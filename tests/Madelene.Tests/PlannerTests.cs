using Madelene.Filtering;
using Madelene.Model;
using Madelene.Search;
using Xunit;

namespace Madelene.Tests;

/// <summary>The shared IVF probe budget, the rescore pool cap and int8 merges.</summary>
public sealed class PlannerTests
{
    private const int Dims = 64;

    [Fact]
    public void IvfSegmentsShareOneProbeBudget()
    {
        using var tmp = new TempDirectory();
        const int days = 8, perDay = 10_000;
        var docs = TestData.Documents(days * perDay, Dims, seed: 11, days: days);
        using var index = VectorIndex.Create(tmp.Path, TestData.Definition("p", Dims, new MadeleneIndexOptions
        {
            SealRows = 10_000, IvfMinRows = 5_000, ExactScanThreshold = 100, Bucket = TimeSpan.FromDays(1),
        }));
        index.UpsertMany(docs);
        index.Flush();
        index.Compact(force: true);
        Assert.Equal(days, index.Segments.Count(s => s.Clusters > 1));

        var rng = new Random(5);
        double recall = 0;
        long scored = 0;
        const int queries = 30, k = 10;
        for (var q = 0; q < queries; q++)
        {
            var query = TestData.Near(docs[rng.Next(docs.Count)].Vector, rng, 0.8f);
            var truth = docs.OrderByDescending(d => TestData.Dot(query, d.Vector)).Take(k).Select(d => d.Id).ToHashSet();
            var result = index.Search(Request(query, k, candidates: 100));
            Assert.Equal(days, result.Stats.SegmentsIvf);
            recall += (double)result.Hits.Count(h => truth.Contains(h.Id)) / k;
            scored += result.Stats.RowsScored;
        }

        // A per-segment budget of 8 × 1,000 matching rows would read ~80 % of every segment; the shared budget
        // reads ~8,000 rows across all eight.
        var scannedFraction = (double)scored / queries / docs.Count;
        Assert.True(scannedFraction < 0.25, $"scanned {scannedFraction:P1} of rows per query");
        Assert.True(recall / queries >= 0.90, $"recall {recall / queries:F3}");
    }

    [Fact]
    public void SelectiveFilterStillGathersEnoughMatchingRows()
    {
        using var tmp = new TempDirectory();
        var docs = TestData.Documents(60_000, Dims, seed: 12, days: 6);
        using var index = VectorIndex.Create(tmp.Path, TestData.Definition("s", Dims, new MadeleneIndexOptions
        {
            SealRows = 10_000, IvfMinRows = 5_000, ExactScanThreshold = 100, Bucket = TimeSpan.FromDays(1),
        }));
        index.UpsertMany(docs);
        index.Flush();
        index.Compact(force: true);

        const string filter = """{ "src": "src3" }"""; // ~5 % of rows: IVF probing, not the exact path
        var node = JsonFilterParser.Parse(filter);
        var rng = new Random(6);
        double recall = 0;
        const int queries = 30, k = 10;
        for (var q = 0; q < queries; q++)
        {
            var query = TestData.Near(docs[rng.Next(docs.Count)].Vector, rng, 0.8f);
            var truth = docs.Where(d => DocumentFilterEvaluator.Matches(node, d.Fields, "ts", d.TimeUnixMs))
                .OrderByDescending(d => TestData.Dot(query, d.Vector)).Take(k).Select(d => d.Id).ToHashSet();
            var result = index.Search(Request(query, k, candidates: 100, filter: filter));
            Assert.True(result.Stats.SegmentsIvf > 0);
            recall += (double)result.Hits.Count(h => truth.Contains(h.Id)) / k;
        }

        Assert.True(recall / queries >= 0.90, $"recall {recall / queries:F3}");
    }

    [Fact]
    public void LargeLimitsGetARescorePoolAboveTenThousand()
    {
        using var tmp = new TempDirectory();
        var docs = TestData.Documents(20_000, Dims, seed: 13, days: 1);
        using var index = VectorIndex.Create(tmp.Path, TestData.Definition("c", Dims, new MadeleneIndexOptions
        {
            SealRows = 50_000, IvfMinRows = 1_000_000, ExactScanThreshold = 100, RescorePoolFraction = 1.0,
        }));
        index.UpsertMany(docs);
        index.Flush();

        var query = docs[0].Vector;
        // pool = matched rows (fraction 1.0), capped at max(10,000, 64 × limit)
        Assert.Equal(10_000, index.Search(Request(query, 24, candidates: 2_000)).Stats.RowsRescored);
        Assert.Equal(200 * 64, index.Search(Request(query, 200, candidates: 2_000)).Stats.RowsRescored);
    }

    [Fact]
    public void Int8MergesKeepExactResults()
    {
        using var tmp = new TempDirectory();
        var docs = TestData.Documents(12_000, Dims, seed: 14, days: 1);
        using var index = VectorIndex.Create(tmp.Path, TestData.Definition("m", Dims, new MadeleneIndexOptions
        {
            SealRows = 3_000, IvfMinRows = 8_000, ExactScanThreshold = 100, Bucket = TimeSpan.FromDays(2),
        }));
        index.UpsertMany(docs);
        index.Flush();
        Assert.True(index.Segments.Count >= 4);

        var queries = Enumerable.Range(0, 10).Select(i => docs[i * 997].Vector).ToList();
        var before = queries.Select(q => index.Search(Request(q, 10, exact: true)).Hits).ToList();

        index.Compact(force: true); // rows are carried over as int8 and decoded per row by the builder
        Assert.Single(index.Segments);
        Assert.True(index.Segments[0].Clusters > 1);

        // Re-quantizing a decoded int8 vector can move a score by a rounding step, which may swap near-ties,
        // so compare as sets and per id.
        for (var i = 0; i < queries.Count; i++)
        {
            var after = index.Search(Request(queries[i], 10, exact: true)).Hits.ToDictionary(h => h.Id, h => h.Score);
            Assert.True(before[i].Count(h => after.ContainsKey(h.Id)) >= 9);
            Assert.Equal(before[i][0].Id, after.MaxBy(kv => kv.Value).Key);
            foreach (var hit in before[i].Where(h => after.ContainsKey(h.Id)))
                Assert.InRange(after[hit.Id] - hit.Score, -2e-3, 2e-3);
        }
    }

    [Fact]
    public void ProbeFloorScansTheSameRowsWhateverTheSegmentSplit()
    {
        const long rows = 100_000_000, reference = 10_000_000;
        static long Lists(long segmentRows) => (long)System.Math.Round(2 * System.Math.Sqrt(segmentRows));

        // 10 × 10M rows (6,325 lists of ~1,581 rows) vs 100 × 1M rows (2,000 lists of 500 rows).
        var large = VectorIndex.ListsPerProbeFraction(10 * Lists(10_000_000), 10, rows, reference);
        var small = VectorIndex.ListsPerProbeFraction(100 * Lists(1_000_000), 100, rows, reference);
        var largeRows = large * (rows / (10.0 * Lists(10_000_000)));
        var smallRows = small * (rows / (100.0 * Lists(1_000_000)));
        Assert.InRange(smallRows / largeRows, 0.99, 1.01);
        // Segments at the reference size keep lists ÷ √segments.
        Assert.Equal(10 * Lists(10_000_000) / System.Math.Sqrt(10), large, 6);

        // 0 is the 0.3.0 floor: lists ÷ √segments, a third of the rows at 1M-row segments.
        var old = VectorIndex.ListsPerProbeFraction(100 * Lists(1_000_000), 100, rows, 0);
        Assert.Equal(100 * Lists(1_000_000) / 10.0, old, 6);
        Assert.InRange(old / small, 0.31, 0.32);

        // An index smaller than the reference counts as one segment; a segment larger than it is unaffected.
        Assert.Equal(4_000, VectorIndex.ListsPerProbeFraction(4_000, 2, 2_000_000, reference), 6);
        Assert.Equal(14_142, VectorIndex.ListsPerProbeFraction(14_142, 1, 50_000_000, reference), 6);
    }

    [Fact]
    public void NearlyNearestListsCountsListsWithinTheDistanceRatio()
    {
        var query = TestData.Normalize([1f, 0f, 0f, 0f, 0f, 0f, 0f, 0f]);
        // Unit query and centroids: distance² = 2 − 2·dot. Nearest dot 0.9 → distance² 0.2.
        float[][] dots = [[0.9f, 0.85f, 0.5f], [0.88f, 0.1f], [0.95f]];
        bool[] flat = [false, false, true]; // the flat segment's 0.95 must not count as the nearest
        Assert.Equal(1, VectorIndex.NearlyNearestLists(query, dots, flat, 0.0));
        // ratio 0.2 → distance² ≤ 1.44 × 0.2 = 0.288 → dot ≥ 0.856: 0.9 and 0.88
        Assert.Equal(2, VectorIndex.NearlyNearestLists(query, dots, flat, 0.2));
        // ratio 0.3 → distance² ≤ 0.338 → dot ≥ 0.831: 0.9, 0.85, 0.88
        Assert.Equal(3, VectorIndex.NearlyNearestLists(query, dots, flat, 0.3));
    }

    [Fact]
    public void AdaptiveProbingSpendsMoreOnlyOnQueriesFarFromEveryCentroid()
    {
        const int days = 4, perDay = 10_000, k = 10;
        var docs = TestData.Documents(days * perDay, Dims, seed: 21, days: days);
        (long Near, long Far) Scored(double ratio)
        {
            using var tmp = new TempDirectory();
            using var index = VectorIndex.Create(tmp.Path, TestData.Definition("a", Dims, new MadeleneIndexOptions
            {
                SealRows = 10_000, IvfMinRows = 5_000, ExactScanThreshold = 100, Bucket = TimeSpan.FromDays(1),
                ProbeDistanceRatio = ratio, MaxProbeFraction = 0.5,
                // A small row target, so the list floor decides how much is probed (as at scale, where the
                // floor covers ~1M rows and the target 8,000).
                MinRescorePool = 10, ProbeCandidateFactor = 1,
            }));
            index.UpsertMany(docs);
            index.Flush();
            index.Compact(force: true);
            var rng = new Random(9);
            long near = 0, far = 0;
            for (var q = 0; q < 20; q++)
            {
                // Near: close to a stored vector, so one centroid is clearly nearest. Far: a random direction,
                // about equally far from every centroid (like a CLIP text query against image vectors).
                near += index.Search(Request(TestData.Near(docs[rng.Next(docs.Count)].Vector, rng, 0.3f), k, candidates: 100)).Stats.RowsScored;
                far += index.Search(Request(TestData.Normalize(TestData.Gaussian(rng, Dims)), k, candidates: 100)).Stats.RowsScored;
            }

            return (near, far);
        }

        var off = Scored(0);
        var on = Scored(0.2);
        Assert.True(on.Far > off.Far * 1.5, $"far queries: {off.Far:N0} rows scored off, {on.Far:N0} on");
        Assert.True(on.Near < off.Near * 1.5, $"near queries: {off.Near:N0} rows scored off, {on.Near:N0} on");
    }

    [Fact]
    public void FilteredFloorScalesWithSelectivityUpToTheBoost()
    {
        Assert.Equal(100, VectorIndex.FilteredFloor(100, 1_000, 1_000, 4)); // unfiltered
        Assert.Equal(100, VectorIndex.FilteredFloor(100, 50, 1_000, 1)); // off
        Assert.Equal(200, VectorIndex.FilteredFloor(100, 500, 1_000, 4)); // 50 %: × 2
        Assert.Equal(400, VectorIndex.FilteredFloor(100, 10, 1_000, 4)); // 1 %: capped at × 4
        Assert.Equal(100, VectorIndex.FilteredFloor(100, 0, 1_000, 4));
    }

    [Fact]
    public void FilteredProbingFindsMatchesThatClusterAwayFromTheQuery()
    {
        // The filtered attribute follows the vector's cluster (like a vehicle make in CLIP space), so its rows sit
        // in a few lists that a query from elsewhere ranks low. A random-direction query (like a text query) with
        // the floor deciding the probe depth, as at scale.
        const int k = 10, days = 4, perDay = 10_000;
        var rng = new Random(31);
        var centres = TestData.Centres(50, Dims, 32);
        var docs = new List<IndexDocument>(days * perDay);
        for (var i = 0; i < days * perDay; i++)
        {
            var c = rng.Next(centres.Length);
            var fields = new Dictionary<string, IReadOnlyList<FieldValue>> { ["src"] = [FieldValue.String("src" + c % 20)] };
            var time = FieldValue.ToUnixMs(TestData.Epoch.AddMinutes(rng.NextDouble() * days * 24 * 60));
            docs.Add(new IndexDocument($"doc{i}", TestData.Near(centres[c], rng, 0.6f), fields, time));
        }

        const string filter = """{ "src": "src3" }"""; // ~6 % of rows, in 3 of 50 clusters
        var node = JsonFilterParser.Parse(filter);
        var queries = Enumerable.Range(0, 30).Select(_ => TestData.Normalize(TestData.Gaussian(rng, Dims))).ToList();
        var truths = queries.Select(q => docs.Where(d => DocumentFilterEvaluator.Matches(node, d.Fields, "ts", d.TimeUnixMs))
            .OrderByDescending(d => TestData.Dot(q, d.Vector)).Take(k).Select(d => d.Id).ToHashSet()).ToList();

        (double Recall, long Filtered, long Unfiltered) Run(double boost)
        {
            using var tmp = new TempDirectory();
            using var index = VectorIndex.Create(tmp.Path, TestData.Definition("f", Dims, new MadeleneIndexOptions
            {
                SealRows = 10_000, IvfMinRows = 5_000, ExactScanThreshold = 100, Bucket = TimeSpan.FromDays(1),
                MinRescorePool = 10, ProbeCandidateFactor = 1, FilteredProbeBoost = boost,
            }));
            index.UpsertMany(docs);
            index.Flush();
            index.Compact(force: true);
            double recall = 0;
            long filtered = 0, unfiltered = 0;
            for (var q = 0; q < queries.Count; q++)
            {
                var result = index.Search(Request(queries[q], k, candidates: 100, filter: filter));
                Assert.True(result.Stats.SegmentsIvf > 0);
                recall += (double)result.Hits.Count(h => truths[q].Contains(h.Id)) / k;
                filtered += result.Stats.RowsScored;
                unfiltered += index.Search(Request(queries[q], k, candidates: 100)).Stats.RowsScored;
            }

            return (recall / queries.Count, filtered, unfiltered);
        }

        var off = Run(1);
        var on = Run(4);
        Assert.True(on.Recall >= off.Recall + 0.1, $"recall {off.Recall:F3} off, {on.Recall:F3} on");
        Assert.True(on.Filtered <= on.Unfiltered, $"filtered {on.Filtered:N0} rows scored, unfiltered {on.Unfiltered:N0}");
        Assert.Equal(off.Unfiltered, on.Unfiltered);
    }

    private static VectorSearchRequest Request(float[] query, int limit, bool exact = false, string? filter = null, int? candidates = null) => new()
    {
        Index = "x",
        Path = "embedding",
        QueryVector = query,
        Limit = limit,
        NumCandidates = exact ? null : candidates ?? System.Math.Max(limit * 10, 100),
        Exact = exact,
        Filter = filter == null ? FilterNode.MatchAll : JsonFilterParser.Parse(filter),
    };
}

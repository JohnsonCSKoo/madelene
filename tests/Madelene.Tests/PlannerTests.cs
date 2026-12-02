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

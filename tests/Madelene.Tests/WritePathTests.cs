using System.Collections.Concurrent;
using Madelene.Filtering;
using Madelene.Model;
using Madelene.Mongo;
using Madelene.Search;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using Xunit;

namespace Madelene.Tests;

/// <summary>Background seals, the lock-free write buffer, batched upserts, planner routing and sync error handling.</summary>
public sealed class WritePathTests
{
    private const int Dims = 32;

    [Fact]
    public void BackgroundSealsKeepEveryRowSearchableAndDurable()
    {
        using var tmp = new TempDirectory();
        var docs = TestData.Documents(12_000, Dims, seed: 21, days: 3);
        var options = new MadeleneIndexOptions { SealRows = 500, IvfMinRows = 1_000_000, MaxPendingSeals = 2 };
        var written = 0;
        var failures = new ConcurrentQueue<string>();
        using (var index = VectorIndex.Create(tmp.Path, TestData.Definition("s", Dims, options)))
        {
            using var stop = new CancellationTokenSource();
            // Readers: any row written so far must be found by an exact search for its own vector, whether it is
            // in the active buffer, a frozen buffer being sealed, or a segment.
            var readers = Enumerable.Range(0, 3).Select(r => new Thread(() =>
            {
                var rng = new Random(r);
                while (!stop.IsCancellationRequested)
                {
                    var upTo = Volatile.Read(ref written);
                    if (upTo == 0)
                        continue;
                    var doc = docs[rng.Next(upTo)];
                    var hits = index.Search(Request(doc.Vector, 3, exact: true)).Hits;
                    if (!hits.Any(h => h.Id == doc.Id))
                        failures.Enqueue($"{doc.Id} missing after {upTo} writes");
                    if (hits.Select(h => h.Id).Distinct().Count() != hits.Count)
                        failures.Enqueue("duplicate hit");
                }
            })).ToArray();
            foreach (var reader in readers)
                reader.Start();

            foreach (var doc in docs)
            {
                index.Upsert(doc);
                Interlocked.Increment(ref written);
            }

            index.Flush("cp-1");
            stop.Cancel();
            foreach (var reader in readers)
                reader.Join();

            var stats = index.GetStatistics();
            Assert.Equal(0, stats.BufferedRows);
            Assert.Equal(docs.Count, stats.LiveSegmentRows);
            Assert.Equal("cp-1", stats.Checkpoint);
        }

        Assert.Empty(failures);
        using var reopened = VectorIndex.Open(tmp.Path, "s");
        Assert.Equal(docs.Count, reopened.GetStatistics().LiveSegmentRows);
        Assert.Equal("cp-1", reopened.Checkpoint);
        foreach (var doc in docs.Where((_, i) => i % 997 == 0))
            Assert.Equal(doc.Id, reopened.Search(Request(doc.Vector, 1, exact: true)).Hits[0].Id);
    }

    [Fact]
    public void DeletesAndUpsertsThatHitPendingSealsAreCarriedOver()
    {
        using var tmp = new TempDirectory();
        var docs = TestData.Documents(6_000, Dims, seed: 22, days: 2);
        var replacement = TestData.Documents(6_000, Dims, seed: 23, days: 2);
        var options = new MadeleneIndexOptions { SealRows = 700, IvfMinRows = 1_000_000, MaxPendingSeals = 3 };
        var deleted = new HashSet<string>();
        var moved = new Dictionary<string, float[]>();
        using (var index = VectorIndex.Create(tmp.Path, TestData.Definition("d", Dims, options)))
        {
            for (var i = 0; i < docs.Count; i++)
            {
                index.Upsert(docs[i]);
                // Mutate rows written a little earlier: they are often in a frozen buffer whose segment is being built.
                if (i >= 500 && i % 3 == 0)
                {
                    var victim = docs[i - 500];
                    if (index.Delete(victim.Id))
                    {
                        deleted.Add(victim.Id);
                        moved.Remove(victim.Id); // moved earlier, deleted now
                    }
                }
                else if (i >= 400 && i % 5 == 0)
                {
                    var target = docs[i - 400];
                    if (deleted.Contains(target.Id))
                        continue;
                    index.Upsert(new IndexDocument(target.Id, replacement[i].Vector, target.Fields, target.TimeUnixMs));
                    moved[target.Id] = replacement[i].Vector;
                }
            }

            index.Flush();
            Check(index);
        }

        using var reopened = VectorIndex.Open(tmp.Path, "d");
        Check(reopened);

        void Check(VectorIndex index)
        {
            Assert.Equal(docs.Count - deleted.Count, index.GetStatistics().LiveSegmentRows);
            foreach (var id in deleted.Take(200))
            {
                var doc = docs[int.Parse(id[3..])];
                Assert.DoesNotContain(index.Search(Request(doc.Vector, 5, exact: true)).Hits, h => h.Id == id);
            }

            foreach (var (id, vector) in moved.Take(200))
            {
                var hits = index.Search(Request(vector, 5, exact: true)).Hits;
                Assert.Equal(id, hits[0].Id);
                Assert.Single(hits, h => h.Id == id);
            }
        }
    }

    [Fact]
    public void AFailedSealIsReportedOnceThenRetriedAndNoCheckpointPassesIt()
    {
        using var tmp = new TempDirectory();
        var docs = TestData.Documents(1_000, Dims, seed: 24, days: 1);
        var options = new MadeleneIndexOptions { SealRows = 10_000, IvfMinRows = 1_000_000 };
        using var index = VectorIndex.Create(tmp.Path, TestData.Definition("f", Dims, options));
        index.UpsertMany(docs);

        // A file where the first segment's temporary directory must go makes the build fail.
        var blocker = Path.Combine(tmp.Path, "seg-00000001.tmp");
        File.WriteAllText(blocker, "in the way");
        Assert.Throws<IOException>(() => index.Flush("cp-1"));
        Assert.Null(index.Checkpoint);
        Assert.Equal(docs.Count, index.GetStatistics().BufferedRows);
        Assert.Equal(docs[5].Id, index.Search(Request(docs[5].Vector, 1, exact: true)).Hits[0].Id); // still searchable

        File.Delete(blocker);
        index.Flush("cp-2");
        Assert.Equal("cp-2", index.Checkpoint);
        Assert.Equal(docs.Count, index.GetStatistics().LiveSegmentRows);
        Assert.Equal(0, index.GetStatistics().BufferedRows);
    }

    [Fact]
    public void UpsertManyMatchesOneByOneUpserts()
    {
        var docs = TestData.Documents(4_000, Dims, seed: 25, days: 4);
        var rng = new Random(26);
        // Re-upserts of existing ids (moved vectors), duplicates within the batch, and new ids.
        var batch = new List<IndexDocument>();
        for (var i = 0; i < 3_000; i++)
        {
            var source = docs[rng.Next(docs.Count)];
            var id = i % 4 == 0 ? $"new{i}" : source.Id;
            batch.Add(new IndexDocument(id, TestData.Normalize(TestData.Gaussian(rng, Dims)), source.Fields, source.TimeUnixMs));
        }

        var options = new MadeleneIndexOptions { SealRows = 600, IvfMinRows = 1_000_000 };
        using var tmpA = new TempDirectory();
        using var tmpB = new TempDirectory();
        using var a = VectorIndex.Create(tmpA.Path, TestData.Definition("a", Dims, options));
        using var b = VectorIndex.Create(tmpB.Path, TestData.Definition("b", Dims, options));
        foreach (var index in new[] { a, b })
        {
            index.UpsertMany(docs.Take(3_000));
            index.Flush();
            foreach (var doc in docs.Skip(3_000))
                index.Upsert(doc); // some rows still buffered when the batch starts
        }

        foreach (var doc in batch)
            a.Upsert(doc);
        b.UpsertMany(batch);
        a.Flush();
        b.Flush();

        Assert.Equal(a.GetStatistics().LiveSegmentRows, b.GetStatistics().LiveSegmentRows);
        foreach (var doc in batch.Take(300))
        {
            var ha = a.Search(Request(doc.Vector, 10, exact: true)).Hits.Select(h => h.Id).ToList();
            var hb = b.Search(Request(doc.Vector, 10, exact: true)).Hits.Select(h => h.Id).ToList();
            Assert.Equal(ha, hb);
        }
    }

    [Fact]
    public void FlatScanFractionRoutesSelectiveFiltersAwayFromIvf()
    {
        using var tmp = new TempDirectory();
        var docs = TestData.Documents(20_000, Dims, seed: 27, days: 1);
        var options = new MadeleneIndexOptions
        {
            SealRows = 5_000, IvfMinRows = 8_000, ExactScanThreshold = 100, Bucket = TimeSpan.FromDays(2), FlatScanFraction = 0.1,
        };
        using var index = VectorIndex.Create(tmp.Path, TestData.Definition("p", Dims, options));
        index.UpsertMany(docs);
        index.Flush();
        index.Compact(force: true);
        Assert.Single(index.Segments);
        Assert.True(index.Segments[0].Clusters > 1);

        // "src1" matches ~5 % of rows (20 sources): within 10 %, so the IVF segment is scanned flat.
        var selective = index.Search(Request(docs[0].Vector, 10, filter: """{ "src": "src1" }""")).Stats;
        Assert.Equal(1, selective.SegmentsFlat);
        Assert.Equal(0, selective.SegmentsIvf);

        var broad = index.Search(Request(docs[0].Vector, 10)).Stats;
        Assert.Equal(1, broad.SegmentsIvf);
    }

    [Fact]
    public void OplogRolloverAndHistoryLossTriggerAResync()
    {
        static MongoCommandException Error(int code)
        {
            var connection = new ConnectionId(new ServerId(new ClusterId(), new System.Net.DnsEndPoint("localhost", 27017)));
            return new MongoCommandException(connection, "test", new BsonDocument("getMore", 1), new BsonDocument { { "ok", 0 }, { "code", code } });
        }

        Assert.True(MongoIndexSync.IsResyncRequired(Error(136))); // CappedPositionLost
        Assert.True(MongoIndexSync.IsResyncRequired(Error(286))); // ChangeStreamHistoryLost
        Assert.True(MongoIndexSync.IsResyncRequired(Error(280))); // ChangeStreamFatalError
        Assert.False(MongoIndexSync.IsResyncRequired(Error(11600))); // InterruptedAtShutdown: retry, don't rebuild
        Assert.True(MongoIndexSync.IsResyncRequired(new MongoSyncInvalidatedException("dropped")));
    }

    [Fact]
    public void TimestampCheckpointsResumeAfterTheCheckpointNotAtIt()
    {
        var checkpoint = new BsonTimestamp(1_700_000_000, 5);
        var start = MongoIndexSync.StartAfter(checkpoint.Value);
        Assert.Equal(1_700_000_000, start.Timestamp);
        Assert.Equal(6, start.Increment);
    }

    private static VectorSearchRequest Request(float[] query, int limit, bool exact = false, string? filter = null) => new()
    {
        Index = "x",
        Path = "embedding",
        QueryVector = query,
        Limit = limit,
        NumCandidates = exact ? null : System.Math.Max(limit * 10, 100),
        Exact = exact,
        Filter = filter == null ? FilterNode.MatchAll : JsonFilterParser.Parse(filter),
    };

    /// <summary>
    /// A leftover file that another process holds open (antivirus, backup) must not make the index fail to open
    /// (round 3 crash test, cycle 233: a stale tombstone .tmp file). It is deleted at a later open instead.
    /// </summary>
    [Fact]
    public void OpenSkipsGarbageThatAnotherProcessHoldsOpen()
    {
        using var tmp = new TempDirectory();
        var docs = TestData.Documents(2_000, 16, seed: 51, days: 1);
        string segmentDir;
        using (var index = VectorIndex.Create(tmp.Path, TestData.Definition("gc", 16, new MadeleneIndexOptions { SealRows = 1_000 })))
        {
            index.UpsertMany(docs);
            index.Flush("cp");
            segmentDir = index.Segments[0].Directory;
        }

        var staleTomb = Path.Combine(segmentDir, "tomb-999999.u64.tmp");
        var orphan = Path.Combine(tmp.Path, "seg-99999999");
        Directory.CreateDirectory(orphan);
        File.WriteAllText(staleTomb, "x");
        File.WriteAllText(Path.Combine(orphan, "codes.u8"), "x");
        using (new FileStream(staleTomb, FileMode.Open, FileAccess.Read, FileShare.None))
        using (new FileStream(Path.Combine(orphan, "codes.u8"), FileMode.Open, FileAccess.Read, FileShare.None))
        using (var index = VectorIndex.Open(tmp.Path, "gc"))
        {
            Assert.Equal("cp", index.Checkpoint);
            Assert.Equal(docs.Count, index.GetStatistics().LiveSegmentRows);
        }

        using (VectorIndex.Open(tmp.Path, "gc"))
        {
            Assert.False(File.Exists(staleTomb));
            Assert.False(Directory.Exists(orphan));
        }
    }
}

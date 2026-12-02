using System.Collections.Concurrent;
using Madelene.Filtering;
using Madelene.Model;
using Madelene.Search;
using Xunit;

namespace Madelene.Tests;

/// <summary>Seals built in parallel, checkpoints stored in the background, and batched deletes.</summary>
public sealed class SealPipelineTests
{
    private const int Dims = 32;

    /// <summary>
    /// Background checkpoints taken while several seals build at once (and finish in any order) must be stored in
    /// order, each only once every row written before it is in a published segment.
    /// </summary>
    [Fact]
    public void BackgroundCheckpointsWaitForEverySealBeforeThem()
    {
        using var tmp = new TempDirectory();
        var docs = TestData.Documents(15_000, Dims, seed: 31, days: 3);
        var options = new MadeleneIndexOptions { SealRows = 250, IvfMinRows = 1_000_000, MaxPendingSeals = 4, SealThreads = 4 };
        var stored = new ConcurrentQueue<(int Written, long InSegments)>();
        VectorIndex? current = null;
        using (var index = VectorIndex.Create(tmp.Path, TestData.Definition("c", Dims, options)))
        {
            current = index;
            var taken = 0;
            for (var i = 0; i < docs.Count; i++)
            {
                index.Insert(docs[i]);
                if ((i + 1) % 310 == 0)
                {
                    taken++;
                    index.FlushInBackground($"cp-{i + 1}", cp =>
                        stored.Enqueue((int.Parse(cp[3..]), current!.GetStatistics().LiveSegmentRows)));
                }
            }

            index.Flush($"cp-{docs.Count}");
            var reported = stored.ToArray();
            Assert.Equal(taken, reported.Length); // every background checkpoint is reported once
            for (var i = 0; i < reported.Length; i++)
            {
                Assert.True(reported[i].InSegments >= reported[i].Written,
                    $"checkpoint after {reported[i].Written} rows stored with only {reported[i].InSegments} rows in segments");
                if (i > 0)
                    Assert.True(reported[i].Written > reported[i - 1].Written, "checkpoints stored out of order");
            }
        }

        using var reopened = VectorIndex.Open(tmp.Path, "c");
        Assert.Equal($"cp-{docs.Count}", reopened.Checkpoint);
        Assert.Equal(docs.Count, reopened.GetStatistics().LiveSegmentRows);
        Assert.Equal(reopened.Segments.Count, reopened.Segments.Select(s => s.Id).Distinct().Count());
        foreach (var doc in docs.Where((_, i) => i % 499 == 0))
            Assert.Equal(doc.Id, reopened.Search(Request(doc.Vector, 1)).Hits[0].Id);
    }

    [Fact]
    public void ABackgroundCheckpointIsNotStoredWhileItsSealFails()
    {
        using var tmp = new TempDirectory();
        var docs = TestData.Documents(1_000, Dims, seed: 32, days: 1);
        var options = new MadeleneIndexOptions { SealRows = 10_000, IvfMinRows = 1_000_000 };
        var reported = new ConcurrentQueue<string>();
        using var index = VectorIndex.Create(tmp.Path, TestData.Definition("f", Dims, options));
        index.UpsertMany(docs);

        var blocker = Path.Combine(tmp.Path, "seg-00000001.tmp"); // the first build's temporary directory
        File.WriteAllText(blocker, "in the way");
        index.FlushInBackground("cp-1", reported.Enqueue); // returns although the build will fail

        var failures = 0;
        while (true)
        {
            try
            {
                index.Flush();
                break;
            }
            catch (IOException)
            {
                failures++;
                Assert.Null(index.Checkpoint);
                Assert.Empty(reported);
                Assert.Equal(docs.Count, index.GetStatistics().BufferedRows);
                File.Delete(blocker);
            }
        }

        Assert.True(failures >= 1);
        Assert.Equal("cp-1", index.Checkpoint);
        Assert.Equal(["cp-1"], reported.ToArray());
        Assert.Equal(docs.Count, index.GetStatistics().LiveSegmentRows);
    }

    [Fact]
    public void ABackgroundCheckpointWithNothingPendingIsStoredAtOnce()
    {
        using var tmp = new TempDirectory();
        using var index = VectorIndex.Create(tmp.Path, TestData.Definition("e", Dims));
        string? reported = null;
        index.FlushInBackground("cp-0", cp => reported = cp);
        Assert.Equal("cp-0", reported);
        Assert.Equal("cp-0", index.Checkpoint);
    }

    [Fact]
    public void DeleteManyMatchesOneByOneDeletes()
    {
        var docs = TestData.Documents(5_000, Dims, seed: 33, days: 4);
        var rng = new Random(34);
        var ids = new List<string>();
        for (var i = 0; i < 1_500; i++)
            ids.Add(i % 7 == 0 ? $"missing{i}" : docs[rng.Next(docs.Count)].Id); // includes repeats and unknown ids

        var options = new MadeleneIndexOptions { SealRows = 600, IvfMinRows = 1_000_000 };
        using var tmpA = new TempDirectory();
        using var tmpB = new TempDirectory();
        using var a = VectorIndex.Create(tmpA.Path, TestData.Definition("a", Dims, options));
        using var b = VectorIndex.Create(tmpB.Path, TestData.Definition("b", Dims, options));
        foreach (var index in new[] { a, b })
        {
            index.UpsertMany(docs.Take(4_000));
            index.Flush();
            foreach (var doc in docs.Skip(4_000))
                index.Upsert(doc); // some rows still buffered
        }

        var foundA = ids.Count(a.Delete);
        var foundB = b.DeleteMany(ids);
        Assert.Equal(foundA, foundB);
        a.Flush();
        b.Flush();
        Assert.Equal(docs.Count - ids.Where(id => !id.StartsWith("missing", StringComparison.Ordinal)).Distinct().Count(),
            b.GetStatistics().LiveSegmentRows);
        Assert.Equal(a.GetStatistics().LiveSegmentRows, b.GetStatistics().LiveSegmentRows);
        foreach (var doc in docs.Where((_, i) => i % 37 == 0))
        {
            var ha = a.Search(Request(doc.Vector, 10)).Hits.Select(h => h.Id).ToList();
            var hb = b.Search(Request(doc.Vector, 10)).Hits.Select(h => h.Id).ToList();
            Assert.Equal(ha, hb);
        }
    }

    private static VectorSearchRequest Request(float[] query, int limit) => new()
    {
        Index = "x",
        Path = "embedding",
        QueryVector = query,
        Limit = limit,
        Exact = true,
        Filter = FilterNode.MatchAll,
    };

    /// <summary>
    /// A disk-full while a sealer thread saves tombstones or the manifest must not end the process (it used to:
    /// an unhandled exception on the sealer thread). It is reported to one writer, the checkpoint waiting for that
    /// seal stays pending, and the next save stores everything.
    /// </summary>
    [Fact]
    public void DiskFullWhileSavingAfterASealIsReportedToAWriter()
    {
        using var tmp = new TempDirectory();
        var docs = TestData.Documents(3_000, Dims, seed: 41, days: 1);
        var name = "persist-fail-" + Guid.NewGuid().ToString("N")[..6];
        var failed = 0;
        Storage.FaultInjection.TestOverride = point =>
        {
            if (point == "manifest.before-save" && Thread.CurrentThread.Name?.Contains(name, StringComparison.Ordinal) == true
                && Interlocked.Exchange(ref failed, 1) == 0)
                throw new IOException("There is not enough space on the disk.");
        };
        var reported = 0;
        var durable = new ConcurrentQueue<string>();
        try
        {
            using (var index = VectorIndex.Create(tmp.Path, TestData.Definition(name, Dims, new MadeleneIndexOptions { SealRows = 500, IvfMinRows = 1_000_000 })))
            {
                void Retry(Action write)
                {
                    try
                    {
                        write();
                    }
                    catch (IOException ex) when (ex.Message.StartsWith("Sealing", StringComparison.Ordinal))
                    {
                        reported++;
                        write();
                    }
                }

                for (var i = 0; i < docs.Count; i++)
                {
                    var doc = docs[i];
                    Retry(() => index.Upsert(doc));
                    if (i == 700)
                        index.FlushInBackground("cp-mid", durable.Enqueue);
                }

                Retry(() => index.Flush("cp-end"));
            }

            Assert.Equal(1, failed);
            Assert.Equal(1, reported);
            Assert.Contains("cp-mid", durable);
            using var reopened = VectorIndex.Open(tmp.Path, name);
            Assert.Equal("cp-end", reopened.Checkpoint);
            Assert.Equal(docs.Select(d => d.Id).Distinct().Count(), reopened.GetStatistics().LiveSegmentRows);
        }
        finally
        {
            Storage.FaultInjection.TestOverride = null;
        }
    }

    /// <summary>
    /// The same writes compact to byte-identical segments however the parallel sealers finish (merge inputs are
    /// read in segment-id order, and merged ids are assigned in bucket order).
    /// </summary>
    /// <para>With 5,000-row seals the first seal trains the int8 codebook while later seals wait for it.</para>
    [Theory]
    [InlineData(500)]
    [InlineData(5_000)]
    public void SameWritesCompactToTheSameSegments(int sealRows)
    {
        var docs = TestData.Documents(12_000, Dims, seed: 43, days: 3);
        string[] Build(string dir)
        {
            using var index = VectorIndex.Create(dir, TestData.Definition("det", Dims, new MadeleneIndexOptions
            {
                SealRows = sealRows, IvfMinRows = 2_000, MaxPendingSeals = 4, SealThreads = 4, Bucket = TimeSpan.FromDays(1),
            }));
            index.UpsertMany(docs);
            index.Flush("end");
            index.Compact(force: true);
            static string Hash(string path) => File.Exists(path) ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))) : "absent";
            return index.Segments.OrderBy(s => s.Id)
                .SelectMany(s => new[] { "centroids.f32", "ids.dat", "codes.u8", "vectors.i8", "scales.f32", "refs.u8" }.Select(f =>
                    $"{s.Id}/{f}:{Hash(Path.Combine(s.Directory, f))}"))
                .Append($"codebook:{Hash(Path.Combine(dir, Madelene.Quantization.Int8Codebook.FileName))}")
                .ToArray();
        }

        using var a = new TempDirectory();
        using var b = new TempDirectory();
        var first = Build(a.Path);
        Assert.Equal(first, Build(b.Path));
        Assert.Equal(sealRows >= Madelene.Quantization.Int8Codebook.MinTrainRows, !first[^1].EndsWith("absent", StringComparison.Ordinal));
    }
}

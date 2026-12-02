using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Madelene;
using Madelene.Mongo;
using Madelene.Storage;
using MongoDB.Bson;
using MongoDB.Driver;

// Crash and fault test of the write path: a MongoDB collection is synced into an index by a child process that
// is killed at random moments or crashed / failed (disk full) at chosen points of the write path, while writes
// continue. After every kill the index on disk must open and hold each document at most once; at sync points the
// restarted sync must catch up to exactly the collection's contents (same ids, current versions).
//
//   run   --mongo <uri> --dir <index root> --results <dir> [--cycles 300] [--docs 20000] [--seed 1] [--verify-every 25]
//   child --mongo <uri> --dir <index root> [--until-marker <id>]     (started by run)
return args.Length > 0 && args[0] == "child" ? await Child.RunAsync(Args.Parse(args)) : await Parent.RunAsync(Args.Parse(args));

internal sealed record Args(Dictionary<string, string> Map)
{
    public static Args Parse(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
            if (args[i].StartsWith("--", StringComparison.Ordinal))
                map[args[i]] = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : "true";
        return new Args(map);
    }

    public string S(string k, string? d = null) => Map.TryGetValue(k, out var v) ? v : d ?? throw new ArgumentException($"{k} is required");
    public int I(string k, int d) => Map.TryGetValue(k, out var v) ? int.Parse(v) : d;
}

internal static class Shared
{
    public const string Database = "madelene_crash";
    public const string Collection = "items";
    public const string IndexName = "crash";
    public const int Dims = 32;
    public static readonly DateTime Epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Small seals, buckets and merges, so a few seconds of writes cross every write-path step.</summary>
    public static VectorIndexDefinition Definition() => new()
    {
        Name = IndexName,
        VectorPath = "v",
        Dimensions = Dims,
        FilterPaths = ["g"],
        TimePath = "ts",
        Options = new MadeleneIndexOptions
        {
            SealRows = 1_500, IvfMinRows = 3_000, Bucket = TimeSpan.FromDays(1), MergeFactor = 3,
            SealThreads = 2, MaxPendingSeals = 2, CompactionThreads = 2,
        },
    };

    /// <summary>The vector for one version of one document: random, so two versions are ~orthogonal.</summary>
    public static double[] Vector(int id, int version)
    {
        var rng = new Random(HashCode.Combine(id, version, 77));
        var v = new double[Dims];
        double norm = 0;
        for (var d = 0; d < Dims; d++)
        {
            var u1 = 1.0 - rng.NextDouble();
            var u2 = rng.NextDouble();
            v[d] = Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
            norm += v[d] * v[d];
        }

        norm = Math.Sqrt(norm);
        for (var d = 0; d < Dims; d++)
            v[d] /= norm;
        return v;
    }

    public static BsonDocument Doc(int id, int version, Random rng) => new()
    {
        { "_id", "d" + id },
        { "n", id },
        { "ver", version },
        { "g", "g" + rng.Next(5) },
        { "ts", Epoch.AddDays(rng.Next(6)).AddMinutes(rng.Next(1440)) },
        { "v", new BsonArray(Vector(id, version)) },
    };

    public static IMongoCollection<BsonDocument> Items(string uri) =>
        new MongoClient(uri).GetDatabase(Database).GetCollection<BsonDocument>(Collection);
}

/// <summary>Runs the sync until killed, or until it applies the marker document when --until-marker is given.</summary>
internal static class Child
{
    public static async Task<int> RunAsync(Args a)
    {
        var marker = a.Map.GetValueOrDefault("--until-marker");
        using var cts = new CancellationTokenSource();
        var engine = new MadeleneEngine(a.S("--dir"));
        if (engine.FailedIndexes.TryGetValue(Shared.IndexName, out var failed))
        {
            Console.WriteLine($"FAILED-OPEN {failed.GetType().Name}: {failed.Message}");
            return 3;
        }

        var sync = new MongoIndexSync(engine, Shared.Items(a.S("--mongo")), Shared.Definition(), new MongoSyncOptions
        {
            BatchSize = 500,
            CheckpointEveryChanges = 500,
            CheckpointInterval = TimeSpan.FromMilliseconds(500),
            MaxAwaitTime = TimeSpan.FromMilliseconds(200),
            Log = m => Console.WriteLine("sync: " + m),
            OnChangeApplied = marker == null ? null : c =>
            {
                if (c.DocumentKey["_id"] == marker)
                    cts.Cancel();
            },
        });

        // Merges run beside the sync, as in a host that compacts on a timer.
        var compactor = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(700, cts.Token);
                    sync.Index.Compact();
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    Console.WriteLine($"compaction: {ex.GetType().Name}: {ex.Message}");
                }
            }
        });

        try
        {
            await sync.RunAsync(cts.Token);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"SYNC-ERROR {ex.GetType().Name}: {ex.Message}");
            cts.Cancel();
            return 2;
        }

        cts.Cancel();
        await compactor;
        engine.Dispose();
        Console.WriteLine("CHILD-DONE");
        return 0;
    }
}

internal static class Parent
{
    private sealed record Cycle(int N, string Fault, int ExitCode, bool FaultFired, double Seconds, long LiveRows, int Segments,
        string? Checkpoint, string Check, int Rebuilds);

    public static async Task<int> RunAsync(Args a)
    {
        var uri = a.S("--mongo");
        var root = Path.GetFullPath(a.S("--dir"));
        var results = Path.GetFullPath(a.S("--results"));
        var cycles = a.I("--cycles", 300);
        var docs = a.I("--docs", 20_000);
        var verifyEvery = a.I("--verify-every", 25);
        var rng = new Random(a.I("--seed", 1));
        var logs = Path.Combine(results, "cycles");
        Directory.CreateDirectory(logs);
        var self = typeof(Parent).Assembly.Location;

        void Log(string m)
        {
            var line = $"{DateTime.Now:HH:mm:ss} {m}";
            Console.WriteLine(line);
            File.AppendAllText(Path.Combine(results, "crash-test.log"), line + Environment.NewLine);
        }

        var items = Shared.Items(uri);
        await items.Database.Client.DropDatabaseAsync(Shared.Database);
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
        var seedRng = new Random(2);
        var versions = new Dictionary<int, int>();
        for (var start = 0; start < docs; start += 5_000)
            await items.InsertManyAsync(Enumerable.Range(start, Math.Min(5_000, docs - start)).Select(i => Shared.Doc(i, 0, seedRng)));
        Log($"seeded {docs:N0} documents; {cycles} cycles, verify every {verifyEvery}");

        var history = new List<Cycle>();
        var failures = new List<string>();
        var markers = 0;
        var nextVersion = 1;
        for (var c = 1; c <= cycles && failures.Count == 0; c++)
        {
            // 60 % killed at a random moment, 30 % crashed at a write-path point, 10 % disk full at one.
            var roll = rng.NextDouble();
            string? fault = roll < 0.6 ? null
                : $"{FaultInjection.Points[rng.Next(FaultInjection.Points.Length)]}:{rng.Next(1, 16)}:{(roll < 0.9 ? "crash" : "diskfull")}";
            var killAfter = TimeSpan.FromMilliseconds(rng.Next(300, 6_000));
            var sw = Stopwatch.StartNew();
            var child = Start(self, uri, root, null, fault, Path.Combine(logs, $"{c:D4}.log"));
            using var stopWrites = new CancellationTokenSource();
            var writer = WriteAsync(items, docs, rng.Next(), () => nextVersion++, stopWrites.Token);
            var exited = await WaitAsync(child.Process, fault == null ? killAfter : TimeSpan.FromSeconds(8));
            if (!exited)
                child.Process.Kill(entireProcessTree: true);
            var output = await child.FinishAsync();
            stopWrites.Cancel();
            await writer;
            var fired = output.Contains("MADELENE_FAULT", StringComparison.Ordinal);
            var rebuilds = CountOf(output, "Rebuilding index");

            // After every kill: the index opens, and no document has two live rows.
            var (check, live, segments, checkpoint) = CheckOnDisk(root);
            if (output.Contains("FAILED-OPEN", StringComparison.Ordinal))
                check = "FAIL: child could not open the index: " + Line(output, "FAILED-OPEN");
            if (check.StartsWith("FAIL", StringComparison.Ordinal))
                failures.Add($"cycle {c} ({fault ?? "kill after " + killAfter.TotalMilliseconds + " ms"}): {check}");

            // Sync points: run the sync until it has caught up, then compare with the collection.
            if (failures.Count == 0 && (c % verifyEvery == 0 || c == cycles))
            {
                var verdict = await CatchUpAndCompareAsync(self, uri, root, items, ++markers, Path.Combine(logs, $"{c:D4}-verify.log"));
                check += "; " + verdict;
                if (verdict.StartsWith("FAIL", StringComparison.Ordinal))
                    failures.Add($"cycle {c} verify: {verdict}");
            }

            history.Add(new Cycle(c, fault ?? $"kill@{killAfter.TotalMilliseconds:F0}ms", child.ExitCode, fired, sw.Elapsed.TotalSeconds,
                live, segments, checkpoint?.Length > 40 ? checkpoint[..40] + "…" : checkpoint, check, rebuilds));
            Log($"cycle {c}: {history[^1].Fault}, exit {child.ExitCode}{(fired ? ", fault fired" : "")}, {live:N0} live rows in {segments} segments" +
                $"{(rebuilds > 0 ? $", {rebuilds} rebuild(s)" : "")}: {check}");
            if (failures.Count > 0)
                CopyDirectory(root, Path.Combine(results, $"failed-index-cycle-{c}"));
        }

        var summary = new JsonObject
        {
            ["cycles"] = history.Count,
            ["passed"] = failures.Count == 0,
            ["failures"] = new JsonArray(failures.Select(f => (JsonNode)f).ToArray()),
            ["faultsFired"] = history.Count(h => h.FaultFired),
            ["byFault"] = new JsonObject(history.GroupBy(h => h.Fault.StartsWith("kill", StringComparison.Ordinal) ? "random kill" : h.Fault.Split(':')[0] + ":" + h.Fault.Split(':')[2])
                .OrderBy(g => g.Key).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)new JsonObject
                {
                    ["cycles"] = g.Count(),
                    ["fired"] = g.Count(h => h.FaultFired),
                    ["exitCodes"] = string.Join(",", g.GroupBy(h => h.ExitCode).OrderBy(e => e.Key).Select(e => $"{e.Key}×{e.Count()}")),
                }))),
            ["rebuilds"] = history.Sum(h => h.Rebuilds),
            ["history"] = JsonSerializer.SerializeToNode(history),
        };
        File.WriteAllText(Path.Combine(results, "crash-test.json"), summary.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Log(failures.Count == 0 ? $"PASSED: {history.Count} cycles" : "FAILED: " + string.Join(" | ", failures));
        return failures.Count == 0 ? 0 : 1;
    }

    /// <summary>A child process whose output is buffered and written to its log once it has exited.</summary>
    private sealed class ChildRun(Process process, StringBuilder output, string logPath)
    {
        public Process Process { get; } = process;

        public int ExitCode => Process.ExitCode;

        public async Task<string> FinishAsync()
        {
            await Process.WaitForExitAsync(); // also waits for the redirected streams to close
            string text;
            lock (output)
                text = output.ToString();
            await File.WriteAllTextAsync(logPath, text);
            return text;
        }
    }

    private static ChildRun Start(string self, string uri, string root, string? marker, string? fault, string logPath)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var arg in new[] { self, "child", "--mongo", uri, "--dir", root })
            psi.ArgumentList.Add(arg);
        if (marker != null)
        {
            psi.ArgumentList.Add("--until-marker");
            psi.ArgumentList.Add(marker);
        }

        if (fault != null)
            psi.Environment["MADELENE_FAULT"] = fault;
        else
            psi.Environment.Remove("MADELENE_FAULT");
        var p = Process.Start(psi)!;
        var output = new StringBuilder();
        void Append(string? line)
        {
            if (line == null)
                return;
            lock (output)
                output.AppendLine(line);
        }

        p.OutputDataReceived += (_, e) => Append(e.Data);
        p.ErrorDataReceived += (_, e) => Append(e.Data);
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return new ChildRun(p, output, logPath);
    }

    private static async Task<bool> WaitAsync(Process p, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await p.WaitForExitAsync(cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Random replaces (new version), field-only updates and deletes, in bulk batches, until stopped.</summary>
    private static async Task WriteAsync(IMongoCollection<BsonDocument> items, int docs, int seed, Func<int> nextVersion, CancellationToken stop)
    {
        var rng = new Random(seed);
        var idSpace = (int)(docs * 1.2);
        while (!stop.IsCancellationRequested)
        {
            var ops = new List<WriteModel<BsonDocument>>();
            for (var i = 0; i < 200; i++)
            {
                var id = rng.Next(idSpace);
                var filter = Builders<BsonDocument>.Filter.Eq("_id", "d" + id);
                var r = rng.NextDouble();
                ops.Add(r < 0.5 ? new ReplaceOneModel<BsonDocument>(filter, Shared.Doc(id, nextVersion(), rng)) { IsUpsert = true }
                    : r < 0.7 ? new UpdateOneModel<BsonDocument>(filter, Builders<BsonDocument>.Update.Set("g", "g" + rng.Next(5)))
                    : new DeleteOneModel<BsonDocument>(filter));
            }

            try
            {
                await items.BulkWriteAsync(ops, new BulkWriteOptions { IsOrdered = true }, stop);
                await Task.Delay(50, stop);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Opens the index as a restarted host would and checks that no document has two live rows.</summary>
    private static (string Check, long Live, int Segments, string? Checkpoint) CheckOnDisk(string root)
    {
        if (!Directory.Exists(root))
            return ("ok (no index yet)", 0, 0, null);
        using var engine = new MadeleneEngine(root);
        if (engine.FailedIndexes.TryGetValue(Shared.IndexName, out var failed))
            return ($"FAIL: index does not open: {failed.GetType().Name}: {failed.Message}", 0, 0, null);
        if (!engine.TryGetIndex(Shared.IndexName, out var index))
            return ("ok (no index yet)", 0, 0, null);
        var rows = LiveRows(index);
        var dupes = rows.GroupBy(r => r.Id).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        // A collection scan returns a document deleted and re-inserted during the scan twice, and the initial sync
        // inserts both; the replay from the scan's start time removes them. So duplicates are expected while the
        // checkpoint is still the initial sync's ("ts:"), and are an error once a replayed one ("rt:") is stored.
        var check = dupes.Count == 0 ? "ok"
            : index.Checkpoint?.StartsWith("ts:", StringComparison.Ordinal) == true
                ? $"ok ({dupes.Count} duplicate(s) from the initial scan, before the first replayed checkpoint)"
                : $"FAIL: {dupes.Count} documents with more than one live row (e.g. {string.Join(", ", dupes.Take(5))})";
        return (check, rows.Count, index.Segments.Count, index.Checkpoint);
    }

    private static unsafe List<(string Id, float[] Vector)> LiveRows(VectorIndex index)
    {
        var rows = new List<(string, float[])>();
        foreach (var seg in index.Segments)
        {
            var dims = seg.Dimensions;
            for (var r = 0; r < seg.Rows; r++)
            {
                if (seg.Tombstones.Get(r))
                    continue;
                var v = new float[dims];
                var scale = seg.Scales[r];
                for (var d = 0; d < dims; d++)
                    v[d] = scale * seg.Vectors[(long)r * dims + d];
                rows.Add((seg.GetId(r), v));
            }
        }

        return rows;
    }

    private static async Task<string> CatchUpAndCompareAsync(string self, string uri, string root, IMongoCollection<BsonDocument> items, int marker, string logPath)
    {
        var markerId = $"marker-{marker}";
        await items.InsertOneAsync(new BsonDocument { { "_id", markerId } }); // no vector: not indexed, but seen by the stream
        var child = Start(self, uri, root, markerId, null, logPath);
        if (!await WaitAsync(child.Process, TimeSpan.FromMinutes(3)))
        {
            child.Process.Kill(entireProcessTree: true);
            await child.FinishAsync();
            return "FAIL: the restarted sync did not catch up within 3 minutes";
        }

        var output = await child.FinishAsync();
        if (child.ExitCode != 0)
            return $"FAIL: the restarted sync exited with {child.ExitCode}: {Line(output, "ERROR")}";

        var expected = new Dictionary<string, double[]>();
        using (var cursor = await items.FindAsync(Builders<BsonDocument>.Filter.Exists("v")))
            while (await cursor.MoveNextAsync())
                foreach (var d in cursor.Current)
                    expected[IdCodec.Encode(d["_id"])] = d["v"].AsBsonArray.Select(x => x.ToDouble()).ToArray();

        using var engine = new MadeleneEngine(root);
        var rows = LiveRows(engine.GetIndex(Shared.IndexName));
        var seen = new HashSet<string>();
        var dupes = new List<string>();
        var extra = new List<string>();
        var stale = new List<string>();
        foreach (var (id, v) in rows)
        {
            if (!seen.Add(id))
                dupes.Add(id);
            if (!expected.TryGetValue(id, out var want))
            {
                extra.Add(id);
                continue;
            }

            double dot = 0, nv = 0;
            for (var d = 0; d < v.Length; d++)
            {
                dot += v[d] * want[d];
                nv += v[d] * v[d];
            }

            if (dot / Math.Sqrt(nv) < 0.95)
                stale.Add(id);
        }

        var missing = expected.Keys.Where(k => !seen.Contains(k)).ToList();
        if (dupes.Count + extra.Count + stale.Count + missing.Count == 0)
            return $"verified: {rows.Count:N0} rows = collection";
        static string Few(List<string> l) => l.Count == 0 ? "0" : $"{l.Count} (e.g. {string.Join(", ", l.Take(5))})";
        return $"FAIL: index vs collection ({expected.Count:N0} documents, {rows.Count:N0} rows): duplicates {Few(dupes)}, " +
               $"deleted but present {Few(extra)}, stale version {Few(stale)}, missing {Few(missing)}";
    }

    private static int CountOf(string text, string what)
    {
        var n = 0;
        for (var i = text.IndexOf(what, StringComparison.Ordinal); i >= 0; i = text.IndexOf(what, i + 1, StringComparison.Ordinal))
            n++;
        return n;
    }

    private static string Line(string text, string containing) =>
        text.Split('\n').FirstOrDefault(l => l.Contains(containing, StringComparison.Ordinal))?.Trim() ?? "";

    private static void CopyDirectory(string from, string to)
    {
        if (!Directory.Exists(from))
            return;
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
}

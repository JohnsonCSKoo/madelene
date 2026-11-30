using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Madelene;
using Madelene.Filtering;
using Madelene.Model;
using Madelene.Mongo;
using Madelene.Search;
using MongoDB.Bson;
using MongoDB.Driver;

// Measures how long a write to MongoDB takes to become searchable through Madelene (MongoIndexSync).
// One process: a writer at a fixed rate, the sync with an OnChangeApplied hook, and a probe thread that
// confirms visibility with real searches. Writes per-scenario JSON summaries and per-second timelines.

var o = Options.Parse(args);
if (OperatingSystem.IsWindows())
    Native.timeBeginPeriod(1); // 1 ms sleep granularity instead of 15.6 ms (pacing and probes)
Directory.CreateDirectory(o.Results);
var log = new StreamWriter(Path.Combine(o.Results, o.Scenario + ".log")) { AutoFlush = true };
void Log(string s)
{
    var line = $"[{DateTime.UtcNow:HH:mm:ss.fff}] {s}";
    Console.WriteLine(line);
    lock (log)
        log.WriteLine(line);
}

Log($"scenario {o.Scenario}: {JsonSerializer.Serialize(o)}");
var pool = VectorPool.Load(o.VectorsDir, o.PoolSize);
Log($"vector pool: {pool.Count:N0} x {pool.Dims}");

var client = new MongoClient(o.Mongo);
var db = client.GetDatabase("mbench");
var wc = o.WriteConcern == "majority" ? WriteConcern.WMajority : WriteConcern.W1;
var coll = db.GetCollection<BsonDocument>("items").WithWriteConcern(wc);
var clockOffsetMs = await ClockOffsetMs(db);
Log($"server clock offset vs this machine: {clockOffsetMs:F2} ms (server - local)");

var definition = new VectorIndexDefinition
{
    Name = "bench",
    VectorPath = "embedding",
    Dimensions = pool.Dims,
    FilterPaths = ["tenantId", "sourceId", "tags"],
    TimePath = "timestamp",
    Options = new MadeleneIndexOptions { SealRows = o.SealRows, IvfMinRows = 1_000_000, Bucket = TimeSpan.FromDays(1), ReleaseMemoryAfterCompaction = !o.NoReleaseMemory },
};

var engine = new MadeleneEngine(o.IndexDir);
if (!o.KeepIndex && (engine.TryGetIndex("bench", out _) || engine.FailedIndexes.ContainsKey("bench")))
    engine.DropIndex("bench");
{
    await db.DropCollectionAsync("items");
    // Advance the cluster time past the drop. Otherwise the sync's initial checkpoint can equal the drop's
    // optime, and the inclusive change-stream start replays the drop (rebuild loop; see findings).
    await db.GetCollection<BsonDocument>("marker").InsertOneAsync(new BsonDocument("at", DateTime.UtcNow));
}

var summary = new JsonObject { ["scenario"] = o.Scenario, ["options"] = JsonSerializer.SerializeToNode(o), ["clockOffsetMs"] = clockOffsetMs };

// ---- optional: pre-populate the index directly (for "index already holds N rows" scenarios)
if (o.PrefillRows > 0)
{
    var idx = engine.CreateIndex(definition);
    var sw = Stopwatch.StartNew();
    var days = Math.Max(1, o.PrefillDays);
    var nowMs = FieldValue.ToUnixMs(DateTime.UtcNow);
    for (long i = 0; i < o.PrefillRows; i++)
    {
        // spread over the last `days` days; with --prefill-today all rows land in today's bucket
        var t = o.PrefillToday ? nowMs - 60_000 : nowMs - (long)((days - (double)i / o.PrefillRows * days) * 86_400_000L);
        idx.Insert(new IndexDocument("p" + i.ToString(CultureInfo.InvariantCulture), pool.Vector(i), Fields(i, false), t));
    }

    idx.Flush("prefill");
    Log($"prefilled {o.PrefillRows:N0} rows in {sw.Elapsed.TotalSeconds:F0} s: {idx.GetStatistics()}");
    if (o.PrefillCompact)
    {
        sw.Restart();
        while (idx.Compact() > 0) { }
        Log($"compacted prefill in {sw.Elapsed.TotalSeconds:F0} s: {idx.GetStatistics()}");
    }

    summary["prefill"] = JsonSerializer.SerializeToNode(idx.GetStatistics());
}

// An index that already holds rows (prefill or an existing benchmark index) starts tailing from now. That includes
// a kept index whose checkpoint is a resume token from an earlier scenario: the collection was dropped above, so
// resuming from that token would replay the drop and rebuild the whole index.
if (engine.TryGetIndex("bench", out var pre) && pre.Checkpoint != null)
{
    var ts = await OperationTime(db);
    pre.Flush("ts:" + ts.Value.ToString(CultureInfo.InvariantCulture));
    Log($"existing index {pre.GetStatistics()} will tail from cluster time {ts}");
}

// ---- optional: documents already in MongoDB before the sync starts (initial-sync scenario, update/delete targets)
if (o.SeedDocs > 0)
{
    var sw = Stopwatch.StartNew();
    const int batch = 5_000;
    var tasks = new List<Task>();
    for (long start = 0; start < o.SeedDocs; start += batch)
    {
        var s0 = start;
        var n = (int)Math.Min(batch, o.SeedDocs - start);
        tasks.Add(coll.WithWriteConcern(WriteConcern.W1).InsertManyAsync(Enumerable.Range(0, n).Select(i => Doc(SeedId(s0 + i), s0 + i, DateTime.UtcNow, false)), new InsertManyOptions { IsOrdered = false }));
        if (tasks.Count >= 8)
        {
            await Task.WhenAll(tasks);
            tasks.Clear();
        }
    }

    await Task.WhenAll(tasks);
    Log($"seeded {o.SeedDocs:N0} documents in MongoDB in {sw.Elapsed.TotalSeconds:F0} s ({o.SeedDocs / sw.Elapsed.TotalSeconds:N0} docs/s)");
    summary["seedDocsPerSecond"] = o.SeedDocs / sw.Elapsed.TotalSeconds;
}

// ---- records
var recs = new ConcurrentDictionary<long, Rec>();
var checkpoints = new ConcurrentQueue<DateTime>();
var events = new ConcurrentQueue<(DateTime At, string What)>();
long applied = 0;
var lastSegments = -1;

MongoIndexSync NewSync() => new(engine, coll, definition, new MongoSyncOptions
{
    Log = s => Log("sync: " + s),
    CheckpointEveryChanges = o.CheckpointChanges,
    OnChangeApplied = change =>
    {
        var now = DateTime.UtcNow;
        Interlocked.Increment(ref applied);
        var key = change.DocumentKey["_id"];
        if (!key.IsInt64 || !recs.TryGetValue(key.AsInt64, out var r))
            return;
        r.Visible = now;
        r.Commit = change.WallTime;
    },
    OnCheckpoint = _ => checkpoints.Enqueue(DateTime.UtcNow),
});

var cts = new CancellationTokenSource();
var sync = NewSync();
var swInit = Stopwatch.StartNew();
var syncTask = Task.Run(() => sync.RunAsync(cts.Token));
while (sync.Index.Checkpoint == null || !(sync.Index.Checkpoint.StartsWith("ts:", StringComparison.Ordinal) || sync.Index.Checkpoint.StartsWith("rt:", StringComparison.Ordinal)))
{
    if (syncTask.IsFaulted)
        throw syncTask.Exception!;
    await Task.Delay(50);
}

var initSeconds = swInit.Elapsed.TotalSeconds;
Log($"sync ready after {initSeconds:F1} s: {sync.Index.GetStatistics()}");
if (o.SeedDocs > 0)
{
    summary["initialSync"] = new JsonObject
    {
        ["docs"] = o.SeedDocs, ["seconds"] = initSeconds, ["docsPerSecond"] = o.SeedDocs / initSeconds,
        ["index"] = JsonSerializer.SerializeToNode(sync.Index.GetStatistics()),
    };
    Log($"initial sync: {o.SeedDocs:N0} docs in {initSeconds:F1} s = {o.SeedDocs / initSeconds:N0} docs/s");
}

if (o.Seconds == 0)
{
    cts.Cancel();
    await Finish();
    return;
}

await Task.Delay(TimeSpan.FromSeconds(2)); // let the change stream open

// ---- monitors: seals (segment count) and probes (real searches)
var stopAll = new CancellationTokenSource();
var monitor = Task.Run(async () =>
{
    while (!stopAll.IsCancellationRequested)
    {
        try
        {
            var st = sync.Index.GetStatistics();
            if (lastSegments >= 0 && st.Segments != lastSegments)
                events.Enqueue((DateTime.UtcNow, $"segments {lastSegments} -> {st.Segments}"));
            lastSegments = st.Segments;
        }
        catch (ObjectDisposedException)
        {
        }

        await Task.Delay(500);
    }
});

// thread-pool sampler on its own OS thread (so pool starvation can't hide it)
var poolCsv = new StringBuilder("t_s,threads,pending,completed\n");
var poolSw = Stopwatch.StartNew();
var poolThread = new Thread(() =>
{
    while (!stopAll.IsCancellationRequested)
    {
        lock (poolCsv)
            poolCsv.Append(CultureInfo.InvariantCulture, $"{poolSw.Elapsed.TotalSeconds:F2},{ThreadPool.ThreadCount},{ThreadPool.PendingWorkItemCount},{ThreadPool.CompletedWorkItemCount}\n");
        Thread.Sleep(250);
    }
}) { IsBackground = true, Name = "pool-sampler" };
poolThread.Start();

var probes = new ConcurrentQueue<long>();
var lastWrite = DateTime.UtcNow;
var prober = new Thread(() =>
{
    var pending = new List<long>();
    while (!stopAll.IsCancellationRequested || pending.Count > 0)
    {
        while (probes.TryDequeue(out var p))
            pending.Add(p);
        for (var i = pending.Count - 1; i >= 0; i--)
        {
            var seq = pending[i];
            var r = recs[seq];
            try
            {
                var res = sync.Index.Search(new VectorSearchRequest
                {
                    Index = "bench", Path = "embedding", QueryVector = r.Vector!, Limit = 1, Exact = true,
                    Filter = new InNode("tags", [FieldValue.String("probe" + r.Seq.ToString(CultureInfo.InvariantCulture))]),
                });
                var found = res.Hits.Count > 0;
                if (o.Op == "delete" ? !found : found)
                {
                    r.Searchable = DateTime.UtcNow;
                    pending.RemoveAt(i);
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (stopAll.IsCancellationRequested && (DateTime.UtcNow - lastWrite).TotalSeconds > 60)
            break;
        if (pending.Count == 0)
            Thread.Sleep(1);
        else
            Thread.Yield();
    }
}) { IsBackground = true, Name = "prober" };
prober.Start();

// ---- optional background compaction / restart
Task? compaction = null;
if (o.CompactAt >= 0)
{
    compaction = Task.Run(async () =>
    {
        await Task.Delay(TimeSpan.FromSeconds(o.CompactAt));
        events.Enqueue((DateTime.UtcNow, "compaction start"));
        var sw = Stopwatch.StartNew();
        var replaced = sync.Index.Compact();
        events.Enqueue((DateTime.UtcNow, $"compaction end: replaced {replaced} in {sw.Elapsed.TotalSeconds:F1} s"));
        Log($"compaction: replaced {replaced} segments in {sw.Elapsed.TotalSeconds:F1} s");
    });
}

if (o.RestartAt >= 0)
{
    _ = Task.Run(async () =>
    {
        await Task.Delay(TimeSpan.FromSeconds(o.RestartAt));
        events.Enqueue((DateTime.UtcNow, "sync stopped"));
        Log("restart: stopping sync");
        cts.Cancel();
        await syncTask;
        engine.Dispose();
        await Task.Delay(TimeSpan.FromSeconds(o.RestartDown));
        var sw = Stopwatch.StartNew();
        engine = new MadeleneEngine(o.IndexDir);
        cts = new CancellationTokenSource();
        sync = NewSync();
        syncTask = Task.Run(() => sync.RunAsync(cts.Token));
        events.Enqueue((DateTime.UtcNow, $"sync restarted (engine open {sw.Elapsed.TotalMilliseconds:F0} ms)"));
        Log($"restart: engine reopened in {sw.Elapsed.TotalMilliseconds:F0} ms, resuming from {sync.Index.Checkpoint}");
    });
}

// ---- writer
var started = DateTime.UtcNow;
var deadline = started.AddSeconds(o.Seconds);
long seqNo = 0;
var writeErrors = 0;
var ackLatency = new ConcurrentBag<double>();
if (o.Rate > 0)
{
    var swRate = Stopwatch.StartNew();
    while (DateTime.UtcNow < deadline)
    {
        long due;
        if (o.BurstEvery > 0)
        {
            var bursts = (long)(swRate.Elapsed.TotalSeconds / o.BurstEvery) + 1;
            due = bursts * o.BurstSize;
        }
        else
        {
            due = (long)(swRate.Elapsed.TotalSeconds * o.Rate);
        }

        var n = (int)Math.Min(due - seqNo, 50_000);
        if (n <= 0)
        {
            Thread.Sleep(1);
            continue;
        }

        var batch = new List<(long Seq, Rec Rec)>(n);
        for (var i = 0; i < n; i++)
        {
            var seq = seqNo++;
            var target = o.Op == "insert" ? seq : SeedId(seq);
            var r = new Rec { Seq = seq, Probe = o.Op != "delete" && seq % o.ProbeEvery == 0 };
            if (r.Probe)
                r.Vector = pool.Vector(seq + 1_000_003);
            recs[target] = r;
            batch.Add((target, r));
        }

        try
        {
            var now = DateTime.UtcNow;
            foreach (var (_, r) in batch)
                r.Write = now;
            if (o.Op == "insert")
            {
                var docs = batch.Select(b => Doc(b.Seq, b.Seq + 1_000_003, now, b.Rec.Probe)).ToList();
                if (docs.Count == 1)
                    await coll.InsertOneAsync(docs[0]);
                else
                    await coll.InsertManyAsync(docs, new InsertManyOptions { IsOrdered = false });
            }
            else if (o.Op == "update")
            {
                var models = batch.Select(b => (WriteModel<BsonDocument>)new ReplaceOneModel<BsonDocument>(
                    new BsonDocument("_id", b.Seq), Doc(b.Seq, b.Rec.Seq + 1_000_003, now, b.Rec.Probe))).ToList();
                await coll.BulkWriteAsync(models, new BulkWriteOptions { IsOrdered = false });
            }
            else
            {
                if (batch.Count == 1)
                    await coll.DeleteOneAsync(new BsonDocument("_id", batch[0].Seq));
                else
                    await coll.DeleteManyAsync(new BsonDocument("_id", new BsonDocument("$in", new BsonArray(batch.Select(b => b.Seq)))));
            }

            var ack = DateTime.UtcNow;
            foreach (var (_, r) in batch)
                r.Ack = ack;
            ackLatency.Add((ack - now).TotalMilliseconds);
            lastWrite = ack;
            foreach (var (t, r) in batch)
                if (r.Probe)
                    probes.Enqueue(t);
        }
        catch (MongoException ex)
        {
            writeErrors++;
            Log("write error: " + ex.Message);
        }
    }
}
else
{
    // max rate: parallel writers of 1,000-doc batches
    var writers = Enumerable.Range(0, o.Writers).Select(w => Task.Run(async () =>
    {
        while (DateTime.UtcNow < deadline)
        {
            var start = Interlocked.Add(ref seqNo, 1000) - 1000;
            var now = DateTime.UtcNow;
            var docs = new List<BsonDocument>(1000);
            for (var i = 0; i < 1000; i++)
            {
                var seq = start + i;
                var r = new Rec { Seq = seq, Write = now };
                recs[seq] = r;
                docs.Add(Doc(seq, seq + 1_000_003, now, false));
            }

            await coll.InsertManyAsync(docs, new InsertManyOptions { IsOrdered = false });
            var ack = DateTime.UtcNow;
            for (var i = 0; i < 1000; i++)
                recs[start + i].Ack = ack;
            ackLatency.Add((ack - now).TotalMilliseconds);
            lastWrite = ack;
        }
    })).ToArray();
    await Task.WhenAll(writers);
}

var writeSeconds = (DateTime.UtcNow - started).TotalSeconds;
Log($"writer done: {seqNo:N0} ops in {writeSeconds:F0} s = {seqNo / writeSeconds:N0} ops/s, {writeErrors} errors");

// wait for everything to become visible
var waitStart = DateTime.UtcNow;
while (recs.Values.Any(r => r.Visible == null) && (DateTime.UtcNow - waitStart).TotalSeconds < 300)
    await Task.Delay(100);
var catchUpSeconds = (DateTime.UtcNow - waitStart).TotalSeconds;
Log($"all visible {catchUpSeconds:F1} s after the writer stopped ({recs.Values.Count(r => r.Visible == null)} never seen)");
stopAll.Cancel();
prober.Join(TimeSpan.FromSeconds(30));
if (compaction != null)
    await compaction;
await Task.Delay(TimeSpan.FromSeconds(31)); // one more checkpoint interval so durability can be measured
cts.Cancel();
await syncTask;
await monitor;

// ---- analysis
var warm = started.AddSeconds(o.Warmup);
var rows = recs.Values.Where(r => r.Write >= warm && r.Visible != null).OrderBy(r => r.Write).ToList();
var cps = checkpoints.OrderBy(x => x).ToArray();
DateTime? Durable(DateTime visible)
{
    var i = Array.BinarySearch(cps, visible);
    i = i >= 0 ? i : ~i;
    return i < cps.Length ? cps[i] : null;
}

var commitToVisible = rows.Where(r => r.Commit != null).Select(r => (r.Visible!.Value - r.Commit!.Value).TotalMilliseconds + clockOffsetMs).ToList();
var writeToVisible = rows.Select(r => (r.Visible!.Value - r.Write).TotalMilliseconds).ToList();
var ackToVisible = rows.Where(r => r.Ack != null).Select(r => (r.Visible!.Value - r.Ack!.Value).TotalMilliseconds).ToList();
var writeToAck = rows.Where(r => r.Ack != null).Select(r => (r.Ack!.Value - r.Write).TotalMilliseconds).ToList();
var writeToSearchable = rows.Where(r => r.Searchable != null).Select(r => (r.Searchable!.Value - r.Write).TotalMilliseconds).ToList();
var visibleToSearchable = rows.Where(r => r.Searchable != null).Select(r => (r.Searchable!.Value - r.Visible!.Value).TotalMilliseconds).ToList();
var writeToDurable = rows.Select(r => Durable(r.Visible!.Value) is { } d ? (d - r.Write).TotalMilliseconds : double.NaN).Where(x => !double.IsNaN(x)).ToList();

summary["ops"] = seqNo;
summary["opsPerSecond"] = seqNo / writeSeconds;
summary["measured"] = rows.Count;
summary["writeErrors"] = writeErrors;
summary["catchUpSecondsAfterWriterStopped"] = catchUpSeconds;
summary["neverVisible"] = recs.Values.Count(r => r.Visible == null);
summary["commitToVisibleMs"] = Stats(commitToVisible);
summary["writeToVisibleMs"] = Stats(writeToVisible);
summary["writeToAckMs"] = Stats(writeToAck);
summary["ackToVisibleMs"] = Stats(ackToVisible);
summary["writeToSearchableMs"] = Stats(writeToSearchable);
summary["visibleToSearchableMs"] = Stats(visibleToSearchable);
summary["writeToDurableMs"] = Stats(writeToDurable);
summary["checkpoints"] = cps.Length;
summary["events"] = new JsonArray(events.Select(e => (JsonNode)$"{(e.At - started).TotalSeconds:F1}s {e.What}").ToArray());

// per-second timeline of write->visible
var timeline = new StringBuilder("second,ops,p50_ms,p99_ms,max_ms\n");
foreach (var g in recs.Values.Where(r => r.Visible != null).GroupBy(r => (int)(r.Write - started).TotalSeconds).OrderBy(g => g.Key))
{
    var l = g.Select(r => (r.Visible!.Value - r.Write).TotalMilliseconds).OrderBy(x => x).ToList();
    timeline.Append(CultureInfo.InvariantCulture, $"{g.Key},{l.Count},{Pct(l, 0.5):F2},{Pct(l, 0.99):F2},{l[^1]:F2}\n");
}

File.WriteAllText(Path.Combine(o.Results, o.Scenario + "-timeline.csv"), timeline.ToString());
lock (poolCsv)
    File.WriteAllText(Path.Combine(o.Results, o.Scenario + "-threadpool.csv"), poolCsv.ToString());
await Finish();

async Task Finish()
{
    summary["finalIndex"] = JsonSerializer.SerializeToNode(sync.Index.GetStatistics());
    File.WriteAllText(Path.Combine(o.Results, o.Scenario + ".json"), summary.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    Log("summary: " + summary.ToJsonString().Replace("\"options\":", "\n  options:", StringComparison.Ordinal)[..Math.Min(3000, summary.ToJsonString().Length)]);
    engine.Dispose();
    await Task.CompletedTask;
}

static JsonObject Stats(List<double> v)
{
    if (v.Count == 0)
        return new JsonObject { ["count"] = 0 };
    v.Sort();
    return new JsonObject
    {
        ["count"] = v.Count, ["mean"] = Math.Round(v.Average(), 3), ["p50"] = Math.Round(Pct(v, 0.5), 3), ["p95"] = Math.Round(Pct(v, 0.95), 3),
        ["p99"] = Math.Round(Pct(v, 0.99), 3), ["p999"] = Math.Round(Pct(v, 0.999), 3), ["max"] = Math.Round(v[^1], 3), ["min"] = Math.Round(v[0], 3),
    };
}

static double Pct(List<double> sorted, double p) => sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];

long SeedId(long i) => 1_000_000_000_000L + i;

Dictionary<string, IReadOnlyList<FieldValue>> Fields(long i, bool probe)
{
    var tags = new List<FieldValue> { FieldValue.String("tag" + (i % 97)), FieldValue.String("tag" + (i % 13 + 100)) };
    return new() { ["tenantId"] = [FieldValue.String("t1")], ["sourceId"] = [FieldValue.String("src" + (i % 200))], ["tags"] = tags };
}

BsonDocument Doc(long id, long vectorSeed, DateTime now, bool probe)
{
    var v = pool.Vector(vectorSeed);
    var bytes = new byte[2 + v.Length * 4];
    bytes[0] = 0x27;
    MemoryMarshal.Cast<float, byte>(v).CopyTo(bytes.AsSpan(2));
    var tags = new BsonArray { "tag" + (id % 97), "tag" + (id % 13 + 100) };
    if (probe)
        tags.Add("probe" + (o.Op == "insert" ? id : id - 1_000_000_000_000L).ToString(CultureInfo.InvariantCulture));
    return new BsonDocument
    {
        { "_id", id },
        { "embedding", new BsonBinaryData(bytes, BsonBinarySubType.Vector) },
        { "tenantId", "t1" },
        { "sourceId", "src" + (id % 200) },
        { "tags", tags },
        { "timestamp", now },
        { "caption", "benchmark document " + id },
    };
}

static async Task<BsonTimestamp> OperationTime(IMongoDatabase db)
{
    using var session = await db.Client.StartSessionAsync();
    var reply = await db.RunCommandAsync<BsonDocument>(session, new BsonDocument("ping", 1));
    return reply["operationTime"].AsBsonTimestamp;
}

static async Task<double> ClockOffsetMs(IMongoDatabase db)
{
    // serverStatus.localTime has ms resolution; take the median over 50 round trips.
    var admin = db.Client.GetDatabase("admin");
    var offsets = new List<double>();
    for (var i = 0; i < 50; i++)
    {
        var t0 = DateTime.UtcNow;
        var r = await admin.RunCommandAsync<BsonDocument>(new BsonDocument { { "hello", 1 } });
        var t1 = DateTime.UtcNow;
        var server = r["localTime"].ToUniversalTime();
        offsets.Add((server - (t0 + (t1 - t0) / 2)).TotalMilliseconds);
    }

    offsets.Sort();
    return offsets[offsets.Count / 2];
}

internal static class Native
{
    [DllImport("winmm.dll")]
    public static extern uint timeBeginPeriod(uint period);
}

internal sealed class Rec
{
    public long Seq;
    public bool Probe;
    public float[]? Vector;
    public DateTime Write;
    public DateTime? Ack;
    public DateTime? Visible;
    public DateTime? Commit;
    public DateTime? Searchable;
}

internal sealed class VectorPool
{
    private readonly Half[] _data;

    private VectorPool(Half[] data, int dims)
    {
        _data = data;
        Dims = dims;
        Count = data.Length / dims;
    }

    public int Dims { get; }
    public int Count { get; }

    public static VectorPool Load(string dir, int max)
    {
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "00000.json")))!;
        var dims = json["dims"]!.GetValue<int>();
        var rows = Math.Min(max, json["rows"]!.GetValue<int>());
        var bytes = new byte[(long)rows * dims * 2];
        using (var f = File.OpenRead(Path.Combine(dir, "00000.vec")))
            f.ReadExactly(bytes);
        return new VectorPool(MemoryMarshal.Cast<byte, Half>(bytes).ToArray(), dims);
    }

    public float[] Vector(long i)
    {
        var row = (int)(i % Count);
        var v = new float[Dims];
        double norm = 0;
        for (var d = 0; d < Dims; d++)
        {
            v[d] = (float)_data[row * Dims + d];
            norm += v[d] * v[d];
        }

        var inv = (float)(1 / Math.Sqrt(norm));
        for (var d = 0; d < Dims; d++)
            v[d] *= inv;
        return v;
    }
}

internal sealed record Options
{
    public string Scenario { get; init; } = "S2";
    public string Mongo { get; init; } = "mongodb://localhost:27117/?directConnection=true";
    public string WriteConcern { get; init; } = "majority";
    public string Op { get; init; } = "insert";
    public double Rate { get; init; } = 1000;
    public int Writers { get; init; } = 8;
    public int Seconds { get; init; } = 600;
    public int Warmup { get; init; } = 30;
    public double BurstEvery { get; init; }
    public int BurstSize { get; init; }
    public int ProbeEvery { get; init; } = 100;
    public long PrefillRows { get; init; }
    public int PrefillDays { get; init; } = 13;
    public bool PrefillToday { get; init; }
    public bool PrefillCompact { get; init; }
    public long SeedDocs { get; init; }
    public double CompactAt { get; init; } = -1;
    public double RestartAt { get; init; } = -1;
    public double RestartDown { get; init; } = 10;
    public int SealRows { get; init; } = 250_000;
    public bool KeepIndex { get; init; }
    public bool NoReleaseMemory { get; init; }
    public int CheckpointChanges { get; init; } = 50_000;
    public int PoolSize { get; init; } = 500_000;
    public string IndexDir { get; init; } = @"C:\bench\idx\sync";
    public string VectorsDir { get; init; } = @"C:\bench\cache\datacomp-small";
    public string Results { get; init; } = @"C:\bench\results\mongo-sync\raw";

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            string N() => args[++i];
            double D() => double.Parse(N(), CultureInfo.InvariantCulture);
            o = args[i] switch
            {
                "--scenario" => o with { Scenario = N() },
                "--mongo" => o with { Mongo = N() },
                "--w" => o with { WriteConcern = N() },
                "--op" => o with { Op = N() },
                "--rate" => o with { Rate = D() },
                "--writers" => o with { Writers = (int)D() },
                "--seconds" => o with { Seconds = (int)D() },
                "--warmup" => o with { Warmup = (int)D() },
                "--burst-every" => o with { BurstEvery = D() },
                "--burst-size" => o with { BurstSize = (int)D() },
                "--probe-every" => o with { ProbeEvery = (int)D() },
                "--prefill" => o with { PrefillRows = (long)D() },
                "--prefill-days" => o with { PrefillDays = (int)D() },
                "--prefill-today" => o with { PrefillToday = true },
                "--prefill-compact" => o with { PrefillCompact = true },
                "--seed-docs" => o with { SeedDocs = (long)D() },
                "--compact-at" => o with { CompactAt = D() },
                "--restart-at" => o with { RestartAt = D() },
                "--restart-down" => o with { RestartDown = D() },
                "--seal-rows" => o with { SealRows = (int)D() },
                "--keep-index" => o with { KeepIndex = true },
                "--no-release-memory" => o with { NoReleaseMemory = true },
                "--checkpoint-changes" => o with { CheckpointChanges = (int)D() },
                "--pool-size" => o with { PoolSize = (int)D() },
                "--index-dir" => o with { IndexDir = N() },
                "--vectors" => o with { VectorsDir = N() },
                "--results" => o with { Results = N() },
                _ => throw new ArgumentException("unknown option " + args[i]),
            };
        }

        return o;
    }
}

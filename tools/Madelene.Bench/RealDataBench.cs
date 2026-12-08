using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Madelene.Filtering;
using Madelene.Model;
using Madelene.Numerics;
using Madelene.Search;

namespace Madelene.Bench;

/// <summary>
/// Benchmark on real embeddings streamed from shard files written by tools/datasets/fetch.py.
/// Each shard is read, scored for ground truth (exact float32, every filter scenario), ingested, and deleted,
/// so the raw vectors never have to fit on disk. Measures ingest, compaction (bulk or continuous), storage,
/// recall/latency, throughput, sweeps and mutation costs, and samples process resources every 10 s.
/// </summary>
internal static class RealDataBench
{
    private const string IndexName = "bench";

    public static void Run(RealOptions o)
    {
        Directory.CreateDirectory(o.IndexDir);
        Directory.CreateDirectory(o.ResultsDir);
        var runTag = $"{o.Name}-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
        var log = new List<string>();
        var logFile = new StreamWriter(Path.Combine(o.ResultsDir, runTag + ".log")) { AutoFlush = true };
        void Log(string line)
        {
            var stamped = $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}] {line}";
            Console.WriteLine(stamped);
            lock (log)
            {
                log.Add(stamped);
                logFile.WriteLine(stamped);
            }
        }

        Log($"real-data bench {runTag}: {JsonSerializer.Serialize(o)}");
        // Background runs (recall only) lower their own priority so other work on the machine stays responsive.
        // Timings from such a run are not comparable; the report records the priority.
        if (o.Priority is { } priority)
            Process.GetCurrentProcess().PriorityClass = priority;
        var sampler = new ResourceSampler(Path.Combine(o.ResultsDir, runTag + "-resources.csv"), o.IndexDir, o.SampleSeconds);
        var report = new JsonObject { ["run"] = runTag, ["options"] = JsonSerializer.SerializeToNode(o) };

        // ---- queries
        var queries = ReadQueries(o.QueryDir, o.Queries, o.Cosine);
        Log($"queries: {queries.Length} x {queries[0].Length} ({(o.Cosine ? "normalized" : "raw")})");
        var dims = queries[0].Length;

        // ---- scenarios (need the first shard's metadata for source/tag ranks)
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var shardSource = new ShardSource(o.ShardDir, o.Days, o.Shards, start, o.Seed);
        var ranksPath = Path.Combine(o.IndexDir, "ranks.json");
        var shardsPath = Path.Combine(o.IndexDir, "shards.json");
        if ((o.Reuse || o.ResumeCompaction) && !File.Exists(ranksPath))
            throw new InvalidOperationException($"{(o.ResumeCompaction ? "--resume-compaction" : "--reuse")}: {ranksPath} is missing, so {o.IndexDir} holds no index from an earlier run. Nothing was changed.");
        string[][] ranks;
        if ((o.Reuse || o.ResumeCompaction) && File.Exists(ranksPath))
        {
            ranks = JsonSerializer.Deserialize<string[][]>(File.ReadAllText(ranksPath))!;
            if (File.Exists(shardsPath))
                shardSource.RowsPerShard = JsonSerializer.Deserialize<ConcurrentDictionary<int, int>>(File.ReadAllText(shardsPath))!;
        }
        else
        {
            var (src, tg) = shardSource.Ranks(shardSource.WaitFor(0, Log));
            ranks = [src, tg];
            File.WriteAllText(ranksPath, JsonSerializer.Serialize(ranks));
        }

        report["sourceRanks"] = new JsonArray(ranks[0].Take(60).Select(x => (JsonNode)x).ToArray());
        report["tagRanks"] = new JsonArray(ranks[1].Take(30).Select(x => (JsonNode)x).ToArray());
        var scenarios = BuildScenarios(o, ranks[0], ranks[1], start);
        foreach (var s in scenarios)
            Log($"scenario: {s.Name} ({s.Queries} queries)");

        var definition = new VectorIndexDefinition
        {
            Name = IndexName,
            VectorPath = "embedding",
            Dimensions = dims,
            Similarity = o.Cosine ? VectorSimilarity.Cosine : VectorSimilarity.DotProduct,
            FilterPaths = ["tenantId", "sourceId", "tags"],
            TimePath = "timestamp",
            Options = new MadeleneIndexOptions
            {
                SealRows = o.SealRows,
                IvfMinRows = o.IvfMinRows,
                Bucket = TimeSpan.FromDays(o.BucketDays),
                ReleaseMemoryAfterCompaction = !o.NoReleaseMemory,
                CompactionGc = o.CompactionGc,
                CompactionThreads = o.CompactionThreads,
                SealThreads = o.SealThreads > 0 ? o.SealThreads : new MadeleneIndexOptions().SealThreads,
                MaxPendingSeals = o.MaxPendingSeals > 0 ? o.MaxPendingSeals : new MadeleneIndexOptions().MaxPendingSeals,
                CodeBits = o.CodeBits,
            },
        };

        var truthPath = Path.Combine(o.IndexDir, "truth.json");
        var engine = new MadeleneEngine(o.IndexDir);
        VectorIndex index;
        long rows;
        Truth truth;
        var ingestPath = Path.Combine(o.IndexDir, "ingest.json");
        if (o.Reuse || o.ResumeCompaction)
        {
            // Never fall through to the build path below: it drops the existing index, and at 1B the shards it
            // was built from are gone (a mutated 1B index was lost this way). Stop and leave the index as it is.
            var flag = o.ResumeCompaction ? "--resume-compaction" : "--reuse";
            string? problem = null;
            if (engine.FailedIndexes.TryGetValue(IndexName, out var openError))
                problem = $"the index in {o.IndexDir} could not be opened ({openError.Message})";
            else if (!engine.TryGetIndex(IndexName, out var found))
                problem = $"there is no index in {o.IndexDir}";
            else if (!o.ResumeCompaction && found.Checkpoint != "bench")
                problem = $"the index checkpoint is '{found.Checkpoint}', not 'bench' (interrupted, or changed by --mutation-tests, so its saved truth no longer matches)";
            else if (!File.Exists(truthPath))
                problem = $"{truthPath} is missing";
            if (problem != null)
            {
                engine.Dispose();
                throw new InvalidOperationException($"{flag}: {problem}. Nothing was changed; run without {flag} to build a new index.");
            }
        }

        if (o.ResumeCompaction && engine.TryGetIndex(IndexName, out var ingested) && File.Exists(truthPath))
        {
            // Compaction was interrupted (merges in progress are discarded on open): compact the ingested index
            // without ingesting again. Ingest stats come from ingest.json when an earlier run saved it.
            index = ingested;
            truth = JsonSerializer.Deserialize<Truth>(File.ReadAllText(truthPath))!;
            rows = truth.Rows;
            if (File.Exists(ingestPath))
                report["ingest"] = JsonNode.Parse(File.ReadAllText(ingestPath));
            Log($"resuming compaction of ingested index: {index.GetStatistics()}");
            Compact(o, index, scenarios, queries, sampler, report, Log);
            index.Flush("bench");
        }
        else if (o.Reuse && engine.TryGetIndex(IndexName, out var existing) && existing.Checkpoint == "bench" && File.Exists(truthPath))
        {
            index = existing;
            var setTruthPath = TruthFile(o.IndexDir, o.QueryDir, queries.Length);
            var usedTruth = File.Exists(setTruthPath) ? setTruthPath : truthPath;
            truth = JsonSerializer.Deserialize<Truth>(File.ReadAllText(usedTruth))!;
            rows = truth.Rows;
            Log($"reusing index: {index.GetStatistics()}");
            if (!o.RecomputeTruth)
                Log($"ground truth from {Path.GetFileName(usedTruth)}");
            if (o.RecomputeTruth)
            {
                // New query set on an existing index: stream the kept shards again for ground truth only.
                var gtw = Stopwatch.StartNew();
                var gt = new GroundTruth(scenarios, queries, o.MaxK);
                long n = 0;
                for (var seq = 0; seq < o.Shards; seq++)
                {
                    var shard = shardSource.WaitFor(seq, Log);
                    if (shard == null)
                        break;
                    var docs = shardSource.Documents(shard, o.Cosine);
                    gt.Add(docs);
                    n += docs.Length;
                }

                truth = gt.Result(n);
                rows = n;
                File.WriteAllText(setTruthPath, JsonSerializer.Serialize(truth));
                Log($"recomputed ground truth over {n:N0} rows in {gtw.Elapsed.TotalMinutes:F1} min; saved {Path.GetFileName(setTruthPath)}");
            }
        }
        else
        {
            if (engine.TryGetIndex(IndexName, out _) || engine.FailedIndexes.ContainsKey(IndexName))
                engine.DropIndex(IndexName);
            index = engine.CreateIndex(definition);
            // A second query set (e.g. image queries next to text ones) gets its ground truth in the same pass over
            // the shards, for runs that delete shards as they go (1B): a later --reuse run with --query-dir set to
            // it loads that truth instead of streaming the shards again. Fewer queries keep the extra cost below
            // the insert time per shard.
            GroundTruth? extraGt = null;
            if (o.ExtraQueryDir is { } extraDir)
            {
                var extraQueries = ReadQueries(extraDir, o.ExtraQueries, o.Cosine);
                extraGt = new GroundTruth(BuildScenarios(o with { Queries = extraQueries.Length }, ranks[0], ranks[1], start), extraQueries, o.MaxK);
                Log($"extra ground truth: {extraQueries.Length} queries from {extraDir}");
            }

            (rows, truth) = Ingest(o, index, shardSource, scenarios, queries, extraGt, sampler, report, Log);
            File.WriteAllText(truthPath, JsonSerializer.Serialize(truth));
            File.WriteAllText(TruthFile(o.IndexDir, o.QueryDir, queries.Length), JsonSerializer.Serialize(truth));
            if (extraGt != null)
            {
                var extraPath = TruthFile(o.IndexDir, o.ExtraQueryDir!, extraGt.QueryCount);
                File.WriteAllText(extraPath, JsonSerializer.Serialize(extraGt.Result(rows)));
                Log($"saved {Path.GetFileName(extraPath)} ({extraGt.Seconds:F0} s of ground-truth work)");
            }
            File.WriteAllText(shardsPath, JsonSerializer.Serialize(shardSource.RowsPerShard));
            File.WriteAllText(ingestPath, report["ingest"]!.ToJsonString());

            if (o.PreCompactionQueries > 0)
            {
                sampler.Phase = "queries-before-compaction";
                var pre = new JsonArray();
                foreach (var pass in new[] { "first", "repeat" })
                    for (var s = 0; s < scenarios.Length; s++)
                        pre.Add(RunPass(index, scenarios[s], s, queries, truth, rows, new QueryConfig(24, 360), exact: false, pass, Log, o.PreCompactionQueries));
                report["queriesBeforeCompaction"] = pre;
                report["statsBeforeCompaction"] = JsonSerializer.SerializeToNode(index.GetStatistics());
            }

            Compact(o, index, scenarios, queries, sampler, report, Log);
            index.Flush("bench");
        }

        // ---- storage and memory
        var stats = index.GetStatistics();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var managed = GC.GetTotalMemory(forceFullCollection: true);
        report["index"] = JsonSerializer.SerializeToNode(stats);
        report["rows"] = rows;
        report["bytesPerVector"] = (double)stats.DiskBytes / rows;
        report["managedHeapBytes"] = managed;
        report["diskBreakdown"] = DiskBreakdown(o.IndexDir, rows);
        Log($"index {stats}; {stats.DiskBytes / 1e9:F1} GB = {(double)stats.DiskBytes / rows:F0} B/vector; managed heap {managed / 1e9:F2} GB");
        LogMemory("after compaction", Log, report, "memoryAfterCompaction");

        // ---- reopen: index open time
        sampler.Phase = "reopen";
        engine.Dispose();
        var openWatch = Stopwatch.StartNew();
        engine = new MadeleneEngine(o.IndexDir);
        index = Open(engine);
        report["openSeconds"] = openWatch.Elapsed.TotalSeconds;
        Log($"index reopened in {openWatch.Elapsed.TotalSeconds:F2} s");
        GC.Collect();
        report["managedHeapAfterOpenBytes"] = GC.GetTotalMemory(forceFullCollection: true);

        // ---- query passes
        sampler.Phase = "queries";
        var results = new JsonArray();
        var primary = o.QueryConfigs[0];
        for (var s = 0; s < scenarios.Length; s++)
            results.Add(RunPass(index, scenarios[s], s, queries, truth, rows, primary, false, "first", Log));
        for (var s = 0; s < scenarios.Length; s++)
            results.Add(RunPass(index, scenarios[s], s, queries, truth, rows, primary, false, "repeat", Log));
        foreach (var config in o.QueryConfigs.Skip(1))
            for (var s = 0; s < scenarios.Length; s++)
                results.Add(RunPass(index, scenarios[s], s, queries, truth, rows, config, false, "repeat", Log));
        for (var s = 0; s < scenarios.Length; s++)
            if (truth.Matched[s] <= o.ExactMaxRows)
                results.Add(RunPass(index, scenarios[s], s, queries, truth, rows, primary, true, "repeat", Log, Math.Min(scenarios[s].Queries, ExactPassQueries)));
        report["results"] = results;

        // ---- numCandidates sweep (limit 24)
        if (o.SweepCandidates.Count > 0)
        {
            sampler.Phase = "sweep-candidates";
            var sweep = new JsonArray();
            foreach (var c in o.SweepCandidates)
                for (var s = 0; s < scenarios.Length; s++)
                    sweep.Add(RunPass(index, scenarios[s], s, queries, truth, rows, new QueryConfig(24, c), false, "repeat", Log, Math.Min(scenarios[s].Queries, o.SweepQueries)));
            report["sweepCandidates"] = sweep;
        }

        // ---- throughput
        sampler.Phase = "throughput";
        var load = new JsonArray();
        foreach (var clients in o.Clients)
            load.Add(LoadTest(index, scenarios, queries, primary, clients, o.LoadSeconds, Log));
        report["load"] = load;

        // ---- probeCandidateFactor sweep (query-time option: edit index.json while closed, reopen)
        if (o.SweepProbeFactor.Count > 0)
        {
            sampler.Phase = "sweep-probe-factor";
            var sweep = new JsonArray();
            foreach (var f in o.SweepProbeFactor)
            {
                engine.Dispose();
                SetOption(o.IndexDir, "probeCandidateFactor", f);
                engine = new MadeleneEngine(o.IndexDir);
                index = Open(engine);
                for (var s = 0; s < scenarios.Length; s++)
                {
                    RunPass(index, scenarios[s], s, queries, truth, rows, primary, false, "warmup", _ => { }, Math.Min(scenarios[s].Queries, o.SweepQueries));
                    var r = RunPass(index, scenarios[s], s, queries, truth, rows, primary, false, "repeat", Log, Math.Min(scenarios[s].Queries, o.SweepQueries));
                    r["probeCandidateFactor"] = f;
                    sweep.Add(r);
                }
            }

            engine.Dispose();
            SetOption(o.IndexDir, "probeCandidateFactor", 8.0);
            engine = new MadeleneEngine(o.IndexDir);
            index = Open(engine);
            report["sweepProbeFactor"] = sweep;
        }

        if (o.SweepOptions.Count > 0)
        {
            sampler.Phase = "sweep-options";
            var sweep = new JsonArray();
            foreach (var (key, values) in o.SweepOptions)
            {
                foreach (var v in values)
                {
                    engine.Dispose();
                    SetOption(o.IndexDir, key, v);
                    engine = new MadeleneEngine(o.IndexDir);
                    index = Open(engine);
                    for (var s = 0; s < scenarios.Length; s++)
                    {
                        RunPass(index, scenarios[s], s, queries, truth, rows, primary, false, "warmup", _ => { }, Math.Min(scenarios[s].Queries, o.SweepQueries));
                        var r = RunPass(index, scenarios[s], s, queries, truth, rows, primary, false, "repeat", Log, Math.Min(scenarios[s].Queries, o.SweepQueries));
                        r["option"] = key;
                        r["value"] = v;
                        sweep.Add(r);
                    }
                }

                engine.Dispose();
                ResetOption(o.IndexDir, key);
                engine = new MadeleneEngine(o.IndexDir);
                index = Open(engine);
            }

            report["sweepOptions"] = sweep;
        }

        LogMemory("after queries", Log, report, "memoryAfterQueries");

        // ---- mutation costs (destructive: run last)
        if (o.MutationTests)
            MutationTests(o, index, rows, shardSource, sampler, report, Log);

        report["machine"] = new JsonObject
        {
            ["processorCount"] = Environment.ProcessorCount,
            ["priority"] = Process.GetCurrentProcess().PriorityClass.ToString(),
            ["ramBytes"] = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            ["os"] = Environment.OSVersion.ToString(),
            ["runtime"] = RuntimeInformation.FrameworkDescription,
            ["gcConfiguration"] = new JsonObject(GC.GetConfigurationVariables()
                .Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(Convert.ToString(kv.Value, CultureInfo.InvariantCulture))))),
        };
        sampler.Dispose();
        report["log"] = new JsonArray(log.Select(l => (JsonNode)l).ToArray());
        var reportPath = Path.Combine(o.ResultsDir, runTag + ".json");
        File.WriteAllText(reportPath, report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Log($"report: {reportPath}");
        engine.Dispose();
        if (!o.Keep)
        {
            Log("deleting index");
            Directory.Delete(o.IndexDir, recursive: true);
        }

        logFile.Dispose();
    }

    private static VectorIndex Open(MadeleneEngine engine) =>
        engine.TryGetIndex(IndexName, out var index) ? index : throw new InvalidOperationException("index did not reopen");

    // ------------------------------------------------------------------ ingest

    private static (long Rows, Truth Truth) Ingest(RealOptions o, VectorIndex index, ShardSource source, Scenario[] scenarios,
        float[][] queries, GroundTruth? extraGt, ResourceSampler sampler, JsonObject report, Action<string> log)
    {
        sampler.Phase = "ingest";
        var gt = new GroundTruth(scenarios, queries, o.MaxK);
        var insertHist = new LatencyHistogram();
        var compactions = new JsonArray();
        using var stopCompaction = new CancellationTokenSource();
        Thread? compactor = null;
        double compactBusySeconds = 0;
        if (o.CompactMode == "continuous")
        {
            compactor = new Thread(() =>
            {
                while (!stopCompaction.Token.WaitHandle.WaitOne(TimeSpan.FromMinutes(o.CompactIntervalMinutes)))
                {
                    var before = index.GetStatistics();
                    var io0 = ResourceSampler.IoCounters();
                    var sw = Stopwatch.StartNew();
                    var replaced = index.Compact();
                    var secs = sw.Elapsed.TotalSeconds;
                    compactBusySeconds += secs;
                    var io1 = ResourceSampler.IoCounters();
                    var after = index.GetStatistics();
                    lock (compactions)
                        compactions.Add(new JsonObject
                        {
                            ["atUtc"] = DateTime.UtcNow.ToString("O"), ["seconds"] = secs, ["replaced"] = replaced,
                            ["segmentsBefore"] = before.Segments, ["segmentsAfter"] = after.Segments,
                            ["writeBytes"] = io1.Write - io0.Write, ["readBytes"] = io1.Read - io0.Read,
                        });
                    log($"continuous compaction: replaced {replaced} segments in {secs:F0} s ({before.Segments} -> {after.Segments} segments), wrote {(io1.Write - io0.Write) / 1e9:F1} GB");
                }
            }) { IsBackground = true, Name = "compactor" };
            compactor.Start();
        }

        var total = Stopwatch.StartNew();
        double waitSeconds = 0, insertSeconds = 0;
        long rows = 0;
        var io0 = ResourceSampler.IoCounters();
        Task<Prepared?> next = Task.Run(() => Prepare(o, source, gt, 0, ref waitSeconds, log));
        var perShard = new JsonArray();
        var stoppedForDisk = false;
        for (var seq = 0; seq < o.Shards; seq++)
        {
            var prepared = next.Result;
            if (prepared == null)
                break;
            var nextSeq = seq + 1;
            next = nextSeq < o.Shards ? Task.Run(() => Prepare(o, source, gt, nextSeq, ref waitSeconds, log)) : Task.FromResult<Prepared?>(null);

            var gtTask = Task.Run(() =>
            {
                gt.Add(prepared.Docs);
                extraGt?.Add(prepared.Docs);
            });
            var sw = Stopwatch.StartNew();
            var t = Stopwatch.StartNew();
            foreach (var doc in prepared.Docs)
            {
                var gcPause0 = GC.GetTotalPauseDuration();
                var gen2Count0 = GC.CollectionCount(2);
                t.Restart();
                index.Insert(doc);
                var ms = t.Elapsed.TotalMilliseconds;
                insertHist.Add(ms);
                if (ms >= 1000)
                {
                    // Where writer stalls come from: GC pauses during the insert, or waiting for a seal.
                    var st = index.GetStatistics();
                    log($"stall: insert took {ms:F0} ms; GC paused {(GC.GetTotalPauseDuration() - gcPause0).TotalMilliseconds:F0} ms, " +
                        $"gen2 +{GC.CollectionCount(2) - gen2Count0}; segments {st.Segments}, buffered {st.BufferedRows:N0}");
                }
            }

            var secs = sw.Elapsed.TotalSeconds;
            gtTask.Wait();
            insertSeconds += secs;
            rows += prepared.Docs.Length;
            source.Delete(seq, o.KeepShards);
            var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(o.IndexDir))!).AvailableFreeSpace;
            perShard.Add(new JsonArray(seq, prepared.Docs.Length, Math.Round(secs, 2), Math.Round(total.Elapsed.TotalSeconds, 1), free));
            if (seq % 10 == 0 || seq == o.Shards - 1)
                log($"shard {seq}: {rows:N0} rows, {rows / total.Elapsed.TotalSeconds:N0} rows/s overall, insert {prepared.Docs.Length / secs:N0} rows/s, waited for download {waitSeconds:F0} s total, free {free / 1e9:F0} GB");
            if (free < o.FreeFloorGb * 1e9)
            {
                log($"STOP: free space {free / 1e9:F0} GB below floor {o.FreeFloorGb} GB after shard {seq}");
                stoppedForDisk = true;
                break;
            }
        }

        index.Flush("bench-ingested");
        var ingestSeconds = total.Elapsed.TotalSeconds;
        stopCompaction.Cancel();
        compactor?.Join();
        var io1 = ResourceSampler.IoCounters();
        var truth = gt.Result(rows);
        report["ingest"] = new JsonObject
        {
            ["rows"] = rows,
            ["seconds"] = ingestSeconds,
            ["rowsPerSecond"] = rows / ingestSeconds,
            ["insertOnlyRowsPerSecond"] = rows / insertSeconds,
            ["waitForDownloadSeconds"] = waitSeconds,
            ["groundTruthSeconds"] = gt.Seconds,
            ["extraGroundTruthSeconds"] = extraGt?.Seconds,
            ["writeBytes"] = io1.Write - io0.Write,
            ["insertLatencyMs"] = insertHist.ToJson(),
            ["stoppedForDisk"] = stoppedForDisk,
            ["continuousCompactions"] = compactions,
            ["continuousCompactionBusySeconds"] = compactBusySeconds,
            ["statsAfterIngest"] = JsonSerializer.SerializeToNode(index.GetStatistics()),
            ["perShard"] = perShard,
        };
        log($"ingest done: {rows:N0} rows in {ingestSeconds / 60:F1} min = {rows / ingestSeconds:N0} rows/s (insert-only {rows / insertSeconds:N0}); " +
            $"insert p99 {insertHist.Percentile(0.99):F3} ms, max {insertHist.Max:F0} ms, {insertHist.CountAbove(1000)} inserts > 1 s; waited for download {waitSeconds / 60:F1} min; " +
            $"wrote {(io1.Write - io0.Write) / 1e9:F1} GB; {index.GetStatistics()}");
        for (var s = 0; s < scenarios.Length; s++)
            log($"selectivity {scenarios[s].Name}: {(double)truth.Matched[s] / rows:P3} ({truth.Matched[s]:N0} rows)");
        return (rows, truth);
    }

    private sealed record Prepared(IndexDocument[] Docs);

    private static Prepared? Prepare(RealOptions o, ShardSource source, GroundTruth gt, int seq, ref double waitSeconds, Action<string> log)
    {
        var w = Stopwatch.StartNew();
        var shard = source.WaitFor(seq, log);
        lock (gt)
            waitSeconds += w.Elapsed.TotalSeconds;
        if (shard == null)
            return null;
        return new Prepared(source.Documents(shard, o.Cosine));
    }

    // ------------------------------------------------------------------ compaction

    private static void Compact(RealOptions o, VectorIndex index, Scenario[] scenarios, float[][] queries, ResourceSampler sampler, JsonObject report, Action<string> log)
    {
        // Start the compaction phase from a clean heap: otherwise its memory peak is the ingest's uncollected
        // garbage (bench documents, ground-truth heaps), which a compacting GC only reclaims a minute or two into
        // the merges (round 3, 3 Dec: 21 GB "compaction peak" vs ≤ 3.5 GB heap for the merges themselves).
        sampler.Phase = "pre-compaction-gc";
        var gcWatch = Stopwatch.StartNew();
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        using (var self = Process.GetCurrentProcess())
        {
            var info = GC.GetGCMemoryInfo();
            report["preCompactionGc"] = new JsonObject
            {
                ["seconds"] = gcWatch.Elapsed.TotalSeconds,
                ["privateBytes"] = self.PrivateMemorySize64,
                ["gcHeapBytes"] = info.HeapSizeBytes,
                ["gcCommittedBytes"] = info.TotalCommittedBytes,
            };
            log($"pre-compaction GC: {gcWatch.Elapsed.TotalSeconds:F1} s; private {self.PrivateMemorySize64 / 1e9:F2} GB, " +
                $"GC heap {info.HeapSizeBytes / 1e9:F2} GB, committed {info.TotalCommittedBytes / 1e9:F2} GB");
        }

        sampler.Phase = "compaction";
        var before = index.GetStatistics();
        var io0 = ResourceSampler.IoCounters();
        var gcPause0 = GC.GetTotalPauseDuration();
        var gcCount0 = GC.CollectionCount(2);
        var probe = new ConcurrentQueue<(double AtSeconds, double Ms, int Scenario, double GcMs)>();
        using var stop = new CancellationTokenSource();
        using var gcListener = new GcPauseListener();
        var startUtc = DateTime.UtcNow;
        var sw = Stopwatch.StartNew();
        Thread? prober = null;
        if (o.QueryDuringCompaction)
        {
            prober = new Thread(() =>
            {
                var rng = new Random(1);
                var probeScenarios = o.ProbeScenarios.ToArray();
                var i = 0;
                while (!stop.IsCancellationRequested)
                {
                    var s = probeScenarios[i++ % probeScenarios.Length];
                    var gc0 = GC.GetTotalPauseDuration();
                    var r = index.Search(new VectorSearchRequest
                    {
                        Index = IndexName, Path = "embedding", QueryVector = queries[rng.Next(Math.Min(100, queries.Length))],
                        Limit = 24, NumCandidates = 360, Filter = scenarios[s].Filter,
                    });
                    // GC pause time (any thread's collection) while this query ran: tells a slow probe held by a GC apart from one that was not.
                    probe.Enqueue((sw.Elapsed.TotalSeconds, r.Stats.ElapsedMs, s, (GC.GetTotalPauseDuration() - gc0).TotalMilliseconds));
                    Thread.Sleep(200);
                }
            }) { IsBackground = true, Name = "compaction-prober" };
            prober.Start();
        }

        var rounds = new JsonArray();
        int replaced, round = 0;
        do
        {
            var r0 = sw.Elapsed.TotalSeconds;
            replaced = index.Compact();
            round++;
            rounds.Add(new JsonObject { ["round"] = round, ["replaced"] = replaced, ["seconds"] = sw.Elapsed.TotalSeconds - r0 });
            log($"compaction round {round}: replaced {replaced} segments, {sw.Elapsed.TotalMinutes:F1} min so far, {index.GetStatistics()}");
        }
        while (replaced > 0 && round < 6);

        var seconds = sw.Elapsed.TotalSeconds;
        stop.Cancel();
        prober?.Join();
        var io1 = ResourceSampler.IoCounters();
        var after = index.GetStatistics();
        var compactionNode = new JsonObject
        {
            ["mode"] = o.CompactMode,
            ["seconds"] = seconds,
            ["rounds"] = rounds,
            ["rowsPerSecond"] = after.LiveSegmentRows / Math.Max(seconds, 1e-9),
            ["writeBytes"] = io1.Write - io0.Write,
            ["readBytes"] = io1.Read - io0.Read,
            ["writeAmplification"] = (double)(io1.Write - io0.Write) / Math.Max(1, after.DiskBytes),
            ["segmentsBefore"] = before.Segments,
            ["segmentsAfter"] = after.Segments,
            ["diskBytesBefore"] = before.DiskBytes,
            ["diskBytesAfter"] = after.DiskBytes,
            ["peakPrivateBytes"] = sampler.PeakPrivateBytes("compaction"),
            ["gcPauseSeconds"] = (GC.GetTotalPauseDuration() - gcPause0).TotalSeconds,
            ["gen2Collections"] = GC.CollectionCount(2) - gcCount0,
            ["minFreeBytes"] = sampler.MinFreeBytes("compaction"),
        };
        var longPauses = gcListener.Pauses.Where(p => p.Ms >= 100).OrderBy(p => p.StartUtc).ToList();
        compactionNode["gcPausesOver100Ms"] = new JsonArray(longPauses.Select(p => (JsonNode)new JsonArray(
            Math.Round((p.StartUtc - startUtc).TotalSeconds, 2), Math.Round(p.Ms, 1), p.Collections)).ToArray());
        compactionNode["gcPausesTraced"] = gcListener.Pauses.Count;
        foreach (var p in longPauses)
            log($"gc pause during compaction: {(p.StartUtc - startUtc).TotalSeconds:F1} s, {p.Ms:F0} ms: {p.Collections}");
        if (o.QueryDuringCompaction)
        {
            var items = probe.ToArray();
            compactionNode["queriesDuringCompaction"] = new JsonObject
            {
                ["count"] = items.Length,
                ["tenantOnly"] = Summary(items.Where(x => x.Scenario == 0).Select(x => x.Ms)),
                ["midSource"] = Summary(items.Where(x => x.Scenario == 2).Select(x => x.Ms)),
                ["timeline"] = new JsonArray(items.Select(x => (JsonNode)new JsonArray(Math.Round(x.AtSeconds, 1), Math.Round(x.Ms, 2), x.Scenario, Math.Round(x.GcMs, 1))).ToArray()),
            };
        }

        report["compaction"] = compactionNode;
        log($"compaction done: {seconds / 60:F1} min, {before.Segments} -> {after.Segments} segments, wrote {(io1.Write - io0.Write) / 1e9:F1} GB " +
            $"(write amp {(double)(io1.Write - io0.Write) / Math.Max(1, after.DiskBytes):F2}), peak private {sampler.PeakPrivateBytes("compaction") / 1e9:F1} GB");
    }

    // ------------------------------------------------------------------ queries

    /// <summary>Queries per scenario in the exact (int8 brute-force) pass, which is slow on large indexes.</summary>
    private const int ExactPassQueries = 50;

    private static JsonObject RunPass(VectorIndex index, Scenario scenario, int s, float[][] queries, Truth truth, long rows, QueryConfig config,
        bool exact, string pass, Action<string> log, int? maxQueries = null)
    {
        var n = Math.Min(maxQueries ?? scenario.Queries, scenario.Queries);
        var latencies = new List<double>(n);
        var tieRecall = new double[TieEpsilons.Length];
        double recall = 0, recallExactSubset = 0, filter = 0, plan = 0, scan = 0, rescore = 0, buffer = 0;
        var subset = Math.Min(n, ExactPassQueries);
        long scored = 0, rescored = 0, ivf = 0, flat = 0, matched = 0;
        for (var q = 0; q < n; q++)
        {
            var result = index.Search(new VectorSearchRequest
            {
                Index = IndexName, Path = "embedding", QueryVector = queries[q], Limit = config.Limit,
                NumCandidates = exact ? null : config.Candidates, Exact = exact, Filter = scenario.Filter,
            });
            var st = result.Stats;
            latencies.Add(st.ElapsedMs);
            filter += st.FilterMs; plan += st.PlanMs; scan += st.ScanMs; rescore += st.RescoreMs; buffer += st.BufferMs;
            scored += st.RowsScored; rescored += st.RowsRescored; ivf += st.SegmentsIvf; flat += st.SegmentsFlat; matched += st.RowsMatchedByFilter;
            var expected = truth.Rows_[s][q];
            var k = Math.Min(config.Limit, expected.Length);
            if (k == 0)
                continue;
            var set = new HashSet<long>(expected.Take(k));
            var hits = result.Hits.Take(k).Count(h => set.Contains(long.Parse(h.Id, CultureInfo.InvariantCulture)));
            recall += (double)hits / k;
            if (q < subset)
                recallExactSubset += (double)hits / k;
            if (truth.Scores != null)
            {
                // A hit counts if its true score is within eps of the k-th true score (ties with duplicates).
                var trueScores = truth.Scores[s][q];
                var scoreOf = new Dictionary<long, float>(expected.Length);
                for (var i = 0; i < expected.Length; i++)
                    scoreOf.TryAdd(expected[i], trueScores[i]);
                for (var e = 0; e < TieEpsilons.Length; e++)
                {
                    var threshold = trueScores[k - 1] - TieEpsilons[e];
                    var tieHits = result.Hits.Take(k).Count(h =>
                        scoreOf.TryGetValue(long.Parse(h.Id, CultureInfo.InvariantCulture), out var ts) && ts >= threshold);
                    tieRecall[e] += (double)tieHits / k;
                }
            }
        }

        latencies.Sort();
        var r = new JsonObject
        {
            ["scenario"] = scenario.Name,
            ["config"] = exact ? $"exact limit {config.Limit}" : $"limit {config.Limit}/cand {config.Candidates}",
            ["limit"] = config.Limit,
            ["candidates"] = exact ? null : config.Candidates,
            ["exact"] = exact,
            ["pass"] = pass,
            ["queries"] = n,
            ["selectivity"] = (double)truth.Matched[s] / rows,
            ["recall"] = recall / n,
            // Recall over the queries the exact pass runs (the first ExactPassQueries), so approximate and exact
            // recall can be compared on the same queries; the first queries are not representative of the rest.
            ["recallExactSubset"] = subset > 0 ? recallExactSubset / subset : null,
            ["recallTie1e4"] = truth.Scores != null ? tieRecall[0] / n : null,
            ["recallTie1e3"] = truth.Scores != null ? tieRecall[1] / n : null,
            ["p50Ms"] = Pct(latencies, 0.5), ["p95Ms"] = Pct(latencies, 0.95), ["p99Ms"] = Pct(latencies, 0.99), ["maxMs"] = latencies[^1],
            ["meanMs"] = latencies.Average(),
            ["filterMs"] = filter / n, ["planMs"] = plan / n, ["scanMs"] = scan / n, ["rescoreMs"] = rescore / n, ["bufferMs"] = buffer / n,
            ["rowsScored"] = (double)scored / n, ["rowsRescored"] = (double)rescored / n, ["ivfSegments"] = (double)ivf / n, ["flatSegments"] = (double)flat / n,
            ["rowsMatched"] = (double)matched / n,
        };
        log($"{scenario.Name,-34} {r["config"],-22} {pass,-6} n={n,4} sel {(double)truth.Matched[s] / rows,8:P3} recall {recall / n:F3} (first {subset}: {(subset > 0 ? recallExactSubset / subset : 0):F3}{(truth.Scores != null ? $"; tie {tieRecall[0] / n:F3}/{tieRecall[1] / n:F3}" : "")}) " +
            $"p50 {Pct(latencies, 0.5),7:F1} p95 {Pct(latencies, 0.95),7:F1} p99 {Pct(latencies, 0.99),7:F1} ms | filter {filter / n:F1} plan {plan / n:F1} scan {scan / n:F1} rescore {rescore / n:F1} | scored {(double)scored / n:N0} rescored {(double)rescored / n:N0}");
        return r;
    }

    private static JsonObject LoadTest(VectorIndex index, Scenario[] scenarios, float[][] queries, QueryConfig config, int clients, int seconds, Action<string> log)
    {
        var latencies = new ConcurrentBag<double>();
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        var threads = Enumerable.Range(0, clients).Select(c => new Thread(() =>
        {
            var rng = new Random(c);
            while (DateTime.UtcNow < deadline)
            {
                var s = rng.Next(scenarios.Length);
                var result = index.Search(new VectorSearchRequest
                {
                    Index = IndexName, Path = "embedding", QueryVector = queries[rng.Next(scenarios[s].Queries)],
                    Limit = config.Limit, NumCandidates = config.Candidates, Filter = scenarios[s].Filter,
                });
                latencies.Add(result.Stats.ElapsedMs);
            }
        })).ToList();
        var wall = Stopwatch.StartNew();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        var sorted = latencies.OrderBy(x => x).ToList();
        var qps = sorted.Count / wall.Elapsed.TotalSeconds;
        log($"load: {clients,2} clients {qps,7:F1} QPS p50 {Pct(sorted, 0.5):F1} p95 {Pct(sorted, 0.95):F1} p99 {Pct(sorted, 0.99):F1} ms");
        return new JsonObject { ["clients"] = clients, ["qps"] = qps, ["p50Ms"] = Pct(sorted, 0.5), ["p95Ms"] = Pct(sorted, 0.95), ["p99Ms"] = Pct(sorted, 0.99), ["count"] = sorted.Count };
    }

    // ------------------------------------------------------------------ mutations

    private static void MutationTests(RealOptions o, VectorIndex index, long rows, ShardSource source, ResourceSampler sampler, JsonObject report, Action<string> log)
    {
        var node = new JsonObject();
        var dims = index.Definition.Dimensions;
        var rng = new Random(11);

        // Upsert: 100k, half replacing existing ids, half new ids. Upsert pays an id lookup per segment.
        sampler.Phase = "upsert";
        var segments = index.GetStatistics().Segments;
        var docs = new IndexDocument[100_000];
        for (var i = 0; i < docs.Length; i++)
        {
            var v = new float[dims];
            for (var d = 0; d < dims; d++)
                v[d] = (float)(rng.NextDouble() - 0.5);
            var id = i % 2 == 0 ? (long)(rng.NextDouble() * rows) : rows + 10_000_000L + i;
            docs[i] = new IndexDocument(id.ToString(CultureInfo.InvariantCulture), v, source.FieldsFor(rng.Next(), rng), source.TimeFor(rng.NextDouble()));
        }

        var hist = new LatencyHistogram();
        var sw = Stopwatch.StartNew();
        var t = Stopwatch.StartNew();
        foreach (var d in docs)
        {
            t.Restart();
            index.Upsert(d);
            hist.Add(t.Elapsed.TotalMilliseconds);
        }

        var upsertSeconds = sw.Elapsed.TotalSeconds;
        sw.Restart();
        index.Flush("bench-mutated");
        node["upsert"] = new JsonObject
        {
            ["count"] = docs.Length, ["segments"] = segments, ["rowsPerSecond"] = docs.Length / upsertSeconds,
            ["latencyMs"] = hist.ToJson(), ["flushSeconds"] = sw.Elapsed.TotalSeconds,
        };
        log($"upsert: {docs.Length / upsertSeconds:N0} rows/s across {segments} segments, p99 {hist.Percentile(0.99):F3} ms, flush {sw.Elapsed.TotalSeconds:F1} s");

        // Delete 25 % of one day (the middle one, above the 20 % rewrite threshold), then compact: tombstone rewrite.
        sampler.Phase = "delete";
        var day = o.Days / 2;
        var dayRows = source.RowsOfDay(day, rows);
        var toDelete = dayRows.Where((_, i) => i % 4 == 0).ToArray();
        sw.Restart();
        var deleted = toDelete.Count(id => index.Delete(id.ToString(CultureInfo.InvariantCulture)));
        var deleteSeconds = sw.Elapsed.TotalSeconds;
        index.Flush("bench-mutated");
        var io0 = ResourceSampler.IoCounters();
        sw.Restart();
        var replaced = index.Compact();
        var rewriteSeconds = sw.Elapsed.TotalSeconds;
        var io1 = ResourceSampler.IoCounters();
        node["delete"] = new JsonObject
        {
            ["deleted"] = deleted, ["rowsPerSecond"] = deleted / Math.Max(deleteSeconds, 1e-9),
            ["rewriteCompactionSeconds"] = rewriteSeconds, ["segmentsReplaced"] = replaced, ["writeBytes"] = io1.Write - io0.Write,
        };
        log($"delete: {deleted:N0} rows at {deleted / Math.Max(deleteSeconds, 1e-9):N0} rows/s; tombstone-rewrite compaction {rewriteSeconds:F1} s replaced {replaced} segments, wrote {(io1.Write - io0.Write) / 1e9:F2} GB");

        // Retention: drop the first 10 days.
        sampler.Phase = "retention";
        var before = index.GetStatistics();
        sw.Restart();
        index.DeleteOlderThan(source.Start.AddDays(10));
        index.Flush("bench-mutated");
        var after = index.GetStatistics();
        node["retention"] = new JsonObject
        {
            ["days"] = 10, ["seconds"] = sw.Elapsed.TotalSeconds, ["rowsBefore"] = before.LiveSegmentRows, ["rowsAfter"] = after.LiveSegmentRows,
            ["diskBytesBefore"] = before.DiskBytes, ["diskBytesAfter"] = after.DiskBytes,
        };
        log($"retention: dropped {before.LiveSegmentRows - after.LiveSegmentRows:N0} rows in {sw.Elapsed.TotalSeconds:F2} s, freed {(before.DiskBytes - after.DiskBytes) / 1e9:F1} GB");
        // Last, so the delete and retention counts stay comparable with earlier runs. The same mix through UpsertMany (new ids for its "new" half, other existing ids for the rest).
        sampler.Phase = "upsert-many";
        var batch = new IndexDocument[100_000];
        for (var i = 0; i < batch.Length; i++)
        {
            var v = new float[dims];
            for (var d = 0; d < dims; d++)
                v[d] = (float)(rng.NextDouble() - 0.5);
            var id = i % 2 == 0 ? (long)(rng.NextDouble() * rows) : rows + 20_000_000L + i;
            batch[i] = new IndexDocument(id.ToString(CultureInfo.InvariantCulture), v, source.FieldsFor(rng.Next(), rng), source.TimeFor(rng.NextDouble()));
        }

        sw.Restart();
        index.UpsertMany(batch);
        var manySeconds = sw.Elapsed.TotalSeconds;
        sw.Restart();
        index.Flush("bench-mutated");
        node["upsertMany"] = new JsonObject
        {
            ["count"] = batch.Length, ["segments"] = index.GetStatistics().Segments, ["rowsPerSecond"] = batch.Length / manySeconds,
            ["flushSeconds"] = sw.Elapsed.TotalSeconds,
        };
        log($"upsertMany: {batch.Length / manySeconds:N0} rows/s across {index.GetStatistics().Segments} segments, flush {sw.Elapsed.TotalSeconds:F1} s");

        report["mutations"] = node;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Ground truth for one query set on this index: <c>truth-&lt;query dir name&gt;-&lt;queries&gt;.json</c>.
    /// (<c>truth.json</c> is the set the index was built with, kept for older indexes.)
    /// </summary>
    private static string TruthFile(string indexDir, string queryDir, int queries) =>
        Path.Combine(indexDir, $"truth-{Path.GetFileName(queryDir.TrimEnd('/', '\\'))}-{queries}.json");

    private static float[][] ReadQueries(string queryDir, int max, bool cosine)
    {
        var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(queryDir, "queries.json")))!;
        var n = Math.Min(meta["rows"]!.GetValue<int>(), max);
        var d = meta["dims"]!.GetValue<int>();
        using var f = File.OpenRead(Path.Combine(queryDir, "queries.vec"));
        var buf = new byte[d * 4];
        var result = new float[n][];
        for (var i = 0; i < n; i++)
        {
            f.ReadExactly(buf);
            result[i] = MemoryMarshal.Cast<byte, float>(buf).ToArray();
            if (cosine)
                VectorMath.NormalizeInPlace(result[i]);
        }

        return result;
    }

    private static Scenario[] BuildScenarios(RealOptions o, string[] sourceRank, string[] tagRank, DateTime start)
    {
        var tenant = new InNode("tenantId", [FieldValue.String("t1")]);
        var end = start.AddDays(o.Days);
        FilterNode Src(int rank) => new InNode("sourceId", [FieldValue.String(sourceRank[rank])]);
        FilterNode Tag(int rank) => new InNode("tags", [FieldValue.String(tagRank[rank])]);
        var few = o.QueriesPerFilter;
        return
        [
            new("tenant only", tenant, o.Queries),
            new("tenant + busiest source", new AndNode([tenant, Src(0)]), few),
            new("tenant + mid source", new AndNode([tenant, Src(sourceRank.Length / 4)]), few),
            new("tenant + 2 tags (AND)", new AndNode([tenant, Tag(1), Tag(7)]), few),
            new("tenant + tag OR + NOT", new AndNode([tenant, new OrNode([Tag(3), Tag(20)]), new NotNode(Tag(2))]), few),
            new("tenant + last 20% of time", new AndNode([tenant, new RangeNode("timestamp", FieldValue.Date(end.AddDays(-o.Days * 0.2)), true, null, false)]), few),
            new("tenant + mid source + 5% of time", new AndNode([tenant, Src(sourceRank.Length / 4),
                new RangeNode("timestamp", FieldValue.Date(start.AddDays(o.Days * 0.5)), true, null, false),
                new RangeNode("timestamp", null, false, FieldValue.Date(start.AddDays(o.Days * 0.55)), false)]), few),
        ];
    }

    private static JsonObject DiskBreakdown(string dir, long rows)
    {
        var byExt = new Dictionary<string, long>();
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            var key = f.Name.Contains('.') ? f.Name[f.Name.IndexOf('.')..] : f.Name;
            if (f.Name.StartsWith("tomb-", StringComparison.Ordinal))
                key = "tombstones";
            byExt[key] = byExt.GetValueOrDefault(key) + f.Length;
        }

        var node = new JsonObject();
        foreach (var (k, v) in byExt.OrderByDescending(kv => kv.Value))
            node[k] = new JsonObject { ["bytes"] = v, ["bytesPerVector"] = (double)v / rows };
        return node;
    }

    private static readonly Dictionary<string, JsonNode?> OriginalOptions = new();

    private static void ResetOption(string dir, string key)
    {
        if (OriginalOptions.TryGetValue(key, out var v))
            foreach (var path in Directory.EnumerateFiles(dir, "index.json", SearchOption.AllDirectories))
            {
                var root = JsonNode.Parse(File.ReadAllText(path))!;
                root["madelene"]![key] = v?.DeepClone();
                File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
    }

    private static void SetOption(string dir, string key, double value)
    {
        foreach (var path in Directory.EnumerateFiles(dir, "index.json", SearchOption.AllDirectories))
        {
            var root = JsonNode.Parse(File.ReadAllText(path))!;
            if (!OriginalOptions.ContainsKey(key))
                OriginalOptions[key] = root["madelene"]![key]?.DeepClone();
        }

        foreach (var path in Directory.EnumerateFiles(dir, "index.json", SearchOption.AllDirectories))
        {
            var root = JsonNode.Parse(File.ReadAllText(path))!;
            root["madelene"]![key] = value;
            File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private static void LogMemory(string when, Action<string> log, JsonObject report, string key)
    {
        using var process = Process.GetCurrentProcess();
        var info = GC.GetGCMemoryInfo();
        report[key] = new JsonObject
        {
            ["privateBytes"] = process.PrivateMemorySize64, ["workingSetBytes"] = process.WorkingSet64,
            ["gcCommittedBytes"] = info.TotalCommittedBytes, ["gcHeapBytes"] = info.HeapSizeBytes,
        };
        log($"memory {when}: private {process.PrivateMemorySize64 / 1e9:F2} GB, working set {process.WorkingSet64 / 1e9:F2} GB, " +
            $"GC committed {info.TotalCommittedBytes / 1e9:F2} GB, GC heap {info.HeapSizeBytes / 1e9:F2} GB");
    }

    private static JsonObject Summary(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(x => x).ToList();
        if (sorted.Count == 0)
            return new JsonObject { ["count"] = 0 };
        return new JsonObject { ["count"] = sorted.Count, ["p50Ms"] = Pct(sorted, 0.5), ["p95Ms"] = Pct(sorted, 0.95), ["p99Ms"] = Pct(sorted, 0.99), ["maxMs"] = sorted[^1] };
    }

    internal static double Pct(List<double> sorted, double p) => sorted.Count == 0 ? double.NaN : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];

    internal sealed record Scenario(string Name, FilterNode Filter, int Queries);

    /// <summary>Exact top-k ids per scenario and query, best first, and their float32 scores (null in truth files
    /// saved before scores were kept; tie-aware recall is then not reported).</summary>
    internal sealed record Truth(long Rows, long[] Matched, long[][][] Rows_, float[][][]? Scores = null);

    /// <summary>Tie-aware recall: a hit counts when its true score is within this of the k-th true score. DataComp
    /// holds duplicate and near-duplicate images whose order among themselves is arbitrary (round 3, 2 Dec).</summary>
    private static readonly float[] TieEpsilons = [1e-4f, 1e-3f];

    // ------------------------------------------------------------------ ground truth

    private sealed class GroundTruth
    {
        private readonly Scenario[] _scenarios;
        private readonly float[][] _queries;
        private readonly int _k;
        private readonly TopK[][] _heaps;
        private readonly long[] _matched;
        private readonly float[] _queryMatrix;
        private readonly int _dims;
        private double _seconds;

        public GroundTruth(Scenario[] scenarios, float[][] queries, int k)
        {
            _scenarios = scenarios;
            _queries = queries;
            _k = k;
            _heaps = scenarios.Select(s => Enumerable.Range(0, s.Queries).Select(_ => new TopK(k)).ToArray()).ToArray();
            _matched = new long[scenarios.Length];
            _dims = queries[0].Length;
            _queryMatrix = queries.SelectMany(q => q).ToArray();
        }

        public double Seconds => _seconds;

        public int QueryCount => _queries.Length;

        /// <summary>
        /// Per-task heaps, reused across shards. Allocating a fresh set (1,600 heaps of k entries) per task per shard
        /// made ~2.3 GB of garbage that reached gen2 before dying and inflated the ingest memory numbers (round 3,
        /// 3 Dec heap dump).
        /// </summary>
        private sealed class Local(GroundTruth owner, int nq)
        {
            public readonly TopK[][] Heaps = owner._scenarios.Select(s => Enumerable.Range(0, s.Queries).Select(_ => new TopK(owner._k)).ToArray()).ToArray();
            public readonly long[] Matched = new long[owner._scenarios.Length];
            public readonly float[] Scores = new float[nq];
            public readonly bool[] Match = new bool[owner._scenarios.Length];
        }

        private readonly ConcurrentBag<Local> _pool = new();

        public void Add(IndexDocument[] docs)
        {
            var sw = Stopwatch.StartNew();
            var nq = _queries.Length;
            var dims = _dims;
            Parallel.ForEach(Partitioner.Create(0, docs.Length, 2_048),
                () => _pool.TryTake(out var pooled) ? pooled : new Local(this, nq),
                (range, _, local) =>
                {
                    for (var r = range.Item1; r < range.Item2; r++)
                    {
                        var doc = docs[r];
                        var maxQ = 0;
                        for (var s = 0; s < _scenarios.Length; s++)
                        {
                            local.Match[s] = DocumentFilterEvaluator.Matches(_scenarios[s].Filter, doc.Fields, "timestamp", doc.TimeUnixMs);
                            if (local.Match[s])
                                maxQ = Math.Max(maxQ, _scenarios[s].Queries);
                        }

                        if (maxQ == 0)
                            continue;
                        var v = doc.Vector.AsSpan();
                        var qm = _queryMatrix.AsSpan();
                        for (var q = 0; q < maxQ; q++)
                            local.Scores[q] = VectorMath.Dot(qm.Slice(q * dims, dims), v);
                        var id = long.Parse(doc.Id, CultureInfo.InvariantCulture);
                        for (var s = 0; s < _scenarios.Length; s++)
                        {
                            if (!local.Match[s])
                                continue;
                            local.Matched[s]++;
                            var heaps = local.Heaps[s];
                            for (var q = 0; q < heaps.Length; q++)
                                heaps[q].Add(local.Scores[q], id);
                        }
                    }

                    return local;
                },
                local =>
                {
                    lock (_heaps)
                        for (var s = 0; s < _scenarios.Length; s++)
                        {
                            _matched[s] += local.Matched[s];
                            for (var q = 0; q < local.Heaps[s].Length; q++)
                                _heaps[s][q].Merge(local.Heaps[s][q]);
                        }

                    foreach (var perQuery in local.Heaps)
                        foreach (var heap in perQuery)
                            heap.Clear();
                    Array.Clear(local.Matched);
                    _pool.Add(local);
                });
            lock (this)
                _seconds += sw.Elapsed.TotalSeconds;
        }

        public Truth Result(long rows) =>
            new(rows, _matched, _heaps.Select(perQuery => perQuery.Select(h => h.BestFirst()).ToArray()).ToArray(),
                _heaps.Select(perQuery => perQuery.Select(h => h.BestFirstScores()).ToArray()).ToArray());
    }

    private sealed class TopK(int k)
    {
        private readonly PriorityQueue<long, float> _heap = new(k + 1);
        private float _min = float.NegativeInfinity;

        public void Add(float score, long id)
        {
            if (_heap.Count < k)
            {
                _heap.Enqueue(id, score);
                if (_heap.Count == k)
                    _heap.TryPeek(out _, out _min);
            }
            else if (score > _min)
            {
                _heap.DequeueEnqueue(id, score);
                _heap.TryPeek(out _, out _min);
            }
        }

        public void Clear()
        {
            _heap.Clear();
            _min = float.NegativeInfinity;
        }

        public void Merge(TopK other)
        {
            foreach (var (id, score) in other._heap.UnorderedItems)
                Add(score, id);
        }

        public long[] BestFirst() => _heap.UnorderedItems.OrderByDescending(x => x.Priority).Select(x => x.Element).ToArray();

        public float[] BestFirstScores() => _heap.UnorderedItems.Select(x => x.Priority).OrderDescending().ToArray();
    }
}

/// <summary>Reads shard files written by fetch.py, in order, waiting for the fetcher when needed.</summary>
internal sealed class ShardSource
{
    private readonly string _dir;
    private readonly int _days;
    private readonly int _shards;
    private readonly long _startMs;
    private readonly int _seed;
    private readonly FieldValue[] _sources;
    private readonly string[] _sourceNames;
    private readonly FieldValue[] _tags;
    private readonly string[] _tagNames;
    private readonly FieldValue[] _tenant = [FieldValue.String("t1")];
    private readonly double[] _syntheticSourceCdf;
    private readonly double[] _syntheticTagCdf;

    public ShardSource(string dir, int days, int shards, DateTime start, int seed)
    {
        _dir = dir;
        _days = days;
        _shards = shards;
        Start = start;
        _startMs = FieldValue.ToUnixMs(start);
        _seed = seed;
        var vocabPath = Path.Combine(dir, "..", "datacomp-queries", "vocab.json");
        var words = File.Exists(vocabPath) ? JsonNode.Parse(File.ReadAllText(vocabPath))!["words"]!.AsArray().Select(w => w!.GetValue<string>()).ToArray() : [];
        _sourceNames = Enumerable.Range(0, 200).Select(i => "src" + i).ToArray();
        _sources = _sourceNames.Select(FieldValue.String).ToArray();
        _tagNames = words.Length > 0 ? words : Enumerable.Range(0, 500).Select(i => "tok" + i).ToArray();
        _tags = _tagNames.Select(FieldValue.String).ToArray();
        _syntheticSourceCdf = ZipfCdf(200, 1.1);
        _syntheticTagCdf = ZipfCdf(500, 1.0);
    }

    public DateTime Start { get; }

    public Shard? WaitFor(int seq, Action<string> log)
    {
        var json = Path.Combine(_dir, $"{seq:D5}.json");
        var waited = Stopwatch.StartNew();
        var lastLog = 0.0;
        while (!File.Exists(json))
        {
            if (File.Exists(Path.Combine(_dir, "STOP")))
                return null;
            Thread.Sleep(1000);
            if (waited.Elapsed.TotalMinutes - lastLog >= 10)
            {
                lastLog = waited.Elapsed.TotalMinutes;
                log($"waiting for shard {seq} ({lastLog:F0} min so far)");
            }
        }

        var meta = JsonNode.Parse(File.ReadAllText(json))!;
        return new Shard(seq, meta["rows"]!.GetValue<int>(), meta["dims"]!.GetValue<int>(), meta["dtype"]!.GetValue<string>(), meta["meta"]!.GetValue<bool>());
    }

    public void Delete(int seq, bool keep)
    {
        if (keep)
            return;
        foreach (var ext in new[] { ".vec", ".meta", ".json" })
        {
            var p = Path.Combine(_dir, $"{seq:D5}{ext}");
            if (File.Exists(p))
                File.Delete(p);
        }

        File.WriteAllText(Path.Combine(_dir, $"{seq:D5}.done"), "");
    }

    /// <summary>Global row id of the first row of a shard: shard index × 1,000,000 + row (stable across runs).</summary>
    private static long RowId(int seq, int row) => (long)seq * 1_000_000 + row;

    public long TimeFor(double fractionOfRun) => _startMs + (long)(fractionOfRun * TimeSpan.FromDays(_days).TotalMilliseconds);

    public IReadOnlyList<long> RowsOfDay(int day, long rows)
    {
        // Shards map linearly onto days; collect the ids of rows whose time falls in [day, day+1).
        var list = new List<long>();
        var perDay = (double)_shards / _days;
        var firstShard = (int)Math.Floor(day * perDay);
        var lastShard = (int)Math.Ceiling((day + 1) * perDay);
        for (var seq = firstShard; seq < lastShard && seq < _shards; seq++)
        {
            if (!RowsPerShard.TryGetValue(seq, out var n))
                continue;
            for (var r = 0; r < n; r++)
            {
                var frac = (seq + (r + 0.5) / n) / _shards;
                var d = (int)(frac * _days);
                if (d == day)
                    list.Add(RowId(seq, r));
            }
        }

        return list;
    }

    public Dictionary<string, IReadOnlyList<FieldValue>> FieldsFor(int seed, Random rng)
    {
        var source = Sample(_syntheticSourceCdf, rng.NextDouble());
        var tags = new HashSet<int>();
        while (tags.Count < 18)
            tags.Add(Sample(_syntheticTagCdf, rng.NextDouble()));
        return new Dictionary<string, IReadOnlyList<FieldValue>>
        {
            ["tenantId"] = _tenant,
            ["sourceId"] = [_sources[source]],
            ["tags"] = tags.Select(t => _tags[t]).ToArray(),
        };
    }

    /// <summary>Rows per ingested shard (persisted next to the index for --reuse).</summary>
    public ConcurrentDictionary<int, int> RowsPerShard { get; set; } = new();

    public IndexDocument[] Documents(Shard shard, bool normalize)
    {
        RowsPerShard[shard.Seq] = shard.Rows;
        var vecPath = Path.Combine(_dir, $"{shard.Seq:D5}.vec");
        var bytes = File.ReadAllBytes(vecPath);
        byte[]? meta = shard.HasMeta ? File.ReadAllBytes(Path.Combine(_dir, $"{shard.Seq:D5}.meta")) : null;
        var offsets = new int[shard.Rows + 1];
        if (meta != null)
        {
            var p = 0;
            for (var r = 0; r < shard.Rows; r++)
            {
                offsets[r] = p;
                p += 2 + meta[p + 1] * 2;
            }

            offsets[shard.Rows] = p;
            if (p != meta.Length)
                throw new InvalidDataException($"shard {shard.Seq}: meta length {meta.Length} != parsed {p}");
        }

        var docs = new IndexDocument[shard.Rows];
        var dims = shard.Dims;
        var rowBytes = dims * (shard.DType == "f16" ? 2 : 4);
        if ((long)rowBytes * shard.Rows != bytes.Length)
            throw new InvalidDataException($"shard {shard.Seq}: {bytes.Length} bytes != {shard.Rows} x {rowBytes}");
        Parallel.For(0, shard.Rows, r =>
        {
            var v = new float[dims];
            var span = bytes.AsSpan(r * rowBytes, rowBytes);
            if (shard.DType == "f16")
            {
                var h = MemoryMarshal.Cast<byte, Half>(span);
                for (var d = 0; d < dims; d++)
                    v[d] = (float)h[d];
            }
            else
            {
                MemoryMarshal.Cast<byte, float>(span).CopyTo(v);
            }

            if (normalize)
                VectorMath.NormalizeInPlace(v);
            var frac = (shard.Seq + (r + 0.5) / shard.Rows) / _shards;
            var time = TimeFor(frac);
            Dictionary<string, IReadOnlyList<FieldValue>> fields;
            if (meta != null)
            {
                var o = offsets[r];
                var n = meta[o + 1];
                var tags = new FieldValue[n];
                for (var i = 0; i < n; i++)
                    tags[i] = _tags[BitConverter.ToUInt16(meta, o + 2 + i * 2)];
                fields = new Dictionary<string, IReadOnlyList<FieldValue>>
                {
                    ["tenantId"] = _tenant,
                    ["sourceId"] = [_sources[meta[o]]],
                    ["tags"] = tags,
                };
            }
            else
            {
                fields = FieldsFor(0, new Random(unchecked(_seed * 1_000_003 + (int)RowId(shard.Seq, r))));
            }

            docs[r] = new IndexDocument(RowId(shard.Seq, r).ToString(CultureInfo.InvariantCulture), v, fields, time);
        });
        return docs;
    }

    /// <summary>Source and tag names ordered by frequency in one shard.</summary>
    public (string[] Sources, string[] Tags) Ranks(Shard? shard)
    {
        if (shard == null || !shard.HasMeta)
            return (_sourceNames, _tagNames); // synthetic: Zipf rank order is index order
        var meta = File.ReadAllBytes(Path.Combine(_dir, $"{shard.Seq:D5}.meta"));
        var sourceCounts = new long[_sourceNames.Length];
        var tagCounts = new long[_tagNames.Length];
        var p = 0;
        while (p < meta.Length)
        {
            sourceCounts[meta[p]]++;
            var n = meta[p + 1];
            for (var i = 0; i < n; i++)
                tagCounts[BitConverter.ToUInt16(meta, p + 2 + i * 2)]++;
            p += 2 + n * 2;
        }

        var sources = Enumerable.Range(0, sourceCounts.Length).OrderByDescending(i => sourceCounts[i]).Select(i => _sourceNames[i]).ToArray();
        var tags = Enumerable.Range(0, tagCounts.Length).OrderByDescending(i => tagCounts[i]).Select(i => _tagNames[i]).ToArray();
        return (sources, tags);
    }

    private static int Sample(double[] cdf, double u)
    {
        var idx = Array.BinarySearch(cdf, u);
        return idx >= 0 ? idx : Math.Min(~idx, cdf.Length - 1);
    }

    private static double[] ZipfCdf(int n, double s)
    {
        var cdf = new double[n];
        double sum = 0;
        for (var i = 0; i < n; i++)
            cdf[i] = sum += 1.0 / Math.Pow(i + 1, s);
        for (var i = 0; i < n; i++)
            cdf[i] /= sum;
        return cdf;
    }
}

internal sealed record Shard(int Seq, int Rows, int Dims, string DType, bool HasMeta);

internal sealed class LatencyHistogram
{
    // log-spaced buckets from 1 µs to ~100 s
    private readonly long[] _buckets = new long[200];
    private double _max;
    private long _count;
    private double _sum;

    public double Max => _max;

    public void Add(double ms)
    {
        _count++;
        _sum += ms;
        if (ms > _max)
            _max = ms;
        var b = ms <= 0.001 ? 0 : (int)Math.Clamp(Math.Log10(ms / 0.001) * 25, 0, _buckets.Length - 1);
        _buckets[b]++;
    }

    public double Percentile(double p)
    {
        var target = (long)Math.Ceiling(p * _count);
        long seen = 0;
        for (var b = 0; b < _buckets.Length; b++)
        {
            seen += _buckets[b];
            if (seen >= target)
                return 0.001 * Math.Pow(10, (b + 1) / 25.0);
        }

        return _max;
    }

    public long CountAbove(double ms)
    {
        var from = (int)Math.Clamp(Math.Log10(ms / 0.001) * 25, 0, _buckets.Length - 1);
        return _buckets.Skip(from + 1).Sum();
    }

    public JsonObject ToJson() => new()
    {
        ["count"] = _count, ["meanMs"] = _count == 0 ? 0 : _sum / _count,
        ["p50Ms"] = Percentile(0.5), ["p99Ms"] = Percentile(0.99), ["p999Ms"] = Percentile(0.999), ["p9999Ms"] = Percentile(0.9999),
        ["maxMs"] = _max, ["over100Ms"] = CountAbove(100), ["over1s"] = CountAbove(1000),
    };
}

/// <summary>Samples process CPU, memory, I/O and free disk every 10 s into a CSV, tagged with the current phase.</summary>
internal sealed class ResourceSampler : IDisposable
{
    private readonly StreamWriter _out;
    private readonly Timer _timer;
    private readonly string _drive;
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly Dictionary<string, (long PeakPrivate, long MinFree)> _perPhase = new();
    private TimeSpan _lastCpu;
    private DateTime _lastAt = DateTime.UtcNow;
    private (long Read, long Write) _lastIo;
    private long _lastAllocated = GC.GetTotalAllocatedBytes();

    public ResourceSampler(string path, string dir, double sampleSeconds = 10)
    {
        _drive = Path.GetPathRoot(Path.GetFullPath(dir))!;
        _out = new StreamWriter(path) { AutoFlush = true };
        _out.WriteLine("utc,phase,cpu_pct_of_machine,private_gb,working_set_gb,gc_heap_gb,gc_committed_gb,read_mb_s,write_mb_s,free_gb," +
            "machine_load_gb,high_load_threshold_gb,gc_fragmented_gb,gen0_gb,gen1_gb,gen2_gb,loh_gb,poh_gb,alloc_mb_s,gc_index,gc_gen,gc_compacted,gc_concurrent,gen0_count,gen1_count,gen2_count");
        _lastCpu = _process.TotalProcessorTime;
        _lastIo = IoCounters();
        _timer = new Timer(_ => Sample(), null, TimeSpan.FromSeconds(sampleSeconds), TimeSpan.FromSeconds(sampleSeconds));
    }

    public string Phase { get; set; } = "start";

    public long PeakPrivateBytes(string phase) { lock (_perPhase) return _perPhase.TryGetValue(phase, out var v) ? v.PeakPrivate : 0; }

    public long MinFreeBytes(string phase) { lock (_perPhase) return _perPhase.TryGetValue(phase, out var v) ? v.MinFree : 0; }

    private void Sample()
    {
        try
        {
            _process.Refresh();
            var now = DateTime.UtcNow;
            var cpu = _process.TotalProcessorTime;
            var secs = (now - _lastAt).TotalSeconds;
            var pct = (cpu - _lastCpu).TotalSeconds / secs / Environment.ProcessorCount * 100;
            var io = IoCounters();
            var info = GC.GetGCMemoryInfo();
            var free = new DriveInfo(_drive).AvailableFreeSpace;
            var priv = _process.PrivateMemorySize64;
            lock (_perPhase)
            {
                var cur = _perPhase.TryGetValue(Phase, out var v) ? v : (0L, long.MaxValue);
                _perPhase[Phase] = (Math.Max(cur.Item1, priv), Math.Min(cur.Item2, free));
            }

            _out.WriteLine(string.Join(',', now.ToString("O"), Phase, pct.ToString("F1", CultureInfo.InvariantCulture),
                (priv / 1e9).ToString("F2", CultureInfo.InvariantCulture), (_process.WorkingSet64 / 1e9).ToString("F2", CultureInfo.InvariantCulture),
                (info.HeapSizeBytes / 1e9).ToString("F2", CultureInfo.InvariantCulture), (info.TotalCommittedBytes / 1e9).ToString("F2", CultureInfo.InvariantCulture),
                ((io.Read - _lastIo.Read) / 1e6 / secs).ToString("F1", CultureInfo.InvariantCulture), ((io.Write - _lastIo.Write) / 1e6 / secs).ToString("F1", CultureInfo.InvariantCulture),
                (free / 1e9).ToString("F1", CultureInfo.InvariantCulture), GcDetail(info, secs)));
            _lastCpu = cpu;
            _lastAt = now;
            _lastIo = io;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// What the GC holds and why, from the last collection: the machine's memory load (the GC trims harder above the
    /// high-load threshold, so another program's memory use changes these numbers), fragmentation, per-generation
    /// size after the collection, and this process's allocation rate since the previous sample.
    /// </summary>
    private string GcDetail(GCMemoryInfo info, double secs)
    {
        static string Gb(long b) => (b / 1e9).ToString("F2", CultureInfo.InvariantCulture);
        var gens = info.GenerationInfo.ToArray();
        string Gen(int i) => i < gens.Length ? Gb(gens[i].SizeAfterBytes) : "";
        var allocated = GC.GetTotalAllocatedBytes();
        var rate = (allocated - _lastAllocated) / 1e6 / secs;
        _lastAllocated = allocated;
        return string.Join(',', Gb(info.MemoryLoadBytes), Gb(info.HighMemoryLoadThresholdBytes), Gb(info.FragmentedBytes),
            Gen(0), Gen(1), Gen(2), Gen(3), Gen(4), rate.ToString("F0", CultureInfo.InvariantCulture), info.Index, info.Generation,
            info.Compacted ? 1 : 0, info.Concurrent ? 1 : 0, GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
    }

    public static (long Read, long Write) IoCounters()
    {
        if (OperatingSystem.IsWindows() && GetProcessIoCounters(Process.GetCurrentProcess().Handle, out var c))
            return ((long)c.ReadTransferCount, (long)c.WriteTransferCount);
        return (0, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCountersNative
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out IoCountersNative counters);

    public void Dispose()
    {
        _timer.Dispose();
        Sample();
        _out.Dispose();
    }
}

internal sealed record RealOptions
{
    public required string Name { get; init; }
    public required string ShardDir { get; init; }
    public required string QueryDir { get; init; }
    public required string IndexDir { get; init; }
    public required string ResultsDir { get; init; }
    public int Shards { get; init; }
    public int Days { get; init; } = 100;
    public double BucketDays { get; init; } = 1;
    public bool Cosine { get; init; } = true;
    public int Queries { get; init; } = 1000;
    public int QueriesPerFilter { get; init; } = 100;
    public int MaxK { get; init; } = 360;
    public int SealRows { get; init; } = 250_000;
    public int IvfMinRows { get; init; } = 1_000_000;
    public string CompactMode { get; init; } = "bulk";
    public double CompactIntervalMinutes { get; init; } = 5;
    public bool QueryDuringCompaction { get; init; }
    public int PreCompactionQueries { get; init; }
    public long ExactMaxRows { get; init; } = 20_000_000;
    public IReadOnlyList<QueryConfig> QueryConfigs { get; init; } = [new(24, 360), new(360, 5400)];
    public IReadOnlyList<int> SweepCandidates { get; init; } = [];
    public IReadOnlyList<double> SweepProbeFactor { get; init; } = [];
    public int SweepQueries { get; init; } = 100;
    public IReadOnlyList<int> Clients { get; init; } = [1, 4, 16];
    public int LoadSeconds { get; init; } = 30;
    public bool MutationTests { get; init; }
    public double FreeFloorGb { get; init; } = 450;
    public double SampleSeconds { get; init; } = 10;
    public bool Keep { get; init; }
    public bool Reuse { get; init; }
    public bool KeepShards { get; init; }
    public bool NoReleaseMemory { get; init; }
    public CompactionGcMode CompactionGc { get; init; } = CompactionGcMode.Compacting;
    public bool RecomputeTruth { get; init; }
    public bool ResumeCompaction { get; init; }
    public int CompactionThreads { get; init; }
    public int SealThreads { get; init; }
    public int CodeBits { get; init; } = 1;
    public ProcessPriorityClass? Priority { get; init; }
    public int MaxPendingSeals { get; init; }
    public IReadOnlyList<int> ProbeScenarios { get; init; } = [0, 2];
    public IReadOnlyList<(string Key, double[] Values)> SweepOptions { get; init; } = [];
    public int Seed { get; init; } = 7;
    public string? ExtraQueryDir { get; init; }
    public int ExtraQueries { get; init; } = 300;

    public static RealOptions Parse(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
        {
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                map[args[i]] = args[++i];
            else
                flags.Add(args[i]);
        }

        string S(string k, string? d = null) => map.TryGetValue(k, out var v) ? v : d ?? throw new ArgumentException($"{k} is required");
        int I(string k, int d) => map.TryGetValue(k, out var v) ? int.Parse(v, CultureInfo.InvariantCulture) : d;
        double D(string k, double d) => map.TryGetValue(k, out var v) ? double.Parse(v, CultureInfo.InvariantCulture) : d;
        List<T> L<T>(string k, Func<string, T> f, List<T> d) => map.TryGetValue(k, out var v) ? v.Split(',').Select(f).ToList() : d;
        return new RealOptions
        {
            Name = S("--name"),
            ShardDir = S("--shards-dir"),
            QueryDir = S("--query-dir"),
            IndexDir = S("--dir"),
            ResultsDir = S("--results", @"C:\bench\results\raw"),
            Shards = I("--shards", 0),
            Days = I("--days", 100),
            BucketDays = D("--bucket-days", 1),
            Cosine = S("--similarity", "cosine") == "cosine",
            Queries = I("--queries", 1000),
            QueriesPerFilter = I("--queries-per-filter", 100),
            SealRows = I("--seal-rows", 250_000),
            IvfMinRows = I("--ivf-min-rows", 1_000_000),
            CompactMode = S("--compact-mode", "bulk"),
            CompactIntervalMinutes = D("--compact-interval-min", 5),
            QueryDuringCompaction = flags.Contains("--query-during-compaction"),
            PreCompactionQueries = I("--pre-compaction-queries", 0),
            ExactMaxRows = I("--exact-max-rows", 20_000_000),
            QueryConfigs = L("--query-configs", QueryConfig.Parse, [new(24, 360), new(360, 5400)]),
            SweepCandidates = L("--sweep-candidates", x => int.Parse(x, CultureInfo.InvariantCulture), []),
            SweepProbeFactor = L("--sweep-probe-factor", x => double.Parse(x, CultureInfo.InvariantCulture), []),
            SweepQueries = I("--sweep-queries", 100),
            Clients = L("--clients", x => int.Parse(x, CultureInfo.InvariantCulture), [1, 4, 16]),
            LoadSeconds = I("--load-seconds", 30),
            MutationTests = flags.Contains("--mutation-tests"),
            FreeFloorGb = D("--free-floor-gb", 450),
            SampleSeconds = D("--sample-seconds", 10),
            Keep = flags.Contains("--keep"),
            Reuse = flags.Contains("--reuse"),
            KeepShards = flags.Contains("--keep-shards"),
            NoReleaseMemory = flags.Contains("--no-release-memory"),
            CompactionGc = map.TryGetValue("--compaction-gc", out var cg) ? Enum.Parse<CompactionGcMode>(cg, ignoreCase: true) : CompactionGcMode.Compacting,
            RecomputeTruth = flags.Contains("--recompute-truth"),
            ResumeCompaction = flags.Contains("--resume-compaction"),
            CompactionThreads = I("--compaction-threads", 0),
            SealThreads = I("--seal-threads", 0),
            CodeBits = I("--code-bits", 1),
            Priority = map.TryGetValue("--priority", out var pr) ? Enum.Parse<ProcessPriorityClass>(pr.Replace("-", ""), ignoreCase: true) : null,
            MaxPendingSeals = I("--max-pending-seals", 0),
            ProbeScenarios = L("--probe-scenarios", x => int.Parse(x, CultureInfo.InvariantCulture), [0, 2]),
            SweepOptions = map.TryGetValue("--sweep-options", out var so)
                ? so.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(x => (x.Split('=')[0], x.Split('=')[1].Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray())).ToList()
                : [],
            Seed = I("--seed", 7),
            ExtraQueryDir = map.TryGetValue("--extra-query-dir", out var eq) ? eq : null,
            ExtraQueries = I("--extra-queries", 300),
        };
    }
}


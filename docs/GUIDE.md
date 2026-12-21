# Madelene guide

How to build, embed, configure, operate and tune Madelene. For how it works inside, read
[ARCHITECTURE.md](ARCHITECTURE.md). For what changed between versions, read [CHANGELOG.md](../CHANGELOG.md).

Madelene is in beta (0.3.0-beta.1 is the released version; `main` has unreleased planner changes towards
0.4.0-beta). Measure it with your own vectors and queries before you rely on it.

## Contents

1. [When to use it](#1-when-to-use-it)
2. [Requirements and sizing](#2-requirements-and-sizing)
3. [Build and reference](#3-build-and-reference)
4. [Define an index](#4-define-an-index)
5. [Write data](#5-write-data)
6. [Query](#6-query)
7. [Run it next to MongoDB](#7-run-it-next-to-mongodb)
8. [Operate it](#8-operate-it)
9. [Tune it](#9-tune-it)
10. [Benchmark it](#10-benchmark-it)
11. [Limits](#11-limits)

## 1. When to use it

Use Madelene when:

* MongoDB (or another store) is the system of record, and you need `$vectorSearch`-style queries (a vector
  plus a filter) over more embeddings than an in-RAM graph index can hold on your hardware.
* Queries almost always carry a filter: a tenant, a source, a time range, a set of tags.
* You can run the index in-process, on one machine, with NVMe storage.

Don't use it when:

* The whole data set fits comfortably in RAM. An HNSW index (MongoDB Atlas Vector Search, Qdrant, Milvus)
  will be simpler and faster.
* You need replication, multiple writers across machines, or a network service out of the box. Madelene is a
  library. You host it.
* You need Euclidean similarity, full-text search, or filters outside MongoDB's `$vectorSearch` subset.

## 2. Requirements and sizing

* .NET 10 SDK (build) or runtime (run). Windows, Linux and macOS. The engine itself has no dependencies.
  `Madelene.Mongo` uses the official MongoDB driver.
* An SSD, ideally local NVMe. Segments are memory mapped, and anything not in the page cache is read from
  disk on demand.

Per vector at 768 dimensions with ~18 filter values per row:

| Resource | Per vector | 100M | 1B | 3B |
|---|---|---|---|---|
| Disk (whole index) | ~950 B | 95 GB | 0.95 TB | 2.9 TB |
| Hot data that should stay in the page cache (1-bit codes + factors) | 100 B | 10 GB | 100 GB | 300 GB |
| Managed heap of the engine (centroids, term dictionaries, tombstones) | ~7–10 B | 0.7–1 GB | 7–10 GB | 21–30 GB |

The hot data doesn't have to fit: queries with a time filter only touch the segments in their range. Queries over
all time read the probed lists of every segment, so the more of the codes the page cache holds, the faster they
are. The int8 vectors (768 B per vector, 81 % of the disk) are only read for the few thousand rows each query
rescores.

One index per tenant gives physical isolation and lets you size and drop each one separately.

Prefer fewer, larger segments: every query scores the centroids of every segment it searches (2·√rows lists per
segment, 3 KB each at 768-d). With 1B rows, 100 segments of 10M rows hold 0.63M centroids (1.9 GB, ~30 ms
of planning per all-time query); 1,000 segments of 1M rows hold 2M (6.1 GB, ~90 ms). Pick the `bucket` so a
bucket holds millions of rows — ideally 10M or more — and filter by time where you can.

On 101.5M DataComp vectors (text→image, old probe floor, `scanQueryBits` 6), 10 segments of ~10M rows beat 100
segments of ~1M rows on both recall and speed: tenant-only recall@24 0.900 at 17.8 ms p50 vs 0.733 at 28.4 ms;
last 20 % of time 0.943 vs 0.824; mixed-filter load 48.3 / 128.2 vs 26.8 / 76.5 QPS at 1 / 16 clients. The costs
were longer compaction (38.9 vs 33.7 min), higher peak private memory (8.5 vs 5.3 GB), coarser time pruning and
retention, and selective filters crossing `exactScanThreshold` into IVF (busiest source 0.954 flat at 56.5 ms vs
0.890 IVF at boost 1, or 0.947 at boost 4 and 16.1 ms). Avoid leaving a segment just under `ivfMinRows` (1M): in
the 100-segment build, one segment stayed flat and was scanned whole on every broad query. See
[round 4](benchmarks/real-data.md#round-4-unreleased-towards-040-beta).

## 3. Build and reference

```bash
dotnet build -c Release
dotnet test
```

Install the packages (prerelease):

```bash
dotnet add package Madelene.Core --prerelease
dotnet add package Madelene.Mongo --prerelease   # if you sync from MongoDB
```

Or reference the projects directly when building from source:

```xml
<ProjectReference Include="path/to/src/Madelene.Core/Madelene.Core.csproj" />
<ProjectReference Include="path/to/src/Madelene.Mongo/Madelene.Mongo.csproj" />  <!-- if you sync from MongoDB -->
```

Use Server GC in the host process (`<ServerGarbageCollection>true</ServerGarbageCollection>`); compaction and
search are parallel. See [memory](#memory) for the GC settings that matter.

## 4. Define an index

An index definition is MongoDB's vector search index JSON plus an optional `madelene` block.

```json
{
  "fields": [
    { "type": "vector", "path": "embedding", "numDimensions": 768, "similarity": "cosine" },
    { "type": "filter", "path": "tenantId" },
    { "type": "filter", "path": "sourceId" },
    { "type": "filter", "path": "tags" },
    { "type": "filter", "path": "timestamp" }
  ],
  "madelene": { "timeField": "timestamp", "bucket": "1.00:00:00" }
}
```

```csharp
using var engine = new MadeleneEngine(@"D:\madelene");
var index = engine.CreateIndex(VectorIndexDefinition.FromJson("items.tenant1", json));
// on later starts: engine.TryGetIndex("items.tenant1", out var index)
```

* `similarity`: `cosine` or `dotProduct`. Cosine vectors are normalized on write and query.
* `filter` fields: any path you want to filter on. Arrays are multi-valued (MongoDB multikey semantics).
* `timeField`: a date field. It drives time buckets (segments never span a bucket, so a time filter skips
  whole segments) and retention. Strongly recommended for append-mostly data.

### `madelene` options

All are optional. The defaults target 768-d CLIP-like embeddings on NVMe.

| Key | Default | What it does |
|---|---|---|
| `timeField` | none | Time path for buckets and retention. |
| `bucket` | `1.00:00:00` | Width of a time bucket (`d.hh:mm:ss`). Aim for tens to hundreds of buckets across the data you keep. |
| `sealRows` | 250,000 | Rows held in the in-memory write buffer before they are sealed into a segment. Bounds the buffer's RAM (3 KB per row at 768-d). |
| `maxPendingSeals` | 3 | Full buffers waiting to be built into segments in the background. A writer that would exceed it waits for the oldest seal. Pending buffers stay searchable (exactly). Each holds `sealRows` × 4 B × dims (0.75 GB at the defaults, 768-d). See [Insert stalls vs buffer memory](#insert-stalls-vs-buffer-memory). |
| `sealThreads` | 3 | Pending buffers built at the same time. One build runs at ~100k rows/s at 768-d. Values above `maxPendingSeals` have no effect. |
| `ivfMinRows` | 1,000,000 | Segments at least this large get an IVF layer; smaller ones are scanned flat. A segment just under this threshold stays flat and is scanned whole on every broad query. |
| `ivfListsPerSqrtRow` | 2 | IVF lists per segment = this × √rows (2,000 lists for 1M rows). |
| `probeFraction` | 0.1 | Floor on the IVF lists probed per query: this × IVF lists searched ÷ √(effective segments). See [Recall vs latency](#recall-vs-latency-and-throughput). |
| `probeSegmentRows` | 10,000,000 | Segment size the probe floor assumes. Smaller IVF segments count as if merged to this size (effective segments = rows ÷ this, between 1 and the segment count), so a query scans about the same share of rows whether the index has 10 segments of 10M or 100 of 1M. **Default changed after 0.3.0-beta.1:** indexes without this key in `index.json` pick up 10,000,000 on open (no rebuild). Set 0 to restore the 0.3.0 floor (÷ √segments). Latency/throughput and the 10M unchanged check have not been run on real data yet. |
| `probeDistanceRatio` | 0 (off) | Adaptive probing: also probe every list whose centroid is within (1 + this) × the distance of the query's nearest centroid, up to `maxProbeFraction`. Queries close to one centroid (same modality) probe few extra lists; queries about equally far from many (text against image vectors) probe more. Set 0.1 for more cross-modal recall (0.733 → 0.886 at 100M in 100 × 1M segments with the 0.3.0 floor; 0.80 → 0.88–0.90 at 1B). It costs latency, a lot at 1B (p50 0.43 s → about 1.2 s unfiltered); see [Recall vs latency](#recall-vs-latency-and-throughput). |
| `maxProbeFraction` | 0.5 | Cap on adaptive probing, in `probeFraction` units. |
| `filteredProbeBoost` | 1 | Filtered IVF probing: a filter matching a fraction s of the rows multiplies the list floor by min(1 / s, this). A filtered probe scores only matching rows, so the rows scored stay at most an unfiltered query's, while it reaches lists further from the query, where matches of an attribute that clusters elsewhere in the embedding space sit. 1 turns it off. Set 2 to 4 when queries come from a different modality than the stored vectors, such as text queries over image embeddings: on 100M rows in 10 segments, 4 raised busiest source recall@24 from 0.890 to 0.947 and OR + NOT from 0.875 to 0.942 for about 2–5 ms more p50. Same-modality queries gain nothing and score more rows. Interaction with `probeSegmentRows` is unit-tested only. |
| `probeCandidateFactor` | 8 | Lists are probed, best first across all searched segments, until they hold this × the rescore pool matching rows. |
| `exactScanThreshold` | 100,000 | A segment with at most this many rows matching the filter is scanned whole instead of probed. |
| `flatScanFraction` | 0 (off) | A segment where the filter matches at most this fraction of the rows is also scanned whole. Use it only when the index fits in RAM. It raises recall for selective filters on segments over 2M rows, but at 1B rows on 64 GB, 0.05 made a 2.95 % filter take 29.9 s per query instead of 0.6 s (recall 0.974 vs 0.933). |
| `scanQueryBits` | 6 | How the query is held while codes are scored. 4–8: quantized to that many bits and scored with AND + popcount. 0: a float lookup table. 6 matches the float table's recall at 100M (text 0.887 vs 0.886, image 0.896) with about 16 % more throughput at 16 clients; 4 is a little faster and costs ~0.002 text recall. |
| `codeBits` | 1 | Bits per dimension of the stored scan codes. 2 adds 96 B per vector at 768-d and makes the text scan ~1.8× slower, for +0.005–0.016 text recall at 20M; image recall doesn't change. Applies to segments built after it is set. |
| `minRescorePool` | 1,000 | Floor on the 1-bit candidate pool that is rescored with int8 vectors, so `numCandidates` below 1,000 has no effect. Following `numCandidates` below it cost up to 4 recall points on real data and saved under 1 ms. |
| `rescorePoolFraction` | 0.001 | The pool is also raised to this fraction of the matching rows. |
| `rescorePoolPerLimit` | 64 | The pool is capped at 10,000 or this × `limit`, whichever is larger. |
| `mergeFactor` | 4 | Compaction merges a bucket once it has this many segments. |
| `tombstoneRewriteRatio` | 0.2 | Compaction rewrites a segment once this fraction of its rows is deleted. |
| `compactionThreads` | 0 (all cores) | Threads that build merged segments. They run on their own scheduler at below-normal priority, not the shared thread pool, so queries and the host's async work keep running during a merge. See [Compaction speed vs CPU](#compaction-speed-vs-cpu-and-memory). |
| `releaseMemoryAfterCompaction` | true | At the end of each `Compact()` call, run a GC that returns the merges' memory to the OS (how: `compactionGc`). Turn it off if the host process manages GC itself. |
| `compactionGc` | `compacting` | `compacting`: a blocking, compacting collection that returns the memory at once but stops every thread for 0.2–0.45 s. `background`: no final pause, but the memory stays committed for a few minutes. See [GC pause vs memory held](#gc-pause-vs-memory-held). |
| `rescorePrefetchMinCandidates` | 0 (off) | Windows only: pools of at least this many candidates ask the OS to read their int8 vectors in one batch before rescoring. Measured slower on NVMe (cold rescore 60 vs 36 ms, warm 3.0 vs 0.9 ms), so it is off; it may help on slower storage. |
| `rotationSeed` | fixed | Seed of the random rotation used by the 1-bit codes. Only read at creation. |

The definition (with all options) is stored in the index's `index.json`. Options are read when the index opens.

## 5. Write data

```csharp
index.Upsert(new IndexDocument(
    id: "65f1c2...",                                   // your _id as a string
    vector: embedding,                                 // float[numDimensions]
    fields: new Dictionary<string, IReadOnlyList<FieldValue>>
    {
        ["tenantId"] = [FieldValue.String("t1")],
        ["sourceId"] = [FieldValue.String("src7")],
        ["tags"] = [FieldValue.String("alpha"), FieldValue.String("beta")],
    },
    timeUnixMs: FieldValue.ToUnixMs(createdAtUtc)));

index.Flush(checkpoint: "my-feed-position");          // durable from here
```

| Call | Use |
|---|---|
| `Upsert(doc)` | Insert or replace by id. Tombstones any older copy in sealed segments. |
| `Insert(doc)` | For ids you know are new (a backfill into an empty index). Skips the per-segment id lookup that `Upsert` pays, which grows with the number of segments. |
| `UpsertMany(docs)` | The same result as `Upsert` for each, but a batch's per-segment id lookups run in parallel: 105k rows/s against 7.2k for single upserts across 100 segments. |
| `DeleteMany(ids)` | Batched `Delete`, with the same parallel lookup. Returns how many ids had a live copy. |
| `Delete(id)` | Delete by id. Returns whether a live copy existed. |
| `Flush(checkpoint)` | Seal the buffer, wait for pending seals, write tombstones and the manifest, store your checkpoint. Everything before the call is durable after it. |
| `FlushInBackground(checkpoint, onDurable)` | Seal the buffer and return at once. The checkpoint is stored once every seal queued before it is published, then `onDurable` runs. For periodic checkpoints that should not pause the writer. |
| `DeleteOlderThan(cutoffUtc)` | Retention. Drops whole segments older than the cutoff without reading them; tombstones older rows in straddling segments. |
| `Compact(force: false)` | Merge small segments per bucket and rewrite segments with many deletes. |

Writes are visible to queries immediately: the write buffer is searched exactly.

Durability: there is no write-ahead log; your change feed is the log. Store its position with `Flush`, and
after a restart replay from `index.Checkpoint`. Every operation is idempotent (upsert and delete by id), so
replaying more than needed is harmless. Writes after the last `Flush` are lost on a crash and come back with the
replay. If you have no change feed, call `Flush` after every batch you can't afford to lose.

Threading: writes are serialized by a per-index lock. They're safe from several threads but don't run in
parallel, so one writer thread per index is enough. Queries run concurrently with writes, seals and compactions: each query pins a consistent snapshot. Full buffers are sealed in the
background; the writer waits only when `maxPendingSeals` buffers are already pending. Run `Compact` and
`DeleteOlderThan` from a background job, not the writer.

## 6. Query

The query surface is MongoDB's `$vectorSearch` stage:

```csharp
var result = engine.Search("""
{ "$vectorSearch": {
    "index": "items.tenant1", "path": "embedding", "queryVector": [ ... ],
    "numCandidates": 360, "limit": 24,
    "filter": { "sourceId": { "$in": ["src7", "src9"] }, "tags": "alpha",
                "timestamp": { "$gte": { "$date": "2026-11-01T00:00:00Z" } } } } }
""");
foreach (var hit in result.Hits)
    Console.WriteLine($"{hit.Id} {hit.Score:F4}");
```

Or build a `VectorSearchRequest` in code and call `engine.Search(request)` or `index.Search(request)`.

* `limit` ≤ `numCandidates` ≤ 10,000, as in MongoDB. `exact: true` (without `numCandidates`) scores every
  matching row with its int8 vector: use it for narrow filters or to check recall.
* Filter operators: `$and`, `$or`, `$nor`, `$not`, `$eq`, `$ne`, `$in`, `$nin`, `$gt`, `$gte`, `$lt`, `$lte`.
* Value types: string, number (any width, compared by value), boolean, ObjectId, date, UUID. Types never compare
  equal across brackets, as in MongoDB.
* Score: `(1 + similarity) / 2`, MongoDB's normalization.
* Anything else (`$exists`, null equality, `$regex`, whole-array equality, an unindexed path) throws
  `FilterNotSupportedException`. Catch it and run the query on MongoDB instead.

`result.Stats` tells you where the time went:

| Field | Meaning |
|---|---|
| `SegmentsTotal`, `SegmentsPrunedByTime` | Segments in the snapshot, and how many the time filter skipped. |
| `SegmentsFlat`, `SegmentsIvf` | Segments scanned whole vs probed through IVF lists. |
| `RowsMatchedByFilter`, `RowsScored`, `RowsRescored` | Rows the filter matched, 1-bit codes scored, int8 vectors rescored. |
| `FilterMs`, `PlanMs`, `ScanMs`, `RescoreMs`, `BufferMs` | Time per phase. |

## 7. Run it next to MongoDB

`Madelene.Mongo` keeps an index in sync with a collection and swaps the `$vectorSearch` stage of an existing
pipeline.

```csharp
var definition = VectorIndexDefinition.FromJson("items.tenant1", json);
var sync = new MongoIndexSync(engine, db.GetCollection<BsonDocument>("items"), definition, new MongoSyncOptions
{
    Match = new BsonDocument("tenantId", "t1"),   // which documents belong in this index
    Log = Console.WriteLine,
});
_ = sync.RunAsync(stoppingToken);   // initial scan, then a change stream with resume-token checkpoints

try
{
    var rewritten = MongoVectorSearch.RewritePipeline(engine, pipeline, out var stats);
    var docs = await collection.Aggregate<BsonDocument>(rewritten).ToListAsync();
}
catch (FilterNotSupportedException)
{
    // run the original pipeline on MongoDB's own $vectorSearch
}
```

* The first run records the cluster time, scans the collection (projected to the indexed paths) and flushes with
  that time as the checkpoint. After that it tails a change stream (`fullDocument: updateLookup`) from the
  checkpoint. Each batch of changes is applied as runs of `UpsertMany` / `DeleteMany`, in order, and every
  `CheckpointEveryChanges` changes or `CheckpointInterval` it stores a checkpoint with `FlushInBackground`, so the
  stream keeps applying while the seal builds. `OnCheckpoint` runs once the checkpoint is stored.
* If the checkpoint has fallen off the oplog (including an oplog rollover while the cursor reads it), or the collection is dropped or renamed, and `AutoResync` is on
  (default), the index is dropped and rebuilt, at most 3 times in a row.
* Documents whose vector is missing, the wrong size, NaN or all zeros are left out instead of stalling the stream.
* `RewritePipeline` turns `[ {$vectorSearch}, ...rest ]` into `[ {$match: {_id: {$in}}}, {$addFields: {score}},
  {$sort}, ...rest ]` and rewrites `{$meta: "vectorSearchScore"}`, so the rest of the pipeline runs unchanged.
  MongoDB re-checks everything after the first stage.

The change stream needs a replica set (a single-node replica set is enough).

## 8. Operate it

### Scheduled jobs

Run these from a background job per index, not from the writer:

* Compaction: `index.Compact()` every few minutes to hourly. It merges a bucket once it has `mergeFactor`
  segments and rewrites segments with ≥ 20 % deleted rows. A merge of 1M rows takes ~36 s on 24 cores. Merges run
  on their own below-normal-priority threads, so queries and the sync keep running (query p99 313 ms during a
  100M compaction, against 8.7 s when they shared the thread pool).
* Retention: `index.DeleteOlderThan(DateTime.UtcNow - retention)` daily, then `Flush`.

### Memory

* The engine's managed heap is small (~7–10 B per vector). Everything else is memory-mapped files in the page
  cache, which the OS evicts as needed.
* The write buffer holds `sealRows` × 3 KB (768-d floats), plus up to `maxPendingSeals` full buffers waiting to
  be sealed: 3 GB at the defaults.
* Merges run one bucket at a time and copy int8 rows without re-encoding them. The managed heap of a merge peaks at
  about 3.5 GB for a 10M-row bucket, and less for smaller buckets. Private memory runs higher because Server GC
  keeps freed memory committed for reuse: compacting a 100M index (100 buckets of ~1M rows) peaked at 5–9 GB
  private.
* At the end of each `Compact()` call the engine runs a compacting GC that hands the merges' memory back to the OS
  (`releaseMemoryAfterCompaction`). Without it, .NET's Server GC keeps the memory committed for reuse: in a 10M
  benchmark a process held ~11 GB after daily compactions while its live heap was 0.14 GB.
* In a container, the GC limits itself to 75 % of the container's memory by default. To cap it explicitly, set
  `DOTNET_GCHeapHardLimit` (bytes, hex) or `System.GC.HeapHardLimit` in `runtimeconfig.json`. To trade some
  throughput for a smaller footprint, set `DOTNET_GCConserveMemory` (1–9).

### Monitoring

* `index.GetStatistics()`: segments, IVF segments, rows, live rows, buffered rows, disk bytes, checkpoint.
* `SearchStats` per query (see [Query](#6-query)).
* `engine.FailedIndexes`: indexes that failed to open (corrupt or truncated files, an old format).

### Recovery

The index is derived data. If an index fails to open, or you change its definition, drop it
(`engine.DropIndex(name)`) and rebuild it from MongoDB. A drop writes a durable marker first, so a crash during
the drop finishes it at the next start. Unreferenced segments and tombstone files are cleaned up at open.

Back up MongoDB, not Madelene.

### Upgrade from 0.2

0.3 changes the segment format and can't open indexes built with 0.2. They show up in `engine.FailedIndexes` with
"Rebuild the index", and `CreateIndex` and the `MongoIndexSync` constructor throw until you drop them. Drop them
once at startup, before you create the sync, and the sync rebuilds them from MongoDB:

```csharp
foreach (var name in engine.FailedIndexes.Keys)
    engine.DropIndex(name);
```

This drops every index that failed to open, whatever the reason. Log `FailedIndexes` first if you want to look at them.

## 9. Tune it

Start from the defaults and measure recall on your own vectors (see [Benchmark it](#10-benchmark-it)). Each
option below trades one thing for another; the numbers show how big each trade was on one data set, so you can
judge which way to move.

Reference setup for the numbers in this section: 101.5M DataComp CLIP ViT-L/14 image vectors (768-d, cosine),
100 daily buckets, compacted to 100 segments; one 24-core desktop (Core Ultra 9 285), 64 GB RAM, NVMe. Recall@24
against exact search, `numCandidates` 360, no filter unless noted. Latencies are p50 with the index in the page
cache; throughput is from 30-second runs of the same queries.

### Recall vs latency and throughput

`probeDistanceRatio`, `probeFraction` and `probeSegmentRows` decide how many IVF lists a query scans. More lists
means more recall, more rows scored and more time per query.

The table below was measured on 100 × 1M-row segments with the **0.3.0 probe floor** (`probeSegmentRows` 0,
float scan table). On `main`, the first row is **no longer the default**: `probeSegmentRows` now defaults to
10,000,000, so indexes with segments smaller than 10M rows probe more lists. The numbers are kept as the 0.3.0
baseline:

| Setting (0.3.0 floor, `probeSegmentRows` 0) | Text→image recall | Rows scored | p50 | QPS at 4 / 16 clients | Image→image recall |
|---|---|---|---|---|---|
| `probeDistanceRatio` 0, `probeFraction` 0.1 (0.3.0 default) | 0.733 | 2.5M | 26 ms | 65 / 66 | 0.895 |
| `probeDistanceRatio` 0, `probeFraction` 0.2 | 0.826 ¹ | 3.8M | 32 ms | | |
| `probeDistanceRatio` 0, `probeFraction` 0.3 | 0.862 ¹ | 5.1M | 34 ms | | |
| `probeDistanceRatio` 0.1 | 0.886 | 7.5M | 37 ms | 56 / 59 | 0.896 |
| `probeDistanceRatio` 0.2 | 0.898 ¹ | 7.6M | 39 ms | | |

¹ On a 300-query subset, where `probeDistanceRatio` 0.1 scores 0.896.

What is measured for `probeSegmentRows` 10,000,000 on 100 × 1M-row segments (daytime run at below-normal
priority, **recall only** — latency and throughput are **not measured**):

* Tenant only (1,000 queries): recall@24 **0.733 → 0.854**, rows scored 2.47M → 5.34M.
* Last 20 % of time (100 queries): recall@24 **0.824 → 0.914**, rows scored 629k → 1.85M.
* Flat-scanned filters are unchanged (0.948–0.977). On the 300-query tenant-only subset, setting 0 reproduced
  0.740 while 10,000,000 scored 0.865 (matching `probeFraction` 0.316 under the old floor).
* On 10M-row segments, `probeSegmentRows` 10,000,000 produces the same floor as 0 by construction, but that
  check has not been run on real data yet.

On 10 × 10M-row segments (101.5M vectors, old floor, `scanQueryBits` 6, `probeDistanceRatio` 0), tenant only
scores **0.900** at 17.8 ms p50 (4.43M rows) and last 20 % scores **0.943** at 19.9 ms (1.87M rows). That is
still better recall than 100 × 1M-row segments reach with the new floor (0.854 and 0.914).

At 1B rows (1.01B vectors, 932 GB on a 64 GB machine, so most reads come from disk) the same trade costs far
more time. Text queries, `probeDistanceRatio` 0 (default) vs 0.2, both from the same sweep on a warm cache
(0.2 scans about as many rows as 0.1: 66.6M vs 60.4M, tenant only). Tenant only is 300 queries, the others 100:

| Filter | Recall at 0 | p50 at 0 | Recall at 0.2 | p50 at 0.2 |
|---|---|---|---|---|
| tenant only | 0.802 | 430 ms | 0.895 | 1,232 ms |
| + busiest source (2.95 %) | 0.824 | 96 ms | 0.935 | 578 ms |
| + tag OR + NOT (1.26 %) | 0.786 | 82 ms | 0.905 | 135 ms |
| + last 20 % of time | 0.877 | 51 ms | 0.934 | 81 ms |

At 0.1, the main query pass scored 0.883 tenant only (1,000 queries), 0.933 with the busiest source and 0.897
with OR + NOT. Mid source, 2 tags and mid source + 5 % of time don't change (0.958–0.966), because their
segments are scanned flat.

Image→image queries at 1B don't gain anything: tenant only scores 0.861 at 0 (446 ms) and 0.862 at 0.2
(388 ms), with the same 14.3M rows scanned at 0 as in the main pass. Recall and rows scanned are the same;
the latency difference is run-to-run noise.

* Same-modality queries (image→image, text→text) sit close to one centroid. Adaptive probing adds almost no
  lists for them (image→image at 100M: 2.37M → 2.39M rows scored), so raising it costs them nothing. Probing more buys them little:
  0.88–0.90 at every setting above.
* Cross-modal queries (text→image) are about equally far from many centroids, which were trained on the
  stored vectors. That is where the extra lists go and where the extra recall comes from.
* The default favours latency and throughput. For more cross-modal recall, set `probeDistanceRatio` to 0.1
  (0.2 adds little more) or raise `probeFraction`, which raises the floor for every query. For filtered
  cross-modal queries on large segments, set `filteredProbeBoost` to 2–4 instead.
* Selective filters don't care while no segment has more than `exactScanThreshold` matching rows: those
  segments are scanned whole and score 0.95–0.98 at every setting. On bigger segments (10M rows at 1B), a
  filter that matches more rows than that goes through IVF and gains from `probeDistanceRatio` the same way
  unfiltered queries do (table above).
* `numCandidates` per query is the other lever: higher is more recall for more time, as in MongoDB. Below
  `minRescorePool` (1,000) it has no effect.

### Filtered probing (`filteredProbeBoost`)

On segments larger than a few million rows, selective filters can exceed `exactScanThreshold` (100,000) and go
through IVF instead of being scanned flat. `filteredProbeBoost` multiplies the list floor by `min(1 / s, boost)`
where `s` is the filter's matching fraction.

Measured on 10 × 10M-row segments (101.5M DataComp vectors, old floor, `probeDistanceRatio` 0, `scanQueryBits` 6;
sweep p50 / rows scored; busiest source is 2.95 % of rows, OR + NOT is 1.26 %):

| `filteredProbeBoost` | Text→image busiest | Text→image OR + NOT | Image→image busiest | Image→image OR + NOT |
|---|---|---|---|---|
| **1 (default, off)** | 0.890 / 11.4 ms / 82k | 0.875 / 15.0 ms / 56k | 0.951 / 10.9 ms / 117k | 0.958 / 13.5 ms / 52k |
| 2 | 0.923 / 15.4 ms / 169k | 0.916 / 14.5 ms / 102k | 0.953 / 11.1 ms / 231k | 0.960 / 17.8 ms / 102k |
| 4 | 0.947 / 15.9–16.8 ms / 353k | 0.942 / 15.8–18.7 ms / 193k | 0.953 / 14.3 ms / 462k | 0.963 / 17.4 ms / 204k |
| 8 | 0.956 / 20.3 ms / 746k | 0.953 / 23.1 ms / 376k | 0.953 / 21.6 ms / 925k | 0.963 / 21.1 ms / 403k |
| `exact: true` (50 q) | 0.972 | 0.986 | 0.955 | 0.957 |

* Tenant only, last 20 % of time and the flat-scanned filters are unchanged across all boost values.
* Mixed-filter load, boost 1 vs 4 (1 / 4 / 16 clients): text 48.3 / 117.1 / 128.2 vs 45.0 / 106.4 / 131.2 QPS;
  image 56.4 / 136.3 / 165.9 vs 53.0 / 129.0 / 155.1 QPS.
* Boost 4 stacks with `probeDistanceRatio` 0.1 (text→image): busiest 0.961 (37.9 ms, 1.60M rows), OR + NOT
  0.958 (31.8 ms, 735k rows), tenant only (300 queries) 0.952 vs 0.909 (37.8 ms, 16.69M rows), last 20 % 0.968.
* `filteredProbeBoost` and `probeSegmentRows` together are covered by unit tests only, not measured.

### Insert stalls vs buffer memory

A full write buffer is sealed in the background while the writer continues. When `maxPendingSeals` buffers are
already waiting, the writer waits for the oldest one. This is back-pressure: a writer that outruns sealing slows
to the sealing rate instead of filling memory. Each pending buffer holds 0.75 GB at the defaults (`sealRows`
250,000 × 768-d floats).

| `sealThreads` / `maxPendingSeals` | Buffer memory (max) | Slowest insert per 100M ingest at full speed | Inserts ≥ 1 s per 100M |
|---|---|---|---|
| 2 / 2 | 2.25 GB | 1.5–2.2 s (2 runs) | 2–5 |
| **3 / 3 (default)** | 3 GB | 1.1–2.2 s (5 runs) | 1–5 |
| 3 / 4 | 3.75 GB | 0.9–1.7 s (3 runs) | 0–2 |

Those ingests wrote 127–139k rows/s from one thread (insert-only), faster than sealing keeps up with in bursts.
Even then the 99th percentile insert took 7 µs: a handful of the 101M inserts waited, often for a seal slot plus
a 0.2–0.35 s GC pause. A change-stream sync next to MongoDB writes far below that rate and does not wait. Under
sustained bulk loads, stalls are expected rather than an error, and no setting guarantees an upper bound: in the 1B
ingest, 34 inserts took 1 s or more and the slowest 13.8 s. Raising
`maxPendingSeals` shortens them a little, at 0.75 GB per extra pending buffer.

### GC pause vs memory held

A merge allocates up to a few GB and drops it all when its segment is published. With
`releaseMemoryAfterCompaction` on, the end of each `Compact()` call hands that memory back to the OS:

| `compactionGc` | Pause at the end of `Compact()` | Private memory right after |
|---|---|---|
| **`compacting` (default)** | 0.33–0.45 s (20M rows), 0.2–0.36 s (100M) | 0.8 GB (20M), 1.4–2.25 GB (100M) |
| `background` | none | 4.6–5.3 GB (20M), 3.7 GB (100M), returned over the next minutes |

GC pauses during a merge reach 0.1–0.6 s in either mode, so `compacting` adds one more pause of about that size.
Pick `background` if no pause can be longer than what the merge itself causes and the process can hold a few GB for a few
minutes after each compaction. Set `releaseMemoryAfterCompaction` to false if the host process manages GC itself.

### Compaction speed vs CPU and memory

`compactionThreads` (default 0: all logical processors) sets how many threads build merged segments. They run at
below-normal priority on their own scheduler, so queries keep running. Compacting the reference index (506 sealed
segments into 100) took 29–34 min at 62 % of the machine's CPU. Fewer threads leave more CPU to the host but merge
more slowly: with half the cores, a 10M-row bucket merged 61 % slower.

Peak private memory during that compaction was 5–9 GB, with a managed heap of at most ~3.5 GB; most of the
difference is memory Server GC keeps committed. To bound it, use smaller `bucket`s, or cap the GC with
`DOTNET_GCHeapHardLimit` (see [Memory](#memory)).

### Other symptoms

| Symptom | Change |
|---|---|
| Recall still too low on broad filters | Raise `probeCandidateFactor` (more rows scanned) or `minRescorePool` (more rows rescored). |
| Recall too low at large `limit` | Raise `rescorePoolPerLimit`. |
| Narrow filters too slow | Raise `exactScanThreshold` only if the matching rows are few; otherwise leave IVF probing on. |
| Too many small segments | Lower `sealRows` only if the write buffer's RAM matters; otherwise compact more often. |

Options are read from `index.json` when an index opens. To change them on an existing index, drop and rebuild
it, or (for the query-time options: `probe*`, `maxProbeFraction`, `filteredProbeBoost`, `exactScanThreshold`,
`flatScanFraction`, `scanQueryBits`, `*RescorePool*`) edit `index.json` while the index is closed. Existing keys
keep the values they were created with; a key added in a newer version (such as `probeSegmentRows` on an index
created with `0.3.0-beta.1`) picks up the new default when omitted. Set `"probeSegmentRows": 0` to keep the
0.3.0 floor.

## 10. Benchmark it

`tools/Madelene.Bench` measures recall (against exact float32 search over the rows that match the filter),
latency and throughput on synthetic CLIP-like data, or on your own `.npy` embeddings.

```bash
# 1M rows in memory
dotnet run -c Release --project tools/Madelene.Bench -- --rows 1000000 --days 1

# 100M rows, streamed (rows are regenerated instead of held in RAM); keep and reuse the index across runs
dotnet run -c Release --project tools/Madelene.Bench -- --stream --rows 100000000 --days 100 \
  --ivf-min-rows 500000 --dir D:/bench/100m --keep --reuse

# your own vectors and queries
dotnet run -c Release --project tools/Madelene.Bench -- --vectors data.npy --query-vectors queries.npy --rows 5000000
```

Useful flags: `--queries`, `--k`, `--candidates`, `--days`, `--bucket-days`, `--sources`, `--vocab`, `--tokens`,
`--seal-rows`, `--ivf-min-rows`, `--probe-fraction`, `--exact-scan-threshold`, `--query-configs 24:360,360:5400`,
`--clients 1,4,16`, `--load-seconds`, `--seed`.

Results are written to `bench-results/*.json`, with the run's log (UTC times) and memory figures.

For real datasets, `tools/datasets/fetch.py` streams DataComp or BigANN vectors into shard files (with filter
fields derived from the data), and `Madelene.Bench real` ingests them while computing exact ground truth, then
measures queries before, during and after compaction, throughput, mutations and option sweeps. The results are in
[benchmarks/real-data.md](benchmarks/real-data.md). `tools/Madelene.SyncLatency` measures how long a MongoDB write
takes to become searchable (`run-study.sh` runs the scenarios). The synthetic data is built to be hard (thin margins between the best matches), but it is still synthetic: it says where the
costs are, not what recall you will get on real embeddings (it overstates text-to-image recall).

## 11. Limits

* One process, one machine, no replication. Recovery is a rebuild from MongoDB.
* A writer that outruns sealing waits when `maxPendingSeals` buffers are pending: 1–5 inserts of 1 s or more per 100M rows
  (2.2 s at worst), and 34 in the 1B ingest (13.8 s at worst). See
  [Insert stalls vs buffer memory](#insert-stalls-vs-buffer-memory).
* Filter values are doubles: int64 values above 2^53 and Decimal128 lose exactness. Positional paths (`a.0.b`)
  are not supported. The time field must be a BSON date.
* `exact: true` is exact over int8 vectors, not float32.
* Merges re-encode from int8; the loss is small but compounds if a row is merged many times.
* No Euclidean similarity, `$exists`, null equality, whole-array equality or full-text search.

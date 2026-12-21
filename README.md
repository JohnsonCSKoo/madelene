# Madelene

Madelene is an embedded, disk-resident filtered vector search engine for MongoDB data, queried with a
`$vectorSearch`-compatible surface. MongoDB stays the system of record; Madelene is a derived index you can drop
and rebuild at any time. It returns `_id`s and scores; MongoDB hydrates the documents.

It is meant for when MongoDB's own vector index no longer fits in RAM: billions of 768-d embeddings on one
machine with ~64–128 GB of RAM and NVMe storage.

Install: `dotnet add package Madelene.Core --prerelease`, plus `Madelene.Mongo` for the MongoDB integration.

> Status: `0.3.0-beta.1` is the released version. `main` has unreleased planner changes towards `0.4.0-beta`
> (`probeSegmentRows`, `filteredProbeBoost`) that are still being benchmarked; see
> [CHANGELOG.md](https://github.com/JohnsonCSKoo/madelene/blob/main/CHANGELOG.md). Indexes built with 0.2 have to
> be rebuilt; existing `0.3.0-beta.1` indexes pick up the new `probeSegmentRows` default on open (set `0` to keep
> the old floor).
> Correctness is covered by tests, including a property test of the filter engine and an end-to-end MongoDB
> change-stream test. It has been benchmarked on real CLIP embeddings up to 1B vectors (see
> [Benchmarks](#benchmarks)). Read
> [Known gaps](https://github.com/JohnsonCSKoo/madelene/blob/main/docs/ARCHITECTURE.md#14-known-gaps) before using
> it for anything real.

| Document | What it covers |
|---|---|
| [docs/GUIDE.md](https://github.com/JohnsonCSKoo/madelene/blob/main/docs/GUIDE.md) | Build, embed, configure, operate, tune and benchmark it. |
| [docs/ARCHITECTURE.md](https://github.com/JohnsonCSKoo/madelene/blob/main/docs/ARCHITECTURE.md) | How it works: storage, encoding, query and write paths, durability, memory, performance. |
| [CHANGELOG.md](https://github.com/JohnsonCSKoo/madelene/blob/main/CHANGELOG.md) | Each iteration: what changed, why, and what was measured. |
| [docs/benchmarks/](https://github.com/JohnsonCSKoo/madelene/blob/main/docs/benchmarks/README.md) | Real-data results (12.8M to 1B vectors, MongoDB sync latency), comparisons with Milvus, Qdrant, SPTAG/SPFresh, and the full-text experiment. |

## Quick start

### Embedded

```csharp
using var engine = new MadeleneEngine(@"D:\madelene");
var index = engine.CreateIndex(VectorIndexDefinition.FromJson("items", """
{
  "fields": [
    { "type": "vector", "path": "embedding", "numDimensions": 768, "similarity": "cosine" },
    { "type": "filter", "path": "sourceId" },
    { "type": "filter", "path": "tags" }
  ],
  "madelene": { "timeField": "timestamp", "bucket": "1.00:00:00" }
}
"""));

index.Upsert(new IndexDocument("item-1", vector,
    new Dictionary<string, IReadOnlyList<FieldValue>>
    {
        ["sourceId"] = [FieldValue.String("src7")],
        ["tags"] = [FieldValue.String("alpha"), FieldValue.String("beta")],
    },
    timeUnixMs: FieldValue.ToUnixMs(DateTime.UtcNow)));
index.Flush(checkpoint: "my-feed-position");   // durable from here

var result = engine.Search("""
{ "$vectorSearch": { "index": "items", "path": "embedding", "queryVector": [ ... ],
    "numCandidates": 400, "limit": 20,
    "filter": { "sourceId": "src7", "tags": { "$in": ["alpha"] },
                "timestamp": { "$gte": { "$date": "2026-11-01T00:00:00Z" } } } } }
""");
```

### Next to MongoDB

```csharp
var sync = new MongoIndexSync(engine, db.GetCollection<BsonDocument>("items"), definition);
_ = sync.RunAsync(stoppingToken);       // initial scan, then change stream with resume-token checkpoints

// Replace the first $vectorSearch stage of an existing pipeline; the rest runs unchanged on MongoDB.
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

## Supported `$vectorSearch` surface

* `index`, `path`, `queryVector` (array or BSON vector), `limit`, `numCandidates` (≤ 10,000), `exact`, `filter`.
* Filter operators: `$and`, `$or`, `$nor`, `$not`, `$eq`, `$ne`, `$in`, `$nin`, `$gt`, `$gte`, `$lt`, `$lte`.
* Value types: string, number (any width, compared by value), boolean, ObjectId, date, UUID. Arrays use
  MongoDB multikey semantics.
* Similarity: `cosine`, `dotProduct`. Score is `(1 + similarity) / 2`, as in MongoDB.
* Anything else (`$exists`, null equality, regex, `euclidean`, …) throws `FilterNotSupportedException`,
  so callers can fall back to MongoDB.

## How it works

Madelene runs inside your application's process, alongside MongoDB. Writes go to MongoDB and reach the index through
the change stream. Queries return matching `_id`s and scores, and MongoDB supplies the documents.

```mermaid
flowchart LR
    App["Application"]
    Mongo[("MongoDB<br/>system of record")]

    subgraph Madelene["Madelene"]
        Sync["Change stream sync"]
        Rewrite["Pipeline rewrite"]
        Core["Search engine"]
    end

    Disk[("Index on NVMe")]

    App <-->|"writes, matched documents"| Mongo
    Mongo -->|"changes"| Sync
    Sync --> Core
    App <-->|"query, _ids and scores"| Rewrite
    Rewrite <--> Core
    Core <--> Disk
```

Writes go into an in-memory buffer that is searched exactly and sealed into immutable, time-bucketed segments on
disk, which compaction later merges.

```mermaid
flowchart LR
    Writes["Upserts & deletes"]
    Buffer["In-memory buffer"]
    Seal["Seal<br/>group by time bucket"]
    Segments[("Immutable segments<br/>on disk")]
    Compact["Compaction<br/>merge & drop deletes"]

    Writes -->|"append"| Buffer
    Writes -->|"tombstone<br/>old copy"| Segments
    Buffer -->|"when full<br/>or flushed"| Seal
    Seal --> Segments
    Segments -->|"many in bucket<br/>or many deletes"| Compact
    Compact -->|"replace"| Segments
```

Each segment stores 1-bit RaBitQ-style codes (96 B/vector at 768-d) for fast scoring, int8 vectors (768 B) for
rescoring, posting lists per filter value, a time column, and an IVF layer once the segment is large. Nothing
per-vector has to stay in RAM.

A query runs against a consistent snapshot of the segments and the in-memory buffer, returning MongoDB-normalized
scores.

```mermaid
flowchart LR
    Prune["Prune segments<br/>by time range"]
    Filter["Filter to row bitset<br/>minus tombstones"]
    Scan["Scan 1-bit codes<br/>all matches or IVF"]
    Rescore["Rescore candidates<br/>with int8 vectors"]
    Merge["Merge with buffer"]
    Top["Top results"]

    Prune --> Filter --> Scan --> Rescore --> Merge --> Top
```

On the scan step, all matching rows are scored when the filter is narrow, and the nearest IVF lists otherwise. The
in-memory buffer is searched exactly and wins if an id appears in both. Details:
[docs/ARCHITECTURE.md](https://github.com/JohnsonCSKoo/madelene/blob/main/docs/ARCHITECTURE.md).

## Projects

| Path | What |
|---|---|
| `src/Madelene.Core` | The engine (no dependencies). |
| `src/Madelene.Mongo` | MongoDB integration: change-stream sync, BSON filters, `$vectorSearch` pipeline rewrite. |
| `tests/Madelene.Tests` | Unit, property and (opt-in) MongoDB integration tests. |
| `tools/Madelene.Bench` | Recall/latency benchmark on synthetic CLIP-like data, `.npy` embeddings, or sharded real datasets (`real` mode). |
| `tools/Madelene.SyncLatency` | How long a MongoDB write takes to become searchable, under load. |
| `tools/Madelene.CrashTest` | Kills a syncing process at random, or fails its disk writes, and checks the index after every restart. |
| `tools/datasets` | Fetches DataComp and BigANN shards for the bench, and builds its report tables. |

## Benchmarks

One desktop: 24 cores, 64 GB of RAM, one NVMe drive. Limit 24, `numCandidates` 360 (raised to the 1,000-row
rescore floor), repeat pass. Recall is against exact float32 search over the rows matching the filter.

DataComp CLIP ViT-L/14 image vectors (768-d). Text→image queries are caption vectors; image→image queries are
image vectors (neither set ingested). Sources come from image domains, tags from caption words. All tables below
used the **0.3.0 probe floor** (before `probeSegmentRows`) and `probeDistanceRatio` 0 unless noted.

### 100M vectors

**10 × 10M-row segments (recommended layout)** — 101.5M rows, 93.5 GB (920 B/vector), round-4 dev build
(`scanQueryBits` 6, old probe floor, `filteredProbeBoost` 1 except where noted):

| Filter | Rows matching | Text→image recall@24 | p50 | Image→image recall@24 | p50 |
|---|---:|---:|---:|---:|---:|
| tenant only (all 10 buckets) | 100% | 0.900 | 17.8 ms | 0.888 | 15.9 ms |
| + busiest source (boost 1 / 4) | 2.9% | 0.890 / 0.947 | 12.7 / 16.1 ms | 0.951 / 0.953 | 14.0 / 16.3 ms |
| + mid source | 0.50% | 0.948 | 14.4 ms | 0.971 | 15.6 ms |
| + 2 tags (AND) | 0.010% | 0.948 | 9.0 ms | 0.963 | 8.7 ms |
| + tag OR + NOT (boost 1 / 4) | 1.3% | 0.875 / 0.942 | 16.2 / 18.1 ms | 0.958 / 0.963 | 15.7 / 16.8 ms |
| + last 20% of time | 20% | 0.943 | 19.9 ms | 0.936 | 17.6 ms |
| + mid source + 5% of time | 0.025% | 0.979 | 21.7 ms | 0.993 | 24.7 ms |

Mixed-filter load (1 / 4 / 16 clients, boost 1): 48.3 / 117.1 / 128.2 QPS for text, 56.4 / 136.3 / 165.9 QPS for
images (boost 4: 45.0 / 106.4 / 131.2 text, 53.0 / 129.0 / 155.1 image). Compaction (416 → 10 segments) took
38.9 min, 8.5 GB peak private memory.

**100 × 1M-row segments (`0.3.0-beta.1` baseline)** — 101.5M rows, 94 GB (925 B/vector), float scan table, old
probe floor:

| Filter | Rows matching | Text→image recall@24 | p50 | Image→image recall@24 | p50 |
|---|---:|---:|---:|---:|---:|
| tenant only (all 100 days) | 100% | 0.733 | 26.0 ms | 0.895 | 27.2 ms |
| + busiest source | 2.9% | 0.952 | 44.8 ms | 0.952 | 49.2 ms |
| + mid source | 0.50% | 0.949 | 16.7 ms | 0.972 | 18.0 ms |
| + 2 tags (AND) | 0.010% | 0.949 | 3.4 ms | 0.962 | 6.6 ms |
| + tag OR + NOT | 1.3% | 0.956 | 27.0 ms | 0.964 | 27.6 ms |
| + last 20% of time | 20% | 0.824 | 11.3 ms | 0.929 | 11.2 ms |
| + mid source + 5% of time | 0.025% | 0.979 | 4.0 ms | 0.992 | 4.5 ms |

Mixing all seven filters with 16 clients: 66 QPS for text, 68 QPS for images. Compacting 506 segments into 100
took 29–34 min with a 5–9 GB peak. On `main`, `probeSegmentRows` (default 10M) raises the 100 × 1M recall-only
check to 0.854 tenant only and 0.914 last 20% (latency/throughput not measured yet).

* Text→image loses recall on broad IVF filters because centroids are trained on image vectors.
  `probeDistanceRatio` 0.1 recovers most of it (0.886 unfiltered at 100M in 100 × 1M segments, +11 ms p50),
  but is off by default because it costs latency, especially at 1B. Image→image doesn't need it (0.896).
* Tuning trade-offs for every option:
  [docs/GUIDE.md#9-tune-it](https://github.com/JohnsonCSKoo/madelene/blob/main/docs/GUIDE.md#9-tune-it).

### Writes

One writer inserts 99–148k vectors/s (768-d, at 100M and 1B, across all runs). If it outruns background sealing,
an insert can wait: the slowest took 1–2 s in most 100M runs (6.5 s in the round-4 100-segment build), 13.8 s at 1B in `0.3.0-beta.1` (7.3 s,
49 inserts > 1 s, in the round-4 rebuild). Next to MongoDB 8.0, a document is searchable 2–5 ms (p50) after
MongoDB commits it, with a p99 of 5–62 ms at 1,000–10,000 writes/s, including on a 91M-row index.

### 1 billion vectors

`0.3.0-beta.1`, old probe floor, 1,011M vectors in 931.6 GB (921 B/vector, 14× the RAM), so most reads come from
disk. Bulk compaction of 4,144 segments into 100 took 5.7 h (14.6 h on `0.2.0-alpha.1`) with a 12.0 GB
private-memory peak. Recall@24 / p50 from the option sweep (warm cache; tenant only on 300 queries, the others
on 100):

| Filter | Text→image | Image→image |
|---|---|---|
| tenant only (all 100 days) | 0.802 / 430 ms | 0.861 / 446 ms |
| + busiest source (2.95 %) | 0.824 / 96 ms | 0.950 / 252 ms |
| + mid source | 0.966 / 106 ms | 0.968 / 106 ms |
| + 2 tags (AND) | 0.958 / 36 ms | 0.966 / 37 ms |
| + tag OR + NOT (1.26 %) | 0.786 / 82 ms | 0.943 / 111 ms |
| + last 20% of time | 0.877 / 51 ms | 0.902 / 44 ms |
| + mid source + 5% of time | 0.962 / 34 ms | 0.980 / 35 ms |

`probeDistanceRatio` 0.1 raises tenant-only text recall to 0.883 and its p50 to about 1.2 s. Unfiltered queries
have a p99 of 5 s or more. Mixed-filter load was only measured at 0.1: 0.69 / 0.85 / 0.87 QPS (text) and
1.72 / 2.25 / 2.46 QPS (image) at 1 / 4 / 16 clients. Retention dropped 10 days (101.5M rows) in 1.2 s.
A round-4 rebuild (same layout, old floor) finished compaction in 5.8 h (12.2 GB peak) and matched these
recalls on a short cold text pass; full warm text/image query passes with load are still pending.

Details, the 20M runs, round 4, BigANN DEEP and Text-to-Image, and the open questions:
[docs/benchmarks/real-data.md](https://github.com/JohnsonCSKoo/madelene/blob/main/docs/benchmarks/real-data.md).
The synthetic benchmark (0.95–0.99 recall@24, 4.7–21 ms p50 at 100M on `0.2.0-alpha.1`) is in
[docs/ARCHITECTURE.md](https://github.com/JohnsonCSKoo/madelene/blob/main/docs/ARCHITECTURE.md#12-performance).
It is built to be hard, but it overstates recall on real text-to-image queries.

Run it yourself:

```bash
dotnet run -c Release --project tools/Madelene.Bench -- --rows 1000000 --days 1
dotnet run -c Release --project tools/Madelene.Bench -- --vectors data.npy --query-vectors queries.npy --rows 5000000
# real datasets: fetch shards with tools/datasets/fetch.py (python -I), then
dotnet run -c Release --project tools/Madelene.Bench -- real --name dc100m --shards-dir D:/shards \
  --query-dir D:/queries --dir D:/bench/dc100m --results bench-results --days 100
```

Measure with your own vectors and queries (`--vectors/--query-vectors`) before you pick settings.

## Tests

```bash
dotnet test
```

The MongoDB end-to-end test (backfill, change-stream tail, updates that move a document out of the index,
deletes, pipeline rewrite + hydration, resume after restart) runs when `MADELENE_MONGO_URI` points at a
replica set; it uses and drops a throwaway database:

```bash
MADELENE_MONGO_URI="mongodb://localhost:27017/?directConnection=true" dotnet test
```

## License

Apache-2.0 (see [LICENSE](https://github.com/JohnsonCSKoo/madelene/blob/main/LICENSE)).

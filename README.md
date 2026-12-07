# Madelene

Madelene is an embedded, disk-resident filtered vector search engine for MongoDB data, queried with a
`$vectorSearch`-compatible surface. MongoDB stays the system of record; Madelene is a derived index you can drop and rebuild
at any time. It returns `_id`s and scores; MongoDB hydrates the documents.

It's meant for when MongoDB's own vector index no longer fits in RAM: billions of 768-d embeddings on
one machine with ~64–128 GB of RAM and NVMe storage.

Install: `dotnet add package Madelene.Core --prerelease`, plus `Madelene.Mongo` for the MongoDB integration.

> Status: prototype (0.2). Correctness is covered by tests, including a property test of the filter
> engine and an end-to-end MongoDB change-stream test. It has been benchmarked on real CLIP embeddings up to 1B
> vectors (see [Benchmarks](#benchmarks)). Read
> [Known gaps](https://github.com/JohnsonCSKoo/madelene/blob/main/docs/ARCHITECTURE.md#14-known-gaps) before using it for anything real.

| Document | What it covers |
|---|---|
| [docs/GUIDE.md](https://github.com/JohnsonCSKoo/madelene/blob/main/docs/GUIDE.md) | Build, embed, configure, operate, tune and benchmark it. |
| [docs/ARCHITECTURE.md](https://github.com/JohnsonCSKoo/madelene/blob/main/docs/ARCHITECTURE.md) | How it works: storage, encoding, query and write paths, durability, memory, performance. |
| [CHANGELOG.md](https://github.com/JohnsonCSKoo/madelene/blob/main/CHANGELOG.md) | Each iteration: what changed, why, and what was measured. |
| [docs/benchmarks/](https://github.com/JohnsonCSKoo/madelene/blob/main/docs/benchmarks/README.md) | Real-data results (12.8M to 1B vectors, MongoDB sync latency), comparisons with Milvus, Qdrant, SPTAG/SPFresh, and the full-text experiment. |

## How it works (one paragraph)

Writes land in an in-memory buffer that is searched exactly. The buffer is sealed into immutable,
time-bucketed segments on disk, with 1-bit RaBitQ-style codes (96 B/vector at 768-d) for fast scoring,
int8 vectors (768 B) for rescoring, posting lists per filter value, a time column, and an IVF layer once a
segment is large. A query prunes segments by time, turns the filter into a row bitset, scores codes
(all matching rows when the filter is narrow, the nearest IVF lists otherwise), rescores the best
candidates with int8 vectors and returns MongoDB-normalized scores. Nothing per-vector has to stay in
RAM. Details: [docs/ARCHITECTURE.md](https://github.com/JohnsonCSKoo/madelene/blob/main/docs/ARCHITECTURE.md).

## Projects

| Path | What |
|---|---|
| `src/Madelene.Core` | The engine (no dependencies). |
| `src/Madelene.Mongo` | MongoDB integration: change-stream sync, BSON filters, `$vectorSearch` pipeline rewrite. |
| `tests/Madelene.Tests` | Unit, property and (opt-in) MongoDB integration tests. |
| `tools/Madelene.Bench` | Recall/latency benchmark on synthetic CLIP-like data, `.npy` embeddings, or sharded real datasets (`real` mode). |
| `tools/Madelene.SyncLatency` | How long a MongoDB write takes to become searchable, under load. |
| `tools/datasets` | Fetches DataComp and BigANN shards for the bench, and builds its report tables. |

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

## Benchmarks

One desktop: 24 cores, 64 GB of RAM, one NVMe drive. Limit 24, `numCandidates` 360 (raised to the 1,000-row
rescore floor), repeat pass. Recall is against exact float32 search over the rows matching the filter.

100M real vectors (round 2, 30 Nov): DataComp CLIP ViT-L/14 image vectors (768-d), queried with CLIP text vectors from captions
that were never ingested. 101.5M rows in 100 daily segments, 94 GB on disk, so the index does not fit in the page
cache. Filter fields come from the data: the image's domain as the source, caption words as tags.

| Filter | Selectivity | Rows scored | Recall@24 | p50 | p99 |
|---|---|---|---|---|---|
| tenant only (all 100 days) | 100% | 2.48M | 0.724 | 27.0 ms | 43.0 ms |
| + busiest source | 2.9% | 2.99M | 0.934 | 47.6 ms | 70.9 ms |
| + mid source | 0.50% | 512k | 0.929 | 22.1 ms | 43.6 ms |
| + 2 tags (AND) | 0.010% | 10k | 0.923 | 16.7 ms | 40.0 ms |
| + tag OR + NOT | 1.3% | 1.28M | 0.934 | 30.8 ms | 51.7 ms |
| + last 20% of time | 20% | 629k | 0.814 | 15.0 ms | 30.1 ms |
| + mid source + 5% of time | 0.025% | 25k | 0.955 | 5.0 ms | 12.3 ms |

Mixing all seven filters: 33 QPS with 1 client, 52 QPS with 16 (p99 0.69 s). Disk 924 B/vector. Compacting
506 sealed segments into 100 took 76 min with a 5.4 GB peak; queries during it had a p99 of 313 ms.

* Selective filters hold 0.92–0.96; the int8 rescore copy caps them at about 0.95.
* Broad filters lose recall on IVF segments with text queries, because the centroids are trained on image
  vectors. Adaptive probing (`probeDistanceRatio` 0.1) recovers most of it: 0.886 unfiltered at 100M, for 11 ms
  more p50, and image→image queries (0.896) cost the same. It's off by default because it costs latency.
  The trade-off for each option is in the guide's [Tune it](docs/GUIDE.md#9-tune-it) section.

Writes: one writer inserts 149k vectors/s (768-d, two 10M-row daily buckets). Next to MongoDB 8.0, a
document is searchable 2–5 ms (p50) after MongoDB commits it, with a p99 of 5–62 ms at 1,000–10,000 writes/s,
including on a 91M-row index.

1.0B, measured on 0.2.0-alpha.1 only: 1,011M DataComp vectors take 930 GB (14× the RAM). Ingest ran at 74k
vectors/s and bulk compaction took 14.6 h. Queries were disk-bound: 287 ms unfiltered p50, 6.2 QPS with 16
clients. It has not been rerun since the fixes.

Details, the 20M and 1B runs, BigANN DEEP and Text-to-Image, and the open questions:
[docs/benchmarks/real-data.md](https://github.com/JohnsonCSKoo/madelene/blob/main/docs/benchmarks/real-data.md).
The synthetic benchmark (0.95–0.99 recall@24, 4.7–21 ms p50 at 100M on 0.2.0-alpha.1) is in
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

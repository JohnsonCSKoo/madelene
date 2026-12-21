# Changelog

What changed in each version, why, and what was measured. Benchmarks are on
synthetic CLIP-like data on one 24-core desktop with 64 GB RAM and NVMe unless noted (the three latest entries use
real embeddings). Reports are in `bench-results/` and [docs/benchmarks/](docs/benchmarks/README.md).

## Unreleased (towards 0.4.0-beta)

`0.3.0-beta.1` is still the released version. `main` has two planner options and a benchmark-tool fix on top of
it, plus a fourth round of real-data runs (100M in 10 vs 100 segments, filtered probing, and a 1B rebuild).
This work is not released and is not fully benchmarked yet.

Before you upgrade:

* **Default probe floor changed (`probeSegmentRows`, default 10,000,000).** Indexes created with `0.3.0-beta.1`
  have no `probeSegmentRows` key in `index.json`, so they pick up the new default when opened — no rebuild needed.
  Indexes with IVF segments smaller than 10M rows now probe more lists on broad queries (higher recall, more rows
  scored). Set `"probeSegmentRows": 0` in `index.json` (while the index is closed) to keep the `0.3.0-beta.1`
  floor. Segments of 10M rows or more are unchanged by construction, though that check has not been run on real
  data yet.
* **`filteredProbeBoost` defaults to 1 (off).** It does not change existing behavior unless you raise it.

Changes:

* **Segment-size-independent probe floor (`probeSegmentRows`, default 10,000,000; 0 = old floor).** The IVF list
  floor is now `probeFraction × IVF lists ÷ √(effective segments)`, where effective segments is `IVF rows ÷
  probeSegmentRows`, clamped to `[1, IVF segments]`. Previously it was `probeFraction × mean lists per segment ×
  √segments`, which covered a share of the rows that fell as `1/√segments`.
* **Selectivity-scaled filtered probing (`filteredProbeBoost`, default 1).** When a filter matches a fraction `s`
  of the rows in the searched IVF segments, the list floor (after `probeDistanceRatio`) is multiplied by
  `min(1 / s, filteredProbeBoost)`. Intended for cross-modal queries (text→image) on segments large enough that
  filtered queries go through IVF.
* **Benchmark `--reuse` / `--resume-compaction` guard.** Both `RealDataBench` and `StreamingBench` now throw with
  the reason when an existing index cannot be reused, instead of falling through to the fresh-build path and
  dropping it.

What was measured (raw reports in `bench-results/real-data/0.4.0-dev/`; see
[docs/benchmarks/real-data.md](docs/benchmarks/real-data.md#round-4-unreleased-towards-040-beta)):

* **100M, 10 × 10M-row segments vs 100 × 1M-row segments** (old probe floor, `scanQueryBits` 6, boost 1,
  `probeDistanceRatio` 0, text→image repeat pass): tenant only 0.900 / 17.8 ms vs 0.733 / 28.4 ms; last 20 % of
  time 0.943 / 19.9 ms vs 0.824 / 15.0 ms; mixed-filter load 48.3 / 128.2 vs 26.8 / 76.5 QPS at 1 / 16 clients.
  Compaction took 38.9 vs 33.7 min, peak private memory 8.5 vs 5.3 GB, GC pause 7.9 vs 21.4 s, stalls 1 vs 9.
* **`filteredProbeBoost` on 100M in 10 × 10M-row segments** (old floor, sweep 1 / 2 / 4 / 8): text→image busiest
  source rose 0.890 → 0.923 → 0.947 → 0.956 (p50 11.4 → 20.3 ms; exact int8 ceiling 0.972), OR + NOT rose
  0.875 → 0.916 → 0.942 → 0.953 (p50 15.0 → 23.1 ms; exact 0.986). Image→image gained almost nothing (busiest
  0.951 → 0.953, OR + NOT 0.958 → 0.963). Boost 4 stacks with `probeDistanceRatio` 0.1 (busiest 0.961,
  OR + NOT 0.958, tenant only 0.952 on the 300-query subset).
* **`probeSegmentRows` recall check on 100M in 100 × 1M-row segments** (daytime, below-normal priority; recall
  only, latency not comparable): tenant only (1,000 queries) 0.733 → 0.854 (2.47M → 5.34M rows scored), last 20 %
  (100 queries) 0.824 → 0.914 (629k → 1.85M rows scored). Setting 0 reproduced `0.3.0-beta.1` on the sweep
  subsets.
* **1.0B rebuild** (old floor, boost 1, `probeDistanceRatio` 0): 1,011M rows, 931.6 GB (921 B/vector). Ingest
  8.1 h (5.8 h waiting on download; insert-only 148k rows/s; 49 inserts > 1 s, max 7.3 s). Compaction 349.5 min
  (4,144 → 100 segments, peak private 12.2 GB, GC pause 78.8 s). Short cold text pass matched round 3's
  `probeDistanceRatio` 0 recall (tenant only 0.793, busiest 0.824, OR + NOT 0.787, last 20 % 0.876).

Still to measure before 0.4.0:

* 1B query passes (text and image) with mixed-filter load.
* Check on real data that 10M-row segments are unchanged by `probeSegmentRows` (10M vs 0).
* Latency and throughput of `probeSegmentRows` on 1M-row segments on an idle machine.
* `probeSegmentRows` and `filteredProbeBoost` used together (covered by unit tests only).

## 0.3.0-beta.1: residual int8, faster merges and 1B vectors

The first beta. The real-data benchmarks ran again, up to 1.0B DataComp vectors, now with image→image queries next to
text→image. A crash and fault test of the write path was added. This version fixes what they found: low recall for text queries on IVF segments, int8 rescoring as the recall ceiling for image queries,
builds that differed between runs, a disk-full on a sealer thread that ended the process, and a flat-scan rule
that made filtered queries take 30 s at 1B.

Before you upgrade:

* **Segment format 3: rebuild existing indexes.** Segments now store residual int8 vectors and a codebook
  reference, and this version refuses to open older segment formats ("Rebuild the index."). An index built
  with 0.2.0-alpha.2 or earlier has to be rebuilt. `CreateIndex` and `MongoIndexSync` throw for such an index until
  you call `DropIndex`; see [Upgrade from 0.2](docs/GUIDE.md#upgrade-from-02).
* **Stored options don't follow new defaults.** An index writes every option into its `index.json` when it is
  created and uses those values when it is opened. An index created with a build where `flatScanFraction` was
  0.05 or `probeDistanceRatio` was 0.1 keeps them until you change them.

Changes:

* **Residual int8 rescoring (format 3).** Each row's int8 vector is now its residual from the nearest centroid
  of a fixed, index-wide codebook (128 trained entries, one-byte reference per row in `refs.u8`). The residual
  is smaller than the vector, so the same 256 levels are finer: offline on 2M DataComp images, exact search over
  the encoding goes from 0.908 to ~0.94 recall@24 by id (0.978 → 0.995 tie-aware), for +1 B per row. The
  codebook is trained once, from the first seal with at least 4,096 rows, and never changes, so compaction copies
  int8 vectors instead of re-encoding them. Rows whose residual isn't smaller than the vector are stored as plain
  int8, so no row is encoded worse than before.
* **Adaptive probing** (`probeDistanceRatio`, `maxProbeFraction`): a query also probes every list whose centroid
  is within (1 + ratio) × the nearest centroid's distance, capped by `maxProbeFraction`. It helps queries that
  are about equally far from many centroids, which is what text queries against image vectors look like. Off by
  default: at 100M, 0.1 raised unfiltered text→image recall@24 from 0.733 to 0.886, but at 1B (index larger than
  RAM) it took tenant-only p50 from 0.43 s to about 1.2 s. Image→image queries don't gain from it. Set 0.1 to
  favour cross-modal recall; [GUIDE](docs/GUIDE.md#recall-vs-latency-and-throughput) has the trade-off.
* **`flatScanFraction` default 0.05 → 0 (off).** At 1B (10M-row segments, 932 GB on 64 GB of RAM) the 0.05 rule
  sent a 2.95 % filter flat through every segment: 29.8M scattered rows, reading nearly every page of the codes,
  29.9 s per query. With it off the same query probes IVF lists: 0.6 s, recall 0.974 → 0.933. Segments up to 2M
  rows were never affected. Set it again if your segments are larger than that and the codes fit in RAM: without it,
  selective filters lose recall there.
* **`sealThreads` and `maxPendingSeals` default 2 → 3.** At 100M, 1–5 inserts of 1 s or more per run (5 runs),
  against 2–5 at 2/2. Stalls are not bounded: the 1B ingest had 34, the slowest 13.8 s.
* **Integer query scan** (`scanQueryBits`, default 6): the rotated query is quantized to 6 bit-planes and codes
  are scored with AND + popcount (AVX2) instead of a float lookup table. At 100M it matches the float table's
  recall (text 0.887 vs 0.886, image 0.896 vs 0.896) with 16-client throughput 61.2 → 70.9 QPS for text and
  69.6 → 80.6 for image. 0 keeps the float table.
* **2-bit codes** (`codeBits`, default 1): 2 adds a level plane for +96 B per vector. At 20M, text recall
  +0.005–0.016, image unchanged, text scan ~1.8× slower. Segments built before read as 1.
* **Scan pool without heaps.** The 1-bit stage kept a full top-k heap per thread and merged them under a lock,
  about half the scan time at 100M. It now appends to per-thread buffers, trims with quickselect and selects
  once at the end, with ties broken by plan order, so the pool no longer depends on thread timing. Filtered scans
  walk the mask's set bits a word at a time. On 2M images: 1-bit scan 2.0 → 1.1 ms, p50 3.8 → 2.2 ms.
* **Planner skips empty work.** Filtered queries that scan IVF segments flat no longer compute the query's dot
  with every centroid (~200k at 100M, 12–15 ms of plan time) or queue lists the filter leaves empty; exact
  search skips centroid dots too. Results are unchanged.
* **Faster kernels.** `Dot4` / `MatVec4` share each load of a centroid or matrix row across four vectors (~2× per
  dot product in k-means assignment, same labels); `DotInt8` has an AVX2 path (~7× the scalar loop).
  Rescoring visits candidates in storage order.
* **Rescore prefetch off by default** (`rescorePrefetchMinCandidates` 0): at 100M it was slower both cold (60 vs
  36 ms) and warm (3.0 vs 0.9 ms).
* **Compaction rows reference their source segment** instead of holding a 768-byte int8 copy each: ~0.8 GB less
  heap per million merged rows.
* **Deterministic compaction.** Merges read buckets in key order and segments in id order, so the same writes
  compact to byte-identical segments however the parallel sealers ordered them (before, every segment file of
  a 4M-row index built twice differed).
* **Crash and fault testing.** `MADELENE_FAULT=point:n:crash|diskfull` crashes the process or throws a disk-full
  error at a chosen write-path point; `tools/Madelene.CrashTest` kills a syncing child process at random and
  checks the index after every restart. Fixed from it:
  * A disk-full while saving tombstones or the manifest on a sealer thread ended the host process. It's now
    reported to a writer like a failed build, and checkpoints waiting on that seal stay pending.
  * Open failed, and a host would rebuild the index, when another process (most likely an antivirus scan) held
    a leftover file the cleanup wanted to delete. Cleanup is now best effort and retries on the next open.
  * Documented: a document deleted and re-inserted during the initial sync's collection scan can come back
    twice; the delete replayed from the scan's start removes both, and search de-duplicates ids meanwhile.
* **`compactionGc`**: `compacting` (default, unchanged) or `background` for a non-blocking gen-2 collection after
  a compaction.
* Tools: `Madelene.Bench real` gains a second query set in the same pass (`--extra-query-dir`), tie-aware recall,
  GC memory columns, `--seal-threads`, `--max-pending-seals`, `--compaction-gc`, `--code-bits` and `--priority`.
* 137 tests (58 in alpha.2), including same writes → same segments and open with a held leftover file.

Measured against 0.2.0-alpha.2 on the same machine and data (100M: DataComp, text queries, defaults unless noted;
1B: the baseline is 0.2.0-alpha.1, the last 1B run before this one):

| | 0.2.0-alpha.2 | Now |
|---|---|---|
| Recall@24 unfiltered, 100M text→image | 0.724 | 0.733 (0.886 with `probeDistanceRatio` 0.1) |
| Recall@24 unfiltered, 100M image→image | not measured | 0.895 |
| Recall@24, the five selective filters, 100M text→image | 0.923–0.955 | 0.949–0.979 |
| QPS at 16 clients, 100M text→image | 52.3 | 66.1 (70.9 with the integer scan and `probeDistanceRatio` 0.1) |
| Compaction time, two 10M-row buckets | 18.5 min | 7.0–7.1 min |
| Slowest query during that compaction | 1.5 s | 0.13–0.18 s |
| Compaction time, 100M | 75.9 min | 29–34 min |
| Disk per vector, 100M | 924 B | 925 B |
| 1B compaction (alpha.1 baseline) | 14.6 h | 5.7 h |
| 1B recall@24 / p50, tenant only, text→image (alpha.1 baseline; now from the option sweep) | 0.666 / 287 ms | 0.802 / 430 ms |
| 1B recall@24 / p50, tenant only, image→image (same sweep) | not measured | 0.861 / 446 ms |
| 1B QPS at 16 clients, text→image (alpha.1 baseline) | 6.2 | 0.87 with `probeDistanceRatio` 0.1; not measured at the default |

## 0.2.0-alpha.2: fixes from the real-data benchmarks

The first benchmarks on real embeddings (DataComp CLIP vectors from 12.8M to 1.0B, BigANN DEEP and Text-to-Image
at 100M) and a MongoDB write → searchable study found compaction stalling everything else in the process,
seals stalling the writer, low recall for text queries on IVF segments, and three sync bugs. Report:
[docs/benchmarks/real-data.md](docs/benchmarks/real-data.md); raw results in `bench-results/real-data/`.

* **Compaction on its own threads.** Merges ran their parallel loops on the shared .NET thread pool, so searches
  and the sync's async I/O queued behind them: query p99 8.7 s with 1M-row merges and 60 s with 10M-row merges,
  sync stalls up to 80 s. Builds now run on a dedicated below-normal-priority scheduler (`compactionThreads`,
  default all cores, which merges as fast as the shared pool did). Idle compaction threads no longer keep the last
  merge's rows alive (~11 GB at 10M rows).
* **Background seals.** A full buffer is frozen (still searched exactly) and built by sealer threads while the
  writer continues; deletes that hit it are carried over. `sealThreads` (default 2) builds buffers in parallel,
  `maxPendingSeals` (default 2) bounds the queue. A failed build is reported once and retried.
* **Write buffer in append-only chunks.** Searches scan a snapshot without holding the lock, so writes never wait
  for a scan.
* **`FlushInBackground(checkpoint, onDurable)`.** Seals and returns; the checkpoint is stored once every seal
  queued before it is published. `Flush` now waits for pending seals.
* **`UpsertMany` and new `DeleteMany`** look ids up across segments in parallel per batch: 105k rows/s against
  7.2k for single upserts across 100 segments.
* **`flatScanFraction`** (default 0.05): scan a segment's matching rows whole when the filter matches at most
  this fraction of it, instead of probing IVF lists that hold few of its rows. Recall on 10M-row segments for a
  2.9 % filter 0.837 → 0.951.
* **`probeFraction` default 0.03 → 0.1.** Unfiltered recall@24 for text queries at 100M 0.554 → 0.724 at the same
  latency; 0.3 reaches 0.847.
* **The post-compaction GC** runs once per `Compact()` call, not once per merged bucket.
* **MongoDB sync.** Each change-stream batch is applied as runs of `UpsertMany` / `DeleteMany`; periodic
  checkpoints use `FlushInBackground`, so the stream keeps applying while the seal builds (`OnCheckpoint` now
  fires when the checkpoint is stored). Fixed: oplog rollover (error 136) stopped the sync instead of resyncing;
  a timestamp checkpoint resumed at its time instead of after it, which replayed a collection drop in a loop;
  `GetStatistics` threw when a segment was deleted while it read sizes. New `OnChangeApplied` hook.
* Tools: `Madelene.Bench real` (sharded real datasets, ground truth while streaming, queries during compaction,
  option sweeps, mutations, GC pause and thread-pool recording), `tools/datasets/` (shard fetcher, report
  scripts) and `tools/Madelene.SyncLatency` (write → searchable latency, 20+ scenarios).
* 13 new tests (58 in total): background seals keep every row searchable and durable, deletes and upserts that
  hit a pending seal are carried over, background checkpoints wait for every earlier seal (four concurrent
  sealers) and never pass a failed one, `UpsertMany` / `DeleteMany` against one-by-one calls, `flatScanFraction`
  routing, idle scheduler threads release their last work, and the sync's rollover resync, timestamp resume and
  start right after a drop.

Measured against 0.2.0-alpha.1 on the same machine and data:

| | 0.2.0-alpha.1 | Now |
|---|---|---|
| Query p99 / max during compaction, 10M-row buckets | 60 s / 66 s | 108 ms / 1.5 s |
| MongoDB sync, commit → visible max during a compaction | 80 s | 0.5 s |
| Sync p99 at 10k writes/s, with searches | 1,832 ms | 62 ms |
| Insert rate, one writer (768-d) | 80–82k rows/s | 149k rows/s |
| Inserts over 1 s, 20M rows | 81 | 2 |
| Recall@24 unfiltered / last 20 % of time, 100M text queries | 0.554 / 0.652 | 0.724 / 0.814 |
| Recall@24 busiest source / OR + NOT, 10M-row segments | 0.837 / 0.807 | 0.951 / 0.934 |
| Compaction time, 100M | 70.3 min | 75.9 min |
| QPS at 16 clients, 100M | 54.2 | 52.3 |

Open: with parallel seals the GC kept up to 31 GB committed during a 10M-row merge in two of three runs (19–21 GB
before), and the forced GC at the end of `Compact()` pauses every thread for 1.5–2.2 s after a 10M-row merge.

## 0.2.0: query cost that doesn't grow with segments, and memory that goes back after compaction

Fixes for the costs found by the 100M benchmark and the SPTAG/SPFresh comparison.

* **One probe budget across segments.** The IVF planner gave every segment the whole query's budget, so a broad
  query read ~9 % of every segment and its cost grew linearly with the segment count. Lists are now ranked by
  centroid similarity across all searched segments (a heap merge of each segment's best-first order) and taken
  until they hold `probeCandidateFactor` × pool matching rows, counted exactly from the filter bitset, with a floor
  of `probeFraction` × mean lists per segment × √segments. For a single segment this is the old plan, with exact
  match counts in place of a selectivity estimate.
* **Parallel filter and planning.** Filter evaluation and centroid scoring run per segment in parallel instead of
  one segment after another.
* **Rescore pool for large limits.** The pool was capped at 10,000 (MongoDB's `numCandidates` limit) whatever the
  `limit`; it's now capped at `max(10,000, rescorePoolPerLimit × limit)` (new option, default 64).
* **Leaner merges.** Compaction carries rows as int8 (≈ 1 KB per row with id and terms) instead of decoded floats
  (≈ 3 KB of floats, plus id and terms), and the segment builder decodes each row into per-thread buffers;
  only the k-means sample is materialized.
* **Memory returned after compaction.** After each merge, a blocking, compacting, aggressive GC decommits what
  the merge used (`releaseMemoryAfterCompaction`, new option, default on).
* Benchmark: logs process memory (private bytes, GC committed, GC heap) after compaction and after the queries.
* Docs: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) (replaces `docs/DESIGN.md`), [docs/GUIDE.md](docs/GUIDE.md),
  this changelog, [docs/benchmarks/](docs/benchmarks/README.md). The README's example passed `DateTime.Ticks` as
  the time; it now uses `FieldValue.ToUnixMs`.
* 4 new tests (45 in total): the shared budget scans < 25 % of rows across 8 IVF segments at recall ≥ 0.90, a
  selective filter keeps recall under the shared budget, the pool cap follows the limit, and int8 merges keep exact
  results.

Measured on the same 100M index (100 daily segments, 95 GB, larger than RAM), same queries and ground truth
([details](docs/ARCHITECTURE.md#100m-vectors-01-against-02)):

| | 0.1 | 0.2 |
|---|---|---|
| p50, repeat pass, seven filters (limit 24) | 13.8–120.1 ms | 4.7–21.3 ms |
| Recall@24 | 0.951–0.993 | identical |
| Rows scored, broad filters | 2.1M–10.3M | 118k–568k |
| Recall@360, tenant only | 0.854 | 0.957 |
| Throughput, 1 / 4 / 16 clients | 13.5 / 24.9 / 27.8 QPS | 53.9 / 96.5 / 111.6 QPS |
| p99 at 16 clients | 1,212 ms | 271 ms |
| Private memory right after compacting 10M rows | 8.72 GB | 0.95 GB |

Not changed: the segment format (0.1 indexes open as they are), disk per vector (952 B), recall at limit 24.


## 0.1.1: open-source preparation

* Apache-2.0 `LICENSE` (full text) and a `NOTICE` file.
* Benchmark reports no longer record local file paths (`--dir`, `--vectors`, `--query-vectors` are left out of
  the JSON), and their logs use UTC times.

No engine change; the 41 tests passed unchanged.

## Experiments (separate branches, not merged)

All four were measured against Madelene 0.1, before the 0.2 changes.

Each experiment used the same harness, data, filters and ground truth as the engine's own benchmarks, behind the
same `$vectorSearch` contract (`IVectorSearchBackend`). The reports are included in
[docs/benchmarks/](docs/benchmarks/README.md); the backend code is not part of this package.

* **Milvus 3.0** ([report](docs/benchmarks/comparison-milvus.md)), 10M rows: every index type needed
  0.26–1.24 KB of RAM per vector (3B vectors: 0.8–3.7 TB against a 128 GB budget). At the same recall, Milvus was
  2–25× slower per query and reached 16–35 QPS against Madelene's 432, with ~7× the disk. 100M was not run: it
  doesn't fit the memory the machine could give it.
* **Qdrant 1.20** ([report](docs/benchmarks/comparison-qdrant.md)), 10M and 100M rows: int8 quantization reached
  the recall target but pinned 17–150× Madelene's RAM per vector; filtered recall needed ACORN. At 100M, the only
  layout near the RAM budget (1-bit codes, nothing pinned) missed recall@24 ≥ 0.95 on five of seven filters and
  was 7–55× slower.
* **SPTAG/SPANN and SPFresh** ([report](docs/benchmarks/comparison-sptag-spfresh.md)), 10M rows, static and
  four simulated days of churn, every engine under the same 24 GB container limit: SPANN has no filters, so
  filtering was written around it; recall plateaued at ~0.95 on broad filters (Madelene 0.977–0.999). SPFresh
  stayed fresh under churn without rebuilds but wrote 16–40× slower and its posting file kept growing; static
  SPANN was stale until a near-full nightly rebuild. Both need ≥ 56 B/vector of pinned RAM at 3B. This run also
  found that Madelene kept ~11 GB of memory committed after daily compactions (fixed in 0.2).
* **Non-exact filters and full-text** ([report](docs/benchmarks/fuzzy-and-text.md)), 10M rows: prefix and general
  `$regex` over the term dictionary, a `$fuzzy` operator, BM25 full-text search (`$search`) with collection-wide
  statistics, and hybrid rank fusion. BM25 scores matched MongoDB Atlas Search to 3 decimals; the text index
  added 26 B/vector on disk.

## 0.1.0: prototype

The first version of the engine and its MongoDB integration.

* Time-bucketed immutable segments on SSD, memory mapped: 1-bit RaBitQ-style codes for scanning, int8 vectors
  for rescoring, posting lists per filter value, a time column, an IVF layer (spherical k-means, 2·√n lists) on
  large segments. An in-memory write buffer searched exactly; tombstones; compaction; retention by time.
* MongoDB `$vectorSearch` surface: the filter subset with multikey and type-bracket semantics, `exact`, score
  normalization; a property test against a reference evaluator.
* `Madelene.Mongo`: backfill, change-stream sync with resume-token checkpoints and auto-resync, pipeline rewrite.
* Durability without a WAL (the change stream is the log), fsync + atomic renames, corruption detection at open.
* Benchmarks: 1M rows in one segment, 1–12 ms p50 at recall@24 0.984–0.995. 100M rows in 100 daily segments
  (95 GB, larger than RAM), 13–117 ms p50 at recall@24 0.95–0.99, 952 B/vector on disk, 0.7 GB managed heap.
  The 100M run showed the planner's per-segment probe budget and serial centroid ranking as the main costs.

# Real data: 12.8M to 1.0B vectors, and MongoDB sync latency

Madelene on public embedding datasets instead of the synthetic CLIP-like data, plus a study of how long a
MongoDB write takes to become searchable. Four rounds: a baseline on 0.2.0-alpha.1 (27–29 Nov 2026), the fixes for
what it found, released as 0.2.0-alpha.2 and checked at 20M and 100M (29–30 Nov), the work released as
0.3.0-beta.1, measured at 20M, 100M and 1.0B (2–7 Dec), and round 4 (7–8 Dec), unreleased work towards
0.4.0-beta: 100M in 10 × 10M vs 100 × 1M segments, `filteredProbeBoost`, the `probeSegmentRows` recall check,
and a 1.0B rebuild. Everything ran on one desktop: Intel Core Ultra 9 285 (24 cores, AVX2), 64 GB of RAM, one
2 TB NVMe drive, Windows 11, .NET 10.

Raw reports are in [`bench-results/real-data/`](../../bench-results/real-data/). The harness is
`tools/Madelene.Bench` (`real` mode, `RealDataBench.cs`), the shard fetcher and report scripts are in
`tools/datasets/`, and the sync study is `tools/Madelene.SyncLatency/`. The reports in `0.3.0-beta.1/` and
`0.4.0-dev/` come from development builds; where a build's options differ from the released defaults, the text
says so.

## Data and queries

| Data | Vectors | Dim | Queries |
|---|---:|---:|---|
| DataComp `small` pool, CLIP ViT-L/14 image features | 12.8M | 768 | 1,000 CLIP text (caption) vectors |
| DataComp `large` pool, same features | 20.5M, 101.5M, 1,011M | 768 | the same 1,000 caption vectors, and CLIP image vectors (1,000 at 100M, 300 at 1.0B) |
| BigANN DEEP | 100M | 96 | official queries |
| BigANN Text-to-Image | 100M | 200 (dotProduct) | official text queries |

The two kinds of query behave differently, so they are reported separately:

* Text→image (a caption searching images) is the hard case: the nearest images to a caption are not where the
  image vectors cluster (the "modality gap").
* Image→image (an image searching for similar images) is the easier one: the query sits close to one cluster.

Both query sets come from a shard that is never ingested.

Filter fields come from the data where it has them. `sourceId` is the image URL's domain hashed into 200 values,
`tags` are caption words from a 500-word vocabulary (up to 18 per row), `timestamp` spreads rows evenly over the
run's days. The seven filters are the synthetic benchmark's, picked by frequency rank, so their selectivities are
whatever the data gives:

| Filter | Rows matched (DataComp) |
|---|---:|
| tenant only | 100 % |
| + busiest source | 2.9 % |
| + mid source | 0.50 % |
| + 2 tags (AND) | 0.010 % |
| + tag OR + NOT | 1.3 % |
| + last 20 % of time | 20 % |
| + mid source + 5 % of time | 0.025 % |

Recall is against exact float32 search over the rows that match the filter, computed while each shard streams
in (no cap on matching rows). Limit 24, `numCandidates` 360, repeat pass, after compaction, unless noted.

## 100M

DataComp `large`, 101.5M vectors in 100 daily buckets (1M-row IVF segments after compaction), 94 GB on disk,
larger than the page cache. `probeDistanceRatio` 0, the default:

| Filter | Text→image recall@24 | p50 | p99 | Image→image recall@24 | p50 | p99 |
|---|---:|---:|---:|---:|---:|---:|
| tenant only | 0.733 | 26.0 ms | 33 ms | 0.895 | 27.2 ms | 63 ms |
| + busiest source | 0.952 | 44.8 ms | 86 ms | 0.952 | 49.2 ms | 111 ms |
| + mid source | 0.949 | 16.7 ms | 32 ms | 0.972 | 18.0 ms | 55 ms |
| + 2 tags (AND) | 0.949 | 3.4 ms | 19 ms | 0.962 | 6.6 ms | 46 ms |
| + tag OR + NOT | 0.956 | 27.0 ms | 44 ms | 0.964 | 27.6 ms | 64 ms |
| + last 20 % of time | 0.824 | 11.3 ms | 22 ms | 0.929 | 11.2 ms | 50 ms |
| + mid source + 5 % of time | 0.979 | 4.0 ms | 6 ms | 0.992 | 4.5 ms | 7 ms |

These runs scored codes with the float lookup table. The integer scan (`scanQueryBits` 6) became the default
afterwards; it has the same recall and was measured with `probeDistanceRatio` 0.1:

| QPS, mixed filters, 1 / 4 / 16 clients | Text→image | Image→image |
|---|---:|---:|
| `probeDistanceRatio` 0, float table | 42.5 / 65.0 / 66.1 | 25.2 / 52.8 / 67.7 |
| `probeDistanceRatio` 0.1, float table | 30.4 / 58.2 / 61.2 | 37.4 / 61.9 / 69.6 |
| `probeDistanceRatio` 0.1, integer scan | 38.7 / 66.7 / 70.9 | 44.6 / 75.1 / 80.6 |

The combination that ships, `probeDistanceRatio` 0 with the integer scan, has not been measured on its own.

| | 0.2.0-alpha.2 | 0.3.0-beta.1 |
|---|---:|---:|
| Text→image recall, tenant only / last 20 % of time | 0.724 / 0.814 | 0.733 / 0.824 |
| Text→image recall, the five selective filters | 0.923–0.955 | 0.949–0.979 |
| Disk per vector | 924 B | 925 B |
| Compaction, 506 sealed segments into 100 | 75.9 min | 29–34 min |
| Peak private memory during compaction | 5.4 GB | 5–9 GB |
| Managed heap after compaction | 0.69 GB | 0.73 GB |

Measured on 0.2.0-alpha.2 and not repeated at 100M: query p99 / max during compaction 313 / 401 ms (8.7 / 9.7 s on
0.2.0-alpha.1), `Upsert` 7.2k rows/s and `UpsertMany` 105k rows/s across 100 segments, deletes 46.6k rows/s, and
retention of 10 days (10.1M rows) in 0.43 s.

What sets these numbers:

* Selective filters hold 0.95–0.99 for both kinds of query. Residual int8 vectors raised the ceiling: `exact: true`,
  which scores every matching row with int8, reaches 0.968–0.991 for text queries (0.946–0.958 before).
* Broad filters lose recall with text queries. The IVF centroids are trained on image vectors, so the lists
  nearest a caption miss some of its neighbours. `probeDistanceRatio` 0.1 probes more lists for exactly those
  queries: 0.886 unfiltered (36.7 ms p50) and 0.940 on the last 20 % of time.
* Image queries don't gain from it (0.896 against 0.895), and barely pay for it.
* Busiest source and OR + NOT are the slowest because the filter, not the vector, picks the rows: 1.3–3.0M codes
  scored per query. They set the 16-client throughput.

## Writes and compaction, 20M

DataComp `large`, 20.5M vectors in two daily buckets of 10M rows (the 1.0B bucket size), bulk compaction. The last
column is two runs with the released sealing defaults (`sealThreads` 3, `maxPendingSeals` 3):

| | 0.2.0-alpha.1 | 0.2.0-alpha.2 | 0.3.0-beta.1 |
|---|---:|---:|---:|
| Insert rate (time inside `Insert`) | 80–82k rows/s | 149k rows/s | 156–185k rows/s |
| Inserts over 1 s / max | 81 / 4.4 s | 2 / 2.3 s | 0 / 0.9 s |
| Compaction | 17.5–18.8 min | 18.5 min | 7.0–7.1 min |
| Query p99 / max during compaction (tenant only) | 60 s / 66 s | 108 ms / 1.5 s | 92–103 / 134–178 ms |
| Peak private memory during compaction | 15.5–17.1 GB | 19.2–30.7 GB | 15.4–18.9 GB |

Most of that peak is the benchmark's own garbage from the ingest phase: with a collection before compaction, the
100M peak fell from 14–21 GB to 5–9 GB, and the heap of a 10M-row merge is about 3.5 GB.

These runs had `flatScanFraction` 0.05, the old default, and scored 0.964 (busiest source) and 0.957 (OR + NOT) for
text queries. It is off now, because of what it did at 1.0B (below). An index with segments over 2M rows that fits
in RAM should turn it back on.

## MongoDB sync: write to searchable

A writer inserts 768-d documents into MongoDB 8.0 (single-node replica set unless noted) at a fixed rate;
the harness polls Madelene for each one. The sync code has not changed since 0.2.0-alpha.2. Commit → visible, ms:

| Scenario | 0.2.0-alpha.1 p50 / p99 / max | 0.2.0-alpha.2 p50 / p99 / max |
|---|---:|---:|
| 1k writes/s | 6.3 / 85 / 1,344 | 2.1 / 4.9 / 38 |
| 10k writes/s, ~10 searches/s | 206 / 1,832 / 2,079 | 4.7 / 62 / 221 |
| 10k writes/s, no searches | 5.2 / 271 / 348 | 4.5 / 34 / 267 |
| 1k writes/s during a compaction | 5.4 / 73,415 / 80,153 | 4.0 / 13.4 / 509 |
| 1k writes/s, 91–100M rows in the index | 2.8 / 20 / 330 | 2.9 / 5.8 / 37 |
| 10k writes/s, 91M rows in the index (280 segments) | not run | 5.4 / 50 / 335 |

With `w: "majority"`, a document is searchable 0.2–0.4 ms (p50) after the client's write returns. Durability
(when a crash no longer needs an oplog replay) follows the checkpoint interval: p50 2.6 s, p99 30 s at
10k writes/s. An initial sync reads 40k documents/s (about 7 hours for 1B before compaction). Oplog
rollover now triggers an automatic resync instead of stopping the sync.

## 1.0B

DataComp `large`, 1,011M vectors in 100 daily buckets of 10M rows, run on 5–7 Dec. The index is 931.6 GB, 14× the
RAM, so most reads come from disk.

Recall@24 and latency at the defaults (`probeDistanceRatio` 0, `flatScanFraction` 0), from the option sweep on a warm
cache. Tenant only is 300 queries, the others 100:

| Filter | Text→image recall@24 | p50 | p99 | Image→image recall@24 | p50 | p99 |
|---|---:|---:|---:|---:|---:|---:|
| tenant only | 0.802 | 430 ms | 5.4 s | 0.861 | 446 ms | 5.5 s |
| + busiest source | 0.824 | 96 ms | 265 ms | 0.950 | 252 ms | 5.9 s |
| + mid source | 0.966 | 106 ms | 319 ms | 0.968 | 106 ms | 352 ms |
| + 2 tags (AND) | 0.958 | 36 ms | 208 ms | 0.966 | 37 ms | 239 ms |
| + tag OR + NOT | 0.786 | 82 ms | 366 ms | 0.943 | 111 ms | 429 ms |
| + last 20 % of time | 0.877 | 51 ms | 187 ms | 0.902 | 44 ms | 167 ms |
| + mid source + 5 % of time | 0.962 | 34 ms | 62 ms | 0.980 | 35 ms | 93 ms |

* `probeDistanceRatio` 0.1 raises text→image to 0.883 tenant only, 0.933 busiest source and 0.897 OR + NOT. It costs
  latency: tenant only p50 goes to 1.2 s and p99 to 14 s. Image→image stays at 0.861.
* Throughput with mixed filters was only measured at `probeDistanceRatio` 0.1: 0.69 / 0.85 / 0.87 QPS for text and
  1.72 / 2.25 / 2.46 for images at 1 / 4 / 16 clients. 0.2.0-alpha.1 reached 2.7 / 4.7 / 6.2 for text, at much lower
  recall (0.666 tenant only).
* `flatScanFraction` 0.05, the old default, scanned 29.8M scattered rows for the busiest source: 0.974 recall, but
  29.9 s per query. That is why it is off.

Build and maintenance:

| | 0.2.0-alpha.1 | 0.3.0-beta.1 |
|---|---:|---:|
| Index on disk / per vector | 930.6 GB / 920 B | 931.6 GB / 921 B |
| Insert rate (time inside `Insert`) | 74k rows/s | 146k rows/s |
| Inserts of 1 s or more / max | not compared | 34 / 13.8 s |
| Bulk compaction | 14.6 h | 5.7 h (4,144 segments into 100), 12.0 GB peak private memory |
| Text→image, tenant only: recall / p50 | 0.666 / 287 ms | 0.802 / 430 ms |
| Retention: drop 10 days (101.5M rows) | 0.53 s | 1.2 s |

On the 1.0B index `Upsert` runs at 1.4k rows/s and `UpsertMany` at 31k rows/s. Deleting 2.5M rows took 2.6 min
(16.5k rows/s), and rewriting their segment 3.2 min.

## Round 4 (unreleased, towards 0.4.0-beta)

Measurements from 7–8 Dec 2026. Raw reports are in
[`bench-results/real-data/0.4.0-dev/`](../../bench-results/real-data/0.4.0-dev/). All runs below used the
**old probe floor** (`probeSegmentRows` did not exist yet), `scanQueryBits` 6, `probeDistanceRatio` 0 and
`flatScanFraction` 0, unless a run below says otherwise.

### Segment size: 10 × 10M vs 100 × 1M (100M)

The same 101,534,516 DataComp rows built with `--days 10` (10 IVF segments of ~10M rows) and `--days 100`
(99 IVF segments + 1 flat segment of ~1M rows). Reports:
[`datacomp-100M-10seg-build-20261207.json`](../../bench-results/real-data/0.4.0-dev/datacomp-100M-10seg-build-20261207.json),
[`datacomp-100M-10seg-text-20261207.json`](../../bench-results/real-data/0.4.0-dev/datacomp-100M-10seg-text-20261207.json),
[`datacomp-100M-10seg-image-20261207.json`](../../bench-results/real-data/0.4.0-dev/datacomp-100M-10seg-image-20261207.json),
[`datacomp-100M-100seg-build-20261207.json`](../../bench-results/real-data/0.4.0-dev/datacomp-100M-100seg-build-20261207.json)
and
[`datacomp-100M-100seg-text-20261207.json`](../../bench-results/real-data/0.4.0-dev/datacomp-100M-100seg-text-20261207.json).

Text→image, repeat pass, limit 24 / `numCandidates` 360, `filteredProbeBoost` 1 (1,000 queries for tenant only,
100 for the others):

| Filter | 100 × 1M recall@24 | p50 | p99 | Rows scored | 10 × 10M recall@24 | p50 | p99 | Rows scored |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| tenant only | 0.733 | 28.4 ms | 78.6 ms | 2.47M | 0.900 | 17.8 ms | 40.4 ms | 4.43M |
| + busiest source (2.95 %) | 0.954 | 56.5 ms | 135.2 ms | 2.99M (flat) | 0.890 | 12.7 ms | 38.7 ms | 82k (IVF) |
| + mid source (0.50 %) | 0.948 | 28.8 ms | 80.8 ms | 512k (flat) | 0.948 | 14.4 ms | 43.4 ms | 512k (flat) |
| + 2 tags (AND) | 0.948 | 5.6 ms | 47.8 ms | 10k (flat) | 0.948 | 9.0 ms | 45.4 ms | 10k (flat) |
| + tag OR + NOT (1.26 %) | 0.958 | 30.5 ms | 70.3 ms | 1.28M (flat) | 0.875 | 16.2 ms | 54.6 ms | 56k (IVF) |
| + last 20 % of time | 0.824 | 15.0 ms | 48.6 ms | 629k | 0.943 | 19.9 ms | 42.9 ms | 1.87M |
| + mid source + 5 % of time | 0.977 | 6.5 ms | 9.7 ms | 25k (flat) | 0.979 | 21.7 ms | 47.1 ms | 25k (flat) |

Build, compaction and mixed-filter load:

| | 100 × 1M | 10 × 10M |
|---|---:|---:|
| Segments after compaction | 100 (99 IVF + 1 flat) | 10 (10 IVF) |
| Disk / per vector | 93.9 GB / 925 B | 93.5 GB / 920 B |
| Ingest (insert-only) | 19.4 min (98.6k rows/s) | 20.9 min (106.4k rows/s) |
| Inserts > 1 s / max | 9 / 6.5 s | 1 / 1.1 s |
| Compaction (write amp) | 33.7 min (506 → 100, 1.000) | 38.9 min (416 → 10, 1.000) |
| Peak private memory | 5.3 GB | 8.5 GB |
| GC pause total (> 100 ms, max) | 21.4 s (21, 205 ms) | 7.9 s (33, 452 ms) |
| After compaction: private / GC heap | 1.41 GB / 0.73 GB | 2.01 GB / 1.33 GB |
| Load QPS, text→image (1 / 4 / 16 clients) | 26.8 / — / 76.5 | 48.3 / 117.1 / 128.2 |

In the 100-segment build, one day came out just below `ivfMinRows` (1,000,000), so it stayed flat and every
tenant-only query scored all of its rows (about 40 % of the 2.47M total under the old floor). At 100 segments,
busiest source and OR + NOT stayed below `exactScanThreshold` (100,000) per segment and were scanned flat; at
10 segments, they went through IVF.

Image→image on 10 × 10M segments (repeat pass, boost 1, 300 queries tenant only, 100 others): tenant only
0.888 (15.9 ms, 4.30M rows), busiest source 0.951 (14.0 ms, 117k), mid source 0.971 (15.6 ms), 2 tags 0.963
(8.7 ms), OR + NOT 0.958 (15.7 ms, 52k), last 20 % 0.936 (17.6 ms, 1.83M), mid + 5 % 0.993 (24.7 ms). Load
56.4 / 136.3 / 165.9 QPS at 1 / 4 / 16 clients.

### `filteredProbeBoost` sweep (100M, 10 × 10M segments)

Reports:
[`datacomp-100M-10seg-text-20261207.json`](../../bench-results/real-data/0.4.0-dev/datacomp-100M-10seg-text-20261207.json),
[`datacomp-100M-10seg-text-boost4-20261207.json`](../../bench-results/real-data/0.4.0-dev/datacomp-100M-10seg-text-boost4-20261207.json),
[`datacomp-100M-10seg-text-boost4-ratio0.1-20261207.json`](../../bench-results/real-data/0.4.0-dev/datacomp-100M-10seg-text-boost4-ratio0.1-20261207.json),
[`datacomp-100M-10seg-image-20261207.json`](../../bench-results/real-data/0.4.0-dev/datacomp-100M-10seg-image-20261207.json)
and
[`datacomp-100M-10seg-image-boost4-20261207.json`](../../bench-results/real-data/0.4.0-dev/datacomp-100M-10seg-image-boost4-20261207.json).

Sweep recall@24 / p50 / rows scored (100 queries per filter; exact is 50 queries):

| `filteredProbeBoost` | Text→image busiest | Text→image OR + NOT | Image→image busiest | Image→image OR + NOT |
|---|---|---|---|---|
| 1 (default, off) | 0.890 / 11.4 ms / 82k | 0.875 / 15.0 ms / 56k | 0.951 / 10.9 ms / 117k | 0.958 / 13.5 ms / 52k |
| 2 | 0.923 / 15.4 ms / 169k | 0.916 / 14.5 ms / 102k | 0.953 / 11.1 ms / 231k | 0.960 / 17.8 ms / 102k |
| 4 (two passes) | 0.947 / 15.9–16.8 ms / 353k | 0.942 / 15.8–18.7 ms / 193k | 0.953 / 14.3–14.5 ms / 462k | 0.963 / 16.4–17.4 ms / 204k |
| 8 | 0.956 / 20.3 ms / 746k | 0.953 / 23.1 ms / 376k | 0.953 / 21.6 ms / 925k | 0.963 / 21.1 ms / 403k |
| `exact: true` (50 q) | 0.972 | 0.986 | 0.955 | 0.957 |

* Tenant only (300 q: text 0.909, image 0.888), last 20 % (100 q: text 0.943, image 0.936) and the three
  flat-scanned filters did not change across boosts.
* Recall matched identically in the reversed-order boost-4 runs (text busiest 0.890 → 0.947, OR + NOT
  0.875 → 0.942; image busiest 0.951 → 0.953, OR + NOT 0.958 → 0.963).
* Load at boost 4 (1 / 4 / 16 clients): text 45.0 / 106.4 / 131.2 QPS, image 53.0 / 129.0 / 155.1 QPS.
* Stacking `filteredProbeBoost` 4 with `probeDistanceRatio` 0.1 (text→image): tenant only (300 q) 0.952
  (37.8 ms, 16.69M rows), busiest 0.961 (37.9 ms, 1.60M rows), OR + NOT 0.958 (31.8 ms, 735k rows), last 20 %
  0.968 (25.4 ms, 6.30M rows).

### `probeSegmentRows` recall check (100M, 100 × 1M segments)

Both runs below ran during the day at below-normal priority on a busy machine, so they are **recall and row-count
checks only** (latency and throughput are not reported). Reports:
[`datacomp-100M-100seg-probefraction-sweep-20261208.json`](../../bench-results/real-data/0.4.0-dev/datacomp-100M-100seg-probefraction-sweep-20261208.json)
and
[`datacomp-100M-100seg-probesegmentrows-20261208.json`](../../bench-results/real-data/0.4.0-dev/datacomp-100M-100seg-probesegmentrows-20261208.json).

Because the old floor was `probeFraction × mean lists × √segments` and lists per segment scale as `√rows`, the
rows covered fell as `1/√segments` — about 3× fewer at 100 × 1M than at 10 × 10M. Sweeping `probeFraction` on
the old floor (300 queries tenant only, 100 last 20 %):

| `probeFraction` (old floor) | Tenant only recall@24 | Rows scored | Last 20 % recall@24 | Rows scored |
|---|---:|---:|---:|---:|
| 0.1 (0.3.0 default) | 0.740 | 2.43M | 0.824 | 629k |
| 0.2 | 0.825 | 3.76M | 0.886 | 1.22M |
| 0.316 (same share as 10 × 10M) | 0.865 | 5.34M | 0.915 | 1.86M |

On the same 300-query subset, 10 × 10M at `probeFraction` 0.1 scored 0.909 (4.42M rows) and 0.943 last 20 %
(1.87M rows), so the floor explains most of the gap; coarser per-segment 2,000-list partitions account for the
rest.

Prototype check of `probeSegmentRows` (default 10,000,000 vs 0):

| Run | Tenant only (1,000 q) | Rows (1,000 q) | Tenant only (300 q) | Last 20 % (100 q) | Rows (last 20 %) |
|---|---:|---:|---:|---:|---:|
| Old floor (`probeSegmentRows` 0) | 0.733 (7 Dec) | 2.47M | 0.740 (2.43M rows) | 0.824 | 629k |
| `probeSegmentRows` 10,000,000 | **0.854** | 5.34M | 0.865 (5.31M rows) | **0.914** | 1.85M |

Flat-scanned filters were unchanged (0.948–0.977). Not yet measured on real data: latency and throughput of
`probeSegmentRows` on 1M-row segments on an idle machine, confirmation that 10M-row segments are unchanged by
it, and `probeSegmentRows` combined with `filteredProbeBoost` (unit-tested only).

### 1.0B rebuild

Report: [`datacomp-1B-build-20261208.json`](../../bench-results/real-data/0.4.0-dev/datacomp-1B-build-20261208.json).
Built with the old probe floor, `probeDistanceRatio` 0, `filteredProbeBoost` 1, 100 daily buckets of ~10M rows:

* Index: 1,011,011,656 rows, 100 IVF segments, 931.6 GB (921.5 B/vector), open 18.4 s.
* Ingest: 485.7 min (8.1 h), of which 348.4 min (5.8 h) waited on the shard download. Insert-only rate 148k
  rows/s; 6,145 inserts > 100 ms, 49 inserts > 1 s (55 stall lines), max 7.3 s; 4,144 segments after ingest.
  Text ground truth 8,932 s, image ground truth 1,609 s.
* Compaction: 349.5 min (5.8 h), 4,144 → 100 segments, write amp 1.000, peak private memory 12.2 GB, GC pause
  total 78.8 s (322 pauses > 100 ms, max 471 ms), min free disk 336.2 GB. After compaction: private 5.65 GB,
  GC heap 2.82 GB.

Short text pass right after compaction (**cold cache**, repeat pass, 1,000 queries tenant only, 100 others;
latency is not comparable to round 3's warm sweep):

| Filter | Recall@24 | p50 (cold) | p99 (cold) | Rows scored |
|---|---:|---:|---:|---:|
| tenant only | 0.793 | 411 ms | 7.2 s | 15.03M |
| + busiest source | 0.824 | 315 ms | 667 ms | 257k |
| + mid source | 0.965 | 197 ms | 1.7 s | 5.09M |
| + 2 tags (AND) | 0.958 | 54 ms | 86 ms | 102k |
| + tag OR + NOT | 0.787 | 284 ms | 449 ms | 205k |
| + last 20 % of time | 0.876 | 195 ms | 6.0 s | 6.21M |
| + mid source + 5 % of time | 0.961 | 54 ms | 135 ms | 256k |

Recall matches round 3's `probeDistanceRatio` 0 sweep (tenant only 0.802 on 300 queries, busiest 0.824, mid
0.966, 2 tags 0.958, OR + NOT 0.786, last 20 % 0.877). The full warm text and image query passes with load were
not run.

## Open questions

* Full 1.0B query passes (text and image, with mixed-filter load at `probeDistanceRatio` 0 and boost 1 vs 4) on
  the rebuilt index have not been run.
* `probeSegmentRows` on real data: latency and throughput on 1M-row segments (idle machine), confirmation that
  10M-row segments are unchanged (10M vs 0), and running it together with `filteredProbeBoost`.
* `ivfMinRows` cliff: a segment just under 1,000,000 rows stays flat and is scanned whole on every broad query
  (observed in the round-4 100M 100-segment build).
* Long inserts. At 1.0B, 34 inserts took 1 s or more (max 13.8 s) in round 3 and 49 (max 7.3 s) in the round-4
  rebuild, while the shard download and ground-truth computation shared the machine. In
  round 3 most of them (25) had 750k rows buffered: three full buffers waiting to be sealed. At 100M the slowest was 1.1–2.2 s (6.5 s in the round-4
  100-segment build). There is no upper bound.
* Throughput at 1.0B with `probeDistanceRatio` 0 has not been measured.
* Tail latency at 1.0B. Unfiltered queries have a p99 of 5 s or more, because the IVF lists they need are often not
  in the page cache.

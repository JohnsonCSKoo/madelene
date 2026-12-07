# Real data: 12.8M to 1.0B vectors, and MongoDB sync latency

Madelene on public embedding datasets instead of the synthetic CLIP-like data, plus a study of how long a
MongoDB write takes to become searchable. Three rounds: a baseline on 0.2.0-alpha.1 (27–29 Nov 2026), the fixes for
what it found, released as 0.2.0-alpha.2 and checked at 20M and 100M (29–30 Nov), and the work released as
0.3.0-beta.1, measured at 20M, 100M and 1.0B (2–7 Dec). Everything ran on one desktop: Intel Core Ultra 9 285 (24 cores, AVX2), 64 GB of RAM, one 2 TB NVMe drive, Windows 11, .NET 10.

Raw reports are in [`bench-results/real-data/`](../../bench-results/real-data/). The harness is
`tools/Madelene.Bench` (`real` mode, `RealDataBench.cs`), the shard fetcher and report scripts are in
`tools/datasets/`, and the sync study is `tools/Madelene.SyncLatency/`. The reports in `0.3.0-beta.1/` come from
development builds of that version; where a build's options differ from the released defaults, the text says so.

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

## Open questions

* Long inserts. At 1.0B, 34 inserts took 1 s or more and the slowest 13.8 s, while the shard download and the
  ground-truth computation shared the machine. Most of them (25) had 750k rows buffered: three full buffers waiting to be
  sealed. At 100M
  the slowest was 1.1–2.2 s. There is no upper bound.
* Throughput at 1.0B with `probeDistanceRatio` 0 has not been measured.
* Tail latency at 1.0B. Unfiltered queries have a p99 of 5 s or more, because the IVF lists they need are often not
  in the page cache.

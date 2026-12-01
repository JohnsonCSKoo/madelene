# Real data: 12.8M to 1.0B vectors, and MongoDB sync latency

Madelene on public embedding datasets instead of the synthetic CLIP-like data, plus a study of how long a
MongoDB write takes to become searchable. Two rounds: a baseline on version 0.2.0-alpha.1 (27–29 Nov 2026), then
the engine fixes for what it found, checked again at 20M and 100M (29–30 Nov 2026). Everything ran on one
desktop: Intel Core Ultra 9 285 (24 cores, AVX2), 64 GB of RAM, one 2 TB NVMe drive, Windows 11, .NET 10.

Raw reports are in [`bench-results/real-data/`](../../bench-results/real-data/). The harness is
`tools/Madelene.Bench` (`real` mode, `RealDataBench.cs`), the shard fetcher and report scripts are in
`tools/datasets/`, and the sync study is `tools/Madelene.SyncLatency/`.

## Data and queries

| Data | Vectors | Dim | Queries |
|---|---:|---:|---|
| DataComp `small` pool, CLIP ViT-L/14 image features | 12.8M | 768 | 1,000 CLIP text (caption) vectors |
| DataComp `large` pool, same features | 20.5M, 101.5M, 1,011M | 768 | the same 1,000 caption vectors |
| BigANN DEEP | 100M | 96 | official queries |
| BigANN Text-to-Image | 100M | 200 (dotProduct) | official text queries |

Text queries against image vectors are the production case for CLIP-style embeddings, and the hard one: the
nearest images to a caption are not where the image vectors cluster (the "modality gap"). The queries come from a
shard that is never ingested.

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

## 100M, current query path

DataComp `large`, 101.5M vectors in 100 daily buckets (1M-row IVF segments after compaction), 94 GB on disk,
larger than the page cache. Measured on the build with fixes A–H and the seal pool, which has the same query path
as the current code:

| Filter | Rows scored | Recall@24 | p50 | p99 | Recall, baseline |
|---|---:|---:|---:|---:|---:|
| tenant only | 2.48M | 0.724 | 27.0 ms | 43.0 ms | 0.554 |
| + busiest source | 2.99M | 0.934 | 47.6 ms | 70.9 ms | 0.935 |
| + mid source | 512k | 0.929 | 22.1 ms | 43.6 ms | 0.929 |
| + 2 tags (AND) | 10k | 0.923 | 16.7 ms | 40.0 ms | 0.923 |
| + tag OR + NOT | 1.28M | 0.934 | 30.8 ms | 51.7 ms | 0.934 |
| + last 20 % of time | 629k | 0.814 | 15.0 ms | 30.1 ms | 0.652 |
| + mid source + 5 % of time | 25k | 0.955 | 5.0 ms | 12.3 ms | 0.954 |

| | Value |
|---|---:|
| QPS, mixed filters, 1 / 4 / 16 clients | 33.0 / 47.1 / 52.3 (p99 692 ms at 16) |
| Disk per vector | 924 B |
| Compaction, 506 sealed segments into 100 | 75.9 min, write amplification 1.00 |
| Peak private memory during compaction | 5.4 GB |
| Managed heap after compaction | 0.69 GB |
| Query p99 / max during compaction (tenant only, 5 queries/s) | 313 ms / 401 ms (baseline 8.7 s / 9.7 s) |
| Upsert 100k rows (half existing ids) across 100 segments | 7.2k rows/s with `Upsert`; `UpsertMany` 105k rows/s |
| Delete 25 % of one day | 46.6k rows/s |
| Retention: drop 10 days (10.1M rows) | 0.43 s |

What sets these numbers:

* **Selective filters hold 0.92–0.96.** The ceiling of about 0.95 is the int8 rescore copy on dense CLIP
  neighbourhoods: `exact: true`, which scores every matching row with int8 vectors, reaches 0.946–0.958.
* **Broad filters lose recall on IVF segments with text queries.** The centroids are trained on image vectors,
  so the lists nearest a caption miss some of its neighbours. `probeFraction` 0.1 (the new default) recovers
  part of it; 0.3 gives 0.847 unfiltered and 0.896 on the last 20 %, for 4–6 ms more p50. Same-modality queries do
  not have the problem: image queries on the 12.8M index lose 2.5 points on IVF, DEEP gets 0.932 at 0.1.
  `numCandidates` and `probeCandidateFactor` do not help; the loss is in list selection.
* **Before compaction recall is higher for broad filters** (0.915 unfiltered on 506 flat segments) and lower
  latency for selective ones; after it, broad queries are 7× faster.
* **Busiest source and OR + NOT are slowest** because the filter, not the vector, picks the rows: 1.3–3.0M
  int8-scored rows per query. They set the 16-client throughput.

## Writes, current code

DataComp `large`, 20.5M vectors in two daily buckets of 10M rows (the 1B bucket size), bulk compaction:

| | 0.2.0-alpha.1 | Current |
|---|---:|---:|
| Insert rate (time inside `Insert`) | 80–82k rows/s (seals ran inside `Insert`) | 149k rows/s |
| Inserts over 1 s / max | 81 / 4.4 s | 2 / 2.3 s |
| Compaction | 17.5–18.8 min | 18.5 min |
| Query p99 / max during compaction (tenant only) | 60 s / 66 s | 108 ms / 1.5 s |
| Recall, busiest source / OR + NOT | 0.837 / 0.807 | 0.951 / 0.934 |
| Peak private memory during compaction | 15.5–17.1 GB | 19.2–30.7 GB (see open questions) |

Seals now run in the background on two sealer threads, so the writer only waits when two buffers are already
pending. The remaining stalls over 1 s are that wait. Busiest source and OR + NOT match 126k–295k rows of a
10M-row segment; `flatScanFraction` keeps them on the flat path instead of probing IVF lists that hold few of
their rows, at 2–3× the p50 (10.7 and 9.3 ms).

## MongoDB sync: write to searchable

A writer inserts 768-d documents into MongoDB 8.0 (single-node replica set unless noted) at a fixed rate;
the harness polls Madelene for each one. Commit → visible, ms:

| Scenario | 0.2.0-alpha.1 p50 / p99 / max | Current p50 / p99 / max |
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

## 1.0B, baseline only

The 1.0B run (DataComp `large`, 1,011M vectors, 100 daily buckets of 10M rows) used 0.2.0-alpha.1. It has not
been repeated on the current code, so its recall figures for busiest source and OR + NOT (0.696 / 0.718), which
`flatScanFraction` addresses, and its compaction stalls are out of date. What carries over:

| | 100M | 1.0B |
|---|---:|---:|
| Index on disk | 93.8 GB | 930.6 GB (14× the RAM) |
| Bytes per vector | 924 | 920 |
| Insert rate | 76k rows/s | 74k rows/s |
| Bulk compaction | 70.3 min | 14.6 h, write amplification 0.99 |
| Unfiltered p50 / p99 | 30.5 / 72 ms | 287 / 552 ms |
| Most selective filter p50 | 5 ms | 57 ms |
| QPS, 16 clients | 54 | 6.2 |
| Retention: drop 10 days | 0.36 s | 0.53 s (101.5M rows, 93.4 GB freed) |

At 1B the index is disk-bound: rescoring reads int8 vectors at random from NVMe. Storage, ingest and write
amplification scale linearly; latency, throughput and upserts do not.

## Open questions

* **Memory during compaction.** With parallel seals, two of three 20M runs kept up to 31 GB committed during a
  10M-row merge (19–21 GB before), with the same 11–15 GB live heap. All of it is returned when the merge ends.
  The cause is not established.
* **The forced GC after `Compact()`** (`releaseMemoryAfterCompaction`) stops all threads for 1.5–2.2 s after a
  10M-row merge. With 1M-row buckets the slowest query during compaction was 0.4 s. Hosts that need low tail latency can turn it off.
* **Max insert latency is still over 1 s** with 10M-row buckets (2.3 s). `sealThreads` 3 or `maxPendingSeals` 3
  would likely close it, at one more 250k-row buffer (~0.8 GB at 768-d). Not measured.
* **The current write path at 100M and 1B.** Parallel seals were measured at 20M; at 100M only the sync used them.

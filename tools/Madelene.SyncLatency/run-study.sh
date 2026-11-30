#!/usr/bin/env bash
# Runs the MongoDB -> Madelene latency scenarios one after another. Usage: run-study.sh [scenario ...]
set -u
H="dotnet $(dirname "$0")/bin/Release/net10.0/Madelene.SyncLatency.dll"
R=${RESULTS:-/c/bench/results/mongo-sync/raw}
run() { name=$1; shift; echo "=== $name $(date +%T)"; $H --scenario "$name" --results $R "$@" > $R/$name-console.log 2>&1; echo "    exit $? $(date +%T)"; }
want() { [ $# -eq 0 ] && return 0; for s in "${ARGS[@]}"; do [ "$s" == "$1" ] && return 0; done; return 1; }
ARGS=("$@"); mkdir -p $R
want S01-trickle-1ps        && run S01-trickle-1ps        --rate 1 --seconds 180 --warmup 10 --probe-every 1
want S02-steady-1kps        && run S02-steady-1kps        --rate 1000 --seconds 600 --warmup 30
want S03a-steady-10kps      && run S03a-steady-10kps      --rate 10000 --seconds 120 --warmup 20 --probe-every 1000
want S03b-max-rate          && run S03b-max-rate          --rate 0 --writers 8 --seconds 60 --warmup 10
want S03c-drain-15s        && run S03c-drain-15s        --rate 0 --writers 8 --seconds 15 --warmup 0 --probe-every 1000
want S03d-10kps-ckpt-500k   && run S03d-10kps-ckpt-500k   --rate 10000 --seconds 120 --warmup 20 --probe-every 1000 --checkpoint-changes 500000
want S04-bursts-100k        && run S04-bursts-100k        --rate 1 --burst-every 60 --burst-size 100000 --seconds 300 --warmup 0 --probe-every 1000
want S05a-updates-1kps      && run S05a-updates-1kps      --op update --seed-docs 300000 --rate 1000 --seconds 240 --warmup 20
want S05b-deletes-1kps      && run S05b-deletes-1kps      --op delete --seed-docs 300000 --rate 1000 --seconds 240 --warmup 20
want S07-during-compaction  && run S07-during-compaction  --prefill 3000000 --prefill-today --rate 1000 --seconds 300 --warmup 20 --compact-at 60
want S07b-compaction-no-gc  && run S07b-compaction-no-gc  --prefill 3000000 --prefill-today --rate 1000 --seconds 300 --warmup 20 --compact-at 60 --no-release-memory
want S07c-compaction-pool  && run S07c-compaction-pool  --prefill 3000000 --prefill-today --rate 1000 --seconds 300 --warmup 20 --compact-at 60 --no-release-memory
want S03e-10kps-ckpt-500k-noprobe && run S03e-10kps-ckpt-500k-noprobe --rate 10000 --seconds 120 --warmup 20 --probe-every 100000000 --checkpoint-changes 500000
want S03g-10kps-noprobe     && run S03g-10kps-noprobe     --rate 10000 --seconds 120 --warmup 20 --probe-every 100000000
want S03f-drain-noprobe     && run S03f-drain-noprobe     --rate 0 --writers 8 --seconds 15 --warmup 0 --probe-every 100000000
want S08a-index-12.8M       && run S08a-index-12.8M       --prefill 12800000 --prefill-days 13 --prefill-compact --rate 1000 --seconds 300 --warmup 20
want S09a-single-w1         && run S09a-single-w1         --w 1 --rate 1000 --seconds 300 --warmup 20
want S10-initial-sync-1M    && run S10-initial-sync-1M    --seed-docs 1000000 --seconds 0
want S11-restart            && run S11-restart            --rate 1000 --seconds 180 --warmup 20 --restart-at 60 --restart-down 10
# needs the R4 100M index kept at C:/bench/idx/r4
want S08b-index-100M        && run S08b-index-100M        --index-dir ${INDEX_100M:-C:/bench/idx/r4} --keep-index --rate 1000 --seconds 300 --warmup 20
want S08c-index-100M-10kps   && run S08c-index-100M-10kps   --index-dir ${INDEX_100M:-C:/bench/idx/r4} --keep-index --rate 10000 --seconds 120 --warmup 20 --probe-every 1000
# needs the 3-node replica set on port 27118
want S09b-3node-majority    && run S09b-3node-majority    --mongo "mongodb://localhost:27118/?directConnection=true" --w majority --rate 1000 --seconds 300 --warmup 20
want S09c-3node-w1          && run S09c-3node-w1          --mongo "mongodb://localhost:27118/?directConnection=true" --w 1 --rate 1000 --seconds 300 --warmup 20
echo "=== done $(date +%T)"

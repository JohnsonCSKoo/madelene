"""Builds mongo-sync/scenarios.md tables from the SyncLatency JSON reports.

Usage: python -I sync_report.py <raw dir> <out.md>
"""
import csv, glob, json, os, sys

raw, out = sys.argv[1], sys.argv[2]
reps = []
for p in sorted(glob.glob(os.path.join(raw, "S*.json"))):
    reps.append(json.load(open(p, encoding="utf-8")))


def p(v, k):
    return "–" if not v or k not in v else (f"{v[k]:,.0f}" if v[k] >= 100 else f"{v[k]:.1f}")


def row(name, v):
    return f"| {name} | {v.get('count', 0):,} | {p(v, 'p50')} | {p(v, 'p95')} | {p(v, 'p99')} | {p(v, 'p999')} | {p(v, 'max')} |"


md = ["# Scenarios", "", "All latencies in milliseconds. Warm-up excluded. Raw JSON, console logs and per-second",
      "timelines are in `raw/`.", "",
      "## Overview: commit → visible", "",
      "| Scenario | Write concern | Offered rate | Achieved writes/s | p50 | p95 | p99 | max | Never visible |",
      "|---|---|---:|---:|---:|---:|---:|---:|---:|"]
for r in reps:
    o = r["options"]
    c = r.get("commitToVisibleMs") or {}
    rate = "max" if o["Rate"] == 0 else (f"{o['BurstSize']:,} every {o['BurstEvery']:.0f} s" if o["BurstSize"] else f"{o['Rate']:,.0f}/s")
    if o.get("SeedDocs") and o["Seconds"] == 0:
        rate = "initial sync"
    md.append(f"| {r['scenario']} | {o['WriteConcern']} | {rate} | {r.get('opsPerSecond', 0):,.0f} | {p(c, 'p50')} | {p(c, 'p95')} | {p(c, 'p99')} | {p(c, 'max')} | {r.get('neverVisible', '–')} |")
md.append("")

for r in reps:
    o = r["options"]
    md += [f"## {r['scenario']}", ""]
    opts = {k: v for k, v in o.items() if k not in ("Scenario", "Results", "IndexDir", "VectorsDir", "Mongo")}
    md += ["Options: `" + json.dumps(opts, separators=(",", ":")) + "`", ""]
    if "initialSync" in r:
        i = r["initialSync"]
        md += [f"Initial sync: {i['docs']:,} documents in {i['seconds']:.1f} s = **{i['docsPerSecond']:,.0f} docs/s** "
               f"(seeding MongoDB ran at {r.get('seedDocsPerSecond', 0):,.0f} docs/s).", ""]
    if r.get("commitToVisibleMs"):
        md += ["| Interval | Count | p50 | p95 | p99 | p99.9 | max |", "|---|---:|---:|---:|---:|---:|---:|"]
        for k, name in [("commitToVisibleMs", "commit → visible"), ("writeToAckMs", "write → ack"), ("ackToVisibleMs", "ack → visible"),
                        ("writeToVisibleMs", "write → visible"), ("writeToSearchableMs", "write → searchable (probed)"),
                        ("visibleToSearchableMs", "visible → searchable"), ("writeToDurableMs", "write → durable")]:
            if r.get(k) and r[k].get("count"):
                md.append(row(name, r[k]))
        md.append("")
        md.append(f"Writes: {r.get('ops', 0):,} at {r.get('opsPerSecond', 0):,.0f}/s, {r.get('writeErrors', 0)} errors; "
                  f"caught up {r.get('catchUpSecondsAfterWriterStopped', 0):.2f} s after the writer stopped; "
                  f"{r.get('checkpoints', 0)} checkpoints; clock offset {r.get('clockOffsetMs', 0):+.2f} ms.")
        md.append("")
    if r.get("events"):
        md += ["Events: " + "; ".join(r["events"]), ""]
    tl = os.path.join(raw, r["scenario"] + "-timeline.csv")
    if os.path.exists(tl):
        rows = list(csv.DictReader(open(tl, encoding="utf-8")))
        worst = sorted(rows, key=lambda x: -float(x["max_ms"]))[:5]
        if worst:
            md.append("Worst seconds (by write time): " + ", ".join(f"s{w['second']} max {float(w['max_ms']):,.0f} ms" for w in worst))
            md.append("")
    tp = os.path.join(raw, r["scenario"] + "-threadpool.csv")
    if os.path.exists(tp):
        rows = list(csv.DictReader(open(tp, encoding="utf-8")))
        if rows:
            mp = max(rows, key=lambda x: int(x["pending"]))
            mt = max(int(x["threads"]) for x in rows)
            md.append(f"Thread pool: max {mt} threads; max {int(mp['pending']):,} queued work items at {float(mp['t_s']):.0f} s.")
            md.append("")
open(out, "w", encoding="utf-8").write("\n".join(md) + "\n")
print("wrote", out)

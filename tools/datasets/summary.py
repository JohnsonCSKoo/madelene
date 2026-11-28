"""Cross-run tables for the result documents.

Usage: python -I summary.py <raw dir> <out dir>
Writes <out dir>/_tables-<section>.md files that the hand-written documents quote from.
"""
import glob, json, os, sys

raw, out = sys.argv[1], sys.argv[2]
ORDER = ["r1-", "r1b-", "r4b-", "r4c-", "r4a-", "r3-", "r2-", "r5-"]
LABEL = {
    "r1-": "R1 DataComp 12.8M (text q)",
    "r1b-": "R1b DataComp 12.8M (image q, GC off)",
    "r4b-": "R4b DataComp 20M, 10M buckets, bulk",
    "r4c-": "R4c DataComp 20M, 10M buckets, continuous",
    "r4a-": "R4a DataComp 101.5M (text q)",
    "r3-": "R3 DEEP 100M (96-d)",
    "r2-": "R2 Text-to-Image 100M (200-d)",
    "r5-": "R5 DataComp 1.0B (text q)",
}
SCEN = ["tenant only", "tenant + busiest source", "tenant + mid source", "tenant + 2 tags (AND)",
        "tenant + tag OR + NOT", "tenant + last 20% of time", "tenant + mid source + 5% of time"]
SHORT = ["none", "busiest src", "mid src", "2 tags AND", "OR+NOT", "last 20%", "mid src+5%"]

runs = []
for pre in ORDER:
    files = sorted(f for f in glob.glob(os.path.join(raw, pre + "*.json")) if not f.endswith("-resources.json"))
    files = [f for f in files if os.path.basename(f).startswith(pre)]
    if pre == "r1-":
        files = [f for f in files if not os.path.basename(f).startswith("r1b-")]
    if files:
        runs.append((pre, json.load(open(files[-1], encoding="utf-8"))))


def t(headers, rows, align=None):
    o = ["| " + " | ".join(headers) + " |", "|" + "|".join("---" if i == 0 else "---:" for i in range(len(headers))) + "|"]
    o += ["| " + " | ".join(str(c) for c in r) + " |" for r in rows]
    return "\n".join(o) + "\n"


def g(x, d=1):
    return "–" if x is None else f"{x:,.{d}f}"


def res(rep, scen, cfg="limit 24/cand 360", pas="repeat", src="results"):
    for r in rep.get(src) or []:
        if r["scenario"] == scen and r["config"] == cfg and r.get("pass") == pas:
            return r
    return None


sections = {}

# ---- recall / latency matrix
rows_r, rows_p, rows_sel, rows_ex = [], [], [], []
for pre, rep in runs:
    rr, pp, ss, ee = [LABEL[pre]], [LABEL[pre]], [LABEL[pre]], [LABEL[pre]]
    for s in SCEN:
        r = res(rep, s)
        rr.append(g(r and r["recall"], 3))
        pp.append(f"{g(r and r['p50Ms'])} / {g(r and r['p99Ms'])}")
        ss.append("–" if not r else f"{r['selectivity'] * 100:.3f}%")
        e = res(rep, s, cfg="exact limit 24")
        ee.append(g(e and e["recall"], 3))
    rows_r.append(rr); rows_p.append(pp); rows_sel.append(ss); rows_ex.append(ee)
sections["recall"] = ("### Recall@24 after compaction (limit 24, numCandidates 360, default options)\n\n" + t(["Run"] + SHORT, rows_r) +
                      "\n### p50 / p99 latency, ms (same queries, repeat pass)\n\n" + t(["Run"] + SHORT, rows_p) +
                      "\n### Exact search over int8 (`exact: true`), recall@24 vs float32 (only filters with ≤ 20M matching rows)\n\n" + t(["Run"] + SHORT, rows_ex) +
                      "\n### Selectivity (fraction of rows matching)\n\n" + t(["Run"] + SHORT, rows_sel))

rows = []
for pre, rep in runs:
    for s, sh in zip(SCEN, SHORT):
        b = res(rep, s, src="queriesBeforeCompaction")
        a = res(rep, s)
        if b and a:
            rows.append([LABEL[pre], sh, g(b["recall"], 3), g(a["recall"], 3), g(b["p50Ms"]), g(a["p50Ms"]), int(b["flatSegments"]), int(a["ivfSegments"])])
sections["beforeafter"] = t(["Run", "Filter", "Recall before", "Recall after", "p50 before", "p50 after", "Flat segs before", "IVF segs after"], rows)

rows = []
for pre, rep in runs:
    for s, sh in zip(SCEN, SHORT):
        r = res(rep, s, cfg="limit 360/cand 5400")
        if r:
            rows.append([LABEL[pre], sh, g(r["recall"], 3), g(r["p50Ms"]), g(r["p99Ms"])])
sections["limit360"] = t(["Run", "Filter", "Recall@360", "p50 ms", "p99 ms"], rows)

rows = []
for pre, rep in runs:
    for s, sh in zip(SCEN, SHORT):
        r = res(rep, s)
        f = res(rep, s, pas="first")
        if r:
            rows.append([LABEL[pre], sh, g(f and f["p50Ms"]), g(r["p50Ms"]), f"{r['filterMs']:.1f}", f"{r['planMs']:.1f}", f"{r['scanMs']:.1f}", f"{r['rescoreMs']:.1f}",
                         f"{int(r['rowsScored']):,}", f"{int(r['rowsRescored']):,}"])
sections["breakdown"] = t(["Run", "Filter", "First-pass p50", "Repeat p50", "filter", "plan", "scan", "rescore", "Rows scored", "Rows rescored"], rows)

# ---- throughput
rows = []
for pre, rep in runs:
    for l in rep.get("load") or []:
        rows.append([LABEL[pre], l["clients"], g(l["qps"]), g(l["p50Ms"]), g(l["p95Ms"]), g(l["p99Ms"])])
sections["throughput"] = t(["Run", "Clients", "QPS", "p50 ms", "p95 ms", "p99 ms"], rows)

# ---- ingest
rows = []
for pre, rep in runs:
    i = rep["ingest"]; L = i["insertLatencyMs"]
    rows.append([LABEL[pre], f"{rep['rows']:,}", g(i["rowsPerSecond"], 0), g(i["seconds"] / 60), g(i.get("waitForDownloadSeconds", 0) / 60),
                 g(L["p50Ms"] * 1000, 1) + " µs", g(L["p99Ms"] * 1000, 1) + " µs", g(L["maxMs"] / 1000, 1) + " s", L["over1s"], g(i.get("groundTruthSeconds"), 0),
                 "yes" if i.get("stoppedForDisk") else "no"])
sections["ingest"] = t(["Run", "Rows", "Rows/s", "Minutes", "Waited for download (min)", "Insert p50", "Insert p99", "Insert max", "Inserts > 1 s", "Ground truth CPU s", "Stopped for disk"], rows)

# ---- storage / memory
rows, rows_m = [], []
for pre, rep in runs:
    db = rep.get("diskBreakdown", {})
    rows.append([LABEL[pre], f"{rep['rows']:,}", g(rep["index"]["DiskBytes"] / 1e9), g(rep["bytesPerVector"], 0),
                 g(db.get(".i8", {}).get("bytesPerVector"), 0), g(db.get(".u8", {}).get("bytesPerVector"), 0),
                 g(rep["bytesPerVector"] - db.get(".i8", {}).get("bytesPerVector", 0) - db.get(".u8", {}).get("bytesPerVector", 0), 0),
                 rep["index"]["Segments"], g(rep.get("openSeconds"), 2)])
    c = rep["compaction"]; ma = rep.get("memoryAfterCompaction") or {}; mq = rep.get("memoryAfterQueries") or {}
    rows_m.append([LABEL[pre], g(c["peakPrivateBytes"] / 1e9), g(ma.get("privateBytes", 0) / 1e9, 2), g(ma.get("workingSetBytes", 0) / 1e9, 2),
                   g(rep.get("managedHeapAfterOpenBytes", 0) / 1e9, 2), g(mq.get("privateBytes", 0) / 1e9, 2), g(mq.get("workingSetBytes", 0) / 1e9, 2), g(mq.get("gcHeapBytes", 0) / 1e9, 2)])
sections["storage"] = t(["Run", "Rows", "Index GB", "B/vector", "int8 (.i8)", "1-bit (.u8)", "ids, postings, IVF, other", "Segments", "Open s"], rows)
sections["memory"] = t(["Run", "Peak private during compaction GB", "Private after compaction", "Working set after compaction", "Managed heap after reopen",
                        "Private after queries", "Working set after queries", "GC heap after queries"], rows_m)

# ---- mutations
rows = []
for pre, rep in runs:
    m = rep.get("mutations")
    if not m:
        continue
    u, d, r = m["upsert"], m["delete"], m["retention"]
    rows.append([LABEL[pre], f"{g(u['rowsPerSecond'], 0)} rows/s, p99 {g(u['latencyMs']['p99Ms'], 2)} ms, max {g(u['latencyMs']['maxMs'], 0)} ms; flush {g(u['flushSeconds'])} s",
                 f"{d['deleted']:,} at {g(d['rowsPerSecond'], 0)}/s; rewrite {g(d['rewriteCompactionSeconds'])} s, {g(d['writeBytes'] / 1e9, 2)} GB",
                 f"{r['rowsBefore'] - r['rowsAfter']:,} rows in {g(r['seconds'], 2)} s, freed {g((r['diskBytesBefore'] - r['diskBytesAfter']) / 1e9)} GB"])
sections["mutations"] = t(["Run", "Upsert 100k (half existing)", "Delete 25% of one day + rewrite", "Retention: drop 10 days"], rows)

# ---- sweeps
rows = []
for pre, rep in runs:
    sw = rep.get("sweepCandidates")
    if not sw:
        continue
    cands = sorted(set(r["candidates"] for r in sw))
    for s, sh in zip(SCEN, SHORT):
        row = [LABEL[pre], sh]
        for c in [100, 360, 1000, 3000, 10000]:
            x = [r for r in sw if r["scenario"] == s and r["candidates"] == c]
            row.append(f"{x[0]['recall']:.3f} / {x[0]['p50Ms']:.0f}" if x else "–")
        rows.append(row)
sections["sweepCandidates"] = t(["Run", "Filter", "100", "360", "1,000", "3,000", "10,000"], rows)

rows = []
for pre, rep in runs:
    so = (rep.get("sweepOptions") or []) + [dict(r, option="probeCandidateFactor", value=r["probeCandidateFactor"]) for r in rep.get("sweepProbeFactor") or []]
    if not so:
        continue
    keys = list(dict.fromkeys((r["option"], r["value"]) for r in so))
    for s, sh in zip(SCEN, SHORT):
        b = res(rep, s)
        row = [LABEL[pre], sh, f"{b['recall']:.3f} / {b['p50Ms']:.0f}" if b else "–"]
        for k in [("probeFraction", 0.1), ("probeFraction", 0.3), ("probeCandidateFactor", 16), ("probeCandidateFactor", 32), ("probeCandidateFactor", 64)]:
            x = [r for r in so if r["scenario"] == s and (r["option"], r["value"]) == k]
            row.append(f"{x[0]['recall']:.3f} / {x[0]['p50Ms']:.0f}" if x else "–")
        rows.append(row)
sections["sweepOptions"] = t(["Run", "Filter", "default (0.03, 8)", "probeFraction 0.1", "probeFraction 0.3", "probeCandidateFactor 16", "probeCandidateFactor 32", "probeCandidateFactor 64"], rows)

# ---- compaction
rows = []
for pre, rep in runs:
    c = rep["compaction"]; i = rep["ingest"]
    cw = sum(x["writeBytes"] for x in i.get("continuousCompactions") or [])
    q = (c.get("queriesDuringCompaction") or {}).get("tenantOnly") or {}
    rows.append([LABEL[pre], c["mode"], g(c["seconds"] / 60), g(c["rowsPerSecond"], 0), g((c["writeBytes"] + cw) / 1e9), g((c["writeBytes"] + cw) / rep["index"]["DiskBytes"], 2),
                 f"{c['segmentsBefore']} → {c['segmentsAfter']}", g(c["peakPrivateBytes"] / 1e9), g(c.get("gcPauseSeconds"), 1),
                 f"{g(q.get('p50Ms'), 0)} / {g(q.get('p99Ms'), 0)} / {g(q.get('maxMs'), 0)}"])
sections["compaction"] = t(["Run", "Mode", "Minutes", "Rows/s", "GB written (incl. during ingest)", "Write amp.", "Segments", "Peak private GB", "GC paused s",
                            "Unfiltered query during compaction p50 / p99 / max ms"], rows)

os.makedirs(out, exist_ok=True)
for k, v in sections.items():
    open(os.path.join(out, f"_tables-{k}.md"), "w", encoding="utf-8").write(v)
print("wrote", len(sections), "tables for", [p for p, _ in runs])

# Fill document templates: <out dir>/tmpl/<name>.md with {{section}} placeholders -> <out dir>/../../<name>.md
tdir = os.path.join(out, "tmpl")
docs = os.path.abspath(os.path.join(out, "..", ".."))
for p in sorted(glob.glob(os.path.join(tdir, "*.md"))):
    s = open(p, encoding="utf-8").read()
    for k, v in sections.items():
        s = s.replace("{{" + k + "}}", v.rstrip("\n"))
    dst = os.path.join(docs, os.path.basename(p))
    open(dst, "w", encoding="utf-8").write(s)
    print("filled", dst)

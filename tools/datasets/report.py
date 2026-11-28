"""Turns Madelene.Bench `real` JSON reports into Markdown tables (one file per run).

Usage: python -I report.py <report.json> [...]   -> writes <report>.tables.md next to each report
"""
import json, os, sys


def f(x, d=1):
    if x is None:
        return "–"
    if isinstance(x, (int,)) and not isinstance(x, bool):
        return f"{x:,}"
    return f"{x:,.{d}f}"


def pct(x, d=2):
    return "–" if x is None else f"{x * 100:.{d}f}%"


def table(headers, rows):
    out = ["| " + " | ".join(headers) + " |", "|" + "|".join("---" if i == 0 else "---:" for i in range(len(headers))) + "|"]
    out += ["| " + " | ".join(str(c) for c in r) + " |" for r in rows]
    return "\n".join(out)


def by(results, **kw):
    return [r for r in results if all(r.get(k) == v for k, v in kw.items())]


def render(rep):
    o = rep["options"]
    rows = rep["rows"]
    md = [f"# {rep['run']}", ""]
    ing = rep.get("ingest", {})
    comp = rep.get("compaction", {})
    md += ["## Summary", "", table(["Metric", "Value"], [
        ["Rows", f(rows)],
        ["Dimensions / similarity", f"{rep['index'].get('Segments') and ''}{o.get('Shards')} shards, {o['Days']} days, {'cosine' if o['Cosine'] else 'dotProduct'}"],
        ["Ingest rows/s (overall / insert only)", f"{f(ing.get('rowsPerSecond'), 0)} / {f(ing.get('insertOnlyRowsPerSecond'), 0)}"],
        ["Ingest minutes / waited for download", f"{f(ing.get('seconds', 0) / 60)} / {f(ing.get('waitForDownloadSeconds', 0) / 60)}"],
        ["Insert latency p50 / p99 / max (ms)", f"{f(ing.get('insertLatencyMs', {}).get('p50Ms'), 4)} / {f(ing.get('insertLatencyMs', {}).get('p99Ms'), 4)} / {f(ing.get('insertLatencyMs', {}).get('maxMs'), 0)}"],
        ["Inserts > 1 s (writer stalls)", f(ing.get('insertLatencyMs', {}).get('over1s'))],
        ["Ground truth CPU seconds", f(ing.get('groundTruthSeconds'), 0)],
        ["Compaction mode / minutes", f"{comp.get('mode')} / {f(comp.get('seconds', 0) / 60)}"],
        ["Compaction rows/s", f(comp.get('rowsPerSecond'), 0)],
        ["Compaction bytes written / write amplification", f"{f(comp.get('writeBytes', 0) / 1e9)} GB / {f(comp.get('writeAmplification'), 2)}"],
        ["Segments before → after compaction", f"{comp.get('segmentsBefore')} → {comp.get('segmentsAfter')}"],
        ["Peak private memory during compaction", f"{f(comp.get('peakPrivateBytes', 0) / 1e9)} GB"],
        ["Disk bytes / vector", f(rep.get('bytesPerVector'), 0)],
        ["Index on disk", f"{f(rep['index']['DiskBytes'] / 1e9)} GB"],
        ["Managed heap after compaction", f"{f(rep.get('managedHeapBytes', 0) / 1e9, 2)} GB"],
        ["Index open time", f"{f(rep.get('openSeconds'), 2)} s"],
    ]), ""]
    cc = ing.get("continuousCompactions") or []
    if cc:
        md += ["### Continuous compaction during ingest", "", table(["#", "Seconds", "Replaced", "Segments", "Written GB"], [
            [i + 1, f(c['seconds'], 0), c['replaced'], f"{c['segmentsBefore']}→{c['segmentsAfter']}", f(c['writeBytes'] / 1e9)] for i, c in enumerate(cc)]), "",
            f"Busy {f(ing.get('continuousCompactionBusySeconds', 0) / 60)} min, written {f(sum(c['writeBytes'] for c in cc) / 1e9)} GB during ingest.", ""]
    if "diskBreakdown" in rep:
        md += ["### Disk by file type", "", table(["File", "GB", "B/vector"], [[k, f(v['bytes'] / 1e9, 2), f(v['bytesPerVector'], 1)] for k, v in rep["diskBreakdown"].items()]), ""]
    res = rep.get("results", [])
    scen = list(dict.fromkeys(r["scenario"] for r in res))
    if res:
        first, cfg = res[0], res[0]["config"]
        hdr = ["Filter", "Selectivity", "Recall@24", "p50 ms", "p95 ms", "p99 ms", "First-pass p50", "Rows scored", "Rows rescored", "plan/scan/rescore ms"]
        tr = []
        for s in scen:
            rep_ = by(res, scenario=s, config=cfg, pass_="x")  # placeholder
            rr = [r for r in res if r["scenario"] == s and r["config"] == cfg and r["pass"] == "repeat"]
            fr = [r for r in res if r["scenario"] == s and r["config"] == cfg and r["pass"] == "first"]
            if not rr:
                continue
            r = rr[0]
            tr.append([s, pct(r["selectivity"], 3), f(r["recall"], 3), f(r["p50Ms"]), f(r["p95Ms"]), f(r["p99Ms"]), f(fr[0]["p50Ms"]) if fr else "–",
                       f(int(r["rowsScored"])), f(int(r["rowsRescored"])), f"{r['planMs']:.1f}/{r['scanMs']:.1f}/{r['rescoreMs']:.1f}"])
        md += [f"## Recall and latency ({cfg}, repeat pass)", "", table(hdr, tr), ""]
        others = sorted(set(r["config"] for r in res) - {cfg})
        for c in others:
            tr = []
            for s in scen:
                rr = [r for r in res if r["scenario"] == s and r["config"] == c]
                if rr:
                    r = rr[0]
                    tr.append([s, pct(r["selectivity"], 3), f(r["recall"], 3), f(r["p50Ms"]), f(r["p95Ms"]), f(r["p99Ms"]), f(int(r["rowsScored"]))])
            md += [f"### {c}", "", table(["Filter", "Selectivity", "Recall", "p50 ms", "p95 ms", "p99 ms", "Rows scored"], tr), ""]
    pre = rep.get("queriesBeforeCompaction")
    if pre:
        tr = []
        for s in scen:
            rr = [r for r in pre if r["scenario"] == s and r["pass"] == "repeat"]
            aa = [r for r in res if r["scenario"] == s and r["config"] == "limit 24/cand 360" and r["pass"] == "repeat"]
            if rr:
                r = rr[0]
                a = aa[0] if aa else {}
                tr.append([s, f(r["recall"], 3), f(a.get("recall"), 3), f(r["p50Ms"]), f(a.get("p50Ms")), f(r["p99Ms"]), f(a.get("p99Ms")), int(r["flatSegments"]), int(a.get("ivfSegments", 0))])
        md += ["## Before vs after compaction (limit 24 / 360, repeat pass)", "", table(
            ["Filter", "Recall before", "Recall after", "p50 before", "p50 after", "p99 before", "p99 after", "Flat segs before", "IVF segs after"], tr), ""]
    q = comp.get("queriesDuringCompaction")
    if q:
        md += ["## Queries during compaction (1 client, 5 queries/s)", "", table(["Filter", "Count", "p50 ms", "p95 ms", "p99 ms", "max ms"], [
            [k, q[k].get("count"), f(q[k].get("p50Ms")), f(q[k].get("p95Ms")), f(q[k].get("p99Ms")), f(q[k].get("maxMs"))] for k in ("tenantOnly", "midSource")]), ""]
    if rep.get("load"):
        md += ["## Throughput (mixed filters, limit 24 / 360)", "", table(["Clients", "QPS", "p50 ms", "p95 ms", "p99 ms"],
                                                                          [[l["clients"], f(l["qps"]), f(l["p50Ms"]), f(l["p95Ms"]), f(l["p99Ms"])] for l in rep["load"]]), ""]
    sw = rep.get("sweepCandidates")
    if sw:
        cands = sorted(set(r["candidates"] for r in sw))
        tr = []
        for s in scen:
            row = [s]
            for c in cands:
                rr = [r for r in sw if r["scenario"] == s and r["candidates"] == c]
                row.append(f"{rr[0]['recall']:.3f} / {rr[0]['p50Ms']:.1f}" if rr else "–")
            tr.append(row)
        md += ["## numCandidates sweep (limit 24): recall / p50 ms", "", table(["Filter"] + [str(c) for c in cands], tr), ""]
    sp = rep.get("sweepProbeFactor")
    if sp:
        facs = sorted(set(r["probeCandidateFactor"] for r in sp))
        base = {r["scenario"]: r for r in res if r["config"] == "limit 24/cand 360" and r["pass"] == "repeat"}
        tr = []
        for s in scen:
            row = [s, f"{base[s]['recall']:.3f} / {base[s]['p50Ms']:.1f}" if s in base else "–"]
            for x in facs:
                rr = [r for r in sp if r["scenario"] == s and r["probeCandidateFactor"] == x]
                row.append(f"{rr[0]['recall']:.3f} / {rr[0]['p50Ms']:.1f}" if rr else "–")
            tr.append(row)
        md += ["## probeCandidateFactor sweep (limit 24 / 360): recall / p50 ms", "", table(["Filter", "8 (default)"] + [f(x, 0) for x in facs], tr), ""]
    so = rep.get("sweepOptions")
    if so:
        keys = list(dict.fromkeys((r["option"], r["value"]) for r in so))
        base = {r["scenario"]: r for r in res if r["config"] == "limit 24/cand 360" and r["pass"] == "repeat"}
        tr = []
        for s in scen:
            row = [s, f"{base[s]['recall']:.3f} / {base[s]['p50Ms']:.1f}" if s in base else "–"]
            for k in keys:
                rr = [r for r in so if r["scenario"] == s and (r["option"], r["value"]) == k]
                row.append(f"{rr[0]['recall']:.3f} / {rr[0]['p50Ms']:.1f} / {int(rr[0]['rowsScored']):,}" if rr else "–")
            tr.append(row)
        md += ["## Query-option sweep (limit 24 / 360): recall / p50 ms / rows scored", "",
               "Each column changes one option from its default; defaults are probeFraction 0.03, probeCandidateFactor 8.", "",
               table(["Filter", "default"] + [f"{k}={v:g}" for k, v in keys], tr), ""]
    if comp.get("gcPauseSeconds") is not None:
        md += [f"- GC during compaction: {f(comp['gcPauseSeconds'], 2)} s paused, {comp.get('gen2Collections')} gen2 collections; "
               f"min free disk {f(comp.get('minFreeBytes', 0) / 1e9, 0)} GB; read {f(comp.get('readBytes', 0) / 1e9)} GB"]
    mu = rep.get("mutations")
    if mu:
        u, d, r = mu["upsert"], mu["delete"], mu["retention"]
        md += ["## Mutations", "", table(["Operation", "Result"], [
            ["Upsert 100k (50% existing ids)", f"{f(u['rowsPerSecond'], 0)} rows/s across {u['segments']} segments; p99 {f(u['latencyMs']['p99Ms'], 3)} ms; flush {f(u['flushSeconds'])} s"],
            ["Delete 25% of one day", f"{f(d['deleted'])} rows at {f(d['rowsPerSecond'], 0)} rows/s"],
            ["Tombstone-rewrite compaction", f"{f(d['rewriteCompactionSeconds'])} s, {d['segmentsReplaced']} segments, {f(d['writeBytes'] / 1e9, 2)} GB written"],
            ["Retention: drop 10 days", f"{f(r['rowsBefore'] - r['rowsAfter'])} rows in {f(r['seconds'], 2)} s, freed {f((r['diskBytesBefore'] - r['diskBytesAfter']) / 1e9)} GB"],
        ]), ""]
    for key in ("memoryAfterCompaction", "memoryAfterQueries"):
        m = rep.get(key)
        if m:
            md.append(f"- {key}: private {f(m['privateBytes'] / 1e9, 2)} GB, working set {f(m['workingSetBytes'] / 1e9, 2)} GB, GC heap {f(m['gcHeapBytes'] / 1e9, 2)} GB")
    return "\n".join(md) + "\n"


for path in sys.argv[1:]:
    rep = json.load(open(path, encoding="utf-8"))
    out = os.path.splitext(path)[0] + ".tables.md"
    open(out, "w", encoding="utf-8").write(render(rep))
    print("wrote", out)

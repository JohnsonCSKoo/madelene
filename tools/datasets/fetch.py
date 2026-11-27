"""Streams benchmark datasets into compact shard files for Madelene.Bench (--source shards:<dir>).

Output per shard (written as .part, renamed when complete; <seq>.json is written last):
  <seq>.vec   raw little-endian rows, float16 (DataComp) or float32 (BigANN), C order
  <seq>.meta  per row: uint8 source, uint8 ntags, ntags x uint16 tag ids   (DataComp only)
  <seq>.json  {"rows", "dims", "dtype", "meta", "name"}

Subcommands:
  queries   DataComp: query vectors (l14_txt) from one held-out shard + tag vocabulary
  datacomp  DataComp: l14_img + metadata-derived filter fields for a range of shards
  fbin      BigANN .fbin: first N rows split into shards of --shard-rows
  fbin-queries  BigANN .fbin queries

Run with `python -I`. The bench deletes each shard after ingesting it. Downloads pause while free disk space
is below the number of GB in --floor-file (re-read every few seconds, so it can be changed while running).
"""
import argparse, collections, concurrent.futures as cf, io, json, os, re, shutil, struct, sys, threading, time
import urllib.error, urllib.request, zipfile, zlib

import numpy as np

UA = {"User-Agent": "madelene-bench-fetch/0.1"}
HF = "https://huggingface.co/datasets/{repo}/resolve/main/{path}"
STOP = set("""the and for with from this that are was were has have had its his her their our your you not but
all can will one two three new out off over under into onto than then them they these those what when where
which who whom why how more most some such very just also any each per via about above after again against
before below between both down during few further here nor once only other own same should too until up while
being been did does doing having more most itself yourself ourselves themselves him she he it we i me my us
www com http https jpg jpeg png gif image images photo photos picture pictures stock free size sale best""".split())
WORD = re.compile(r"[a-z]{3,}")


def log(*a):
    print(time.strftime("%H:%M:%S"), *a, flush=True)


def free_gb(path):
    return shutil.disk_usage(path).free / 1e9


def wait_for_space(out, floor_file):
    while True:
        try:
            floor = float(open(floor_file).read().strip()) if floor_file and os.path.exists(floor_file) else 0
        except ValueError:
            floor = 0
        if floor < 0:
            log("floor file says stop (negative value); exiting")
            sys.exit(3)
        if free_gb(out) >= floor:
            return
        log(f"paused: free {free_gb(out):.0f} GB < floor {floor:.0f} GB")
        time.sleep(60)


def http(url, headers=None, method="GET", retries=8, allow_redirect=True):
    delay = 2
    for attempt in range(retries):
        try:
            req = urllib.request.Request(url, headers={**UA, **(headers or {})}, method=method)
            if not allow_redirect:
                opener = urllib.request.build_opener(NoRedirect)
                return opener.open(req, timeout=120)
            return urllib.request.urlopen(req, timeout=120)
        except urllib.error.HTTPError as e:
            if e.code in (301, 302, 303, 307, 308) and not allow_redirect:
                return e
            if e.code in (429, 500, 502, 503, 504) and attempt < retries - 1:
                log(f"HTTP {e.code} on {url[:80]}, retry in {delay}s")
                time.sleep(delay); delay = min(delay * 2, 300); continue
            raise
        except (urllib.error.URLError, TimeoutError, ConnectionError, OSError) as e:
            if attempt < retries - 1:
                log(f"{type(e).__name__} on {url[:80]}, retry in {delay}s")
                time.sleep(delay); delay = min(delay * 2, 300); continue
            raise


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *a, **k):
        return None


class Remote:
    """A remote file addressed by HTTP range requests. Resolves the CDN URL once and re-resolves on 403."""

    def __init__(self, url):
        self.url = url
        self.lock = threading.Lock()
        self.resolve()

    def resolve(self):
        r = http(self.url, method="HEAD", allow_redirect=False)
        loc = r.headers.get("Location")
        self.cdn = loc if loc else self.url
        h = http(self.cdn, method="HEAD")
        self.size = int(h.headers["Content-Length"])

    def range(self, start, length):
        for attempt in range(6):
            try:
                with http(self.cdn, {"Range": f"bytes={start}-{start + length - 1}"}) as r:
                    data = r.read()
                if len(data) != length:
                    raise IOError(f"short read {len(data)} != {length}")
                return data
            except urllib.error.HTTPError as e:
                if e.code == 403:
                    with self.lock:
                        self.resolve()
                    continue
                raise
            except IOError:
                if attempt == 5:
                    raise
                time.sleep(5)

    def range_to_file(self, start, length, path, conns, chunk=64 << 20):
        with open(path, "wb") as f:
            f.truncate(length)
        pieces = [(o, min(chunk, length - o)) for o in range(0, length, chunk)]

        def get(p):
            o, n = p
            data = self.range(start + o, n)
            with open(path, "r+b") as f:
                f.seek(o); f.write(data)
            return n

        with cf.ThreadPoolExecutor(conns) as ex:
            return sum(ex.map(get, pieces))


class RangeFile(io.RawIOBase):
    def __init__(self, remote):
        self.r, self.pos = remote, 0

    def seekable(self): return True
    def readable(self): return True
    def tell(self): return self.pos

    def seek(self, o, w=0):
        self.pos = o if w == 0 else (self.pos + o if w == 1 else self.r.size + o)
        return self.pos

    def readinto(self, b):
        n = min(len(b), self.r.size - self.pos)
        if n <= 0:
            return 0
        d = self.r.range(self.pos, n)
        b[:n] = d
        self.pos += n
        return n


def npz_member(remote, name):
    """Returns (data_offset, shape, dtype) of an uncompressed .npy member of a remote .npz."""
    z = zipfile.ZipFile(io.BufferedReader(RangeFile(remote), 1 << 16))
    info = z.getinfo(name)
    if info.compress_type != zipfile.ZIP_STORED:
        raise ValueError(f"{name} is compressed")
    local = remote.range(info.header_offset, 30)
    name_len, extra_len = struct.unpack("<HH", local[26:30])
    member = info.header_offset + 30 + name_len + extra_len
    head = remote.range(member, 4096)
    bio = io.BytesIO(head)
    ver = np.lib.format.read_magic(bio)
    reader = np.lib.format.read_array_header_1_0 if ver[0] == 1 else np.lib.format.read_array_header_2_0
    shape, fortran, dtype = reader(bio)
    if fortran:
        raise ValueError("fortran order")
    return member + bio.tell(), shape, dtype


def list_files(repo, ext):
    out, url = [], f"https://huggingface.co/api/datasets/{repo}/tree/main"
    while url:
        r = http(url)
        out += [f["path"] for f in json.load(r) if f["path"].endswith(ext)]
        link = r.headers.get("Link", "")
        m = re.search(r'<([^>]+)>;\s*rel="next"', link)
        url = m.group(1) if m else None
    return sorted(out)


def registered_domain(url):
    host = url.split("://", 1)[-1].split("/", 1)[0].split(":", 1)[0].lower()
    parts = [p for p in host.split(".") if p]
    if len(parts) >= 3 and (parts[-2] in ("co", "com", "net", "org", "gov", "edu", "ac") and len(parts[-1]) == 2):
        return ".".join(parts[-3:])
    return ".".join(parts[-2:])


def fnv1a(s):
    h = 0x811C9DC5
    for b in s.encode("utf-8", "ignore"):
        h = ((h ^ b) * 0x01000193) & 0xFFFFFFFF
    return h


def read_columns(remote, cols):
    import pyarrow.parquet as pq
    pf = pq.ParquetFile(io.BufferedReader(RangeFile(remote), 8 << 20), pre_buffer=False)
    return pf.read(columns=cols)


def build_meta(table, vocab, sources, max_tags):
    urls = table.column("url").to_pylist()
    texts = table.column("text").to_pylist()
    out = bytearray()
    counts = collections.Counter()
    for u, t in zip(urls, texts):
        src = fnv1a(registered_domain(u or "")) % sources
        tags = []
        for w in WORD.findall((t or "").lower()):
            i = vocab.get(w)
            if i is not None and i not in tags:
                tags.append(i)
                if len(tags) == max_tags:
                    break
        out += struct.pack("<BB", src, len(tags))
        out += struct.pack(f"<{len(tags)}H", *tags)
        counts[len(tags)] += 1
    return bytes(out)


def finish(out, seq, meta):
    for ext in (".vec", ".meta"):
        p = os.path.join(out, f"{seq:05d}{ext}.part")
        if os.path.exists(p):
            os.replace(p, p[:-5])
    tmp = os.path.join(out, f"{seq:05d}.json.part")
    with open(tmp, "w") as f:
        json.dump(meta, f)
    os.replace(tmp, tmp[:-5])


def cmd_queries(a):
    os.makedirs(a.out, exist_ok=True)
    npzs, pqs = list_files(a.repo, ".npz"), list_files(a.repo, ".parquet")
    name = npzs[a.shard_index][:-4]
    log(f"query shard {name} ({a.shard_index} of {len(npzs)})")
    pq_remote = Remote(HF.format(repo=a.repo, path=name + ".parquet"))
    table = read_columns(pq_remote, ["text"])
    texts = table.column("text").to_pylist()
    # vocabulary: most frequent caption words in the held-out shard
    c = collections.Counter()
    for t in texts:
        c.update(set(w for w in WORD.findall((t or "").lower()) if w not in STOP))
    vocab = [w for w, _ in c.most_common(a.vocab)]
    json.dump({"words": vocab, "rows_seen": len(texts), "source_shard": name}, open(os.path.join(a.out, "vocab.json"), "w"))
    rng = np.random.default_rng(a.seed)
    good = [i for i, t in enumerate(texts) if t and len(WORD.findall(t.lower())) >= 3]
    pick = np.sort(rng.choice(good, size=a.n, replace=False))
    remote = Remote(HF.format(repo=a.repo, path=name + ".npz"))
    off, shape, dtype = npz_member(remote, a.member + ".npy")
    row = shape[1] * dtype.itemsize
    q = np.empty((a.n, shape[1]), dtype=np.float32)

    def get(k):
        i = int(pick[k])
        q[k] = np.frombuffer(remote.range(off + i * row, row), dtype=dtype).astype(np.float32)

    with cf.ThreadPoolExecutor(16) as ex:
        list(ex.map(get, range(a.n)))
    q.tofile(os.path.join(a.out, "queries.vec"))
    json.dump({"rows": a.n, "dims": int(shape[1]), "dtype": "f32", "source_shard": name, "seed": a.seed, "member": a.member},
              open(os.path.join(a.out, "queries.json"), "w"))
    log(f"wrote {a.n} queries x {shape[1]} and a {len(vocab)}-word vocabulary")


def cmd_datacomp(a):
    os.makedirs(a.out, exist_ok=True)
    vocab_words = json.load(open(a.vocab))["words"]
    vocab = {w: i for i, w in enumerate(vocab_words)}
    npzs = list_files(a.repo, ".npz")
    names = [n[:-4] for n in npzs]
    if a.exclude_last:
        names = names[:-1]
    todo = list(range(a.start, min(a.start + a.count, len(names))))
    log(f"{a.repo}: {len(names)} shards available, fetching seq {todo[0]}..{todo[-1]}")
    started = time.time(); done_bytes = 0; lock = threading.Lock()

    def one(seq):
        nonlocal done_bytes
        if os.path.exists(os.path.join(a.out, f"{seq:05d}.json")) or os.path.exists(os.path.join(a.out, f"{seq:05d}.done")):
            return 0
        wait_for_space(a.out, a.floor_file)
        name = names[seq]
        t0 = time.time()
        npz = Remote(HF.format(repo=a.repo, path=name + ".npz"))
        off, shape, dtype = npz_member(npz, "l14_img.npy")
        nbytes = shape[0] * shape[1] * dtype.itemsize
        npz.range_to_file(off, nbytes, os.path.join(a.out, f"{seq:05d}.vec.part"), a.conns)
        par = Remote(HF.format(repo=a.repo, path=name + ".parquet"))
        table = read_columns(par, ["url", "text"])
        if table.num_rows != shape[0]:
            raise ValueError(f"{name}: parquet rows {table.num_rows} != npz rows {shape[0]}")
        meta = build_meta(table, vocab, a.sources, a.max_tags)
        with open(os.path.join(a.out, f"{seq:05d}.meta.part"), "wb") as f:
            f.write(meta)
        finish(a.out, seq, {"rows": int(shape[0]), "dims": int(shape[1]), "dtype": "f16", "meta": True, "name": name})
        with lock:
            done_bytes += nbytes
            mbps = done_bytes / 1e6 / (time.time() - started)
        log(f"seq {seq} {name[:12]} rows {shape[0]} {time.time() - t0:.0f}s, avg {mbps:.1f} MB/s vectors, free {free_gb(a.out):.0f} GB")
        return nbytes

    with cf.ThreadPoolExecutor(a.workers) as ex:
        futures = {}
        it = iter(todo)
        # keep at most `workers` shards in flight, in order, so the bench always finds the next one soon
        for seq in it:
            futures[ex.submit(one, seq)] = seq
            if len(futures) >= a.workers:
                doneset, _ = cf.wait(futures, return_when=cf.FIRST_COMPLETED)
                for f in doneset:
                    f.result(); futures.pop(f)
        for f in cf.as_completed(futures):
            f.result()
    log("all shards fetched")


def cmd_fbin(a):
    os.makedirs(a.out, exist_ok=True)
    remote = Remote(a.url)
    n, d = struct.unpack("<ii", remote.range(0, 8))
    rows = min(a.rows, n)
    log(f"{a.url}: {n} x {d}, fetching {rows} rows in shards of {a.shard_rows}")
    started = time.time()
    for seq in range((rows + a.shard_rows - 1) // a.shard_rows):
        if os.path.exists(os.path.join(a.out, f"{seq:05d}.json")) or os.path.exists(os.path.join(a.out, f"{seq:05d}.done")):
            continue
        wait_for_space(a.out, a.floor_file)
        r0 = seq * a.shard_rows
        cnt = min(a.shard_rows, rows - r0)
        remote.range_to_file(8 + r0 * d * 4, cnt * d * 4, os.path.join(a.out, f"{seq:05d}.vec.part"), a.conns, chunk=32 << 20)
        finish(a.out, seq, {"rows": cnt, "dims": d, "dtype": "f32", "meta": False, "name": f"rows {r0}-{r0 + cnt}"})
        log(f"seq {seq} rows {r0}+{cnt}, avg {(r0 + cnt) * d * 4 / 1e6 / (time.time() - started):.1f} MB/s, free {free_gb(a.out):.0f} GB")


def cmd_fbin_queries(a):
    os.makedirs(a.out, exist_ok=True)
    remote = Remote(a.url)
    n, d = struct.unpack("<ii", remote.range(0, 8))
    cnt = min(a.n, n)
    data = remote.range(8, cnt * d * 4)
    open(os.path.join(a.out, "queries.vec"), "wb").write(data)
    json.dump({"rows": cnt, "dims": d, "dtype": "f32", "source": a.url}, open(os.path.join(a.out, "queries.json"), "w"))
    log(f"wrote {cnt} queries x {d}")


def main():
    p = argparse.ArgumentParser()
    sub = p.add_subparsers(dest="cmd", required=True)
    q = sub.add_parser("queries"); q.add_argument("--repo", required=True); q.add_argument("--out", required=True)
    q.add_argument("--shard-index", type=int, default=-1); q.add_argument("--n", type=int, default=1000)
    q.add_argument("--vocab", type=int, default=500); q.add_argument("--seed", type=int, default=7)
    q.add_argument("--member", default="l14_txt", help="l14_txt (text queries) or l14_img (image queries)")
    d = sub.add_parser("datacomp"); d.add_argument("--repo", required=True); d.add_argument("--out", required=True)
    d.add_argument("--vocab", required=True); d.add_argument("--start", type=int, default=0); d.add_argument("--count", type=int, required=True)
    d.add_argument("--workers", type=int, default=3); d.add_argument("--conns", type=int, default=6)
    d.add_argument("--sources", type=int, default=200); d.add_argument("--max-tags", type=int, default=18)
    d.add_argument("--exclude-last", action="store_true", help="never fetch the last shard (it holds the queries)")
    d.add_argument("--floor-file")
    f = sub.add_parser("fbin"); f.add_argument("--url", required=True); f.add_argument("--out", required=True)
    f.add_argument("--rows", type=int, required=True); f.add_argument("--shard-rows", type=int, default=1_000_000)
    f.add_argument("--conns", type=int, default=16); f.add_argument("--floor-file")
    fq = sub.add_parser("fbin-queries"); fq.add_argument("--url", required=True); fq.add_argument("--out", required=True)
    fq.add_argument("--n", type=int, default=10_000)
    a = p.parse_args()
    {"queries": cmd_queries, "datacomp": cmd_datacomp, "fbin": cmd_fbin, "fbin-queries": cmd_fbin_queries}[a.cmd](a)


if __name__ == "__main__":
    main()

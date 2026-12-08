using System.Collections.Concurrent;
using System.Diagnostics;
using Madelene.Filtering;
using Madelene.Indexing;
using Madelene.Numerics;
using Madelene.Quantization;
using Madelene.Search;
using Madelene.Storage;

namespace Madelene;

public sealed partial class VectorIndex
{
    /// <summary>Extra results kept before de-duplication so duplicates can't push hits below `limit`.</summary>
    private const int DuplicateSlack = 32;

    /// <summary>
    /// Runs a <c>$vectorSearch</c>. Approximate search scores 1-bit codes for the candidate pool, then
    /// rescores the pool with int8 vectors; the write buffer is always scored exactly.
    /// </summary>
    /// <exception cref="FilterNotSupportedException">The filter references a field that is not indexed as a filter.</exception>
    public VectorSearchResult Search(VectorSearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        if (request.Path != Definition.VectorPath)
            throw new VectorSearchRequestException($"path '{request.Path}' does not match the index vector path '{Definition.VectorPath}'.");
        if (request.QueryVector.Length != Definition.Dimensions)
            throw new VectorSearchRequestException($"queryVector has {request.QueryVector.Length} dimensions, the index expects {Definition.Dimensions}.");
        ValidateFilterPaths(request.Filter);

        var sw = Stopwatch.StartNew();
        var query = (float[])request.QueryVector.Clone();
        if (Definition.Similarity == VectorSimilarity.Cosine)
            VectorMath.NormalizeInPlace(query);

        // Pin every segment of one consistent snapshot. If a segment was retired and closed between
        // reading the snapshot and pinning it, a newer snapshot (with its replacement) exists: retry.
        IndexState state;
        var segments = new List<Segment>();
        while (true)
        {
            ThrowIfDisposed(); // a disposed index has only closed segments; don't spin
            state = _state;
            var complete = true;
            foreach (var seg in state.Segments)
            {
                if (seg.TryAddRef())
                {
                    segments.Add(seg);
                    continue;
                }

                complete = false;
                break;
            }

            if (complete)
                break;
            foreach (var seg in segments)
                seg.Release();
            segments.Clear();
        }

        try
        {
            return Execute(request, query, state, segments, sw);
        }
        finally
        {
            foreach (var seg in segments)
                seg.Release();
        }
    }

    private VectorSearchResult Execute(VectorSearchRequest request, float[] query, IndexState state, List<Segment> segments, Stopwatch sw)
    {
        var options = Definition.Options;
        var (lower, upper) = TimeBounds(request.Filter, Definition.TimePath);

        var rotated = new float[Definition.Dimensions];
        _rotation.Apply(query, rotated);
        var lut = new float[BinaryCodec.CodeBytes(Definition.Dimensions) * 256];
        var querySum = BinaryCodec.BuildLookup(rotated, lut);
        var intQuery = options.ScanQueryBits != 0 ? new IntQuery(rotated, options.ScanQueryBits) : null;
        var codeDots = _codebook.QueryDots(query);

        var phase = Stopwatch.StartNew();

        // ---- filter: prune by time, then evaluate the filter into row masks (minus tombstones), segments in parallel
        var inRange = new List<Segment>(segments.Count);
        foreach (var seg in segments)
            if ((lower == null && upper == null) || seg.OverlapsTime(lower, upper))
                inRange.Add(seg);
        var pruned = segments.Count - inRange.Count;

        var evaluated = new (Bitset? Mask, int Matched)[inRange.Count];
        Parallel.For(0, inRange.Count, i =>
        {
            var seg = inRange[i];
            var mask = new SegmentFilterEvaluator(seg, Definition.TimePath).Evaluate(request.Filter);
            if (seg.DeletedRows > 0)
            {
                mask ??= new Bitset(seg.Rows, fill: true);
                mask.AndNot(seg.Tombstones);
            }

            evaluated[i] = (mask, mask?.Count() ?? seg.Rows);
        });

        var candidatesBySegment = new List<(Segment Segment, Bitset? Mask, int Matched)>();
        long matchedTotal = 0;
        for (var i = 0; i < inRange.Count; i++)
        {
            if (evaluated[i].Matched == 0)
                continue;
            matchedTotal += evaluated[i].Matched;
            candidatesBySegment.Add((inRange[i], evaluated[i].Mask, evaluated[i].Matched));
        }

        // The 1-bit pool that gets int8-rescored: numCandidates, raised to the floor and to a fraction of the
        // matching rows (more rows crowd the top-k boundary). Capped at MongoDB's 10,000, or at
        // RescorePoolPerLimit × limit when that is larger, so large limits still get a deep enough pool.
        var poolCap = System.Math.Max(VectorSearchRequest.MaxCandidates, (long)request.Limit * options.RescorePoolPerLimit);
        var poolSize = request.Exact
            ? request.Limit + DuplicateSlack
            : (int)System.Math.Min(poolCap, System.Math.Max(
                System.Math.Max(request.NumCandidates!.Value, options.MinRescorePool),
                (long)(matchedTotal * options.RescorePoolFraction)));

        var filterMs = phase.Elapsed.TotalMilliseconds;
        phase.Restart();

        // ---- plan: flat scan for small or exact segments; one shared IVF probe budget for the rest
        var (work, flat, ivf) = Plan(request, query, candidatesBySegment, poolSize);

        var planMs = phase.Elapsed.TotalMilliseconds;
        phase.Restart();

        // ---- stage 1: score codes (or int8 when exact) across all work items in parallel. Rows are keyed by plan
        // order (work item, row), which breaks ties at the pool boundary deterministically.
        var pool = new ScanPool(poolSize);
        long scored = 0;
        Parallel.ForEach(work, () => (Pool: pool.CreateLocal(), Scored: 0L), (item, _, index, local) =>
        {
            var itemKey = index << 32;
            local.Scored += request.Exact
                ? ScanExact(item, itemKey, query, codeDots, pool, local.Pool)
                : ScanCodes(item, itemKey, lut, querySum, intQuery, pool, local.Pool);
            return local;
        }, local =>
        {
            pool.Complete(local.Pool);
            Interlocked.Add(ref scored, local.Scored);
        });

        var (poolKeys, poolScores) = pool.Select();
        var candidates = new List<(Candidate Candidate, float Score)>(poolKeys.Length);
        for (var i = 0; i < poolKeys.Length; i++)
            candidates.Add((new Candidate(work[(int)(poolKeys[i] >> 32)].Segment, (int)poolKeys[i], null), poolScores[i]));

        var scanMs = phase.Elapsed.TotalMilliseconds;
        phase.Restart();

        // ---- stage 2: rescore the pool with int8 vectors
        var final = new TopK(request.Limit + DuplicateSlack);
        var rescored = 0;
        if (request.Exact)
        {
            foreach (var (candidate, score) in candidates)
                final.Add(score, candidate);
        }
        else
        {
            rescored = candidates.Count;
            var rescoredScores = new float[candidates.Count];
            var storageOrder = StorageOrder(candidates, options.RescorePrefetchMinCandidates);
            // Contiguous slices of the storage order per task, so each thread reads its vectors in ascending address order.
            var slice = System.Math.Max(64, storageOrder.Length / (4 * Environment.ProcessorCount) + 1);
            if (storageOrder.Length > 0)
                Parallel.ForEach(Partitioner.Create(0, storageOrder.Length, slice), range =>
            {
                for (var j = range.Item1; j < range.Item2; j++)
                {
                    var i = storageOrder[j];
                    rescoredScores[i] = RescoreInt8(candidates[i].Candidate, query, codeDots);
                }
            });
            for (var i = 0; i < candidates.Count; i++)
                final.Add(rescoredScores[i], candidates[i].Candidate);
        }

        var rescoreMs = phase.Elapsed.TotalMilliseconds;
        phase.Restart();

        // ---- the write buffer, scored exactly
        var memMatched = 0;
        var memTop = new TopK(request.Limit + DuplicateSlack);
        state.Active.Search(query, request.Filter, Definition.TimePath, memTop, ref memMatched);
        foreach (var frozen in state.Frozen)
            frozen.Search(query, request.Filter, Definition.TimePath, memTop, ref memMatched);

        var bufferMs = phase.Elapsed.TotalMilliseconds;

        // ---- resolve ids and de-duplicate before cutting to `limit`. An upsert can briefly be visible both
        // as the old segment row and the new buffer row; the buffer copy is the newer one and wins.
        var best = new Dictionary<string, (float Score, bool FromBuffer)>(StringComparer.Ordinal);
        foreach (var (candidate, score) in memTop.ToDescending())
            best.TryAdd(candidate.Mem!.Id, (score, true));
        foreach (var (candidate, score) in final.ToDescending())
        {
            var id = candidate.Segment!.GetId(candidate.Row);
            if (!best.TryGetValue(id, out var existing))
                best[id] = (score, false);
            else if (!existing.FromBuffer && score > existing.Score)
                best[id] = (score, false);
        }

        var hits = best
            .OrderByDescending(kv => kv.Value.Score)
            .Take(request.Limit)
            .Select(kv => new VectorSearchHit(kv.Key, (1.0 + kv.Value.Score) / 2.0))
            .ToList();

        return new VectorSearchResult(hits, new SearchStats
        {
            SegmentsTotal = segments.Count,
            SegmentsPrunedByTime = pruned,
            SegmentsFlat = flat,
            SegmentsIvf = ivf,
            RowsMatchedByFilter = matchedTotal,
            RowsScored = scored,
            RowsRescored = rescored,
            MemTableRowsMatched = memMatched,
            ElapsedMs = sw.Elapsed.TotalMilliseconds,
            FilterMs = filterMs,
            PlanMs = planMs,
            ScanMs = scanMs,
            RescoreMs = rescoreMs,
            BufferMs = bufferMs,
        });
    }

    /// <summary>
    /// Chooses the rows to scan. Exact queries, single-list segments and segments with at most
    /// <see cref="MadeleneIndexOptions.ExactScanThreshold"/> matching rows (or at most
    /// <see cref="MadeleneIndexOptions.FlatScanFraction"/> of their rows) are scanned whole. The other segments
    /// share one IVF probe budget: lists are ranked by their centroid's similarity to the query across all of
    /// them and taken best-first until they hold <see cref="MadeleneIndexOptions.ProbeCandidateFactor"/> × pool
    /// matching rows and at least the list floor (<see cref="MadeleneIndexOptions.ProbeFraction"/> × IVF lists ÷
    /// √effective segments, see <see cref="ListsPerProbeFraction"/>). The scan therefore grows with the pool and
    /// slowly with the index size, and doesn't depend on how compaction split the rows into segments. With
    /// <see cref="MadeleneIndexOptions.ProbeDistanceRatio"/> the floor is raised, per query, to the number of lists
    /// nearly as close as the nearest one (capped at <see cref="MadeleneIndexOptions.MaxProbeFraction"/> in the same
    /// units). Centroid scoring runs per segment in parallel.
    /// </summary>
    private (List<WorkItem> Work, int Flat, int Ivf) Plan(VectorSearchRequest request, float[] query,
        List<(Segment Segment, Bitset? Mask, int Matched)> candidates, int poolSize)
    {
        var options = Definition.Options;
        var n = candidates.Count;
        var isFlat = new bool[n];
        for (var i = 0; i < n; i++)
        {
            var (seg, _, matched) = candidates[i];
            isFlat[i] = request.Exact || seg.Clusters == 1 || matched <= options.ExactScanThreshold
                        || matched <= options.FlatScanFraction * seg.LiveRows;
        }

        // Similarity of the query to every centroid, and each IVF segment's lists in best-first order. A segment
        // scanned flat needs a list's centroid dot only for the 1-bit estimates of rows it scans: not for lists its
        // mask leaves empty (most lists under a selective filter: ~200k centroid dots at 100M rows otherwise), and
        // not at all for exact search, which scores int8. Its empty lists get no work items either.
        var dots = new float[n][];
        var order = new int[n][];
        var scanList = new bool[n][];
        Parallel.For(0, n, i =>
        {
            var (seg, mask, _) = candidates[i];
            var d = new float[seg.Clusters];
            dots[i] = d;
            if (isFlat[i])
            {
                var scan = new bool[seg.Clusters];
                for (var c = 0; c < seg.Clusters; c++)
                {
                    scan[c] = mask == null || mask.AnySet(seg.ClusterOffsets[c], seg.ClusterOffsets[c + 1]);
                    if (scan[c] && !request.Exact)
                        d[c] = VectorMath.Dot(query, seg.Centroids.AsSpan(c * seg.Dimensions, seg.Dimensions));
                }

                scanList[i] = scan;
                return;
            }

            for (var c = 0; c < seg.Clusters; c++)
                d[c] = VectorMath.Dot(query, seg.Centroids.AsSpan(c * seg.Dimensions, seg.Dimensions));
            var keys = new float[seg.Clusters];
            var lists = new int[seg.Clusters];
            for (var c = 0; c < seg.Clusters; c++)
            {
                keys[c] = -d[c];
                lists[c] = c;
            }

            Array.Sort(keys, lists);
            order[i] = lists;
        });

        var work = new List<WorkItem>();
        int flat = 0, ivf = 0;
        long ivfLists = 0, ivfMatched = 0, ivfRows = 0;
        for (var i = 0; i < n; i++)
        {
            if (isFlat[i])
            {
                flat++;
                var (seg, mask, _) = candidates[i];
                for (var c = 0; c < seg.Clusters; c++)
                    if (scanList[i][c])
                        AddList(work, seg, mask, c, dots[i][c]);
            }
            else
            {
                ivf++;
                ivfLists += candidates[i].Segment.Clusters;
                ivfMatched += candidates[i].Matched;
                ivfRows += candidates[i].Segment.LiveRows;
            }
        }

        if (ivf == 0)
            return (work, flat, ivf);

        var listsPerFraction = ListsPerProbeFraction(ivfLists, ivf, ivfRows, options.ProbeSegmentRows);
        var floor = (long)System.Math.Ceiling(options.ProbeFraction * listsPerFraction);
        if (options.ProbeDistanceRatio > 0)
            floor = System.Math.Max(floor, System.Math.Min(
                NearlyNearestLists(query, dots, isFlat, options.ProbeDistanceRatio),
                (long)System.Math.Ceiling(options.MaxProbeFraction * listsPerFraction)));
        floor = FilteredFloor(floor, ivfMatched, ivfRows, options.FilteredProbeBoost);
        var target = poolSize * options.ProbeCandidateFactor;
        var heap = new PriorityQueue<(int Segment, int Rank), float>(ivf);
        for (var i = 0; i < n; i++)
            if (!isFlat[i])
                heap.Enqueue((i, 0), -dots[i][order[i][0]]);

        double gathered = 0;
        long taken = 0;
        while (heap.TryDequeue(out var next, out _))
        {
            var (i, rank) = next;
            var (seg, mask, _) = candidates[i];
            var c = order[i][rank];
            int start = seg.ClusterOffsets[c], end = seg.ClusterOffsets[c + 1];
            gathered += mask == null ? end - start : mask.CountRange(start, end);
            taken++;
            AddList(work, seg, mask, c, dots[i][c]);
            if (rank + 1 < seg.Clusters)
                heap.Enqueue((i, rank + 1), -dots[i][order[i][rank + 1]]);
            if (gathered >= target && taken >= floor)
                break;
        }

        return (work, flat, ivf);
    }

    /// <summary>
    /// The list floor for a filter that matches <paramref name="matched"/> of <paramref name="rows"/> rows in the
    /// IVF segments: × min(rows / matched, boost), so the matching rows scored stay at most the unfiltered floor's.
    /// </summary>
    internal static long FilteredFloor(long floor, long matched, long rows, double boost)
    {
        if (boost <= 1 || matched <= 0 || matched >= rows)
            return floor;
        var multiplier = System.Math.Min((double)rows / matched, boost);
        return (long)System.Math.Ceiling(floor * multiplier);
    }

    /// <summary>
    /// Lists per unit of <see cref="MadeleneIndexOptions.ProbeFraction"/>: IVF lists ÷ √(effective segments). The
    /// effective count is the IVF segments, but at most rows ÷ <paramref name="segmentRows"/> and at least 1, so
    /// segments smaller than <paramref name="segmentRows"/> are counted as if merged to that size. Lists per segment
    /// grow as √rows, so the floor then scans ProbeFraction × rows ÷ √(rows ÷ segmentRows) rows whatever the
    /// split (per-list skew aside). With plain √segments, 100M rows in 100 segments of 1M scanned a third of the
    /// rows that 10 segments of 10M did. 0 (or segments of at least that size): lists ÷ √segments.
    /// </summary>
    internal static double ListsPerProbeFraction(long lists, int segments, long rows, long segmentRows)
    {
        double effective = segments;
        if (segmentRows > 0)
            effective = System.Math.Clamp((double)rows / segmentRows, 1, segments);
        return lists / System.Math.Sqrt(effective);
    }

    /// <summary>
    /// Counts the IVF lists (across the non-flat segments) whose centroid is within (1 + ratio) × the distance of
    /// the nearest one. Centroids are unit vectors, so distance² = |q|² + 1 − 2·dot.
    /// </summary>
    internal static long NearlyNearestLists(float[] query, float[][] dots, bool[] isFlat, double ratio)
    {
        var qq = (double)VectorMath.Dot(query, query);
        var best = double.NegativeInfinity;
        for (var i = 0; i < dots.Length; i++)
            if (!isFlat[i])
                foreach (var d in dots[i])
                    best = System.Math.Max(best, d);

        var nearest = System.Math.Max(qq + 1 - 2 * best, 0);
        var limit = (1 + ratio) * (1 + ratio) * nearest;
        // distance² ≤ limit  ⇔  dot ≥ (qq + 1 − limit) / 2
        var minDot = (qq + 1 - limit) / 2;
        long count = 0;
        for (var i = 0; i < dots.Length; i++)
            if (!isFlat[i])
                foreach (var d in dots[i])
                    if (d >= minDot)
                        count++;
        return count;
    }

    private static void AddList(List<WorkItem> work, Segment seg, Bitset? mask, int cluster, float centreDot)
    {
        for (var start = seg.ClusterOffsets[cluster]; start < seg.ClusterOffsets[cluster + 1]; start += MaxRangeRows)
        {
            var end = System.Math.Min(start + MaxRangeRows, seg.ClusterOffsets[cluster + 1]);
            work.Add(new WorkItem(seg, mask, start, end, centreDot));
        }
    }

    /// <summary>Rows of a work item fetched per batch (set bits of the mask, or every row).</summary>
    private const int RowBatch = 256;

    /// <summary>Fills <paramref name="rows"/> with the item's next rows from <paramref name="position"/>: the mask's
    /// set bits a word at a time, or consecutive rows without a mask. Returns the count (0: done).</summary>
    private static int NextRows(WorkItem item, ref int position, Span<int> rows)
    {
        if (item.Mask != null)
            return item.Mask.CollectSet(ref position, item.End, rows);
        var count = System.Math.Min(rows.Length, item.End - position);
        for (var i = 0; i < count; i++)
            rows[i] = position + i;
        position += count;
        return count;
    }

    private static unsafe long ScanCodes(WorkItem item, long itemKey, float[] lut, float querySum, IntQuery? intQuery, ScanPool pool, ScanPool.Local local)
    {
        var seg = item.Segment;
        var codeBytes = seg.CodeBytes;
        var codes = seg.CodesPointer;
        var twoBit = seg.Meta.CodeBits == 2;
        var planeBytes = codeBytes / seg.Meta.CodeBits;
        var qSum = intQuery?.QuantizedSum ?? querySum;
        var factors = seg.Factors;
        Span<int> rows = stackalloc int[RowBatch];
        long scored = 0;
        var min = System.Math.Max(local.Floor, pool.Floor);
        var position = item.Start;
        fixed (float* table = lut)
        fixed (byte* planes = intQuery?.Planes)
        {
            int count;
            while ((count = NextRows(item, ref position, rows)) > 0)
            {
                scored += count;
                for (var i = 0; i < count; i++)
                {
                    var row = rows[i];
                    var code = codes + (long)row * codeBytes;
                    // 1-bit: f·(2·S − Q). 2-bit, levels 2L−3 with L = 2·sign + low bit: f·(4·S_sign + 2·S_low − 3·Q).
                    var sign = intQuery == null ? BinaryCodec.SumSetBits(code, planeBytes, table) : intQuery.SumSetBits(code, planes);
                    float estimate;
                    if (twoBit)
                    {
                        var low = intQuery == null
                            ? BinaryCodec.SumSetBits(code + planeBytes, planeBytes, table)
                            : intQuery.SumSetBits(code + planeBytes, planes);
                        estimate = item.CentreDot + factors[row] * (4f * sign + 2f * low - 3f * qSum);
                    }
                    else
                    {
                        estimate = item.CentreDot + factors[row] * (2f * sign - qSum);
                    }
                    if (estimate >= min) // false for NaN
                    {
                        if (local.Add(estimate, itemKey | (uint)row))
                            pool.Raise(local.Floor);
                        min = System.Math.Max(local.Floor, pool.Floor);
                    }
                }
            }
        }

        return scored;
    }

    private static long ScanExact(WorkItem item, long itemKey, float[] query, float[] codeDots, ScanPool pool, ScanPool.Local local)
    {
        var seg = item.Segment;
        Span<int> rows = stackalloc int[RowBatch];
        long scored = 0;
        var min = System.Math.Max(local.Floor, pool.Floor);
        var position = item.Start;
        int count;
        while ((count = NextRows(item, ref position, rows)) > 0)
        {
            scored += count;
            for (var i = 0; i < count; i++)
            {
                var row = rows[i];
                var score = RescoreInt8(new Candidate(seg, row, null), query, codeDots);
                if (score >= min)
                {
                    if (local.Add(score, itemKey | (uint)row))
                        pool.Raise(local.Floor);
                    min = System.Math.Max(local.Floor, pool.Floor);
                }
            }
        }

        return scored;
    }

    /// <summary>
    /// The candidates' indexes in storage order (segment, row), and, for pools of at least
    /// <paramref name="prefetchMin"/> candidates (0: never), a batched OS read-ahead of their int8 vectors.
    /// </summary>
    private static unsafe int[] StorageOrder(List<(Candidate Candidate, float Score)> candidates, int prefetchMin)
    {
        var n = candidates.Count;
        var keys = new long[n];
        var order = new int[n];
        for (var i = 0; i < n; i++)
        {
            var c = candidates[i].Candidate;
            keys[i] = (c.Segment!.Id << 31) | (uint)c.Row;
            order[i] = i;
        }

        Array.Sort(keys, order);
        if (prefetchMin > 0 && n >= prefetchMin)
        {
            var ranges = new (nint, int)[n];
            for (var j = 0; j < n; j++)
            {
                var c = candidates[order[j]].Candidate;
                var dims = c.Segment!.Dimensions;
                ranges[j] = ((nint)(c.Segment.Vectors + (long)c.Row * dims), dims);
            }

            MemoryPrefetch.Prefetch(ranges);
        }

        return order;
    }

    /// <summary>
    /// q·x = q·c + q·(x − c): the int8 vector holds the residual from codebook centroid c (<paramref name="codeDots"/>
    /// holds q·c per reference, 0 for a plain int8 row).
    /// </summary>
    private static unsafe float RescoreInt8(Candidate candidate, float[] query, float[] codeDots)
    {
        var seg = candidate.Segment!;
        var dims = seg.Dimensions;
        var row = candidate.Row;
        var residual = new ReadOnlySpan<sbyte>(seg.Vectors + (long)row * dims, dims);
        return codeDots[seg.Refs[row]] + seg.Scales[row] * VectorMath.DotInt8(query, residual);
    }

    private void ValidateFilterPaths(FilterNode node)
    {
        switch (node)
        {
            case AndNode and: foreach (var c in and.Children) ValidateFilterPaths(c); break;
            case OrNode or: foreach (var c in or.Children) ValidateFilterPaths(c); break;
            case NorNode nor: foreach (var c in nor.Children) ValidateFilterPaths(c); break;
            case NotNode not: ValidateFilterPaths(not.Child); break;
            case InNode @in when !Definition.IsFilterable(@in.Path):
            case RangeNode range when !Definition.IsFilterable(range.Path):
                var path = node is InNode i ? i.Path : ((RangeNode)node).Path;
                throw new FilterNotSupportedException($"Path '{path}' needs to be indexed as filter in index '{Definition.Name}'.");
        }
    }

    /// <summary>Conservative [lower, upper] time bounds implied by the filter, used only for segment pruning.</summary>
    internal static (long? Lower, long? Upper) TimeBounds(FilterNode node, string? timePath)
    {
        if (timePath == null)
            return (null, null);
        switch (node)
        {
            case RangeNode range when range.Path == timePath:
                return (range.Lower is { Kind: Model.FieldKind.Date } lo ? (long)lo.Number : null,
                        range.Upper is { Kind: Model.FieldKind.Date } hi ? (long)hi.Number : null);
            case InNode @in when @in.Path == timePath && @in.Values.Count > 0 && @in.Values.All(v => v.Kind == Model.FieldKind.Date):
                return ((long)@in.Values.Min(v => v.Number), (long)@in.Values.Max(v => v.Number));
            case AndNode and:
                long? lower = null, upper = null;
                foreach (var child in and.Children)
                {
                    var (l, u) = TimeBounds(child, timePath);
                    if (l != null)
                        lower = lower == null ? l : System.Math.Max(lower.Value, l.Value);
                    if (u != null)
                        upper = upper == null ? u : System.Math.Min(upper.Value, u.Value);
                }

                return (lower, upper);
            default:
                return (null, null);
        }
    }

    private sealed record WorkItem(Segment Segment, Bitset? Mask, int Start, int End, float CentreDot);
}

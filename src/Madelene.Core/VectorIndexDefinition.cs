using System.Text.Json;
using System.Text.Json.Nodes;
using Madelene.Filtering;

namespace Madelene;

public enum VectorSimilarity
{
    Cosine,
    DotProduct,
}

/// <summary>Engine tuning knobs. Defaults target 768-d CLIP-like embeddings on NVMe.</summary>
public sealed record MadeleneIndexOptions
{
    /// <summary>Width of a time bucket. Segments never span buckets, so time filters prune whole segments.</summary>
    public TimeSpan Bucket { get; init; } = TimeSpan.FromDays(1);

    /// <summary>Rows buffered in memory before they are sealed into an immutable segment.</summary>
    public int SealRows { get; init; } = 250_000;

    /// <summary>Segments at or above this size get an IVF layer; smaller ones are scanned flat.</summary>
    public int IvfMinRows { get; init; } = 1_000_000;

    /// <summary>IVF list count = factor × √rows.</summary>
    public double IvfListsPerSqrtRow { get; init; } = 2.0;

    /// <summary>
    /// Floor on the IVF lists probed per query, as a fraction of one segment's lists. The searched IVF segments
    /// share one budget: the floor is this × IVF lists searched ÷ √(effective segments), where the effective
    /// segment count is the IVF segments searched, but at most their rows ÷ <see cref="ProbeSegmentRows"/> (and at least 1).
    /// </summary>
    public double ProbeFraction { get; init; } = 0.1;

    /// <summary>
    /// Segment size the probe floor assumes. IVF segments smaller than this are counted as if they were merged into
    /// segments of this many rows, so a query scans about the same share of the rows whether compaction left
    /// 10 segments of 10M rows or 100 of 1M. Without it the floor's share falls as 1/√segments: at 100M rows, 1M-row
    /// segments scanned a third of the rows that 10M-row segments did, and unfiltered text→image recall@24 fell from
    /// 0.900 to 0.733. Segments at or above this size are unaffected (1B rows in 10M-row segments, for one).
    /// 0 turns it off (the 0.3.0 floor).
    /// </summary>
    public long ProbeSegmentRows { get; init; } = 10_000_000;

    /// <summary>
    /// Adaptive probing: also probe every list whose centroid is within (1 + this) × the distance of the query's
    /// nearest centroid (SPANN's query-aware pruning), up to <see cref="MaxProbeFraction"/>. A query that sits
    /// close to one centroid probes few lists; one that is about equally far from many (a CLIP text query against
    /// image vectors) probes more. 0 (the default) turns it off; <see cref="ProbeFraction"/> stays the minimum.
    /// Raise it for cross-modal recall. At 0.1 on 100M DataComp CLIP vectors, unfiltered text→image recall@24 rose
    /// from 0.733 to 0.886 for 11 ms more p50 and 10–14 % less throughput. At 1B rows (index larger than RAM) it
    /// rose from 0.80 to 0.88–0.90, but p50 went from 0.43 s to about 1.2 s. Image→image queries probe almost no extra lists.
    /// </summary>
    public double ProbeDistanceRatio { get; init; }

    /// <summary>Cap on adaptive probing, in the same units as <see cref="ProbeFraction"/>.</summary>
    public double MaxProbeFraction { get; init; } = 0.5;

    /// <summary>
    /// Filtered IVF probing: when the filter matches a fraction s of the IVF segments' rows, the list floor
    /// (<see cref="ProbeFraction"/>, raised by <see cref="ProbeDistanceRatio"/>) is multiplied by min(1 / s, this).
    /// A filtered probe scores only the matching rows of a list, so up to 1 / s the query scores no more rows than
    /// an unfiltered one at the floor, while it reaches deeper lists, where matches of an attribute that clusters
    /// away from the query sit. 1 or less turns it off; unfiltered queries are not affected.
    /// Off by default: it pays off when queries come from a different modality than the stored vectors (text queries
    /// over image embeddings), where 2 to 4 recovers most of the gap to exact search; same-modality queries gain nothing
    /// and score more rows.
    /// </summary>
    public double FilteredProbeBoost { get; init; } = 1.0;

    /// <summary>Lists are probed (best-first across all searched segments) until they hold this × the rescore pool matching rows.</summary>
    public double ProbeCandidateFactor { get; init; } = 8.0;

    /// <summary>
    /// Floor on the 1-bit candidate pool that gets int8-rescored (numCandidates is raised to this, capped at 10,000).
    /// 1-bit estimates are noisy when top-k margins are thin (CLIP text→image), and rescoring is cheap.
    /// </summary>
    public int MinRescorePool { get; init; } = 1_000;

    /// <summary>The rescore pool is also raised to this fraction of the rows that match the filter.</summary>
    public double RescorePoolFraction { get; init; } = 0.001;

    /// <summary>
    /// The rescore pool is capped at 10,000 (MongoDB's numCandidates limit) or at this × limit, whichever is larger,
    /// so queries with a large limit still rescore a deep enough pool.
    /// </summary>
    public int RescorePoolPerLimit { get; init; } = 64;

    /// <summary>
    /// Pools of at least this many candidates ask the OS to read their int8 vectors in one batch before rescoring
    /// (Windows; see <see cref="Storage.MemoryPrefetch"/>). 0 (the default) turns it off. Candidates are rescored in
    /// storage order either way. Off by default because it measured slower at 100M on NVMe: with a 10,000-candidate
    /// pool, cold rescoring took 60 ms with the prefetch and 36 ms without, and warm rescoring took 3.0 ms and 0.9 ms.
    /// </summary>
    public int RescorePrefetchMinCandidates { get; init; }

    /// <summary>
    /// How the rotated query is held when codes are scored. 0: float32, summed with a 96 KB per-byte lookup table.
    /// 4–8: quantized to that many bits per dimension and scored with AND + popcount over that many bit-planes
    /// (RaBitQ's query quantization). Default 6: at 100M it matches the float table's recall (text 0.887 vs 0.886, image 0.896)
    /// with +16–27 % throughput; 4 bits is a little faster but costs ~0.002 text recall.
    /// </summary>
    public int ScanQueryBits { get; init; } = 6;

    /// <summary>
    /// Bits per dimension of the stored scan codes. 1: RaBitQ sign codes (96 B at 768 dims). 2: sign plus a magnitude
    /// bit, levels {-3,-1,1,3}·δ with a per-vector threshold fitted to maximise cosine (192 B). Applies to segments
    /// built after it is set: +96 B per vector, ~1.8× scan cost, text recall +0.005–0.016 at 20M.
    /// </summary>
    public int CodeBits { get; init; } = 1;

    /// <summary>If a segment has this few rows matching the filter, scan them all instead of probing.</summary>
    public int ExactScanThreshold { get; init; } = 100_000;

    /// <summary>
    /// Also scan a segment's matching rows whole when the filter matches at most this fraction of its rows.
    /// 0, the default, turns it off. Set it only when the index's codes fit in memory. It raises recall for
    /// selective filters on large segments, but the work grows with segment size, and on an index larger than RAM
    /// the matching rows are scattered, so the scan reads nearly every page of the segment's codes. At 1B rows
    /// (10M-row segments, 932 GB on 64 GB of RAM), 0.05 sent a 2.95 % filter flat through every segment: 29.9 s
    /// per query instead of 0.6 s (recall 0.974 vs 0.933).
    /// </summary>
    public double FlatScanFraction { get; init; }

    /// <summary>
    /// Threads that build merged segments during compaction (k-means, encoding). They run on their own
    /// scheduler at below-normal priority, not the shared thread pool, so searches and the host's async work keep
    /// running. 0 means all logical processors (with half, a 10M-row bucket merged 61 % slower and searches were no
    /// faster).
    /// </summary>
    public int CompactionThreads { get; init; }

    /// <summary>
    /// Sealed write buffers waiting to be built into segments in the background. A writer that would exceed
    /// it waits for the oldest seal (back-pressure: a writer that outruns sealing can wait over a second). Each pending
    /// buffer stays searchable (exactly) until its segment is published, and holds <see cref="SealRows"/> × 4 B × dims.
    /// </summary>
    public int MaxPendingSeals { get; init; } = 3;

    /// <summary>
    /// Pending seals built at the same time. One build runs at ~100k rows/s on 768-d vectors, mostly serial work
    /// (postings, ids, file writes), which capped one writer's ingest and made it wait at
    /// <see cref="MaxPendingSeals"/>. Values above <see cref="MaxPendingSeals"/> have no effect. With 3 / 3 instead
    /// of 2 / 2, the slowest insert of a 100M ingest at full speed fell from 2.2 s to 1.2 s.
    /// </summary>
    public int SealThreads { get; init; } = 3;

    /// <summary>Compaction merges a bucket once it has this many segments.</summary>
    public int MergeFactor { get; init; } = 4;

    /// <summary>Compaction rewrites a segment once this fraction of its rows are deleted.</summary>
    public double TombstoneRewriteRatio { get; init; } = 0.2;

    /// <summary>
    /// After each merge, run a compacting garbage collection that returns the merge's memory to the OS.
    /// Turn off if the host process manages GC itself.
    /// </summary>
    public bool ReleaseMemoryAfterCompaction { get; init; } = true;

    /// <summary>
    /// How the collection after a compaction runs (when <see cref="ReleaseMemoryAfterCompaction"/> is on).
    /// <see cref="CompactionGcMode.Compacting"/> is blocking and returns the most memory at once, but pauses every
    /// thread (0.2–0.45 s after compacting 20M–100M rows). <see cref="CompactionGcMode.Background"/> runs a
    /// non-blocking gen-2 collection: no final pause, but ~4–5 GB stays committed after a 20M compaction until the
    /// GC decommits the freed regions over the following collections.
    /// </summary>
    public CompactionGcMode CompactionGc { get; init; } = CompactionGcMode.Compacting;

    /// <summary>Seed for the random rotation. Persisted, so it only matters at index creation.</summary>
    public int RotationSeed { get; init; } = 0x4D41444C;
}

/// <summary>
/// Definition of one vector index. Mirrors a MongoDB vector search index definition:
/// <code>
/// { "fields": [ { "type": "vector", "path": "...", "numDimensions": 768, "similarity": "cosine" },
///               { "type": "filter", "path": "tenantId" }, ... ],
///   "madelene": { "timeField": "timestamp", "bucket": "1.00:00:00", ... } }
/// </code>
/// </summary>
public sealed record VectorIndexDefinition
{
    private static readonly JsonSerializerOptions __json = new() { WriteIndented = true };

    public required string Name { get; init; }
    public required string VectorPath { get; init; }
    public required int Dimensions { get; init; }
    public VectorSimilarity Similarity { get; init; } = VectorSimilarity.Cosine;
    public IReadOnlyList<string> FilterPaths { get; init; } = [];

    /// <summary>Optional date field used for bucketing and range pruning. Stored as a column, not as terms.</summary>
    public string? TimePath { get; init; }

    public MadeleneIndexOptions Options { get; init; } = new();

    public bool IsFilterable(string path) => path == TimePath || FilterPaths.Contains(path, StringComparer.Ordinal);

    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(VectorPath);
        if (Dimensions is < 8 or > 8192)
            throw new ArgumentOutOfRangeException(nameof(Dimensions), Dimensions, "numDimensions must be between 8 and 8192.");
        if (Options.SealRows < 1 || Options.IvfMinRows < 2 || Options.MergeFactor < 2 || Options.MaxPendingSeals < 1 || Options.SealThreads < 1
            || Options.CompactionThreads < 0 || Options.FlatScanFraction is < 0 or > 1
            || Options.ProbeDistanceRatio < 0 || Options.MaxProbeFraction < 0 || Options.FilteredProbeBoost < 0 || Options.ProbeSegmentRows < 0 || Options.RescorePrefetchMinCandidates < 0 || Options.ScanQueryBits is not (0 or (>= 4 and <= 8)) || Options.CodeBits is not (1 or 2))
            throw new ArgumentException("Invalid index options.");
    }

    /// <summary>Parses a MongoDB-style vector index definition (plus the optional "madelene" block).</summary>
    public static VectorIndexDefinition FromJson(string name, string json)
    {
        var root = JsonNode.Parse(json)?.AsObject() ?? throw new VectorSearchRequestException("Index definition must be a JSON object.");
        var fields = root["fields"]?.AsArray() ?? throw new VectorSearchRequestException("Index definition needs 'fields'.");

        string? vectorPath = null;
        var dims = 0;
        var similarity = VectorSimilarity.Cosine;
        var filters = new List<string>();
        foreach (var field in fields)
        {
            var type = field?["type"]?.GetValue<string>();
            var path = field?["path"]?.GetValue<string>() ?? throw new VectorSearchRequestException("Every field needs a 'path'.");
            switch (type)
            {
                case "vector":
                    if (vectorPath != null)
                        throw new VectorSearchRequestException("Only one vector field per index is supported.");
                    vectorPath = path;
                    dims = field!["numDimensions"]?.GetValue<int>() ?? throw new VectorSearchRequestException("Vector field needs numDimensions.");
                    similarity = (field["similarity"]?.GetValue<string>() ?? "cosine") switch
                    {
                        "cosine" => VectorSimilarity.Cosine,
                        "dotProduct" => VectorSimilarity.DotProduct,
                        var other => throw new FilterNotSupportedException($"Similarity '{other}' is not supported (cosine, dotProduct)."),
                    };
                    break;
                case "filter":
                    filters.Add(path);
                    break;
                default:
                    throw new VectorSearchRequestException($"Unknown field type '{type}'.");
            }
        }

        var options = new MadeleneIndexOptions();
        string? timePath = null;
        if (root["madelene"] is JsonObject m)
        {
            timePath = m["timeField"]?.GetValue<string>();
            options = options with
            {
                Bucket = m["bucket"] is { } b ? TimeSpan.Parse(b.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture) : options.Bucket,
                SealRows = m["sealRows"]?.GetValue<int>() ?? options.SealRows,
                IvfMinRows = m["ivfMinRows"]?.GetValue<int>() ?? options.IvfMinRows,
                IvfListsPerSqrtRow = m["ivfListsPerSqrtRow"]?.GetValue<double>() ?? options.IvfListsPerSqrtRow,
                ProbeFraction = m["probeFraction"]?.GetValue<double>() ?? options.ProbeFraction,
                ProbeSegmentRows = m["probeSegmentRows"]?.GetValue<long>() ?? options.ProbeSegmentRows,
                ProbeCandidateFactor = m["probeCandidateFactor"]?.GetValue<double>() ?? options.ProbeCandidateFactor,
                ProbeDistanceRatio = m["probeDistanceRatio"]?.GetValue<double>() ?? options.ProbeDistanceRatio,
                MaxProbeFraction = m["maxProbeFraction"]?.GetValue<double>() ?? options.MaxProbeFraction,
                FilteredProbeBoost = m["filteredProbeBoost"]?.GetValue<double>() ?? options.FilteredProbeBoost,
                ExactScanThreshold = m["exactScanThreshold"]?.GetValue<int>() ?? options.ExactScanThreshold,
                FlatScanFraction = m["flatScanFraction"]?.GetValue<double>() ?? options.FlatScanFraction,
                CompactionThreads = m["compactionThreads"]?.GetValue<int>() ?? options.CompactionThreads,
                MaxPendingSeals = m["maxPendingSeals"]?.GetValue<int>() ?? options.MaxPendingSeals,
                SealThreads = m["sealThreads"]?.GetValue<int>() ?? options.SealThreads,
                MinRescorePool = m["minRescorePool"]?.GetValue<int>() ?? options.MinRescorePool,
                RescorePoolFraction = m["rescorePoolFraction"]?.GetValue<double>() ?? options.RescorePoolFraction,
                RescorePoolPerLimit = m["rescorePoolPerLimit"]?.GetValue<int>() ?? options.RescorePoolPerLimit,
                RescorePrefetchMinCandidates = m["rescorePrefetchMinCandidates"]?.GetValue<int>() ?? options.RescorePrefetchMinCandidates,
                ScanQueryBits = m["scanQueryBits"]?.GetValue<int>() ?? options.ScanQueryBits,
                CodeBits = m["codeBits"]?.GetValue<int>() ?? options.CodeBits,
                ReleaseMemoryAfterCompaction = m["releaseMemoryAfterCompaction"]?.GetValue<bool>() ?? options.ReleaseMemoryAfterCompaction,
                CompactionGc = m["compactionGc"] is { } gc ? Enum.Parse<CompactionGcMode>(gc.GetValue<string>(), ignoreCase: true) : options.CompactionGc,
                MergeFactor = m["mergeFactor"]?.GetValue<int>() ?? options.MergeFactor,
                TombstoneRewriteRatio = m["tombstoneRewriteRatio"]?.GetValue<double>() ?? options.TombstoneRewriteRatio,
                RotationSeed = m["rotationSeed"]?.GetValue<int>() ?? options.RotationSeed,
            };
        }

        var definition = new VectorIndexDefinition
        {
            Name = name,
            VectorPath = vectorPath ?? throw new VectorSearchRequestException("Index definition needs a vector field."),
            Dimensions = dims,
            Similarity = similarity,
            FilterPaths = filters.Where(f => f != timePath).Distinct(StringComparer.Ordinal).ToList(),
            TimePath = timePath,
            Options = options,
        };
        definition.Validate();
        return definition;
    }

    public string ToJson()
    {
        var fields = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "vector",
                ["path"] = VectorPath,
                ["numDimensions"] = Dimensions,
                ["similarity"] = Similarity == VectorSimilarity.Cosine ? "cosine" : "dotProduct",
            },
        };
        foreach (var path in FilterPaths)
            fields.Add(new JsonObject { ["type"] = "filter", ["path"] = path });
        if (TimePath != null)
            fields.Add(new JsonObject { ["type"] = "filter", ["path"] = TimePath });

        var root = new JsonObject
        {
            ["fields"] = fields,
            ["madelene"] = new JsonObject
            {
                ["timeField"] = TimePath,
                ["bucket"] = Options.Bucket.ToString("c"),
                ["sealRows"] = Options.SealRows,
                ["ivfMinRows"] = Options.IvfMinRows,
                ["ivfListsPerSqrtRow"] = Options.IvfListsPerSqrtRow,
                ["probeFraction"] = Options.ProbeFraction,
                ["probeSegmentRows"] = Options.ProbeSegmentRows,
                ["probeCandidateFactor"] = Options.ProbeCandidateFactor,
                ["probeDistanceRatio"] = Options.ProbeDistanceRatio,
                ["maxProbeFraction"] = Options.MaxProbeFraction,
                ["filteredProbeBoost"] = Options.FilteredProbeBoost,
                ["exactScanThreshold"] = Options.ExactScanThreshold,
                ["flatScanFraction"] = Options.FlatScanFraction,
                ["compactionThreads"] = Options.CompactionThreads,
                ["maxPendingSeals"] = Options.MaxPendingSeals,
                ["sealThreads"] = Options.SealThreads,
                ["minRescorePool"] = Options.MinRescorePool,
                ["rescorePoolFraction"] = Options.RescorePoolFraction,
                ["rescorePoolPerLimit"] = Options.RescorePoolPerLimit,
                ["rescorePrefetchMinCandidates"] = Options.RescorePrefetchMinCandidates,
                ["scanQueryBits"] = Options.ScanQueryBits,
                ["codeBits"] = Options.CodeBits,
                ["releaseMemoryAfterCompaction"] = Options.ReleaseMemoryAfterCompaction,
                ["compactionGc"] = Options.CompactionGc.ToString().ToLowerInvariant(),
                ["mergeFactor"] = Options.MergeFactor,
                ["tombstoneRewriteRatio"] = Options.TombstoneRewriteRatio,
                ["rotationSeed"] = Options.RotationSeed,
            },
        };
        return root.ToJsonString(__json);
    }
}

/// <summary>How the collection after a compaction runs. See <see cref="MadeleneIndexOptions.CompactionGc"/>.</summary>
public enum CompactionGcMode
{
    /// <summary>Blocking, compacting, aggressive: returns the most memory to the OS; pauses every thread.</summary>
    Compacting,

    /// <summary>A non-blocking (background) gen-2 collection; freed regions are decommitted later by the GC.</summary>
    Background,
}

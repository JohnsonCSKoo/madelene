using System.Diagnostics;
using System.Text.Json;
using Madelene.Filtering;
using Madelene.Indexing;
using Madelene.Model;
using Madelene.Numerics;
using Madelene.Quantization;
using Madelene.Search;
using Madelene.Storage;

namespace Madelene;

/// <summary>
/// One vector index: an in-memory write buffer plus immutable, time-bucketed segments on disk.
/// Single writer (all mutations are serialized), many concurrent readers.
/// </summary>
public sealed partial class VectorIndex : IDisposable
{
    internal const string DefinitionFile = "index.json";
    internal const string RotationFile = "rotation.f32";
    private const int MaxRangeRows = 16_384;

    private readonly object _writeLock = new();
    private readonly object _compactLock = new();
    private readonly RandomRotation _rotation;
    private readonly object _codebookLock = new();
    private readonly Int8Codebook _noCodebook;
    private volatile Int8Codebook _codebook;

    /// <summary>A seal job has been chosen to train the codebook (or it exists). Guarded by <c>_writeLock</c>.</summary>
    private bool _codebookPlanned;
    private readonly Manifest _manifest;
    private volatile IndexState _state;
    private volatile bool _disposed;

    private VectorIndex(string directory, VectorIndexDefinition definition, RandomRotation rotation, Int8Codebook codebook, Manifest manifest, Segment[] segments)
    {
        Directory = directory;
        Definition = definition;
        _rotation = rotation;
        _codebook = codebook;
        _noCodebook = Int8Codebook.Empty(definition.Dimensions);
        _codebookPlanned = codebook.Count > 0;
        _manifest = manifest;
        _state = new IndexState(segments, new MemTable(), []);
    }

    public string Directory { get; }

    public VectorIndexDefinition Definition { get; }

    /// <summary>The host checkpoint (e.g. change-stream resume token) persisted with the current durable state.</summary>
    public string? Checkpoint => _manifest.Checkpoint;

    internal IReadOnlyList<Segment> Segments => _state.Segments;

    public static VectorIndex Create(string directory, VectorIndexDefinition definition)
    {
        definition.Validate();
        System.IO.Directory.CreateDirectory(directory);
        if (File.Exists(Path.Combine(directory, DefinitionFile)))
            throw new InvalidOperationException($"An index already exists in '{directory}'.");
        var rotation = RandomRotation.Create(definition.Dimensions, definition.Options.RotationSeed);
        rotation.Save(Path.Combine(directory, RotationFile));
        BinaryFiles.WriteDurable(Path.Combine(directory, DefinitionFile), System.Text.Encoding.UTF8.GetBytes(definition.ToJson()));
        var manifest = new Manifest();
        manifest.Save(directory);
        return new VectorIndex(directory, definition, rotation, Int8Codebook.Empty(definition.Dimensions), manifest, []);
    }

    public static VectorIndex Open(string directory, string name)
    {
        var definition = VectorIndexDefinition.FromJson(name, File.ReadAllText(Path.Combine(directory, DefinitionFile)));
        var rotation = RandomRotation.Load(Path.Combine(directory, RotationFile), definition.Dimensions);
        var codebook = Int8Codebook.Load(directory, definition.Dimensions) ?? Int8Codebook.Empty(definition.Dimensions);
        var manifest = Manifest.LoadOrCreate(directory);
        CollectGarbage(directory, manifest);
        var segments = new List<Segment>();
        try
        {
            foreach (var s in manifest.Segments)
                segments.Add(Segment.Open(Path.Combine(directory, SegmentBuilder.SegmentDirectoryName(s.Id)), s.TombstoneGeneration, codebook));
        }
        catch
        {
            foreach (var seg in segments)
                seg.Retire(deleteFiles: false); // release memory maps so the files stay usable
            throw;
        }

        return new VectorIndex(directory, definition, rotation, codebook, manifest, segments.ToArray());
    }

    // ------------------------------------------------------------------ writes

    /// <summary>Inserts or replaces a document (by id).</summary>
    public void Upsert(IndexDocument document)
    {
        var row = Prepare(document);
        lock (_writeLock)
        {
            ThrowIfDisposed();
            var state = _state;
            var hash = Hashing.Hash64(row.Id);
            // Tombstone the old version before the new one becomes visible; readers de-duplicate the overlap.
            DeleteFromSegments(state, row.Id, hash);
            foreach (var frozen in state.Frozen)
                frozen.Delete(row.Id);
            state.Active.Upsert(row);
            if (state.Active.LiveCount >= Definition.Options.SealRows)
                SealLocked(force: false);
        }
    }

    /// <summary>
    /// Adds a document whose id the caller guarantees is not in any sealed segment (e.g. a backfill into an
    /// empty index). Skips the per-segment id lookup that <see cref="Upsert"/> pays, which grows with the
    /// segment count. Duplicates within the write buffer are still replaced.
    /// </summary>
    public void Insert(IndexDocument document)
    {
        var row = Prepare(document);
        lock (_writeLock)
        {
            ThrowIfDisposed();
            var state = _state;
            state.Active.Upsert(row);
            if (state.Active.LiveCount >= Definition.Options.SealRows)
                SealLocked(force: false);
        }
    }

    /// <summary>
    /// Upserts documents in order, with the same result as calling <see cref="Upsert"/> for each. The per-segment
    /// id lookups for a batch run in parallel across segments, which is what dominates a single upsert once there
    /// are many segments.
    /// </summary>
    public void UpsertMany(IEnumerable<IndexDocument> documents)
    {
        const int batchSize = 4096;
        var batch = new List<MemRow>(batchSize);
        foreach (var doc in documents)
        {
            batch.Add(Prepare(doc));
            if (batch.Count == batchSize)
            {
                UpsertBatch(batch);
                batch.Clear();
            }
        }

        if (batch.Count > 0)
            UpsertBatch(batch);
    }

    private void UpsertBatch(List<MemRow> rows)
    {
        var hashes = new ulong[rows.Count];
        for (var i = 0; i < rows.Count; i++)
            hashes[i] = Hashing.Hash64(rows[i].Id);
        lock (_writeLock)
        {
            ThrowIfDisposed();
            // Tombstone every older version in the segments first (all under this lock hold, so a compaction
            // swap carries them over), then add the rows in order. A seal below may release the lock while it
            // waits for capacity; rows already sealed are then found in the frozen buffers, not in segments.
            var segments = _state.Segments;
            foreach (var (seg, row, _) in FindInSegments(segments, rows.Select(r => r.Id).ToList(), hashes))
                seg.Delete(row);

            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                var state = _state;
                // The segment set changed while a seal wait released the lock (a buffer was published, or a
                // compaction swapped segments): look this row up again the slow way.
                if (!ReferenceEquals(state.Segments, segments))
                    DeleteFromSegments(state, row.Id, hashes[i]);
                foreach (var frozen in state.Frozen)
                    frozen.Delete(row.Id);
                state.Active.Upsert(row);
                if (state.Active.LiveCount >= Definition.Options.SealRows)
                    SealLocked(force: false);
            }
        }
    }

    /// <summary>
    /// Deletes documents by id, with the same result as calling <see cref="Delete"/> for each. Like
    /// <see cref="UpsertMany"/>, the per-segment id lookups for a batch run in parallel across segments.
    /// Returns the number of ids that had a live copy.
    /// </summary>
    public long DeleteMany(IEnumerable<string> ids)
    {
        const int batchSize = 4096;
        var batch = new List<string>(batchSize);
        long found = 0;
        foreach (var id in ids)
        {
            ArgumentException.ThrowIfNullOrEmpty(id);
            batch.Add(id);
            if (batch.Count == batchSize)
            {
                found += DeleteBatch(batch);
                batch.Clear();
            }
        }

        if (batch.Count > 0)
            found += DeleteBatch(batch);
        return found;
    }

    private int DeleteBatch(List<string> ids)
    {
        var hashes = new ulong[ids.Count];
        for (var i = 0; i < ids.Count; i++)
            hashes[i] = Hashing.Hash64(ids[i]);
        lock (_writeLock)
        {
            ThrowIfDisposed();
            var state = _state;
            var found = new bool[ids.Count];
            foreach (var (seg, row, i) in FindInSegments(state.Segments, ids, hashes))
            {
                if (seg.Delete(row))
                    found[i] = true;
            }

            for (var i = 0; i < ids.Count; i++)
            {
                found[i] |= state.Active.Delete(ids[i]);
                foreach (var frozen in state.Frozen)
                    found[i] |= frozen.Delete(ids[i]);
            }

            return found.Count(f => f);
        }
    }

    /// <summary>Looks up a batch of ids in every segment, segments in parallel. Returns (segment, row, index in the batch).</summary>
    private static System.Collections.Concurrent.ConcurrentBag<(Segment Segment, int Row, int Index)> FindInSegments(
        Segment[] segments, IReadOnlyList<string> ids, ulong[] hashes)
    {
        var found = new System.Collections.Concurrent.ConcurrentBag<(Segment Segment, int Row, int Index)>();
        Parallel.For(0, segments.Length, s =>
        {
            var seg = segments[s];
            for (var i = 0; i < ids.Count; i++)
            {
                var row = seg.FindRow(ids[i], hashes[i]);
                if (row >= 0)
                    found.Add((seg, row, i));
            }
        });
        return found;
    }

    /// <summary>Deletes a document by id. Returns true if a live copy was found.</summary>
    public bool Delete(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        lock (_writeLock)
        {
            ThrowIfDisposed();
            var state = _state;
            var found = state.Active.Delete(id);
            foreach (var frozen in state.Frozen)
                found |= frozen.Delete(id);
            found |= DeleteFromSegments(state, id, Hashing.Hash64(id));
            return found;
        }
    }

    /// <summary>
    /// Makes every write so far durable and records <paramref name="checkpoint"/> with it.
    /// After a crash, replay the host's change feed from <see cref="Checkpoint"/>; writes are idempotent.
    /// </summary>
    public void Flush(string? checkpoint = null)
    {
        lock (_writeLock)
        {
            ThrowIfDisposed();
            SealLocked(force: true);
            WaitForSealsLocked(); // the checkpoint may only cover rows that are in segments on disk
            PersistLocked(checkpoint);
        }
    }

    /// <summary>Removes every document whose time field is older than <paramref name="cutoffUtc"/>.</summary>
    public long DeleteOlderThan(DateTime cutoffUtc)
    {
        if (Definition.TimePath == null)
            throw new InvalidOperationException("Retention needs a timeField in the index definition.");
        var cutoff = FieldValue.ToUnixMs(cutoffUtc);
        long removed = 0;
        lock (_writeLock)
        {
            ThrowIfDisposed();
            var state = _state;
            removed += state.Active.DeleteWhere(r => r.Time != long.MinValue && r.Time < cutoff);
            foreach (var frozen in state.Frozen)
                removed += frozen.DeleteWhere(r => r.Time != long.MinValue && r.Time < cutoff);

            var keep = new List<Segment>();
            var drop = new List<Segment>();
            foreach (var seg in state.Segments)
            {
                if (seg.Meta.HasTime && seg.Meta.MaxTime != long.MinValue && seg.Meta.MaxTime < cutoff)
                {
                    removed += seg.LiveRows;
                    drop.Add(seg);
                    continue;
                }

                keep.Add(seg);
                if (!seg.Meta.HasTime || seg.Meta.MinTime == long.MinValue || seg.Meta.MinTime >= cutoff)
                    continue;
                for (var r = 0; r < seg.Rows; r++)
                {
                    var t = seg.TimeAt(r);
                    if (t != long.MinValue && t < cutoff && seg.Delete(r))
                        removed++;
                }
            }

            if (drop.Count > 0)
            {
                _state = state with { Segments = keep.ToArray() };
                PersistLocked(checkpoint: null);
                foreach (var seg in drop)
                    seg.Retire(deleteFiles: true);
            }
            else
            {
                PersistLocked(checkpoint: null);
            }
        }

        return removed;
    }

    private bool DeleteFromSegments(IndexState state, string id, ulong hash)
    {
        var found = false;
        foreach (var seg in state.Segments)
        {
            var row = seg.FindRow(id, hash);
            if (row >= 0 && seg.Delete(row))
                found = true;
        }

        return found;
    }

    private MemRow Prepare(IndexDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Vector.Length != Definition.Dimensions)
            throw new ArgumentException($"Document '{document.Id}' has {document.Vector.Length} dimensions, index '{Definition.Name}' expects {Definition.Dimensions}.");
        var vector = (float[])document.Vector.Clone();
        if (Definition.Similarity == VectorSimilarity.Cosine)
            VectorMath.NormalizeInPlace(vector);

        var fields = new Dictionary<string, IReadOnlyList<FieldValue>>(StringComparer.Ordinal);
        var terms = new List<string>();
        foreach (var path in Definition.FilterPaths)
        {
            if (!document.Fields.TryGetValue(path, out var values) || values.Count == 0)
                continue;
            fields[path] = values;
            foreach (var value in values.Distinct())
                terms.Add(TermKeys.Of(path, value));
        }

        return new MemRow
        {
            Id = document.Id,
            Vector = vector,
            Fields = fields,
            Terms = terms,
            Time = Definition.TimePath != null && document.TimeUnixMs is { } t ? t : long.MinValue,
        };
    }

    private static long FloorDiv(long a, long b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    private void PersistLocked(string? checkpoint)
    {
        var generation = _manifest.NextGeneration++;
        var obsolete = new List<(Segment Segment, long Generation)>();
        foreach (var seg in _state.Segments)
        {
            if (seg.TombstonesDirty)
                obsolete.Add((seg, seg.SaveTombstones(generation)));
        }

        _manifest.Segments = _state.Segments.Select(s => new ManifestSegment(s.Id, s.TombstoneGeneration)).ToList();
        if (checkpoint != null)
        {
            _manifest.Checkpoint = checkpoint;
            _manifest.CheckpointUtc = DateTime.UtcNow;
        }

        FaultInjection.Hit("manifest.before-save");
        _manifest.Save(Directory);
        FaultInjection.Hit("manifest.after-save");
        foreach (var (seg, previous) in obsolete)
            seg.DeleteTombstoneGeneration(previous);
    }

    /// <summary>
    /// Deletes what the manifest does not reference: segment directories of unpublished seals and merges, and
    /// tombstone generations other than the live one. Best effort: nothing here is read, so a file that another
    /// process holds open (an antivirus scan of a fresh file, a backup agent) is left for the next open instead of
    /// failing this one. A failed open marks the index as failed, and the host would rebuild it from scratch.
    /// </summary>
    /// <summary>
    /// The codebook a seal encodes with. It is trained from the rows (full precision, straight from the write buffer)
    /// of the first seal with at least <see cref="Int8Codebook.MinTrainRows"/> rows, and saved before any segment
    /// refers to it; it never changes afterwards, so compaction can copy int8 vectors (see <see cref="Int8Codebook"/>).
    /// Seals created after the training seal wait for it; seals created before it store plain int8.
    /// </summary>
    private Int8Codebook CodebookForSeal(CodebookRole role, IEnumerable<BuildRow> rows, ParallelOptions parallel)
    {
        if (role == CodebookRole.None)
            return _noCodebook;
        lock (_codebookLock)
        {
            if (role == CodebookRole.Train && _codebook.Count == 0)
            {
                // Retried after a failure, a training seal finds the codebook it already saved (above) instead.
                var vectors = rows.Select(r => r.Vector ?? throw new InvalidOperationException("Seal rows carry full-precision vectors.")).ToList();
                var codebook = Int8Codebook.Train(vectors, Definition.Dimensions, unchecked(Definition.Options.RotationSeed * 7919 + 101), parallel);
                codebook.Save(Directory);
                _codebook = codebook;
                Monitor.PulseAll(_codebookLock);
            }

            // The training seal is claimed before any later seal (seals are claimed in order), so this ends unless it
            // fails, in which case it is retried like any seal.
            while (_codebook.Count == 0)
            {
                ThrowIfDisposed();
                Monitor.Wait(_codebookLock, TimeSpan.FromSeconds(1));
            }

            return _codebook;
        }
    }

    private static void CollectGarbage(string directory, Manifest manifest)
    {
        var live = manifest.Segments.ToDictionary(s => SegmentBuilder.SegmentDirectoryName(s.Id), s => s.TombstoneGeneration);
        foreach (var dir in System.IO.Directory.EnumerateDirectories(directory, "seg-*"))
        {
            var name = Path.GetFileName(dir);
            if (!live.TryGetValue(name, out var generation))
            {
                TryDeleteGarbage(() => System.IO.Directory.Delete(dir, recursive: true));
                continue;
            }

            foreach (var tomb in System.IO.Directory.EnumerateFiles(dir, "tomb-*"))
            {
                if (Path.GetFileName(tomb) != SegmentFileNames.Tombstones(generation))
                    TryDeleteGarbage(() => File.Delete(tomb));
            }
        }
    }

    private static void TryDeleteGarbage(Action delete)
    {
        try
        {
            FileRetry.Run(delete, attempts: 3);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Held by another process: left for the next open.
        }
    }

    // ------------------------------------------------------------------ info

    public IndexStatistics GetStatistics()
    {
        var state = _state;
        long bytes = 0;
        foreach (var seg in state.Segments)
        {
            // The state is a snapshot: a merge, rebuild or retention pass may delete a retired segment's files
            // while this runs. Statistics are informational, so a segment that is gone counts as 0 bytes.
            try
            {
                bytes += new DirectoryInfo(seg.Directory).EnumerateFiles().Sum(f => f.Length);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
            {
            }
        }
        return new IndexStatistics
        {
            Segments = state.Segments.Length,
            SegmentRows = state.Segments.Sum(s => (long)s.Rows),
            LiveSegmentRows = state.Segments.Sum(s => (long)s.LiveRows),
            IvfSegments = state.Segments.Count(s => s.Clusters > 1),
            BufferedRows = state.Active.LiveCount + state.Frozen.Sum(f => f.LiveCount),
            DiskBytes = bytes,
            Checkpoint = _manifest.Checkpoint,
        };
    }

    public void Dispose()
    {
        lock (_writeLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            Monitor.PulseAll(_writeLock); // wake writers waiting for seal capacity, and the sealers
        }

        JoinSealers();
        lock (_writeLock)
        {
            foreach (var seg in _state.Segments)
                seg.Retire(deleteFiles: false);
        }

        DisposeCompactionScheduler();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    internal sealed record IndexState(Segment[] Segments, MemTable Active, MemTable[] Frozen);
}

public sealed record IndexStatistics
{
    public int Segments { get; init; }
    public int IvfSegments { get; init; }
    public long SegmentRows { get; init; }
    public long LiveSegmentRows { get; init; }
    public long BufferedRows { get; init; }
    public long DiskBytes { get; init; }
    public string? Checkpoint { get; init; }

    public override string ToString() => JsonSerializer.Serialize(this);
}

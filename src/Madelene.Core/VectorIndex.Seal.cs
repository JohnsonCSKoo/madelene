using Madelene.Indexing;
using Madelene.Storage;

namespace Madelene;

/// <summary>
/// Background seals. A full write buffer is swapped for an empty one under the write lock and handed to a sealer
/// thread, which builds its segments while writes continue. Until its segments are published the frozen buffer
/// stays in the index state and is searched exactly, so a seal never changes what a query can see. Deletes that
/// hit a frozen buffer during the build mark its rows, and are carried over to the new segments when they are
/// published. <see cref="Flush"/> waits for every pending seal before it records a checkpoint, so a checkpoint
/// never covers rows that are only in memory.
/// </summary>
public sealed partial class VectorIndex
{
    /// <summary>
    /// Shared by all indexes: seals are small and frequent, and must not queue behind a merge. Seals are on the
    /// write path: if they build slower than the writer fills buffers, <see cref="MadeleneIndexOptions.MaxPendingSeals"/>
    /// makes the writer wait for a whole build, which is the stall background seals are meant to remove. With a
    /// quarter of the cores at normal priority, competing with other CPU work in the process, a 768-d seal ran at
    /// ~67k rows/s, below one writer's insert rate. Half the cores, above normal priority: seals are short bursts,
    /// so they take CPU from searches and merges only briefly.
    /// </summary>
    private static readonly Lazy<DedicatedScheduler> s_sealScheduler =
        new(() => new DedicatedScheduler("madelene-seal", System.Math.Max(2, Environment.ProcessorCount / 2), ThreadPriority.AboveNormal));

    private readonly Queue<SealJob> _sealQueue = new();
    private Thread? _sealer;
    private Exception? _sealFailure;
    private DedicatedScheduler? _compactionScheduler;

    private sealed record SealJob(MemTable Frozen, List<SealGroup> Groups);

    private sealed record SealGroup(long SegmentId, long Bucket, List<MemRow> Rows);

    /// <summary>
    /// Under the write lock: hands the write buffer to the sealer once it is full (or whenever it has rows, with
    /// <paramref name="force"/>). Waits, releasing the lock, while <see cref="MadeleneIndexOptions.MaxPendingSeals"/>
    /// seals are pending.
    /// </summary>
    private void SealLocked(bool force)
    {
        WaitForSealCapacityLocked();
        var state = _state;
        var live = state.Active.LiveCount;
        if (live == 0 || (!force && live < Definition.Options.SealRows))
            return; // another writer sealed the buffer while this one waited

        var frozen = state.Active;
        _state = state with { Active = new MemTable(), Frozen = [.. state.Frozen, frozen] };
        var bucketMs = System.Math.Max(1L, (long)Definition.Options.Bucket.TotalMilliseconds);
        var groups = frozen.LiveRows()
            .GroupBy(r => r.Time == long.MinValue ? long.MinValue : FloorDiv(r.Time, bucketMs))
            .OrderBy(g => g.Key)
            .Select(g => new SealGroup(_manifest.NextSegmentId++, g.Key, g.ToList()))
            .ToList();
        _sealQueue.Enqueue(new SealJob(frozen, groups));
        if (_sealer == null)
        {
            _sealer = new Thread(SealerLoop) { IsBackground = true, Name = $"madelene-sealer-{Definition.Name}" };
            _sealer.Start();
        }

        Monitor.PulseAll(_writeLock);
    }

    private void WaitForSealCapacityLocked()
    {
        while (true)
        {
            ThrowIfDisposed();
            ThrowIfSealFailedLocked();
            if (_sealQueue.Count < Definition.Options.MaxPendingSeals)
                return;
            Monitor.Wait(_writeLock);
        }
    }

    /// <summary>Under the write lock: waits (releasing it) until every pending seal is published.</summary>
    private void WaitForSealsLocked()
    {
        while (true)
        {
            ThrowIfDisposed();
            ThrowIfSealFailedLocked();
            if (_sealQueue.Count == 0)
                return;
            Monitor.Wait(_writeLock);
        }
    }

    /// <summary>Reports a failed background build once to a writer; the sealer then retries it.</summary>
    private void ThrowIfSealFailedLocked()
    {
        var failure = _sealFailure;
        if (failure == null)
            return;
        _sealFailure = null;
        Monitor.PulseAll(_writeLock);
        throw new IOException(
            $"Building a segment from the write buffer of index '{Definition.Name}' failed ({failure.Message}). " +
            "The rows are still buffered and searchable, no checkpoint covers them, and the build will be retried.", failure);
    }

    private void SealerLoop()
    {
        while (true)
        {
            SealJob job;
            lock (_writeLock)
            {
                while (!_disposed && (_sealQueue.Count == 0 || _sealFailure != null))
                    Monitor.Wait(_writeLock);
                if (_disposed)
                    return;
                job = _sealQueue.Peek();
            }

            var created = new List<Segment>();
            try
            {
                foreach (var group in job.Groups)
                {
                    var dir = SegmentBuilder.Build(Directory, group.SegmentId, group.Bucket, group.Rows.Select(r => r.ToBuildRow()).ToList(),
                        Definition, _rotation, s_sealScheduler.Value.ParallelOptions);
                    created.Add(Segment.Open(dir, tombstoneGeneration: 0));
                }
            }
            catch (Exception ex)
            {
                // e.g. disk full. The frozen buffer stays searchable and pending, so no checkpoint can pass it.
                foreach (var seg in created)
                    seg.Retire(deleteFiles: true);
                lock (_writeLock)
                {
                    _sealFailure = ex;
                    Monitor.PulseAll(_writeLock);
                }

                continue;
            }

            lock (_writeLock)
            {
                if (_disposed)
                {
                    foreach (var seg in created)
                        seg.Retire(deleteFiles: true);
                    return;
                }

                // Carry over deletes (and upserts' tombstones) that hit the frozen buffer during the build.
                for (var g = 0; g < job.Groups.Count; g++)
                {
                    foreach (var row in job.Groups[g].Rows)
                    {
                        if (!row.Deleted)
                            continue;
                        var r = created[g].FindRow(row.Id, Hashing.Hash64(row.Id));
                        if (r >= 0)
                            created[g].Delete(r);
                    }
                }

                var current = _state;
                _state = current with
                {
                    Segments = [.. current.Segments, .. created],
                    Frozen = current.Frozen.Where(f => !ReferenceEquals(f, job.Frozen)).ToArray(),
                };
                PersistLocked(checkpoint: null);
                _sealQueue.Dequeue();
                Monitor.PulseAll(_writeLock);
            }
        }
    }

    /// <summary>Merges run their parallel loops on this index's own threads, at below-normal priority.</summary>
    private ParallelOptions CompactionParallelism()
    {
        if (_compactionScheduler == null)
        {
            var threads = Definition.Options.CompactionThreads > 0
                ? Definition.Options.CompactionThreads
                : Environment.ProcessorCount; // below-normal priority keeps searches responsive; half the cores made merges 61 % slower
            _compactionScheduler = new DedicatedScheduler($"madelene-compact-{Definition.Name}", threads, ThreadPriority.BelowNormal);
        }

        return _compactionScheduler.ParallelOptions;
    }

    private void DisposeCompactionScheduler()
    {
        // A merge in progress still uses it; Compact disposes it on the way out when the index is disposed.
        if (!Monitor.TryEnter(_compactLock))
            return;
        try
        {
            _compactionScheduler?.Dispose();
            _compactionScheduler = null;
        }
        finally
        {
            Monitor.Exit(_compactLock);
        }
    }
}

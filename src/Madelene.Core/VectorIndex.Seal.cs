using Madelene.Indexing;
using Madelene.Quantization;
using Madelene.Storage;

namespace Madelene;

/// <summary>
/// Background seals. A full write buffer is swapped for an empty one under the write lock and handed to the
/// sealer threads, which build its segments while writes continue. Up to <see cref="MadeleneIndexOptions.SealThreads"/>
/// buffers are built at the same time, and a build may finish before an older one. Until its segments are published
/// a frozen buffer stays in the index state and is searched exactly, so a seal never changes what a query can see.
/// Deletes that hit a frozen buffer during the build mark its rows, and are carried over to the new segments when
/// they are published.
/// <para>
/// Checkpoints: <see cref="Flush"/> waits for every pending seal before it records its checkpoint.
/// <see cref="FlushInBackground"/> does not wait: it tags the checkpoint with the seals queued so far and records it
/// once all of them are published, even if newer seals finished first. Either way a stored checkpoint never covers
/// rows that are only in memory.
/// </para>
/// </summary>
public sealed partial class VectorIndex
{
    /// <summary>
    /// Shared by all indexes: seals are small and frequent, and must not queue behind a merge. Half the cores, above
    /// normal priority: seals are short bursts, so they take CPU from searches and merges only briefly. A build's one
    /// parallel loop (encoding) runs here; the rest of a build (postings, ids, file writes) is serial, which is why
    /// several buffers are built at once.
    /// </summary>
    private static readonly Lazy<DedicatedScheduler> s_sealScheduler =
        new(() => new DedicatedScheduler("madelene-seal", System.Math.Max(2, Environment.ProcessorCount / 2), ThreadPriority.AboveNormal));

    /// <summary>Pending seals, oldest first. A seal leaves the list when its segments are published.</summary>
    private readonly List<SealJob> _pendingSeals = new();

    /// <summary>Background checkpoints waiting for the seals queued before them, oldest first.</summary>
    private readonly List<PendingCheckpoint> _pendingCheckpoints = new();

    private readonly List<Thread> _sealers = new();
    private long _nextSealSeq;
    private Exception? _sealFailure;
    private DedicatedScheduler? _compactionScheduler;

    private sealed class SealJob(long seq, MemTable frozen, List<SealGroup> groups, CodebookRole codebook)
    {
        public long Seq { get; } = seq;
        public MemTable Frozen { get; } = frozen;
        public List<SealGroup> Groups { get; } = groups;
        public bool Claimed { get; set; }

        /// <summary>Fixed when the job is created, so the index's bytes don't depend on which sealer runs first.</summary>
        public CodebookRole Codebook { get; } = codebook;
    }

    /// <summary>How a seal encodes its int8 vectors (see <see cref="Int8Codebook"/>).</summary>
    private enum CodebookRole
    {
        /// <summary>Before the codebook exists: plain int8.</summary>
        None,

        /// <summary>The first seal with enough rows: trains the codebook from its rows, then uses it.</summary>
        Train,

        /// <summary>Every later seal: uses the codebook (waiting for the training seal if it is still running).</summary>
        Use,
    }

    private sealed record SealGroup(long SegmentId, long Bucket, List<MemRow> Rows);

    /// <summary>A checkpoint that becomes durable once every seal with a sequence number up to <see cref="LastSeal"/> is published.</summary>
    private sealed record PendingCheckpoint(long LastSeal, string Checkpoint, Action<string>? OnDurable);

    /// <summary>
    /// Makes every write so far durable in the background and records <paramref name="checkpoint"/> once it is.
    /// Hands the write buffer to the sealers and returns without waiting for the build (it only waits while
    /// <see cref="MadeleneIndexOptions.MaxPendingSeals"/> seals are pending, like any write). Until the checkpoint is
    /// stored, <see cref="Checkpoint"/> keeps its previous value, so a crash replays from there. A later checkpoint
    /// replaces an earlier one that is still waiting only once it is durable itself; both are reported.
    /// </summary>
    /// <param name="onDurable">Called once the checkpoint is stored, in checkpoint order, under the index's write lock,
    /// on a sealer thread or (if nothing was pending) on this one. Keep it cheap: writers wait while it runs. It may
    /// read the index (search, statistics) but must not write to it. Exceptions from it are ignored.</param>
    public void FlushInBackground(string checkpoint, Action<string>? onDurable = null)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        lock (_writeLock)
        {
            ThrowIfDisposed();
            if (_state.Active.LiveCount > 0)
                SealLocked(force: true);
            _pendingCheckpoints.Add(new PendingCheckpoint(_nextSealSeq - 1, checkpoint, onDurable));
            StoreDurableCheckpointsLocked();
        }
    }

    /// <summary>
    /// Under the write lock: hands the write buffer to the sealers once it is full (or whenever it has rows, with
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
        var role = CodebookRole.Use;
        if (!_codebookPlanned)
        {
            role = groups.Sum(g => g.Rows.Count) >= Int8Codebook.MinTrainRows ? CodebookRole.Train : CodebookRole.None;
            _codebookPlanned = role == CodebookRole.Train;
        }

        _pendingSeals.Add(new SealJob(_nextSealSeq++, frozen, groups, role));
        // Start another sealer while there are more unclaimed seals than idle sealers (sealers only exit on Dispose).
        var unclaimed = _pendingSeals.Count(j => !j.Claimed);
        var idle = _sealers.Count - _pendingSeals.Count(j => j.Claimed);
        if (_sealers.Count < System.Math.Max(1, Definition.Options.SealThreads) && unclaimed > idle)
        {
            var thread = new Thread(SealerLoop) { IsBackground = true, Name = $"madelene-sealer-{Definition.Name}-{_sealers.Count}" };
            _sealers.Add(thread);
            thread.Start();
        }

        Monitor.PulseAll(_writeLock);
    }

    private void WaitForSealCapacityLocked()
    {
        while (true)
        {
            ThrowIfDisposed();
            ThrowIfSealFailedLocked();
            if (_pendingSeals.Count < Definition.Options.MaxPendingSeals)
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
            if (_pendingSeals.Count == 0)
                return;
            Monitor.Wait(_writeLock);
        }
    }

    /// <summary>
    /// Under the write lock: persists the state with the newest background checkpoint whose seals are all published
    /// (or with no new checkpoint if there is none), then reports each newly durable checkpoint, oldest first.
    /// Reporting under the lock keeps the reports in order and makes them happen before <see cref="Flush"/> returns.
    /// </summary>
    private void StoreDurableCheckpointsLocked(bool persistAnyway = false)
    {
        var oldestPending = _pendingSeals.Count == 0 ? long.MaxValue : _pendingSeals.Min(j => j.Seq);
        var count = 0;
        while (count < _pendingCheckpoints.Count && _pendingCheckpoints[count].LastSeal < oldestPending)
            count++;
        if (count == 0)
        {
            if (persistAnyway)
                PersistLocked(checkpoint: null);
            return;
        }

        // Persist first: if it fails (disk full), the checkpoints stay pending and a later persist stores them.
        var durable = _pendingCheckpoints.GetRange(0, count);
        PersistLocked(durable[^1].Checkpoint);
        _pendingCheckpoints.RemoveRange(0, count);
        foreach (var cp in durable)
        {
            try
            {
                cp.OnDurable?.Invoke(cp.Checkpoint);
            }
            catch (Exception)
            {
                // A host callback must not stop the sealers (it runs on their thread); the checkpoint is stored.
            }
        }
    }

    /// <summary>Reports a failed background build once to a writer; the sealers then retry it.</summary>
    private void ThrowIfSealFailedLocked()
    {
        var failure = _sealFailure;
        if (failure == null)
            return;
        _sealFailure = null;
        Monitor.PulseAll(_writeLock);
        throw new IOException(
            $"Sealing the write buffer of index '{Definition.Name}' failed ({failure.Message}). " +
            "The rows are still searchable, no checkpoint covers them, and the seal (or saving its state) will be retried.", failure);
    }

    private SealJob? NextUnclaimedLocked()
    {
        foreach (var job in _pendingSeals)
        {
            if (!job.Claimed)
                return job;
        }

        return null;
    }

    private void SealerLoop()
    {
        while (true)
        {
            SealJob? job;
            lock (_writeLock)
            {
                while (true)
                {
                    if (_disposed)
                        return;
                    job = _sealFailure == null ? NextUnclaimedLocked() : null;
                    if (job != null)
                        break;
                    Monitor.Wait(_writeLock);
                }

                job.Claimed = true;
            }

            var created = new List<Segment>();
            try
            {
                var groups = job.Groups.Select(g => (Group: g, Rows: g.Rows.Select(r => r.ToBuildRow()).ToList())).ToList();
                var codebook = CodebookForSeal(job.Codebook, groups.SelectMany(g => g.Rows), s_sealScheduler.Value.ParallelOptions);
                foreach (var (group, rows) in groups)
                {
                    var dir = SegmentBuilder.Build(Directory, group.SegmentId, group.Bucket, rows,
                        Definition, _rotation, codebook, s_sealScheduler.Value.ParallelOptions);
                    created.Add(Segment.Open(dir, tombstoneGeneration: 0, codebook));
                }

                FaultInjection.Hit("seal.before-publish");
            }
            catch (Exception ex)
            {
                // e.g. disk full. The frozen buffer stays searchable and pending, so no checkpoint can pass it.
                foreach (var seg in created)
                    seg.Retire(deleteFiles: true);
                lock (_writeLock)
                {
                    job.Claimed = false;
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
                _pendingSeals.Remove(job);
                try
                {
                    StoreDurableCheckpointsLocked(persistAnyway: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // e.g. disk full while saving tombstones or the manifest. The new segments are published in
                    // memory but not in the manifest, and no checkpoint covers them: after a crash they are
                    // discarded and replayed. The next persist (seal or flush) records them. Report the error to a
                    // writer instead of letting it end the process on this thread.
                    _sealFailure = ex;
                }

                Monitor.PulseAll(_writeLock);
            }
        }
    }

    private void JoinSealers()
    {
        Thread[] sealers;
        lock (_writeLock)
            sealers = _sealers.ToArray();
        // A build in progress finishes and is discarded; buffered rows are not durable anyway (the host replays
        // from the checkpoint, which never covers unsealed rows).
        foreach (var t in sealers)
            t.Join();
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

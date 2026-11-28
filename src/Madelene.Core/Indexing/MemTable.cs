using Madelene.Filtering;
using Madelene.Model;
using Madelene.Numerics;
using Madelene.Storage;

namespace Madelene.Indexing;

/// <summary>
/// Mutable in-memory buffer of recent writes, searched exactly with float32 vectors.
/// Sealed into an immutable segment when full or at a checkpoint.
/// Not persisted: after a crash the host replays its change feed from the last checkpoint.
/// </summary>
/// <remarks>
/// Rows live in fixed-size chunks that are never moved, and the row count is published after the row is
/// written. A search reads the count and the chunk table once and scans that snapshot without a lock, so writes
/// never wait for a scan (a scan of a full buffer takes milliseconds to seconds under load). Writers serialize on
/// a lock among themselves. A delete that lands during a scan may or may not be seen by it, which is the same
/// outcome as the scan running just before or just after the delete.
/// </remarks>
internal sealed class MemTable
{
    private const int ChunkShift = 12;
    private const int ChunkRows = 1 << ChunkShift;

    private readonly object _gate = new();
    private readonly Dictionary<string, int> _byId = new(StringComparer.Ordinal);
    private MemRow[][] _chunks = [];
    private int _count;
    private int _live;

    public int LiveCount => Volatile.Read(ref _live);

    public void Upsert(MemRow row)
    {
        lock (_gate)
        {
            if (_byId.TryGetValue(row.Id, out var existing) && !RowAt(existing).Deleted)
            {
                RowAt(existing).Deleted = true;
                _live--;
            }

            var slot = _count;
            var chunk = slot >> ChunkShift;
            if (chunk == _chunks.Length)
            {
                var grown = new MemRow[_chunks.Length + 1][];
                Array.Copy(_chunks, grown, _chunks.Length);
                grown[chunk] = new MemRow[ChunkRows];
                Volatile.Write(ref _chunks, grown);
            }

            _chunks[chunk][slot & (ChunkRows - 1)] = row;
            _byId[row.Id] = slot;
            Volatile.Write(ref _count, slot + 1); // publish the row after it is written
            _live++;
        }
    }

    public bool Delete(string id)
    {
        lock (_gate)
        {
            if (!_byId.Remove(id, out var slot) || RowAt(slot).Deleted)
                return false;
            RowAt(slot).Deleted = true;
            _live--;
            return true;
        }
    }

    public bool Contains(string id)
    {
        lock (_gate)
            return _byId.TryGetValue(id, out var slot) && !RowAt(slot).Deleted;
    }

    public int DeleteWhere(Func<MemRow, bool> predicate)
    {
        lock (_gate)
        {
            var removed = 0;
            for (var i = 0; i < _count; i++)
            {
                var row = RowAt(i);
                if (row.Deleted || !predicate(row))
                    continue;
                row.Deleted = true;
                _byId.Remove(row.Id);
                _live--;
                removed++;
            }

            return removed;
        }
    }

    /// <summary>Live rows (snapshot), used when sealing.</summary>
    public List<MemRow> LiveRows()
    {
        lock (_gate)
        {
            var rows = new List<MemRow>(_live);
            for (var i = 0; i < _count; i++)
            {
                var row = RowAt(i);
                if (!row.Deleted)
                    rows.Add(row);
            }

            return rows;
        }
    }

    /// <summary>Exact search over live rows. Scores are raw inner products. Takes no lock (see remarks).</summary>
    public void Search(ReadOnlySpan<float> query, FilterNode filter, string? timePath, TopK results, ref int matched)
    {
        // Count first: every row below it was written, and its chunk published, before the count was.
        var count = Volatile.Read(ref _count);
        var chunks = Volatile.Read(ref _chunks);
        if (count == 0)
            return;
        var q = query.ToArray();
        var local = 0;
        var sync = new object();
        Parallel.ForEach(
            System.Collections.Concurrent.Partitioner.Create(0, count, 4096),
            () => new TopK(results.Capacity),
            (range, _, top) =>
            {
                var hits = 0;
                for (var i = range.Item1; i < range.Item2; i++)
                {
                    var row = chunks[i >> ChunkShift][i & (ChunkRows - 1)];
                    if (row.Deleted || !DocumentFilterEvaluator.Matches(filter, row.Fields, timePath, row.TimeOrNull))
                        continue;
                    hits++;
                    top.Add(VectorMath.Dot(q, row.Vector), new Candidate(row));
                }

                Interlocked.Add(ref local, hits);
                return top;
            },
            top =>
            {
                lock (sync)
                    results.Merge(top);
            });
        matched += local;
    }

    private MemRow RowAt(int slot) => _chunks[slot >> ChunkShift][slot & (ChunkRows - 1)];
}

internal sealed class MemRow
{
    private volatile bool _deleted;

    public required string Id { get; init; }
    public required float[] Vector { get; init; }
    public required IReadOnlyDictionary<string, IReadOnlyList<FieldValue>> Fields { get; init; }
    public required IReadOnlyList<string> Terms { get; init; }
    public long Time { get; init; } = long.MinValue;
    public long? TimeOrNull => Time == long.MinValue ? null : Time;

    /// <summary>Set under the owning buffer's lock; read without it by searches and by the background seal.</summary>
    public bool Deleted
    {
        get => _deleted;
        set => _deleted = value;
    }

    public BuildRow ToBuildRow() => new() { Id = Id, Vector = Vector, Terms = Terms, Time = Time };
}

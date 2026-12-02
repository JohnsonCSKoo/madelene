namespace Madelene.Indexing;

/// <summary>
/// The candidate pool of a parallel scan: the <see cref="Capacity"/> highest scores among all scanned rows, each row
/// identified by a 64-bit key (the search uses work-item index × 2³² + row, i.e. plan order).
/// <para>
/// Each scanning thread appends to its own unordered <see cref="Local"/> buffer and, when the buffer holds 2 ×
/// capacity entries, finds the capacity-th largest score (quickselect) and keeps the entries at or above it: amortized
/// O(1) per add, instead of a heap operation per add plus a serialized heap merge of every thread's full pool.
/// </para>
/// <para>
/// Exact, not approximate: a buffer's capacity-th largest score is the capacity-th largest of a subset of all scores,
/// so it never exceeds the global one. The largest such value across threads is shared as <see cref="Floor"/>, and
/// rows scoring below it are skipped; rows scoring equal to it are kept, so ties are never lost. <see cref="Select"/>
/// then picks the top capacity with ties at the boundary broken by the smaller key, so the pool is the same for the
/// same plan whatever the thread timing.
/// </para>
/// </summary>
internal sealed class ScanPool(int capacity)
{
    private readonly List<Local> _locals = [];
    private float _floor = float.NegativeInfinity;

    public int Capacity { get; } = capacity >= 1 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));

    /// <summary>A lower bound of the final pool's smallest score; only rises.</summary>
    public float Floor => Volatile.Read(ref _floor);

    public Local CreateLocal() => new(Capacity);

    /// <summary>Raises <see cref="Floor"/> to <paramref name="value"/> if that is higher.</summary>
    public void Raise(float value)
    {
        var current = Volatile.Read(ref _floor);
        while (value > current)
        {
            var seen = Interlocked.CompareExchange(ref _floor, value, current);
            if (seen == current)
                return;
            current = seen;
        }
    }

    /// <summary>Hands a thread's buffer back (thread-safe); call once per buffer after its last add.</summary>
    public void Complete(Local local)
    {
        if (local.Count > Capacity)
        {
            local.Trim();
            Raise(local.Floor);
        }

        lock (_locals)
            _locals.Add(local);
    }

    /// <summary>The pool, in ascending key order: every entry above the capacity-th largest score, then the
    /// entries equal to it with the smallest keys, up to <see cref="Capacity"/>.</summary>
    public (long[] Keys, float[] Scores) Select()
    {
        var floor = Floor;
        var total = 0;
        foreach (var local in _locals)
            for (var i = 0; i < local.Count; i++)
                if (local.Scores[i] >= floor)
                    total++;

        var keys = new long[total];
        var scores = new float[total];
        var n = 0;
        foreach (var local in _locals)
            for (var i = 0; i < local.Count; i++)
                if (local.Scores[i] >= floor)
                {
                    keys[n] = local.Keys[i];
                    scores[n++] = local.Scores[i];
                }

        Array.Sort(keys, scores);
        if (n <= Capacity)
            return (keys, scores);

        var kth = KthLargest((float[])scores.Clone(), n, Capacity);
        var above = 0;
        for (var i = 0; i < n; i++)
            if (scores[i] > kth)
                above++;
        var tiesTaken = Capacity - above;
        var w = 0;
        for (var i = 0; i < n; i++)
        {
            var s = scores[i];
            if (s > kth || (s == kth && tiesTaken-- > 0))
            {
                keys[w] = keys[i];
                scores[w++] = s;
            }
        }

        Array.Resize(ref keys, w);
        Array.Resize(ref scores, w);
        return (keys, scores);
    }

    /// <summary>The k-th largest of <paramref name="a"/>[0..n) (1 ≤ k ≤ n). Permutes the array.</summary>
    internal static float KthLargest(float[] a, int n, int k)
    {
        int lo = 0, hi = n - 1, target = k - 1;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            // Median of three, arranged so a[lo] >= a[mid] >= a[hi].
            if (a[mid] > a[lo])
                (a[mid], a[lo]) = (a[lo], a[mid]);
            if (a[hi] > a[lo])
                (a[hi], a[lo]) = (a[lo], a[hi]);
            if (a[hi] > a[mid])
                (a[hi], a[mid]) = (a[mid], a[hi]);
            var pivot = a[mid];
            int i = lo, j = hi;
            while (i <= j)
            {
                while (a[i] > pivot)
                    i++;
                while (a[j] < pivot)
                    j--;
                if (i <= j)
                {
                    (a[i], a[j]) = (a[j], a[i]);
                    i++;
                    j--;
                }
            }

            // Descending partition: [lo..j] >= pivot >= [i..hi], and anything strictly between equals the pivot.
            if (target <= j)
                hi = j;
            else if (target >= i)
                lo = i;
            else
                return pivot;
        }

        return a[lo];
    }

    /// <summary>One thread's unordered buffer. Not thread-safe.</summary>
    internal sealed class Local
    {
        private readonly int _capacity;
        private float[]? _scratch;

        public Local(int capacity)
        {
            _capacity = capacity;
            var initial = System.Math.Min(2 * capacity, 256);
            Scores = new float[initial];
            Keys = new long[initial];
        }

        public float[] Scores { get; private set; }
        public long[] Keys { get; private set; }
        public int Count { get; private set; }

        /// <summary>This buffer's capacity-th largest score once it has had that many (else −∞); only rises.</summary>
        public float Floor { get; private set; } = float.NegativeInfinity;

        /// <summary>Adds an entry scoring at least <see cref="Floor"/>. Returns true when <see cref="Floor"/> rose.</summary>
        public bool Add(float score, long key)
        {
            var rose = false;
            if (Count == Scores.Length)
            {
                if (Count >= 2 * _capacity)
                {
                    Trim();
                    rose = true;
                    if (score < Floor)
                        return true;
                }

                if (Count == Scores.Length)
                    Grow();
            }

            Scores[Count] = score;
            Keys[Count++] = key;
            return rose;
        }

        /// <summary>Keeps the entries at or above the capacity-th largest score (Count &gt; capacity).</summary>
        public void Trim()
        {
            if (_scratch == null || _scratch.Length < Count)
                _scratch = new float[Scores.Length];
            Array.Copy(Scores, _scratch, Count);
            var kth = KthLargest(_scratch, Count, _capacity);
            var w = 0;
            for (var i = 0; i < Count; i++)
                if (Scores[i] >= kth)
                {
                    Scores[w] = Scores[i];
                    Keys[w++] = Keys[i];
                }

            Count = w;
            Floor = kth;
        }

        private void Grow()
        {
            var size = Scores.Length < 2 * _capacity ? System.Math.Min(2 * _capacity, Scores.Length * 2) : Scores.Length * 2;
            var scores = Scores;
            var keys = Keys;
            Array.Resize(ref scores, size);
            Array.Resize(ref keys, size);
            Scores = scores;
            Keys = keys;
        }
    }
}

using System.Numerics;
using System.Runtime.CompilerServices;

namespace Madelene.Filtering;

/// <summary>Dense, fixed-length bitset over segment row numbers.</summary>
public sealed class Bitset
{
    private readonly ulong[] _words;

    public Bitset(int length, bool fill = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        Length = length;
        _words = new ulong[(length + 63) >> 6];
        if (fill)
            SetAll();
    }

    private Bitset(int length, ulong[] words)
    {
        Length = length;
        _words = words;
    }

    public int Length { get; }

    internal ulong[] Words => _words;

    public static Bitset FromWords(int length, ReadOnlySpan<ulong> words)
    {
        var bits = new Bitset(length);
        words[..bits._words.Length].CopyTo(bits._words);
        bits.ClearTail();
        return bits;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Get(int index) => (_words[index >> 6] & (1UL << index)) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(int index) => _words[index >> 6] |= 1UL << index;

    /// <summary>Thread-safe set, for tombstones written while readers scan.</summary>
    public bool SetAtomic(int index)
    {
        ref var word = ref _words[index >> 6];
        var mask = 1UL << index;
        var before = Interlocked.Or(ref word, mask);
        return (before & mask) == 0;
    }

    public void Clear(int index) => _words[index >> 6] &= ~(1UL << index);

    public void SetAll()
    {
        Array.Fill(_words, ulong.MaxValue);
        ClearTail();
    }

    public Bitset Clone() => new(Length, (ulong[])_words.Clone());

    public void And(Bitset other)
    {
        Check(other);
        for (var i = 0; i < _words.Length; i++)
            _words[i] &= other._words[i];
    }

    public void Or(Bitset other)
    {
        Check(other);
        for (var i = 0; i < _words.Length; i++)
            _words[i] |= other._words[i];
    }

    public void AndNot(Bitset other)
    {
        Check(other);
        for (var i = 0; i < _words.Length; i++)
            _words[i] &= ~other._words[i];
    }

    public void Not()
    {
        for (var i = 0; i < _words.Length; i++)
            _words[i] = ~_words[i];
        ClearTail();
    }

    public void OrWords(ReadOnlySpan<ulong> words)
    {
        for (var i = 0; i < _words.Length; i++)
            _words[i] |= words[i];
    }

    public int Count()
    {
        var count = 0;
        foreach (var w in _words)
            count += BitOperations.PopCount(w);
        return count;
    }

    /// <summary>Number of set bits in [start, end).</summary>
    public int CountRange(int start, int end)
    {
        var count = 0;
        for (var p = start; p < end;)
        {
            var w = p >> 6;
            var wordEnd = System.Math.Min(end, (w + 1) << 6);
            count += BitOperations.PopCount(RangeBits(w, p, wordEnd));
            p = wordEnd;
        }

        return count;
    }

    /// <summary>True if any bit in [<paramref name="start"/>, <paramref name="end"/>) is set.</summary>
    public bool AnySet(int start, int end)
    {
        for (var p = start; p < end;)
        {
            var w = p >> 6;
            var wordEnd = System.Math.Min(end, (w + 1) << 6);
            if (RangeBits(w, p, wordEnd) != 0)
                return true;
            p = wordEnd;
        }

        return false;
    }

    /// <summary>Word <paramref name="w"/> masked to bit positions [<paramref name="from"/>, <paramref name="to"/>),
    /// which lie within that word (to may be the next word's first bit).</summary>
    private ulong RangeBits(int w, int from, int to)
    {
        var bits = _words[w] & (~0UL << (from & 63));
        if ((to & 63) != 0)
            bits &= (1UL << (to & 63)) - 1;
        return bits;
    }

    /// <summary>
    /// Writes the indexes of the set bits in [<paramref name="position"/>, <paramref name="end"/>) to
    /// <paramref name="rows"/>, at most rows.Length of them, a 64-bit word at a time (clear words cost one load), and
    /// moves <paramref name="position"/> past the last one written (to <paramref name="end"/> when none are left).
    /// Returns how many were written; fewer than rows.Length only when the range is done.
    /// </summary>
    internal int CollectSet(ref int position, int end, Span<int> rows)
    {
        var n = 0;
        var p = position;
        while (p < end)
        {
            var w = p >> 6;
            var wordEnd = System.Math.Min(end, (w + 1) << 6);
            var bits = _words[w] & (~0UL << (p & 63));
            if ((wordEnd & 63) != 0)
                bits &= (1UL << (wordEnd & 63)) - 1;
            while (bits != 0)
            {
                if (n == rows.Length)
                {
                    position = p;
                    return n;
                }

                var row = (w << 6) + BitOperations.TrailingZeroCount(bits);
                rows[n++] = row;
                p = row + 1;
                bits &= bits - 1;
            }

            p = wordEnd;
        }

        position = p;
        return n;
    }

    public IEnumerable<int> EnumerateSet()
    {
        for (var wi = 0; wi < _words.Length; wi++)
        {
            var w = _words[wi];
            while (w != 0)
            {
                var bit = BitOperations.TrailingZeroCount(w);
                yield return (wi << 6) + bit;
                w &= w - 1;
            }
        }
    }

    private void ClearTail()
    {
        var tail = Length & 63;
        if (tail != 0 && _words.Length > 0)
            _words[^1] &= (1UL << tail) - 1;
    }

    private void Check(Bitset other)
    {
        if (other.Length != Length)
            throw new ArgumentException($"Bitset length mismatch ({Length} vs {other.Length}).");
    }
}

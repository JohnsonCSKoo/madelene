using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Madelene.Quantization;

/// <summary>
/// The rotated query quantized to B bits per dimension (4 ≤ B ≤ 8), stored as B bit-planes in the code layout
/// (RaBitQ's query quantization; Elastic's BBQ uses B = 4). With q'_i ≈ lo + Δ·u_i (u_i in 0..2^B−1), the sum over a
/// code plane's set bits is S ≈ lo·popcount(code) + Δ·Σ_b 2^b·popcount(code AND plane_b): bitwise work on the
/// 96-byte plane instead of 96 lookups into a 96 KB float table.
/// </summary>
internal sealed class IntQuery
{
    public const int MinBits = 4, MaxBits = 8;
    private readonly byte[] _planes; // plane b at [b * codeBytes, (b + 1) * codeBytes)
    private readonly int _codeBytes;

    public int Bits { get; }
    public float Low { get; }
    public float Step { get; }

    /// <summary>Σ of the quantized query values, used in place of Q so both terms carry the same rounding.</summary>
    public float QuantizedSum { get; }

    /// <summary>The bit-planes, to pin once per scan.</summary>
    public byte[] Planes => _planes;

    public IntQuery(ReadOnlySpan<float> rotatedQuery, int bits)
    {
        if (bits is < MinBits or > MaxBits)
            throw new ArgumentOutOfRangeException(nameof(bits));
        Bits = bits;
        _codeBytes = BinaryCodec.CodeBytes(rotatedQuery.Length);
        _planes = new byte[bits * _codeBytes];
        float lo = float.PositiveInfinity, hi = float.NegativeInfinity;
        foreach (var v in rotatedQuery)
        {
            lo = MathF.Min(lo, v);
            hi = MathF.Max(hi, v);
        }

        var top = (1 << bits) - 1;
        var step = hi > lo ? (hi - lo) / top : 0f;
        long sumU = 0;
        for (var i = 0; i < rotatedQuery.Length; i++)
        {
            var u = step > 0 ? (int)MathF.Round((rotatedQuery[i] - lo) / step) : 0;
            u = System.Math.Clamp(u, 0, top);
            sumU += u;
            for (var b = 0; b < bits; b++)
                if ((u & (1 << b)) != 0)
                    _planes[b * _codeBytes + (i >> 3)] |= (byte)(1 << (i & 7));
        }

        Low = lo;
        Step = step;
        QuantizedSum = lo * rotatedQuery.Length + step * sumU;
    }

    /// <summary>Estimated Σ q'_i over the set bits of one code plane; <paramref name="planes"/> is the pinned <see cref="Planes"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe float SumSetBits(byte* code, byte* planes)
    {
        WeightedPopCount(code, planes, _codeBytes, Bits, out var weighted, out var count);
        return Low * count + Step * weighted;
    }

    /// <summary>
    /// weighted = Σ_b 2^b · popcount(code AND plane_b), count = popcount(code). AVX2: per 32 code bytes, a nibble
    /// table popcount of each plane, combined in bytes four planes at a time (≤ 8 · 15 = 120 per byte, so no
    /// overflow); each group is summed with vpsadbw into its own accumulator, the high group shifted by 4 at the end.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static unsafe void WeightedPopCount(byte* code, byte* planes, int codeBytes, int bits, out long weighted, out int count)
    {
        var j = 0;
        long w = 0, c = 0;
        if (Avx2.IsSupported && codeBytes >= 32)
        {
            var nibbles = Vector256.Create((byte)0, 1, 1, 2, 1, 2, 2, 3, 1, 2, 2, 3, 2, 3, 3, 4,
                0, 1, 1, 2, 1, 2, 2, 3, 1, 2, 2, 3, 2, 3, 3, 4);
            var low4 = Vector256.Create((byte)0x0F);
            var wLow = Vector256<ulong>.Zero;  // planes 0..3
            var wHigh = Vector256<ulong>.Zero; // planes 4..7
            var cAcc = Vector256<ulong>.Zero;
            var lowTop = System.Math.Min(bits, 4) - 1;
            for (; j + 32 <= codeBytes; j += 32)
            {
                var v = Avx.LoadVector256(code + j);
                var acc = Vector256<byte>.Zero;
                for (var b = lowTop; b >= 0; b--)
                    acc = Avx2.Add(Avx2.Add(acc, acc), PopCountBytes(Avx2.And(v, Avx.LoadVector256(planes + b * codeBytes + j)), nibbles, low4));
                wLow = Avx2.Add(wLow, Avx2.SumAbsoluteDifferences(acc, Vector256<byte>.Zero).AsUInt64());
                if (bits > 4)
                {
                    acc = Vector256<byte>.Zero;
                    for (var b = bits - 1; b >= 4; b--)
                        acc = Avx2.Add(Avx2.Add(acc, acc), PopCountBytes(Avx2.And(v, Avx.LoadVector256(planes + b * codeBytes + j)), nibbles, low4));
                    wHigh = Avx2.Add(wHigh, Avx2.SumAbsoluteDifferences(acc, Vector256<byte>.Zero).AsUInt64());
                }

                cAcc = Avx2.Add(cAcc, Avx2.SumAbsoluteDifferences(PopCountBytes(v, nibbles, low4), Vector256<byte>.Zero).AsUInt64());
            }

            w = (long)(wLow.GetElement(0) + wLow.GetElement(1) + wLow.GetElement(2) + wLow.GetElement(3))
                + ((long)(wHigh.GetElement(0) + wHigh.GetElement(1) + wHigh.GetElement(2) + wHigh.GetElement(3)) << 4);
            c = (long)(cAcc.GetElement(0) + cAcc.GetElement(1) + cAcc.GetElement(2) + cAcc.GetElement(3));
        }

        for (; j + 8 <= codeBytes; j += 8)
        {
            var v = *(ulong*)(code + j);
            c += BitOperations.PopCount(v);
            for (var b = 0; b < bits; b++)
                w += (long)BitOperations.PopCount(v & *(ulong*)(planes + b * codeBytes + j)) << b;
        }

        for (; j < codeBytes; j++)
        {
            uint v = code[j];
            c += BitOperations.PopCount(v);
            for (var b = 0; b < bits; b++)
                w += (long)BitOperations.PopCount(v & planes[b * codeBytes + j]) << b;
        }

        weighted = w;
        count = (int)c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> PopCountBytes(Vector256<byte> x, Vector256<byte> nibbles, Vector256<byte> low4) =>
        Avx2.Add(Avx2.Shuffle(nibbles, Avx2.And(x, low4)),
            Avx2.Shuffle(nibbles, Avx2.And(Avx2.ShiftRightLogical(x.AsUInt16(), 4).AsByte(), low4)));
}

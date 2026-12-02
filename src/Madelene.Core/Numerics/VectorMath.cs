using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Madelene.Numerics;

internal static class VectorMath
{
    /// <summary>Fused multiply-add is a single instruction here (x86 FMA3, Arm64); elsewhere multiply then add.</summary>
    private static readonly bool s_fusedMultiplyAdd = Fma.IsSupported || System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.IsSupported;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var n = a.Length;
        var i = 0;
        var acc = Vector<float>.Zero;
        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count)
        {
            var va = MemoryMarshal.Cast<float, Vector<float>>(a);
            var vb = MemoryMarshal.Cast<float, Vector<float>>(b);
            for (var v = 0; v < va.Length; v++)
                acc += va[v] * vb[v];
            i = va.Length * Vector<float>.Count;
        }

        var sum = Vector.Sum(acc);
        for (; i < n; i++)
            sum += a[i] * b[i];
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> MultiplyAdd(Vector<float> a, Vector<float> b, Vector<float> c) =>
        s_fusedMultiplyAdd ? Vector.FusedMultiplyAdd(a, b, c) : a * b + c;

    /// <summary>
    /// Dot products of four vectors with one shared vector, into <paramref name="result"/>[0..3]. Each element of the
    /// shared vector is loaded once for all four, so a loop over many shared vectors (centroids, matrix rows) reads
    /// each of them once per four points instead of once per point; that, and eight independent accumulators, make
    /// it ~2× faster per dot product than <see cref="Dot"/> (round 3 microbenchmark: k-means assignment, 768 dims).
    /// </summary>
    public static void Dot4(ReadOnlySpan<float> shared, ReadOnlySpan<float> p0, ReadOnlySpan<float> p1, ReadOnlySpan<float> p2,
        ReadOnlySpan<float> p3, Span<float> result)
    {
        var n = shared.Length;
        if (p0.Length < n || p1.Length < n || p2.Length < n || p3.Length < n || result.Length < 4)
            throw new ArgumentException("Vectors are shorter than the shared vector.");
        float r0 = 0, r1 = 0, r2 = 0, r3 = 0;
        var i = 0;
        if (Vector.IsHardwareAccelerated && n >= 2 * Vector<float>.Count)
        {
            ref var s = ref MemoryMarshal.GetReference(shared);
            ref var x0 = ref MemoryMarshal.GetReference(p0);
            ref var x1 = ref MemoryMarshal.GetReference(p1);
            ref var x2 = ref MemoryMarshal.GetReference(p2);
            ref var x3 = ref MemoryMarshal.GetReference(p3);
            Vector<float> a0 = default, a1 = default, a2 = default, a3 = default;
            Vector<float> b0 = default, b1 = default, b2 = default, b3 = default;
            var w = Vector<float>.Count;
            for (; i + 2 * w <= n; i += 2 * w)
            {
                var sa = Vector.LoadUnsafe(ref s, (nuint)i);
                var sb = Vector.LoadUnsafe(ref s, (nuint)(i + w));
                a0 = MultiplyAdd(Vector.LoadUnsafe(ref x0, (nuint)i), sa, a0);
                b0 = MultiplyAdd(Vector.LoadUnsafe(ref x0, (nuint)(i + w)), sb, b0);
                a1 = MultiplyAdd(Vector.LoadUnsafe(ref x1, (nuint)i), sa, a1);
                b1 = MultiplyAdd(Vector.LoadUnsafe(ref x1, (nuint)(i + w)), sb, b1);
                a2 = MultiplyAdd(Vector.LoadUnsafe(ref x2, (nuint)i), sa, a2);
                b2 = MultiplyAdd(Vector.LoadUnsafe(ref x2, (nuint)(i + w)), sb, b2);
                a3 = MultiplyAdd(Vector.LoadUnsafe(ref x3, (nuint)i), sa, a3);
                b3 = MultiplyAdd(Vector.LoadUnsafe(ref x3, (nuint)(i + w)), sb, b3);
            }

            r0 = Vector.Sum(a0 + b0);
            r1 = Vector.Sum(a1 + b1);
            r2 = Vector.Sum(a2 + b2);
            r3 = Vector.Sum(a3 + b3);
        }

        for (; i < n; i++)
        {
            var v = shared[i];
            r0 += v * p0[i];
            r1 += v * p1[i];
            r2 += v * p2[i];
            r3 += v * p3[i];
        }

        result[0] = r0;
        result[1] = r1;
        result[2] = r2;
        result[3] = r3;
    }

    public static float Norm(ReadOnlySpan<float> a) => MathF.Sqrt(Dot(a, a));

    public static void NormalizeInPlace(Span<float> a)
    {
        var norm = Norm(a);
        if (norm <= 0 || float.IsNaN(norm))
            throw new ArgumentException("Cannot normalize a zero or NaN vector.");
        var inv = 1f / norm;
        for (var i = 0; i < a.Length; i++)
            a[i] *= inv;
    }

    /// <summary>Dot product of a float query with an int8 vector (no scale applied).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe float DotInt8(ReadOnlySpan<float> q, ReadOnlySpan<sbyte> v)
    {
        var n = q.Length;
        if (v.Length < n)
            throw new ArgumentException("The int8 vector is shorter than the query.");
        var sum0 = 0f;
        var sum1 = 0f;
        var sum2 = 0f;
        var sum3 = 0f;
        var i = 0;
        if (Avx2.IsSupported && Fma.IsSupported && n >= 16)
        {
            // Sign-extend 8 int8 values to int32 straight from memory, convert to float, multiply-add: ~7× the scalar
            // loop (round 3 microbenchmark, 768 dims). The sum order differs from the scalar loop by float rounding only.
            fixed (float* qp = q)
            fixed (sbyte* vp = v)
            {
                Vector256<float> a = Vector256<float>.Zero, b = Vector256<float>.Zero;
                for (; i + 16 <= n; i += 16)
                {
                    a = Fma.MultiplyAdd(Avx.LoadVector256(qp + i), Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(vp + i)), a);
                    b = Fma.MultiplyAdd(Avx.LoadVector256(qp + i + 8), Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(vp + i + 8)), b);
                }

                sum0 = Vector256.Sum(a + b);
            }
        }

        for (; i + 4 <= n; i += 4)
        {
            sum0 += q[i] * v[i];
            sum1 += q[i + 1] * v[i + 1];
            sum2 += q[i + 2] * v[i + 2];
            sum3 += q[i + 3] * v[i + 3];
        }

        for (; i < n; i++)
            sum0 += q[i] * v[i];
        return sum0 + sum1 + sum2 + sum3;
    }

    /// <summary>y = M x for a row-major square matrix.</summary>
    public static void MatVec(ReadOnlySpan<float> matrix, ReadOnlySpan<float> x, Span<float> y)
    {
        var d = x.Length;
        for (var r = 0; r < d; r++)
            y[r] = Dot(matrix.Slice(r * d, d), x);
    }

    /// <summary>y_k = M x_k for four vectors at once (see <see cref="Dot4"/>).</summary>
    public static void MatVec4(ReadOnlySpan<float> matrix, ReadOnlySpan<float> x0, ReadOnlySpan<float> x1, ReadOnlySpan<float> x2,
        ReadOnlySpan<float> x3, Span<float> y0, Span<float> y1, Span<float> y2, Span<float> y3)
    {
        var d = x0.Length;
        Span<float> r = stackalloc float[4];
        for (var row = 0; row < d; row++)
        {
            Dot4(matrix.Slice(row * d, d), x0, x1, x2, x3, r);
            y0[row] = r[0];
            y1[row] = r[1];
            y2[row] = r[2];
            y3[row] = r[3];
        }
    }
}

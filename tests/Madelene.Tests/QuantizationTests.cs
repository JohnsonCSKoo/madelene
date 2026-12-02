using Madelene.Numerics;
using Madelene.Quantization;
using Xunit;

namespace Madelene.Tests;

public sealed class QuantizationTests
{
    [Fact]
    public void RotationIsOrthogonal()
    {
        var rotation = RandomRotation.Create(64, seed: 1);
        var m = rotation.Matrix.ToArray();
        for (var a = 0; a < 64; a++)
        for (var b = 0; b < 64; b++)
        {
            var dot = VectorMath.Dot(m.AsSpan(a * 64, 64), m.AsSpan(b * 64, 64));
            Assert.InRange(dot, a == b ? 0.999f : -0.001f, a == b ? 1.001f : 0.001f);
        }
    }

    [Fact]
    public unsafe void OneBitEstimatorIsUnbiasedWithTheExpectedError()
    {
        const int dims = 768;
        var rng = new Random(3);
        var rotation = RandomRotation.Create(dims, seed: 2);
        var codeBytes = BinaryCodec.CodeBytes(dims);
        var lut = new float[codeBytes * 256];
        var errors = new List<double>();
        var rotated = new float[dims];
        var rotatedQuery = new float[dims];
        var code = new byte[codeBytes];
        for (var trial = 0; trial < 400; trial++)
        {
            var o = TestData.Normalize(TestData.Gaussian(rng, dims));
            var q = TestData.Normalize(TestData.Gaussian(rng, dims));
            rotation.Apply(o, rotated);
            var factor = BinaryCodec.Encode(rotated, code);
            rotation.Apply(q, rotatedQuery);
            var querySum = BinaryCodec.BuildLookup(rotatedQuery, lut);
            float setSum;
            fixed (byte* c = code)
            fixed (float* l = lut)
                setSum = BinaryCodec.SumSetBits(c, codeBytes, l);
            var estimate = factor * (2 * setSum - querySum);
            errors.Add(estimate - TestData.Dot(o, q));
        }

        var mean = errors.Average();
        var std = Math.Sqrt(errors.Average(e => (e - mean) * (e - mean)));
        // RaBitQ: error ≈ sqrt(1 - <x̄,o>²)/<x̄,o> / sqrt(D - 1) with <x̄,o> ≈ 0.8 for unit vectors → ≈ 0.027.
        Assert.InRange(mean, -0.006, 0.006);
        Assert.InRange(std, 0.015, 0.035);
    }

    [Theory]
    [InlineData(768)]
    [InlineData(64)]
    [InlineData(37)]
    [InlineData(5)]
    public void BlockedKernelsMatchPlainDotProducts(int dims)
    {
        var rng = new Random(dims);
        float[] Rand() => Enumerable.Range(0, dims).Select(_ => (float)(rng.NextDouble() * 2 - 1)).ToArray();
        static double Exact(float[] a, float[] b) => a.Zip(b).Sum(p => (double)p.First * p.Second);
        var shared = Rand();
        var p = Enumerable.Range(0, 4).Select(_ => Rand()).ToArray();
        var r = new float[4];
        VectorMath.Dot4(shared, p[0], p[1], p[2], p[3], r);
        for (var k = 0; k < 4; k++)
            Assert.Equal(Exact(shared, p[k]), r[k], 1e-3);

        var q = Rand();
        var int8 = Enumerable.Range(0, dims).Select(_ => (sbyte)rng.Next(-127, 128)).ToArray();
        var expected = q.Zip(int8).Sum(t => (double)t.First * t.Second);
        Assert.Equal(expected, VectorMath.DotInt8(q, int8), System.Math.Max(1e-3, System.Math.Abs(expected) * 1e-5));

        var matrix = Enumerable.Range(0, dims * dims).Select(_ => (float)(rng.NextDouble() * 2 - 1)).ToArray();
        var y = Enumerable.Range(0, 4).Select(_ => new float[dims]).ToArray();
        VectorMath.MatVec4(matrix, p[0], p[1], p[2], p[3], y[0], y[1], y[2], y[3]);
        var single = new float[dims];
        for (var k = 0; k < 4; k++)
        {
            VectorMath.MatVec(matrix, p[k], single);
            for (var d = 0; d < dims; d++)
                Assert.Equal(single[d], y[k][d], 1e-3);
        }
    }

    [Fact]
    public void BlockedAssignmentMatchesNearestCentroid()
    {
        var rng = new Random(5);
        const int dims = 48;
        float[] Rand() => TestData.Normalize(Enumerable.Range(0, dims).Select(_ => (float)(rng.NextDouble() * 2 - 1)).ToArray());
        var centroids = Enumerable.Range(0, 37).Select(_ => Rand()).ToArray();
        var points = Enumerable.Range(0, 1_003).Select(_ => Rand()).ToArray(); // not a multiple of 4
        var labels = SphericalKMeans.Assign(points, centroids);
        var loaded = SphericalKMeans.Assign(points.Length, dims, (i, buffer) => points[i].CopyTo(buffer, 0), centroids);
        for (var i = 0; i < points.Length; i++)
        {
            var best = Enumerable.Range(0, centroids.Length).MaxBy(c => centroids[c].Zip(points[i]).Sum(t => (double)t.First * t.Second));
            Assert.Equal(best, labels[i]);
            Assert.Equal(best, loaded[i]);
        }
    }

    [Fact]
    public unsafe void PrefetchAcceptsScatteredAndOverlappingRanges()
    {
        var buffer = new byte[1 << 20];
        fixed (byte* p = buffer)
        {
            var ranges = new (nint, int)[] { ((nint)p, 768), ((nint)(p + 100), 768), ((nint)(p + 8192), 768), ((nint)(p + 500_000), 768) };
            Madelene.Storage.MemoryPrefetch.Prefetch(ranges);
            Madelene.Storage.MemoryPrefetch.Prefetch([]);
        }
    }

    [Fact]
    public void Int8RoundTripIsClose()
    {
        var rng = new Random(4);
        var v = TestData.Normalize(TestData.Gaussian(rng, 768));
        var codes = new sbyte[768];
        var scale = Int8Codec.Encode(v, codes);
        var back = new float[768];
        Int8Codec.Decode(codes, scale, back);
        Assert.True(TestData.Dot(v, back) > 0.9995f);
    }
}

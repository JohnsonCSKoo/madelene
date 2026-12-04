using Madelene.Quantization;
using Xunit;

namespace Madelene.Tests;

public sealed class TwoBitCodecTests
{
    private static unsafe float Estimate(byte[] code, float f, float[] q, int bits)
    {
        var lut = new float[BinaryCodec.CodeBytes(q.Length) * 256];
        var sum = BinaryCodec.BuildLookup(q, lut);
        var n = BinaryCodec.CodeBytes(q.Length);
        fixed (byte* c = code)
        fixed (float* t = lut)
            return bits == 1
                ? f * (2f * BinaryCodec.SumSetBits(c, n, t) - sum)
                : f * (4f * BinaryCodec.SumSetBits(c, n, t) + 2f * BinaryCodec.SumSetBits(c + n, n, t) - 3f * sum);
    }

    [Theory]
    [InlineData(768)]
    [InlineData(100)]
    public void SignPlaneIsTheOneBitCodeAndSelfEstimateIsExact(int dims)
    {
        var rng = new Random(dims);
        var r = TestData.Gaussian(rng, dims);
        var one = new byte[BinaryCodec.CodeBytes(dims)];
        var two = new byte[2 * one.Length];
        BinaryCodec.Encode(r, one);
        var f = BinaryCodec.Encode2(r, two);
        Assert.Equal(one, two.Take(one.Length).ToArray());
        Assert.Equal(r.Sum(v => (double)v * v), Estimate(two, f, r, 2), 2);
    }

    [Fact]
    public void TwoBitEstimatesAreCloserThanOneBit()
    {
        const int dims = 768;
        var rng = new Random(5);
        double err1 = 0, err2 = 0;
        for (var trial = 0; trial < 200; trial++)
        {
            var r = TestData.Gaussian(rng, dims);
            var q = TestData.Gaussian(rng, dims);
            var exact = r.Zip(q, (a, b) => (double)a * b).Sum();
            var one = new byte[BinaryCodec.CodeBytes(dims)];
            var two = new byte[2 * one.Length];
            err1 += System.Math.Abs(Estimate(one, BinaryCodec.Encode(r, one), q, 1) - exact);
            err2 += System.Math.Abs(Estimate(two, BinaryCodec.Encode2(r, two), q, 2) - exact);
        }

        Assert.True(err2 < 0.6 * err1, $"1-bit {err1 / 200:F3}, 2-bit {err2 / 200:F3}");
    }
}

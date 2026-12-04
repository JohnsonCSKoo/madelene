using System.Numerics;
using Madelene.Quantization;
using Xunit;

namespace Madelene.Tests;

public sealed class IntQueryTests
{
    public static TheoryData<int, int> PopCountCases()
    {
        var data = new TheoryData<int, int>();
        foreach (var bits in new[] { 4, 5, 6, 7, 8 })
            foreach (var codeBytes in new[] { 1, 7, 8, 31, 32, 40, 96, 100 })
                data.Add(bits, codeBytes);
        return data;
    }

    [Theory]
    [MemberData(nameof(PopCountCases))]
    public unsafe void WeightedPopCountMatchesBitByBit(int bits, int codeBytes)
    {
        var rng = new Random(codeBytes * 16 + bits);
        var code = new byte[codeBytes];
        var planes = new byte[bits * codeBytes];
        for (var trial = 0; trial < 50; trial++)
        {
            rng.NextBytes(code);
            rng.NextBytes(planes);
            long expectedW = 0, expectedC = 0;
            for (var j = 0; j < codeBytes; j++)
            {
                expectedC += BitOperations.PopCount((uint)code[j]);
                for (var b = 0; b < bits; b++)
                    expectedW += (long)BitOperations.PopCount((uint)(code[j] & planes[b * codeBytes + j])) << b;
            }

            fixed (byte* c = code)
            fixed (byte* p = planes)
            {
                IntQuery.WeightedPopCount(c, p, codeBytes, bits, out var w, out var n);
                Assert.Equal(expectedW, w);
                Assert.Equal(expectedC, n);
            }
        }
    }

    [Theory]
    [InlineData(768, 4)]
    [InlineData(768, 5)]
    [InlineData(768, 6)]
    [InlineData(768, 8)]
    [InlineData(100, 6)]
    [InlineData(3, 4)]
    public unsafe void SumOverSetBitsIsWithinHalfAStepPerBit(int dims, int bits)
    {
        var rng = new Random(dims + bits);
        var query = Enumerable.Range(0, dims).Select(_ => (float)(rng.NextDouble() * 2 - 1) / MathF.Sqrt(dims)).ToArray();
        var iq = new IntQuery(query, bits);
        var code = new byte[BinaryCodec.CodeBytes(dims)];
        for (var trial = 0; trial < 100; trial++)
        {
            Array.Clear(code);
            var set = 0;
            var exact = 0.0;
            for (var i = 0; i < dims; i++)
                if (rng.Next(2) == 1)
                {
                    code[i >> 3] |= (byte)(1 << (i & 7));
                    exact += query[i];
                    set++;
                }

            fixed (byte* c = code)
            fixed (byte* p = iq.Planes)
            {
                var estimate = iq.SumSetBits(c, p);
                Assert.True(System.Math.Abs(estimate - exact) <= set * iq.Step / 2 + 1e-4,
                    $"estimate {estimate} exact {exact} set {set} step {iq.Step}");
            }
        }

        Assert.Equal(query.Sum(), iq.QuantizedSum, 1);
    }

    [Fact]
    public void MoreBitsGiveSmallerError()
    {
        const int dims = 768;
        var rng = new Random(9);
        var query = TestData.Gaussian(rng, dims);
        var errors = new[] { 4, 5, 6, 8 }.Select(bits =>
        {
            var iq = new IntQuery(query, bits);
            double err = 0;
            for (var i = 0; i < dims; i++)
            {
                var u = 0;
                for (var b = 0; b < bits; b++)
                    if ((iq.Planes[b * (dims / 8) + (i >> 3)] & (1 << (i & 7))) != 0)
                        u |= 1 << b;
                err += System.Math.Abs(iq.Low + iq.Step * u - query[i]);
            }

            return err;
        }).ToArray();
        for (var k = 1; k < errors.Length; k++)
            Assert.True(errors[k] < errors[k - 1], string.Join(", ", errors));
    }

    [Fact]
    public unsafe void ConstantQueryIsExact()
    {
        var query = Enumerable.Repeat(0.25f, 64).ToArray();
        var iq = new IntQuery(query, 6);
        var code = new byte[8];
        code[0] = 0b1011;
        fixed (byte* c = code)
        fixed (byte* p = iq.Planes)
            Assert.Equal(0.75f, iq.SumSetBits(c, p), 5);
        Assert.Equal(16f, iq.QuantizedSum, 4);
    }

    [Fact]
    public void BitsOutsideFourToEightAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new IntQuery(new float[16], 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => new IntQuery(new float[16], 9));
    }
}

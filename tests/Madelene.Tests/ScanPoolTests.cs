using Madelene.Filtering;
using Madelene.Indexing;
using Xunit;

namespace Madelene.Tests;

public sealed class ScanPoolTests
{
    /// <summary>The expected pool: top <paramref name="k"/> by score, ties broken by the smaller key, in key order.</summary>
    private static long[] Expected((long Key, float Score)[] all, int k) =>
        all.Where(x => !float.IsNaN(x.Score))
            .OrderByDescending(x => x.Score).ThenBy(x => x.Key)
            .Take(k).Select(x => x.Key).Order().ToArray();

    [Theory]
    [InlineData(1, 1_000, 0)]
    [InlineData(56, 50_000, 0)]
    [InlineData(1_000, 200_000, 0)]
    [InlineData(1_000, 200_000, 16)] // heavy ties: 16 distinct scores
    [InlineData(10_000, 300_000, 1_000)]
    [InlineData(500, 300, 0)] // fewer rows than the capacity
    public void ParallelPoolEqualsSortingEverything(int capacity, int rows, int distinct)
    {
        var rng = new Random(capacity + rows + distinct);
        var all = new (long Key, float Score)[rows];
        for (var i = 0; i < rows; i++)
        {
            var score = distinct > 0 ? rng.Next(distinct) / (float)distinct : (float)rng.NextDouble();
            if (i % 997 == 0)
                score = float.NaN;
            // Keys like the search's: work item × 2³² + row.
            all[i] = (((long)(i / 1_000) << 32) | (uint)(i % 1_000 * 7), score);
        }

        var expected = Expected(all, capacity);
        for (var run = 0; run < 3; run++)
        {
            var pool = new ScanPool(capacity);
            var chunks = Enumerable.Range(0, (rows + 999) / 1_000).ToArray();
            Parallel.ForEach(chunks, pool.CreateLocal, (chunk, _, local) =>
            {
                var min = System.Math.Max(local.Floor, pool.Floor);
                for (var i = chunk * 1_000; i < System.Math.Min(rows, chunk * 1_000 + 1_000); i++)
                {
                    if (!(all[i].Score >= min))
                        continue;
                    if (local.Add(all[i].Score, all[i].Key))
                        pool.Raise(local.Floor);
                    min = System.Math.Max(local.Floor, pool.Floor);
                }

                return local;
            }, pool.Complete);

            var (keys, scores) = pool.Select();
            Assert.Equal(expected, keys);
            for (var i = 0; i < keys.Length; i++)
                Assert.Equal(all.First(x => x.Key == keys[i]).Score, scores[i]);
        }
    }

    [Fact]
    public void KthLargestMatchesSorting()
    {
        var rng = new Random(5);
        foreach (var n in new[] { 1, 2, 3, 10, 101, 5_000 })
        foreach (var distinct in new[] { 0, 1, 3, 50 })
        {
            var values = Enumerable.Range(0, n).Select(_ => distinct > 0 ? rng.Next(distinct) : (float)rng.NextDouble()).ToArray();
            var sorted = values.OrderByDescending(v => v).ToArray();
            foreach (var k in new[] { 1, n / 2 + 1, n })
                Assert.Equal(sorted[k - 1], ScanPool.KthLargest((float[])values.Clone(), n, k));
        }
    }

    [Fact]
    public void CollectSetMatchesGetForAnyRangeAndBufferSize()
    {
        var rng = new Random(9);
        foreach (var density in new[] { 0.0, 0.01, 0.3, 1.0 })
        {
            var bits = new Bitset(1_000);
            for (var i = 0; i < 1_000; i++)
                if (rng.NextDouble() < density)
                    bits.Set(i);
            foreach (var (start, end) in new[] { (0, 1_000), (0, 64), (1, 63), (63, 65), (100, 100), (127, 999), (500, 501) })
            foreach (var size in new[] { 1, 3, 64, 256 })
            {
                var expected = Enumerable.Range(start, end - start).Where(bits.Get).ToList();
                var actual = new List<int>();
                var buffer = new int[size];
                var position = start;
                int count;
                while ((count = bits.CollectSet(ref position, end, buffer)) > 0)
                {
                    Assert.True(count == size || position == end);
                    actual.AddRange(buffer.Take(count));
                }

                Assert.Equal(end, position);
                Assert.Equal(expected, actual);
            }
        }
    }

    [Fact]
    public void CountRangeAndAnySetMatchGetForAnyRange()
    {
        var rng = new Random(11);
        foreach (var density in new[] { 0.0, 0.002, 0.3, 1.0 })
        {
            var bits = new Bitset(1_000);
            for (var i = 0; i < 1_000; i++)
                if (rng.NextDouble() < density)
                    bits.Set(i);
            for (var start = 0; start <= 1_000; start += 7)
            foreach (var length in new[] { 0, 1, 5, 63, 64, 65, 130, 1_000 })
            {
                var end = System.Math.Min(1_000, start + length);
                var expected = Enumerable.Range(start, end - start).Count(bits.Get);
                Assert.Equal(expected, bits.CountRange(start, end));
                Assert.Equal(expected > 0, bits.AnySet(start, end));
            }
        }
    }
}

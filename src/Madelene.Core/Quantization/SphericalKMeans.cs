using Madelene.Numerics;

namespace Madelene.Quantization;

/// <summary>Spherical k-means (cosine) used to build the IVF layer of large segments.</summary>
internal static class SphericalKMeans
{
    public static float[][] Train(IReadOnlyList<float[]> points, int k, int iterations, int maxSample, int seed, ParallelOptions? parallel = null)
    {
        parallel ??= Indexing.DedicatedScheduler.SharedPool;
        ArgumentOutOfRangeException.ThrowIfLessThan(k, 1);
        var rng = new Random(seed);
        var dims = points[0].Length;

        var sample = points.Count <= maxSample
            ? points.ToArray()
            : Enumerable.Range(0, maxSample).Select(_ => points[rng.Next(points.Count)]).ToArray();
        k = System.Math.Min(k, sample.Length);

        var centroids = new float[k][];
        var order = Enumerable.Range(0, sample.Length).OrderBy(_ => rng.Next()).ToArray();
        for (var c = 0; c < k; c++)
            centroids[c] = Normalized(sample[order[c]]);

        var labels = new int[sample.Length];
        for (var iter = 0; iter < iterations; iter++)
        {
            AssignInto(sample, centroids, labels, parallel);

            var sums = new double[k][];
            var counts = new int[k];
            for (var c = 0; c < k; c++)
                sums[c] = new double[dims];
            for (var i = 0; i < sample.Length; i++)
            {
                var c = labels[i];
                counts[c]++;
                var s = sums[c];
                var p = sample[i];
                for (var d = 0; d < dims; d++)
                    s[d] += p[d];
            }

            for (var c = 0; c < k; c++)
            {
                if (counts[c] == 0)
                {
                    centroids[c] = Normalized(sample[rng.Next(sample.Length)]); // re-seed empty cluster
                    continue;
                }

                var next = new float[dims];
                for (var d = 0; d < dims; d++)
                    next[d] = (float)sums[c][d];
                centroids[c] = TryNormalize(next) ? next : centroids[c];
            }
        }

        return centroids;
    }

    public static int[] Assign(IReadOnlyList<float[]> points, float[][] centroids)
    {
        var labels = new int[points.Count];
        AssignInto(points, centroids, labels, Indexing.DedicatedScheduler.SharedPool);
        return labels;
    }

    /// <summary>Assigns <paramref name="count"/> points that <paramref name="load"/> writes into per-thread buffers.</summary>
    public static int[] Assign(int count, int dims, Action<int, float[]> load, float[][] centroids, ParallelOptions? parallel = null)
    {
        var labels = new int[count];
        Parallel.For(0, (count + 3) / 4, parallel ?? Indexing.DedicatedScheduler.SharedPool,
            () => new[] { new float[dims], new float[dims], new float[dims], new float[dims] }, (block, _, p) =>
        {
            var first = block * 4;
            var m = System.Math.Min(4, count - first);
            for (var k = 0; k < m; k++)
                load(first + k, p[k]);
            NearestBlock(p, m, centroids, labels, first);
            return p;
        }, _ => { });
        return labels;
    }

    /// <summary>
    /// Labels points[0..m) (m ≤ 4) with their nearest centroid, written to labels[offset..]. Four points share each
    /// centroid load (<see cref="VectorMath.Dot4"/>); missing points are padded with the last one and discarded.
    /// Ties go to the lowest centroid index, as in a one-point scan.
    /// </summary>
    private static void NearestBlock(float[][] p, int m, float[][] centroids, int[] labels, int offset)
    {
        var p0 = p[0];
        var p1 = m > 1 ? p[1] : p0;
        var p2 = m > 2 ? p[2] : p1;
        var p3 = m > 3 ? p[3] : p2;
        Span<float> s = stackalloc float[4];
        Span<float> bestScore = stackalloc float[4];
        Span<int> best = stackalloc int[4];
        bestScore.Fill(float.NegativeInfinity);
        for (var c = 0; c < centroids.Length; c++)
        {
            VectorMath.Dot4(centroids[c], p0, p1, p2, p3, s);
            for (var k = 0; k < 4; k++)
            {
                if (s[k] > bestScore[k])
                {
                    bestScore[k] = s[k];
                    best[k] = c;
                }
            }
        }

        for (var k = 0; k < m; k++)
            labels[offset + k] = best[k];
    }

    private static void AssignInto(IReadOnlyList<float[]> points, float[][] centroids, int[] labels, ParallelOptions parallel)
    {
        Parallel.For(0, (points.Count + 3) / 4, parallel, block =>
        {
            var first = block * 4;
            var m = System.Math.Min(4, points.Count - first);
            var p = new float[m][];
            for (var k = 0; k < m; k++)
                p[k] = points[first + k];
            NearestBlock(p, m, centroids, labels, first);
        });
    }

    private static float[] Normalized(float[] v)
    {
        var copy = (float[])v.Clone();
        return TryNormalize(copy) ? copy : copy;
    }

    private static bool TryNormalize(float[] v)
    {
        var n = VectorMath.Norm(v);
        if (n <= 0 || float.IsNaN(n))
            return false;
        for (var i = 0; i < v.Length; i++)
            v[i] /= n;
        return true;
    }
}

using System.Text;
using Madelene.Numerics;
using Madelene.Quantization;

namespace Madelene.Storage;

/// <summary>
/// Writes an immutable segment: rows are grouped by IVF cluster (one cluster for small segments),
/// encoded as 1-bit codes (of the residual from the row's cluster centroid) + int8 rescoring vectors (residuals
/// from the index codebook, see <see cref="Int8Codebook"/>), and given posting lists for every filter term.
/// The directory is written under a temporary name and renamed when complete.
/// </summary>
internal static class SegmentBuilder
{
    private const int ChunkRows = 16_384;

    /// <param name="parallel">Where the build's parallel loops run; the index passes its seal or compaction scheduler.</param>
    public static string Build(string indexDirectory, long segmentId, long bucket, IReadOnlyList<BuildRow> rows, VectorIndexDefinition definition, RandomRotation rotation,
        Int8Codebook codebook, ParallelOptions? parallel = null)
    {
        parallel ??= Indexing.DedicatedScheduler.SharedPool;
        if (rows.Count == 0)
            throw new ArgumentException("Cannot build an empty segment.", nameof(rows));

        var finalDir = Path.Combine(indexDirectory, SegmentDirectoryName(segmentId));
        var tmpDir = finalDir + ".tmp";
        FileRetry.Run(() =>
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
            Directory.CreateDirectory(tmpDir);
        });

        var n = rows.Count;
        var dims = definition.Dimensions;
        var codeBits = definition.Options.CodeBits;
        var codeBytes = BinaryCodec.CodeBytes(dims) * codeBits;

        // Vectors are decoded per row into scratch buffers (rows carried over by compaction are int8), so a
        // merge holds ~1 KB per row instead of 3 KB of floats. Only the k-means training sample is materialized.

        // 1. Clusters (IVF lists) and the row order they imply.
        float[][] centroids;
        int[] labels;
        if (n >= definition.Options.IvfMinRows)
        {
            var lists = (int)System.Math.Clamp(System.Math.Round(definition.Options.IvfListsPerSqrtRow * System.Math.Sqrt(n)), 2, 65_536);
            var sample = (int)System.Math.Min(n, System.Math.Min(500_000L, lists * 128L));
            centroids = SphericalKMeans.Train(new DecodedVectors(rows, dims), lists, iterations: 10, maxSample: sample, seed: unchecked((int)segmentId * 7919 + 17), parallel);
            labels = SphericalKMeans.Assign(n, dims, (i, buffer) => rows[i].CopyVectorTo(buffer), centroids, parallel);
        }
        else
        {
            centroids = [Mean(rows, dims)];
            labels = new int[n];
        }

        var clusters = centroids.Length;
        var offsets = new int[clusters + 1];
        foreach (var l in labels)
            offsets[l + 1]++;
        for (var c = 0; c < clusters; c++)
            offsets[c + 1] += offsets[c];
        var cursor = (int[])offsets.Clone();
        var order = new int[n]; // new row -> source row
        for (var i = 0; i < n; i++)
            order[cursor[labels[i]]++] = i;

        // 2. Vector payloads, written in row order chunk by chunk.
        using (var codesFs = Create(tmpDir, SegmentFileNames.Codes))
        using (var factorsFs = Create(tmpDir, SegmentFileNames.Factors))
        using (var vecFs = Create(tmpDir, SegmentFileNames.Vectors))
        using (var scalesFs = Create(tmpDir, SegmentFileNames.Scales))
        using (var refsFs = Create(tmpDir, SegmentFileNames.Refs))
        {
            var codeChunk = new byte[ChunkRows * codeBytes];
            var factorChunk = new float[ChunkRows];
            var vecChunk = new sbyte[ChunkRows * dims];
            var scaleChunk = new float[ChunkRows];
            var refChunk = new byte[ChunkRows];
            for (var start = 0; start < n; start += ChunkRows)
            {
                var count = System.Math.Min(ChunkRows, n - start);
                // Rows go in blocks of four, so the rotation's matrix rows and the codebook's centroids are loaded once
                // per four rows (VectorMath.Dot4, ~2× faster than one row at a time).
                Parallel.For(0, (count + 3) / 4, parallel, () => new BlockScratch(dims), (block, _, s) =>
                {
                    var first = block * 4;
                    var m = System.Math.Min(4, count - first);
                    var needsCodebook = false;
                    for (var k = 0; k < m; k++)
                    {
                        var src = order[start + first + k];
                        rows[src].CopyVectorTo(s.Vector[k]);
                        var centre = centroids[labels[src]];
                        var v = s.Vector[k];
                        var r = s.Residual[k];
                        for (var d = 0; d < dims; d++)
                            r[d] = v[d] - centre[d];
                        needsCodebook |= rows[src].Source == null;
                    }

                    // A partial block repeats its last row; the extra results are discarded.
                    int k1 = System.Math.Min(1, m - 1), k2 = System.Math.Min(2, m - 1), k3 = System.Math.Min(3, m - 1);
                    rotation.Apply4(s.Residual[0], s.Residual[k1], s.Residual[k2], s.Residual[k3], s.Rotated[0], s.Rotated[1], s.Rotated[2], s.Rotated[3]);
                    if (needsCodebook)
                        codebook.Nearest4(s.Vector[0], s.Vector[k1], s.Vector[k2], s.Vector[k3], s.Nearest);
                    for (var k = 0; k < m; k++)
                    {
                        var i = first + k;
                        var src = order[start + i];
                        factorChunk[i] = codeBits == 2
                            ? BinaryCodec.Encode2(s.Rotated[k], codeChunk.AsSpan(i * codeBytes, codeBytes))
                            : BinaryCodec.Encode(s.Rotated[k], codeChunk.AsSpan(i * codeBytes, codeBytes));
                        var int8 = vecChunk.AsSpan(i * dims, dims);
                        if (rows[src].Source is { } source)
                        {
                            // Rows carried over by compaction keep their int8 vector: the codebook never changes, so
                            // copying is exact (re-encoding the decoded vector would add a second rounding error).
                            source.CopyInt8(rows[src].SourceRow, int8, out scaleChunk[i], out refChunk[i]);
                        }
                        else
                        {
                            refChunk[i] = codebook.EncodeAt(s.Nearest[k], s.Vector[k], s.Residual[k], int8, out scaleChunk[i]);
                        }
                    }

                    return s;
                }, _ => { });

                BinaryFiles.Append<byte>(codesFs, codeChunk.AsSpan(0, count * codeBytes));
                BinaryFiles.Append<float>(factorsFs, factorChunk.AsSpan(0, count));
                BinaryFiles.Append<sbyte>(vecFs, vecChunk.AsSpan(0, count * dims));
                BinaryFiles.Append<float>(scalesFs, scaleChunk.AsSpan(0, count));
                BinaryFiles.Append<byte>(refsFs, refChunk.AsSpan(0, count));
            }
        }

        var flatCentroids = new float[clusters * dims];
        for (var c = 0; c < clusters; c++)
            centroids[c].CopyTo(flatCentroids, c * dims);
        BinaryFiles.Write<float>(Path.Combine(tmpDir, SegmentFileNames.Centroids), flatCentroids);
        BinaryFiles.Write<int>(Path.Combine(tmpDir, SegmentFileNames.ClusterOffsets), offsets);

        // 3. Ids, id hash index and bloom filter.
        var idOffsets = new long[n + 1];
        var hashes = new ulong[n];
        using (var idFs = Create(tmpDir, SegmentFileNames.IdData))
        {
            long pos = 0;
            for (var r = 0; r < n; r++)
            {
                var id = rows[order[r]].Id;
                var bytes = Encoding.UTF8.GetBytes(id);
                idFs.Write(bytes);
                idOffsets[r] = pos;
                pos += bytes.Length;
                hashes[r] = Hashing.Hash64(id);
            }

            idOffsets[n] = pos;
        }

        BinaryFiles.Write<long>(Path.Combine(tmpDir, SegmentFileNames.IdOffsets), idOffsets);
        var hashRows = Enumerable.Range(0, n).ToArray();
        var sortedHashes = (ulong[])hashes.Clone();
        Array.Sort(sortedHashes, hashRows);
        BinaryFiles.Write<ulong>(Path.Combine(tmpDir, SegmentFileNames.IdHashes), sortedHashes);
        BinaryFiles.Write<int>(Path.Combine(tmpDir, SegmentFileNames.IdHashRows), hashRows);
        BinaryFiles.Write<ulong>(Path.Combine(tmpDir, SegmentFileNames.Bloom), Bloom.Build(hashes, n));

        // 4. Time column.
        long minTime = long.MaxValue, maxTime = long.MinValue;
        var hasTime = definition.TimePath != null;
        if (hasTime)
        {
            var times = new long[n];
            for (var r = 0; r < n; r++)
            {
                var t = rows[order[r]].Time;
                times[r] = t;
                if (t == long.MinValue)
                    continue;
                minTime = System.Math.Min(minTime, t);
                maxTime = System.Math.Max(maxTime, t);
            }

            BinaryFiles.Write<long>(Path.Combine(tmpDir, SegmentFileNames.Time), times);
        }

        if (minTime == long.MaxValue)
            minTime = maxTime = long.MinValue;

        // 5. Posting lists. Dense terms are stored as bitsets, sparse ones as sorted row arrays.
        WritePostings(tmpDir, rows, order, n);

        new SegmentMeta
        {
            Id = segmentId,
            Rows = n,
            Dimensions = dims,
            CodeBytes = codeBytes,
            CodeBits = codeBits,
            Clusters = clusters,
            CodebookEntries = codebook.Count,
            MinTime = minTime,
            MaxTime = maxTime,
            HasTime = hasTime,
            Bucket = bucket,
            CreatedUtc = DateTime.UtcNow,
        }.Save(Path.Combine(tmpDir, SegmentFileNames.Meta));

        FaultInjection.Hit("segment.before-publish");
        FileRetry.Run(() =>
        {
            if (Directory.Exists(finalDir))
                Directory.Delete(finalDir, recursive: true);
            Directory.Move(tmpDir, finalDir);
        });
        return finalDir;
    }

    public static string SegmentDirectoryName(long segmentId) => $"seg-{segmentId:D8}";

    /// <summary>Per-thread buffers for one block of four rows.</summary>
    private sealed class BlockScratch(int dims)
    {
        public float[][] Vector { get; } = [new float[dims], new float[dims], new float[dims], new float[dims]];
        public float[][] Residual { get; } = [new float[dims], new float[dims], new float[dims], new float[dims]];
        public float[][] Rotated { get; } = [new float[dims], new float[dims], new float[dims], new float[dims]];
        public int[] Nearest { get; } = new int[4];
    }

    private static void WritePostings(string dir, IReadOnlyList<BuildRow> rows, int[] order, int n)
    {
        var postings = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var r = 0; r < n; r++)
        {
            foreach (var term in rows[order[r]].Terms)
            {
                if (!postings.TryGetValue(term, out var list))
                    postings[term] = list = [];
                if (list.Count == 0 || list[^1] != r)
                    list.Add(r);
            }
        }

        var terms = postings.Keys.ToArray();
        Array.Sort(terms, StringComparer.Ordinal);
        var termOffsets = new long[terms.Length + 1];
        var postOffsets = new long[terms.Length];
        var postCounts = new int[terms.Length];
        var postKinds = new byte[terms.Length];
        var words = (n + 63) >> 6;

        using (var termFs = Create(dir, SegmentFileNames.TermData))
        using (var postFs = Create(dir, SegmentFileNames.Postings))
        {
            long termPos = 0, postPos = 0;
            var bitset = new ulong[words];
            for (var t = 0; t < terms.Length; t++)
            {
                var bytes = Encoding.UTF8.GetBytes(terms[t]);
                termFs.Write(bytes);
                termOffsets[t] = termPos;
                termPos += bytes.Length;

                var list = postings[terms[t]];
                postOffsets[t] = postPos;
                postCounts[t] = list.Count;
                if ((long)list.Count * 32 > n)
                {
                    postKinds[t] = (byte)PostingKind.Bitset;
                    Array.Clear(bitset);
                    foreach (var row in list)
                        bitset[row >> 6] |= 1UL << row;
                    BinaryFiles.Append<ulong>(postFs, bitset);
                    postPos += words * 8L;
                }
                else
                {
                    postKinds[t] = (byte)PostingKind.Array;
                    BinaryFiles.Append<int>(postFs, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list));
                    postPos += list.Count * 4L;
                }
            }

            termOffsets[terms.Length] = termPos;
        }

        BinaryFiles.Write<long>(Path.Combine(dir, SegmentFileNames.TermOffsets), termOffsets);
        BinaryFiles.Write<long>(Path.Combine(dir, SegmentFileNames.PostingOffsets), postOffsets);
        BinaryFiles.Write<int>(Path.Combine(dir, SegmentFileNames.PostingCounts), postCounts);
        BinaryFiles.Write<byte>(Path.Combine(dir, SegmentFileNames.PostingKinds), postKinds);
    }

    private static float[] Mean(IReadOnlyList<BuildRow> rows, int dims)
    {
        var sum = new double[dims];
        var v = new float[dims];
        foreach (var row in rows)
        {
            row.CopyVectorTo(v);
            for (var d = 0; d < dims; d++)
                sum[d] += v[d];
        }

        var mean = new float[dims];
        for (var d = 0; d < dims; d++)
            mean[d] = (float)(sum[d] / rows.Count);
        return mean;
    }

    /// <summary>Rows' vectors as a list; each access to an int8 row decodes a fresh array (used for the k-means sample only).</summary>
    private sealed class DecodedVectors(IReadOnlyList<BuildRow> rows, int dims) : IReadOnlyList<float[]>
    {
        public int Count => rows.Count;

        public float[] this[int index]
        {
            get
            {
                if (rows[index].Vector is { } full)
                    return full;
                var v = new float[dims];
                rows[index].CopyVectorTo(v);
                return v;
            }
        }

        public IEnumerator<float[]> GetEnumerator()
        {
            for (var i = 0; i < rows.Count; i++)
                yield return this[i];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static FileStream Create(string dir, string name) => BinaryFiles.CreateDurable(Path.Combine(dir, name));
}

internal enum PostingKind : byte
{
    Array = 1,
    Bitset = 2,
}

using Madelene.Numerics;

namespace Madelene.Quantization;

/// <summary>
/// Index-wide reference centroids for the int8 rescoring vectors. A row's int8 vector holds its residual from the
/// nearest codebook centroid (x − c is smaller than x, so the same 256 levels are finer), plus a one-byte reference
/// to that centroid. The codebook is trained once, at the index's first seal, and never changes, so compaction
/// carries rows' int8 vectors over unchanged instead of re-encoding them from a rounded copy (per-segment IVF
/// centroids would change at every merge and add a rounding error each time).
/// <para>
/// A row whose residual is not smaller than the vector itself (data unlike the first seal's) is stored as plain int8
/// with reference <see cref="None"/>, so the encoding is never worse than per-vector int8.
/// </para>
/// </summary>
internal sealed class Int8Codebook
{
    /// <summary>Reference of a row stored as plain int8.</summary>
    public const byte None = 255;

    public const int MaxEntries = 255;

    /// <summary>
    /// Entries trained. Offline (2M DataComp images) 64, 256 and 1,024 entries are within 0.003 tie-aware recall of
    /// each other, while assigning every sealed row to its nearest entry costs entries × dims multiply-adds, so a
    /// moderate size keeps seals cheap. The format allows up to <see cref="MaxEntries"/>.
    /// </summary>
    public const int TrainEntries = 128;
    public const string FileName = "codebook.f32";

    /// <summary>The first seal with at least this many rows trains the codebook; smaller seals before it store plain int8.</summary>
    public const int MinTrainRows = 4_096;

    private const int SamplePerEntry = 64;
    private const int RowsPerEntry = 32;
    private const int TrainIterations = 6;

    /// <summary>No codebook yet: every row is stored as plain int8.</summary>
    public static Int8Codebook Empty(int dimensions) => new(dimensions, []);

    private readonly float[] _centroids;

    private Int8Codebook(int dimensions, float[] centroids)
    {
        Dimensions = dimensions;
        _centroids = centroids;
        Count = centroids.Length / dimensions;
    }

    public int Dimensions { get; }

    /// <summary>Number of centroids (at most <see cref="MaxEntries"/>; fewer if the first seal was small).</summary>
    public int Count { get; }

    public ReadOnlySpan<float> Centroid(int index) => _centroids.AsSpan(index * Dimensions, Dimensions);

    /// <summary>Spherical k-means over the rows' vectors (full precision: the first seal's rows come from the write buffer).</summary>
    public static Int8Codebook Train(IReadOnlyList<float[]> vectors, int dimensions, int seed, ParallelOptions? parallel = null)
    {
        var k = System.Math.Clamp(vectors.Count / RowsPerEntry, 1, TrainEntries);
        var centroids = SphericalKMeans.Train(vectors, k, TrainIterations, maxSample: k * SamplePerEntry, seed, parallel);
        var flat = new float[centroids.Length * dimensions];
        for (var c = 0; c < centroids.Length; c++)
            centroids[c].CopyTo(flat, c * dimensions);
        return new Int8Codebook(dimensions, flat);
    }

    public static string PathIn(string indexDirectory) => Path.Combine(indexDirectory, FileName);

    /// <summary>Loads the index's codebook, or null if no segment has been sealed yet.</summary>
    public static Int8Codebook? Load(string indexDirectory, int dimensions)
    {
        var path = PathIn(indexDirectory);
        if (!File.Exists(path))
            return null;
        var values = Storage.BinaryFiles.Read<float>(path);
        if (values.Length == 0 || values.Length % dimensions != 0 || values.Length / dimensions > MaxEntries)
            throw new InvalidDataException($"Codebook '{path}' has {values.Length} values, not 1..{MaxEntries} centroids of {dimensions} dimensions.");
        return new Int8Codebook(dimensions, values);
    }

    /// <summary>Writes the codebook durably under a temporary name and renames it, so a crash leaves it whole or absent.</summary>
    public void Save(string indexDirectory)
    {
        var path = PathIn(indexDirectory);
        var tmp = path + ".tmp";
        Storage.BinaryFiles.Write<float>(tmp, _centroids);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// Encodes <paramref name="vector"/> into <paramref name="output"/> as the int8 residual from its nearest centroid
    /// (or as plain int8, see <see cref="None"/>). <paramref name="scratch"/> needs <see cref="Dimensions"/> floats.
    /// </summary>
    public byte Encode(ReadOnlySpan<float> vector, Span<float> scratch, Span<sbyte> output, out float scale)
    {
        Span<int> nearest = stackalloc int[4];
        Nearest4(vector, vector, vector, vector, nearest);
        return EncodeAt(nearest[0], vector, scratch, output, out scale);
    }

    /// <summary>
    /// The nearest centroid of each of four vectors (pass a vector more than once to fill a block), or -1 without a
    /// codebook. Four vectors share each centroid load (<see cref="VectorMath.Dot4"/>); ties go to the lowest index.
    /// </summary>
    public void Nearest4(ReadOnlySpan<float> v0, ReadOnlySpan<float> v1, ReadOnlySpan<float> v2, ReadOnlySpan<float> v3, Span<int> nearest)
    {
        Span<float> s = stackalloc float[4];
        Span<float> bestScore = stackalloc float[4];
        bestScore.Fill(float.NegativeInfinity);
        nearest[..4].Fill(-1);
        for (var c = 0; c < Count; c++)
        {
            VectorMath.Dot4(Centroid(c), v0, v1, v2, v3, s);
            for (var k = 0; k < 4; k++)
            {
                if (s[k] > bestScore[k])
                {
                    bestScore[k] = s[k];
                    nearest[k] = c;
                }
            }
        }
    }

    /// <summary>Encodes <paramref name="vector"/> relative to centroid <paramref name="nearest"/> (from <see cref="Nearest4"/>).</summary>
    public byte EncodeAt(int nearest, ReadOnlySpan<float> vector, Span<float> scratch, Span<sbyte> output, out float scale)
    {
        if (nearest < 0)
        {
            scale = Int8Codec.Encode(vector, output);
            return None;
        }

        var best = nearest;
        var centre = Centroid(best);
        float maxResidual = 0, maxVector = 0;
        for (var d = 0; d < vector.Length; d++)
        {
            scratch[d] = vector[d] - centre[d];
            maxResidual = MathF.Max(maxResidual, MathF.Abs(scratch[d]));
            maxVector = MathF.Max(maxVector, MathF.Abs(vector[d]));
        }

        if (maxResidual < maxVector)
        {
            scale = Int8Codec.Encode(scratch[..vector.Length], output);
            return (byte)best;
        }

        scale = Int8Codec.Encode(vector, output);
        return None;
    }

    /// <summary>Decodes a stored int8 vector with its reference.</summary>
    public void Decode(byte reference, ReadOnlySpan<sbyte> int8, float scale, Span<float> destination)
    {
        Int8Codec.Decode(int8, scale, destination);
        if (reference >= Count)
            return;
        var centre = Centroid(reference);
        for (var d = 0; d < destination.Length; d++)
            destination[d] += centre[d];
    }

    /// <summary>
    /// The query's dot product with every centroid, indexed by reference: 256 entries, with 0 for <see cref="None"/>
    /// (and for unused references), so rescoring is <c>dots[ref] + scale · (q · int8)</c> without a branch.
    /// </summary>
    public float[] QueryDots(ReadOnlySpan<float> query)
    {
        var dots = new float[256];
        for (var c = 0; c < Count; c++)
            dots[c] = VectorMath.Dot(query, Centroid(c));
        return dots;
    }
}

namespace OmlMemory.Engine;

/// <summary>
/// A boosted-tree forest over small integer features (M15). Every tree has depth 3: 7 nodes of (feature byte, split
/// short) and 8 leaves of 16-bit values in units of 1/256. Inference is integer arithmetic only, allocates nothing and
/// gives the same number on every machine. Layout (little endian): trees u16, features u16, bias i16, then per tree
/// 7 x (u8 feature, i16 split) followed by 8 x i16 leaf. A node goes left when feature &lt;= split. Same layout and
/// idea as the parser's table-row model.
/// </summary>
internal sealed class RerankModel
{
    public const int Depth = 3;
    public const int Nodes = (1 << Depth) - 1;
    public const int Leaves = 1 << Depth;
    public const int Unit = 256;
    public const int TreeBytes = Nodes * 3 + Leaves * 2;
    public const int HeaderBytes = 6;

    private readonly byte[] _data;

    public RerankModel(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length < HeaderBytes) throw new ArgumentException("model too short");
        _data = data;
        Trees = data[0] | (data[1] << 8);
        FeatureCount = data[2] | (data[3] << 8);
        Bias = (short)(data[4] | (data[5] << 8));
        if (data.Length != HeaderBytes + Trees * TreeBytes)
            throw new ArgumentException("model length does not match its tree count");
    }

    public int Trees { get; }

    public int FeatureCount { get; }

    public int Bias { get; }

    public int ByteLength => _data.Length;

    /// <summary>Sum of the bias and one leaf per tree, in units of 1/256 (a logit).</summary>
    public int Score(ReadOnlySpan<short> f)
    {
        var sum = Bias;
        var p = HeaderBytes;
        for (var t = 0; t < Trees; t++)
        {
            var node = 0;
            for (var d = 0; d < Depth; d++)
            {
                var o = p + node * 3;
                int feat = _data[o];
                var split = (short)(_data[o + 1] | (_data[o + 2] << 8));
                node = 2 * node + (f[feat] <= split ? 1 : 2);
            }

            var lo = p + Nodes * 3 + (node - Nodes) * 2;
            sum += (short)(_data[lo] | (_data[lo + 1] << 8));
            p += TreeBytes;
        }

        return sum;
    }

    /// <summary>The embedded weights, or null when none are built in.</summary>
    public static RerankModel? Embedded => _embedded.Value;

    private static readonly Lazy<RerankModel?> _embedded = new(static () =>
        RerankWeights.Data.Length >= HeaderBytes ? new RerankModel(RerankWeights.Data) : null);

    /// <summary>Writes a forest in the layout above (used by the trainer and the tests).</summary>
    public static byte[] Write(
        int featureCount,
        int bias,
        IReadOnlyList<(byte[] Feature, short[] Split, short[] Leaf)> trees)
    {
        var buf = new byte[HeaderBytes + trees.Count * TreeBytes];
        buf[0] = (byte)trees.Count;
        buf[1] = (byte)(trees.Count >> 8);
        buf[2] = (byte)featureCount;
        buf[3] = (byte)(featureCount >> 8);
        buf[4] = (byte)bias;
        buf[5] = (byte)(bias >> 8);
        var p = HeaderBytes;
        foreach (var (feat, split, leaf) in trees)
        {
            for (var n = 0; n < Nodes; n++)
            {
                buf[p++] = feat[n];
                buf[p++] = (byte)split[n];
                buf[p++] = (byte)(split[n] >> 8);
            }

            for (var l = 0; l < Leaves; l++)
            {
                buf[p++] = (byte)leaf[l];
                buf[p++] = (byte)(leaf[l] >> 8);
            }
        }

        return buf;
    }
}

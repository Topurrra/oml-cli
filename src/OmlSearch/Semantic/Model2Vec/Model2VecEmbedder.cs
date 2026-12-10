using System.Text;
using System.Text.Json;
using OmlSearch.Storage;

namespace OmlSearch.Semantic.Model2Vec;

/// <summary>
/// Pure-C# NativeAOT-compatible Model2Vec static embedding engine.
/// Supports loading HuggingFace (model.safetensors + tokenizer.json) or compact Int8-quantized .omlv files.
/// </summary>
public sealed class Model2VecEmbedder : ITextEmbedder
{
    private const uint OmlvMagic = 0x564C4D4F; // "OMLV"
    private const int OmlvVersion = 1;

    private readonly HfTokenizer _tokenizer;
    private readonly sbyte[]? _weights;
    private readonly float[]? _scales;
    private readonly int _vocabRows;
    private readonly int _dim;

    // Lazy (memory-mapped) mode: scales and weights are read from the mapped file on demand.
    private readonly MmapBuffer? _map;
    private readonly long _scalesOffset;
    private readonly long _weightsOffset;

    private Model2VecEmbedder(
        string modelId,
        HfTokenizer tokenizer,
        sbyte[] weights,
        float[] scales,
        int vocabRows,
        int dim)
    {
        ModelId = modelId;
        _tokenizer = tokenizer;
        _weights = weights;
        _scales = scales;
        _vocabRows = vocabRows;
        _dim = dim;
    }

    private Model2VecEmbedder(
        string modelId,
        HfTokenizer tokenizer,
        MmapBuffer map,
        long scalesOffset,
        long weightsOffset,
        int vocabRows,
        int dim)
    {
        ModelId = modelId;
        _tokenizer = tokenizer;
        _map = map;
        _scalesOffset = scalesOffset;
        _weightsOffset = weightsOffset;
        _vocabRows = vocabRows;
        _dim = dim;
    }

    public string ModelId { get; }
    public int Dimensions => _dim;
    public int VocabRows => _vocabRows;

    public static Model2VecEmbedder CreateInMemory(
        string modelId,
        int dim,
        Dictionary<string, int> vocab,
        float[] f32Weights,
        string subwordPrefix = "##",
        bool isUnigram = false)
    {
        ArgumentNullException.ThrowIfNull(modelId);
        ArgumentNullException.ThrowIfNull(vocab);
        ArgumentNullException.ThrowIfNull(f32Weights);

        if (dim <= 0 || f32Weights.Length % dim != 0)
        {
            throw new ArgumentException("f32Weights length must be a positive multiple of dim.");
        }

        var rows = f32Weights.Length / dim;
        var qWeights = new sbyte[f32Weights.Length];
        var scales = new float[rows];

        for (var r = 0; r < rows; r++)
        {
            scales[r] = SimdVectorMath.QuantizeInt8(
                f32Weights.AsSpan(r * dim, dim),
                qWeights.AsSpan(r * dim, dim));
        }

        var tok = HfTokenizer.CreateInMemory(vocab, subwordPrefix, isUnigram);
        return new Model2VecEmbedder(modelId, tok, qWeights, scales, rows, dim);
    }

    /// <summary>
    /// Loads a model from an .omlv file or a HuggingFace directory. With <paramref name="lazy"/> an .omlv file
    /// is memory-mapped and only the rows of the tokens actually embedded are touched; results are
    /// bit-identical to the eager load. The lazy embedder must be disposed. Directories always load eagerly.
    /// </summary>
    public static Model2VecEmbedder LoadFromPath(string path, string? modelId = null, bool lazy = false)
    {
        ArgumentNullException.ThrowIfNull(path);
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) return LoadFromDirectory(full, modelId);
        return lazy ? LoadFromOmlvLazy(full) : LoadFromOmlv(full);
    }

    /// <summary>Memory-maps an .omlv file; weights and scales are read on demand (see <see cref="LoadFromPath"/>).</summary>
    public static Model2VecEmbedder LoadFromOmlvLazy(string omlvPath)
    {
        try
        {
            return LoadFromOmlvLazyCore(omlvPath);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Truncated OMLV model file.", ex);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("Corrupted OMLV model encoding.", ex);
        }
        catch (IOException ex)
        {
            throw new InvalidDataException("OMLV model I/O error.", ex);
        }
    }

    private static unsafe Model2VecEmbedder LoadFromOmlvLazyCore(string omlvPath)
    {
        ArgumentNullException.ThrowIfNull(omlvPath);
        var map = MmapBuffer.OpenFile(omlvPath);
        try
        {
            var length = map.Length;
            if (length < 20) throw new InvalidDataException("OMLV file is truncated.");
            var all = map.Span;
            fixed (byte* p = all)
            {
                using var ums = new UnmanagedMemoryStream(p, length);
                using var r = new BinaryReader(ums, Encoding.UTF8, leaveOpen: true);

                if (r.ReadUInt32() != OmlvMagic) throw new InvalidDataException("Invalid OMLV magic header.");
                var ver = r.ReadInt32();
                if (ver != OmlvVersion) throw new InvalidDataException($"Unsupported OMLV version {ver}.");

                var idLen = r.Read7BitEncodedInt();
                if (idLen < 0 || idLen > length - ums.Position) throw new InvalidDataException("Corrupted OMLV model id length.");
                var modelId = Encoding.UTF8.GetString(r.ReadBytes(idLen));
                var rows = r.ReadInt32();
                var dim = r.ReadInt32();
                if (rows <= 0 || dim <= 0 || (long)rows * dim > length)
                {
                    throw new InvalidDataException("Invalid OMLV matrix dimensions.");
                }

                var tokenizer = HfTokenizer.ReadBinary(r, length);
                var scalesOffset = ums.Position;
                var weightsOffset = scalesOffset + 4L * rows;
                if (weightsOffset + (long)rows * dim > length) throw new InvalidDataException("Truncated OMLV model file.");

                return new Model2VecEmbedder(modelId, tokenizer, map, scalesOffset, weightsOffset, rows, dim);
            }
        }
        catch
        {
            map.Dispose();
            throw;
        }
    }

    public static Model2VecEmbedder LoadFromDirectory(string hfModelDir, string? modelId = null)
    {
        ArgumentNullException.ThrowIfNull(hfModelDir);
        var dir = Path.GetFullPath(hfModelDir);
        var tokPath = Path.Combine(dir, "tokenizer.json");
        var weightsPath = Path.Combine(dir, "model.safetensors");
        var cfgPath = Path.Combine(dir, "config.json");

        if (!File.Exists(tokPath)) throw new FileNotFoundException("Missing tokenizer.json in Model2Vec directory.", tokPath);
        if (!File.Exists(weightsPath)) throw new FileNotFoundException("Missing model.safetensors in Model2Vec directory.", weightsPath);

        if (modelId is null)
        {
            modelId = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
            if (File.Exists(cfgPath))
            {
                try
                {
                    using var cfgDoc = JsonDocument.Parse(File.ReadAllBytes(cfgPath));
                    if (cfgDoc.RootElement.TryGetProperty("tokenizer_name", out var tn) && tn.ValueKind == JsonValueKind.String)
                    {
                        modelId = string.IsNullOrWhiteSpace(modelId) ? tn.GetString() ?? "model2vec" : modelId;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    // config.json only names the model; an unreadable or malformed one falls back to the folder name.
                }
            }
        }

        var tokenizer = HfTokenizer.LoadFromFile(tokPath);
        var matrix = SafeTensorsReader.LoadEmbeddingMatrixQuantized(weightsPath);

        return new Model2VecEmbedder(
            modelId ?? "model2vec",
            tokenizer,
            matrix.Weights,
            matrix.Scales,
            matrix.Rows,
            matrix.Cols);
    }

    public static void ExportOmlv(string hfModelDir, string outputOmlvPath, string? modelId = null)
    {
        using var embedder = LoadFromDirectory(hfModelDir, modelId);
        embedder.SaveOmlv(outputOmlvPath);
    }

    public void SaveOmlv(string outputOmlvPath)
    {
        ArgumentNullException.ThrowIfNull(outputOmlvPath);
        var full = Path.GetFullPath(outputOmlvPath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var w = new BinaryWriter(new BufferedStream(File.Create(temp), 1 << 20), Encoding.UTF8))
            {
                w.Write(OmlvMagic);
                w.Write(OmlvVersion);
                w.Write(ModelId);
                w.Write(_vocabRows);
                w.Write(_dim);

                _tokenizer.WriteBinary(w);

                for (var i = 0; i < _vocabRows; i++)
                {
                    w.Write(ScaleOf(i));
                }

                if (_map is not null)
                {
                    w.Write(_map.Slice(_weightsOffset, checked(_vocabRows * _dim)));
                }
                else
                {
                    var rawBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(_weights.AsSpan());
                    w.Write(rawBytes);
                }
            }

            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best-effort temp cleanup; the original error is rethrown */ }
            }
        }
    }

    public static Model2VecEmbedder LoadFromOmlv(string omlvPath)
    {
        try
        {
            return LoadFromOmlvCore(omlvPath);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Truncated OMLV model file.", ex);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("Corrupted OMLV model encoding.", ex);
        }
        catch (IOException ex)
        {
            throw new InvalidDataException("OMLV model I/O error.", ex);
        }
    }

    private static Model2VecEmbedder LoadFromOmlvCore(string omlvPath)
    {
        ArgumentNullException.ThrowIfNull(omlvPath);
        using var fs = new FileStream(Path.GetFullPath(omlvPath), FileMode.Open, FileAccess.Read, FileShare.Read);
        using var r = new BinaryReader(new BufferedStream(fs, 1 << 20), Encoding.UTF8);

        if (fs.Length < 20) throw new InvalidDataException("OMLV file is truncated.");
        if (r.ReadUInt32() != OmlvMagic) throw new InvalidDataException("Invalid OMLV magic header.");
        var ver = r.ReadInt32();
        if (ver != OmlvVersion) throw new InvalidDataException($"Unsupported OMLV version {ver}.");

        var idLen = r.Read7BitEncodedInt();
        if (idLen < 0 || idLen > fs.Length - r.BaseStream.Position) throw new InvalidDataException("Corrupted OMLV model id length.");
        var modelId = Encoding.UTF8.GetString(r.ReadBytes(idLen));
        var rows = r.ReadInt32();
        var dim = r.ReadInt32();
        if (rows <= 0 || dim <= 0 || (long)rows * dim > fs.Length)
        {
            throw new InvalidDataException("Invalid OMLV matrix dimensions.");
        }

        var tokenizer = HfTokenizer.ReadBinary(r, fs.Length);

        var scales = new float[rows];
        for (var i = 0; i < rows; i++) scales[i] = r.ReadSingle();

        var weights = new sbyte[(long)rows * dim];
        var rawBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(weights.AsSpan());
        r.BaseStream.ReadExactly(rawBytes);

        return new Model2VecEmbedder(modelId, tokenizer, weights, scales, rows, dim);
    }

    public float[] Embed(string text)
    {
        var vec = new float[_dim];
        Embed(text.AsSpan(), vec);
        return vec;
    }

    public void Embed(ReadOnlySpan<char> text, Span<float> destination)
    {
        if (destination.Length < _dim)
        {
            throw new ArgumentException($"Destination span must have length >= {_dim}.", nameof(destination));
        }

        var dest = destination[.._dim];
        dest.Clear();

        if (text.IsWhiteSpace())
        {
            return;
        }

        Span<int> tokenIds = stackalloc int[512];
        var tokenCount = _tokenizer.Tokenize(text, tokenIds, skipSpecial: true);
        if (tokenCount == 0)
        {
            return;
        }

        var valid = 0;
        for (var i = 0; i < tokenCount; i++)
        {
            var tid = tokenIds[i];
            if ((uint)tid >= (uint)_vocabRows) continue;

            var scale = ScaleOf(tid);
            if (scale == 0f) continue;

            var row = RowOf(tid);
            SimdVectorMath.AddInt8ScaledInPlace(dest, row, scale);
            valid++;
        }

        if (valid == 0)
        {
            dest.Clear();
            return;
        }

        SimdVectorMath.NormalizeInPlace(dest);
    }

    /// <summary>The longest token list <see cref="Embed(ReadOnlySpan{char}, Span{float})"/> reads from a text (longer texts are cut).</summary>
    public const int MaxEmbedTokens = 512;

    /// <summary>
    /// The model's token ids of a text, exactly the ones <see cref="Embed(ReadOnlySpan{char}, Span{float})"/> sums (special tokens
    /// skipped, at most <see cref="MaxEmbedTokens"/>); 0 for a blank text. Keep them to embed the same text again with
    /// <see cref="EmbedTokenIds"/> without tokenising it.
    /// </summary>
    public int TokenizeIds(ReadOnlySpan<char> text, Span<int> ids)
    {
        if (text.IsWhiteSpace())
        {
            return 0;
        }

        return _tokenizer.Tokenize(text, ids.Length > MaxEmbedTokens ? ids[..MaxEmbedTokens] : ids, skipSpecial: true);
    }

    /// <summary>
    /// The embedding of a text from its token ids (see <see cref="TokenizeIds"/>): bit-identical to
    /// <see cref="Embed(ReadOnlySpan{char}, Span{float})"/> of that text.
    /// </summary>
    public void EmbedTokenIds(ReadOnlySpan<int> ids, Span<float> destination)
    {
        if (destination.Length < _dim)
        {
            throw new ArgumentException($"Destination span must have length >= {_dim}.", nameof(destination));
        }

        var dest = destination[.._dim];
        dest.Clear();
        var valid = 0;
        for (var i = 0; i < ids.Length; i++)
        {
            var tid = ids[i];
            if ((uint)tid >= (uint)_vocabRows) continue;

            var scale = ScaleOf(tid);
            if (scale == 0f) continue;

            SimdVectorMath.AddInt8ScaledInPlace(dest, RowOf(tid), scale);
            valid++;
        }

        if (valid == 0)
        {
            dest.Clear();
            return;
        }

        SimdVectorMath.NormalizeInPlace(dest);
    }

    public void EmbedBatch(IReadOnlyList<string> texts, float[] destinationFlat, int maxDegreeOfParallelism = -1)
    {
        ArgumentNullException.ThrowIfNull(texts);
        ArgumentNullException.ThrowIfNull(destinationFlat);
        if (destinationFlat.Length < texts.Count * _dim)
        {
            throw new ArgumentException("destinationFlat buffer is smaller than texts.Count * Dimensions.");
        }

        var dop = maxDegreeOfParallelism > 0 ? maxDegreeOfParallelism : Environment.ProcessorCount;
        if (dop == 1 || texts.Count < 32)
        {
            for (var i = 0; i < texts.Count; i++)
            {
                Embed(texts[i].AsSpan(), destinationFlat.AsSpan(i * _dim, _dim));
            }
            return;
        }

        Parallel.For(0, texts.Count, new ParallelOptions { MaxDegreeOfParallelism = dop }, i =>
        {
            Embed(texts[i].AsSpan(), destinationFlat.AsSpan(i * _dim, _dim));
        });
    }

    private float ScaleOf(int row)
    {
        if (_scales is not null) return _scales[row];
        return System.Runtime.InteropServices.MemoryMarshal.Read<float>(_map!.Slice(_scalesOffset + 4L * row, 4));
    }

    private ReadOnlySpan<sbyte> RowOf(int row)
    {
        if (_weights is not null) return _weights.AsSpan(row * _dim, _dim);
        return System.Runtime.InteropServices.MemoryMarshal.Cast<byte, sbyte>(_map!.Slice(_weightsOffset + (long)row * _dim, _dim));
    }

    public void Dispose() => _map?.Dispose();
}

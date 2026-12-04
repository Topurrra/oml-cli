using System.Text;
using System.Text.Json;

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
    private readonly sbyte[] _weights;
    private readonly float[] _scales;
    private readonly int _vocabRows;
    private readonly int _dim;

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

    public static Model2VecEmbedder LoadFromPath(string path, string? modelId = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        var full = Path.GetFullPath(path);
        return File.Exists(full)
            ? LoadFromOmlv(full)
            : LoadFromDirectory(full, modelId);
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
                        // Keep concise dir name if available, otherwise fallback cleanly
                        modelId = string.IsNullOrWhiteSpace(modelId) ? tn.GetString() ?? "model2vec" : modelId;
                    }
                }
                catch
                {
                    // Ignore malformed optional config.json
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
                    w.Write(_scales[i]);
                }

                var rawBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(_weights.AsSpan());
                w.Write(rawBytes);
            }

            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { /* ignore */ }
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

            var scale = _scales[tid];
            if (scale == 0f) continue;

            var row = _weights.AsSpan(tid * _dim, _dim);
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

    public void Dispose() { }
}

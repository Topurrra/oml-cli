using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace OmlSearch.Rerank;

/// <summary>
/// Pure managed BERT cross-encoder (embeddings, N encoder layers with multi-head attention, GELU, LayerNorm, pooler
/// and a one-logit classifier). Weights are read straight from a memory-mapped <c>model.safetensors</c> (F32) and
/// nothing is loaded until the first <see cref="Score"/> call. Scoring is single-threaded and allocation-light; call
/// it from several threads for parallelism (each call has its own scratch memory).
/// </summary>
public sealed unsafe class CrossEncoder : IDisposable
{
    private readonly string _dir;
    private readonly object _gate = new();
    private Model? _model;
    private bool _disposed;

    private CrossEncoder(string dir) => _dir = dir;

    /// <summary>Remembers the folder; <c>config.json</c>, <c>vocab.txt</c> and <c>model.safetensors</c> are read on
    /// first use.</summary>
    public static CrossEncoder Open(string modelDir)
    {
        ArgumentNullException.ThrowIfNull(modelDir);
        var full = Path.GetFullPath(modelDir);
        foreach (var f in (string[])["config.json", "vocab.txt", "model.safetensors"])
        {
            if (!File.Exists(Path.Combine(full, f)))
            {
                throw new FileNotFoundException($"Reranker model folder '{modelDir}' has no {f}. Use a BERT cross-encoder folder in HuggingFace layout (config.json, vocab.txt, model.safetensors).");
            }
        }

        return new CrossEncoder(full);
    }

    /// <summary>True once the first score has loaded the weights.</summary>
    public bool IsLoaded => _model is not null;

    /// <summary>Relevance logit of a query/passage pair (higher is more relevant).</summary>
    public float Score(string query, string passage, int maxTokens = 256)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(passage);
        var m = EnsureLoaded();
        var (ids, types) = m.Tokenizer.EncodePair(query, passage, Math.Min(maxTokens, m.MaxPositions));
        return m.Forward(ids, types);
    }

    /// <summary>Logit for an already tokenized input ([CLS] .. [SEP] .. [SEP] ids and segment ids).</summary>
    internal float ScoreIds(int[] ids, int[] types) => EnsureLoaded().Forward(ids, types);

    internal BertWordPiece Tokenizer => EnsureLoaded().Tokenizer;

    private Model EnsureLoaded()
    {
        var m = _model;
        if (m is not null)
        {
            return m;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _model ??= Model.Load(_dir);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _model?.Dispose();
            _model = null;
        }
    }

    private sealed class Layer
    {
        public float* Qw, Qb, Kw, Kb, Vw, Vb, Ow, Ob, Ln1g, Ln1b, Iw, Ib, Fw, Fb, Ln2g, Ln2b;
    }

    private sealed class Model : IDisposable
    {
        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _view;
        private byte* _base;

        public BertWordPiece Tokenizer = null!;
        public int Hidden, Heads, Inter, Vocab, MaxPositions;
        public float Eps;
        private float* _word, _pos, _type, _embG, _embB, _poolW, _poolB, _clsW, _clsB;
        private Layer[] _layers = [];

        private Model(MemoryMappedFile mmf, MemoryMappedViewAccessor view)
        {
            _mmf = mmf;
            _view = view;
        }

        public static Model Load(string dir)
        {
            var cfg = ReadConfig(Path.Combine(dir, "config.json"));
            var path = Path.Combine(dir, "model.safetensors");
            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            MemoryMappedFile mmf;
            try
            {
                mmf = MemoryMappedFile.CreateFromFile(
                    fs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
            }
            catch
            {
                fs.Dispose();
                throw;
            }

            var view = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            var model = new Model(mmf, view);
            try
            {
                byte* p = null;
                view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
                model._base = p + view.PointerOffset;
                model.Init(cfg, view.Capacity, Path.Combine(dir, "vocab.txt"));
                return model;
            }
            catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException
                or OverflowException or ArgumentException or KeyNotFoundException)
            {
                model.Dispose();
                throw new InvalidDataException($"Corrupted reranker model in '{dir}': {ex.Message}", ex);
            }
            catch
            {
                model.Dispose();
                throw;
            }
        }

        private sealed record Config(int Hidden, int Layers, int Heads, int Inter, int MaxPos, int Vocab, float Eps);

        private static Config ReadConfig(string file)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
                var r = doc.RootElement;
                var act = r.TryGetProperty("hidden_act", out var a) ? a.GetString() : "gelu";
                if (act != "gelu")
                {
                    throw new InvalidDataException($"Reranker activation '{act}' is not supported (only gelu).");
                }

                var cfg = new Config(
                    r.GetProperty("hidden_size").GetInt32(),
                    r.GetProperty("num_hidden_layers").GetInt32(),
                    r.GetProperty("num_attention_heads").GetInt32(),
                    r.GetProperty("intermediate_size").GetInt32(),
                    r.GetProperty("max_position_embeddings").GetInt32(),
                    r.GetProperty("vocab_size").GetInt32(),
                    r.TryGetProperty("layer_norm_eps", out var e) ? (float)e.GetDouble() : 1e-12f);
                if (cfg.Hidden <= 0 || cfg.Layers <= 0 || cfg.Layers > 64 || cfg.Heads <= 0
                    || cfg.Hidden % cfg.Heads != 0 ||
                    cfg.Inter <= 0 || cfg.MaxPos <= 0 || cfg.Vocab <= 0 || cfg.Hidden > 8192 || cfg.Inter > 65536)
                {
                    throw new InvalidDataException("config.json has invalid model dimensions.");
                }

                return cfg;
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException
                or FormatException)
            {
                throw new InvalidDataException($"Invalid reranker config.json: {ex.Message}", ex);
            }
        }

        private void Init(Config cfg, long fileLength, string vocabFile)
        {
            Hidden = cfg.Hidden; Heads = cfg.Heads; Inter = cfg.Inter; Vocab = cfg.Vocab;
            MaxPositions = cfg.MaxPos; Eps = cfg.Eps;
            if (fileLength < 8)
            {
                throw new InvalidDataException("model.safetensors is truncated.");
            }

            var headerLen = BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(_base, 8));
            if (headerLen == 0 || headerLen > 64 * 1024 * 1024 || headerLen > (ulong)(fileLength - 8))
            {
                throw new InvalidDataException($"Invalid SafeTensors header length {headerLen}.");
            }

            var dataStart = 8 + (long)headerLen;
            using var doc = JsonDocument.Parse(new ReadOnlySpan<byte>(_base + 8, (int)headerLen).ToArray());
            var root = doc.RootElement;

            // Names are "bert.embeddings...." in HuggingFace BertForSequenceClassification checkpoints; accept a bare
            // prefix too.
            var prefix = root.TryGetProperty("bert.embeddings.word_embeddings.weight", out _) ? "bert." : "";
            float* T(string name, params long[] shape)
            {
                var el = root.GetProperty(name);
                if (el.GetProperty("dtype").GetString() != "F32")
                {
                    throw new InvalidDataException($"Tensor {name} is not F32.");
                }

                var dims = el.GetProperty("shape").EnumerateArray().Select(x => x.GetInt64()).ToArray();
                if (!dims.AsSpan().SequenceEqual(shape))
                {
                    throw new InvalidDataException($"Tensor {name} has shape [{string.Join(",", dims)}], expected [{string.Join(",", shape)}].");
                }

                var off = el.GetProperty("data_offsets");
                long s = off[0].GetInt64(), e = off[1].GetInt64(), n = 4;
                foreach (var d in shape) { n = checked(n * d); }
                if (s < 0 || e - s != n || dataStart + e > fileLength)
                {
                    throw new InvalidDataException($"Tensor {name} is out of bounds.");
                }

                return (float*)(_base + dataStart + s);
            }

            var h = Hidden;
            _word = T(prefix + "embeddings.word_embeddings.weight", cfg.Vocab, h);
            _pos = T(prefix + "embeddings.position_embeddings.weight", cfg.MaxPos, h);
            _type = T(prefix + "embeddings.token_type_embeddings.weight", 2, h);
            _embG = T(prefix + "embeddings.LayerNorm.weight", h);
            _embB = T(prefix + "embeddings.LayerNorm.bias", h);
            _layers = new Layer[cfg.Layers];
            for (var i = 0; i < cfg.Layers; i++)
            {
                var l = prefix + "encoder.layer." + i + ".";
                _layers[i] = new Layer
                {
                    Qw = T(l + "attention.self.query.weight", h, h),
                    Qb = T(l + "attention.self.query.bias", h),
                    Kw = T(l + "attention.self.key.weight", h, h),
                    Kb = T(l + "attention.self.key.bias", h),
                    Vw = T(l + "attention.self.value.weight", h, h),
                    Vb = T(l + "attention.self.value.bias", h),
                    Ow = T(l + "attention.output.dense.weight", h, h),
                    Ob = T(l + "attention.output.dense.bias", h),
                    Ln1g = T(l + "attention.output.LayerNorm.weight", h),
                    Ln1b = T(l + "attention.output.LayerNorm.bias", h),
                    Iw = T(l + "intermediate.dense.weight", cfg.Inter, h),
                    Ib = T(l + "intermediate.dense.bias", cfg.Inter),
                    Fw = T(l + "output.dense.weight", h, cfg.Inter),
                    Fb = T(l + "output.dense.bias", h),
                    Ln2g = T(l + "output.LayerNorm.weight", h),
                    Ln2b = T(l + "output.LayerNorm.bias", h),
                };
            }

            _poolW = T(prefix + "pooler.dense.weight", h, h);
            _poolB = T(prefix + "pooler.dense.bias", h);
            _clsW = T("classifier.weight", 1, h);
            _clsB = T("classifier.bias", 1);

            Tokenizer = BertWordPiece.LoadVocabFile(vocabFile);
            if (Tokenizer.VocabSize != cfg.Vocab)
            {
                throw new InvalidDataException(
                    $"vocab.txt has {Tokenizer.VocabSize} entries, config.json says {cfg.Vocab}.");
            }
        }

        [ThreadStatic] private static Scratch? t_scratch;

        private sealed class Scratch
        {
            public float[] X = [], Q = [], K = [], V = [], Ctx = [], Tmp = [], Mid = [], Probs = [];

            public void Ensure(int len, int hidden, int inter)
            {
                if (X.Length < len * hidden)
                {
                    X = new float[len * hidden]; Q = new float[len * hidden]; K = new float[len * hidden];
                    V = new float[len * hidden]; Ctx = new float[len * hidden]; Tmp = new float[len * hidden];
                }

                if (Mid.Length < len * inter) { Mid = new float[len * inter]; }
                if (Probs.Length < len) { Probs = new float[len]; }
            }
        }

        public float Forward(int[] ids, int[] types)
        {
            var len = ids.Length;
            if (len == 0 || len > MaxPositions || types.Length != len)
            {
                throw new ArgumentException($"Input of {len} tokens is outside 1..{MaxPositions}.");
            }

            var h = Hidden;
            var s = t_scratch ??= new Scratch();
            s.Ensure(len, h, Inter);
            fixed (float* x = s.X, q = s.Q, k = s.K, v = s.V, ctx = s.Ctx, tmp = s.Tmp, mid = s.Mid, probs = s.Probs)
            {
                for (var i = 0; i < len; i++)
                {
                    var id = ids[i];
                    var ty = types[i];
                    if ((uint)id >= (uint)Vocab || (uint)ty > 1)
                    {
                        throw new ArgumentException("Token or segment id out of range.");
                    }

                    var w = _word + (long)id * h;
                    var p = _pos + (long)i * h;
                    var t = _type + ty * h;
                    var row = x + i * h;
                    for (var j = 0; j < h; j++) { row[j] = w[j] + p[j] + t[j]; }
                    LayerNorm(row, row, _embG, _embB, h, Eps);
                }

                var headDim = h / Heads;
                var scale = 1f / MathF.Sqrt(headDim);
                foreach (var l in _layers)
                {
                    Linear(x, len, h, l.Qw, l.Qb, h, q);
                    Linear(x, len, h, l.Kw, l.Kb, h, k);
                    Linear(x, len, h, l.Vw, l.Vb, h, v);
                    for (var head = 0; head < Heads; head++)
                    {
                        var ho = head * headDim;
                        for (var i = 0; i < len; i++)
                        {
                            var qi = q + i * h + ho;
                            var max = float.NegativeInfinity;
                            for (var j = 0; j < len; j++)
                            {
                                var sc = Dot(qi, k + j * h + ho, headDim) * scale;
                                probs[j] = sc;
                                if (sc > max) { max = sc; }
                            }

                            for (var j = 0; j < len; j++) { probs[j] -= max; }
                            ExpInPlace(probs, len);
                            var sum = 0f;
                            for (var j = 0; j < len; j++) { sum += probs[j]; }

                            var inv = 1f / sum;
                            var o = ctx + i * h + ho;
                            for (var d = 0; d < headDim; d++) { o[d] = 0; }
                            for (var j = 0; j < len; j++)
                            {
                                AddScaled(o, v + j * h + ho, probs[j] * inv, headDim);
                            }
                        }
                    }

                    Linear(ctx, len, h, l.Ow, l.Ob, h, tmp);
                    for (var i = 0; i < len * h; i++) { tmp[i] += x[i]; }
                    for (var i = 0; i < len; i++) { LayerNorm(tmp + i * h, x + i * h, l.Ln1g, l.Ln1b, h, Eps); }

                    Linear(x, len, h, l.Iw, l.Ib, Inter, mid);
                    Gelu(mid, len * Inter);
                    Linear(mid, len, Inter, l.Fw, l.Fb, h, tmp);
                    for (var i = 0; i < len * h; i++) { tmp[i] += x[i]; }
                    for (var i = 0; i < len; i++) { LayerNorm(tmp + i * h, x + i * h, l.Ln2g, l.Ln2b, h, Eps); }
                }

                // Pooler on [CLS]: tanh(W x0 + b), then the one-logit classifier.
                Linear(x, 1, h, _poolW, _poolB, h, tmp);
                for (var j = 0; j < h; j++) { tmp[j] = MathF.Tanh(tmp[j]); }
                return Dot(tmp, _clsW, h) + _clsB[0];
            }
        }

        public void Dispose()
        {
            if (_base != null)
            {
                _view.SafeMemoryMappedViewHandle.ReleasePointer();
                _base = null;
            }

            _view.Dispose();
            _mmf.Dispose();
        }
    }

    /// <summary>a * b + c. Not Vector.FusedMultiplyAdd: a NativeAOT build targets baseline x64 without FMA, where
    /// that call is emulated in software (measured: 1.3 s instead of tens of ms for a four-pair
    /// query).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> Mad(Vector<float> a, Vector<float> b, Vector<float> c) => a * b + c;

    /// <summary>y[r, o] = b[o] + x[r] . w[o] for r in rows. Four rows share each streamed weight row.</summary>
    private static void Linear(float* x, int rows, int inDim, float* w, float* b, int outDim, float* y)
    {
        var vc = Vector<float>.Count;
        var vend = inDim - inDim % vc;
        var r = 0;
        for (; r + 4 <= rows; r += 4)
        {
            var x0 = x + (long)r * inDim;
            var x1 = x0 + inDim;
            var x2 = x1 + inDim;
            var x3 = x2 + inDim;
            var o = 0;
            // Two weight rows at once: 6 loads feed 8 multiply-adds instead of 5 loads for 4.
            for (; o + 2 <= outDim; o += 2)
            {
                var wa = w + (long)o * inDim;
                var wb = wa + inDim;
                var a0 = Vector<float>.Zero; var a1 = Vector<float>.Zero;
                var a2 = Vector<float>.Zero; var a3 = Vector<float>.Zero;
                var b0 = Vector<float>.Zero; var b1 = Vector<float>.Zero;
                var b2 = Vector<float>.Zero; var b3 = Vector<float>.Zero;
                var i = 0;
                for (; i < vend; i += vc)
                {
                    var wva = Vector.Load(wa + i);
                    var wvb = Vector.Load(wb + i);
                    var xv0 = Vector.Load(x0 + i);
                    var xv1 = Vector.Load(x1 + i);
                    var xv2 = Vector.Load(x2 + i);
                    var xv3 = Vector.Load(x3 + i);
                    a0 = Mad(xv0, wva, a0); b0 = Mad(xv0, wvb, b0);
                    a1 = Mad(xv1, wva, a1); b1 = Mad(xv1, wvb, b1);
                    a2 = Mad(xv2, wva, a2); b2 = Mad(xv2, wvb, b2);
                    a3 = Mad(xv3, wva, a3); b3 = Mad(xv3, wvb, b3);
                }

                float sa0 = Vector.Sum(a0), sa1 = Vector.Sum(a1), sa2 = Vector.Sum(a2), sa3 = Vector.Sum(a3);
                float sb0 = Vector.Sum(b0), sb1 = Vector.Sum(b1), sb2 = Vector.Sum(b2), sb3 = Vector.Sum(b3);
                for (; i < inDim; i++)
                {
                    float wva = wa[i], wvb = wb[i], xv0 = x0[i], xv1 = x1[i], xv2 = x2[i], xv3 = x3[i];
                    sa0 += xv0 * wva; sb0 += xv0 * wvb; sa1 += xv1 * wva; sb1 += xv1 * wvb;
                    sa2 += xv2 * wva; sb2 += xv2 * wvb; sa3 += xv3 * wva; sb3 += xv3 * wvb;
                }

                float ba = b[o], bb = b[o + 1];
                var yo = y + (long)r * outDim + o;
                yo[0] = sa0 + ba; yo[1] = sb0 + bb;
                yo[outDim] = sa1 + ba; yo[outDim + 1] = sb1 + bb;
                yo[2L * outDim] = sa2 + ba; yo[2L * outDim + 1] = sb2 + bb;
                yo[3L * outDim] = sa3 + ba; yo[3L * outDim + 1] = sb3 + bb;
            }

            for (; o < outDim; o++)
            {
                var wo = w + (long)o * inDim;
                var a0 = Vector<float>.Zero;
                var a1 = Vector<float>.Zero;
                var a2 = Vector<float>.Zero;
                var a3 = Vector<float>.Zero;
                var i = 0;
                for (; i < vend; i += vc)
                {
                    var wv = Vector.Load(wo + i);
                    a0 = Mad(Vector.Load(x0 + i), wv, a0);
                    a1 = Mad(Vector.Load(x1 + i), wv, a1);
                    a2 = Mad(Vector.Load(x2 + i), wv, a2);
                    a3 = Mad(Vector.Load(x3 + i), wv, a3);
                }

                float s0 = Vector.Sum(a0), s1 = Vector.Sum(a1), s2 = Vector.Sum(a2), s3 = Vector.Sum(a3);
                for (; i < inDim; i++)
                {
                    var wv = wo[i];
                    s0 += x0[i] * wv; s1 += x1[i] * wv; s2 += x2[i] * wv; s3 += x3[i] * wv;
                }

                var bo = b[o];
                var yo = y + (long)r * outDim + o;
                yo[0] = s0 + bo;
                yo[outDim] = s1 + bo;
                yo[2L * outDim] = s2 + bo;
                yo[3L * outDim] = s3 + bo;
            }
        }

        for (; r < rows; r++)
        {
            var xr = x + (long)r * inDim;
            for (var o = 0; o < outDim; o++)
            {
                y[(long)r * outDim + o] = Dot(xr, w + (long)o * inDim, inDim) + b[o];
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Dot(float* a, float* b, int n)
    {
        var vc = Vector<float>.Count;
        var acc = Vector<float>.Zero;
        var i = 0;
        for (; i <= n - vc; i += vc)
        {
            acc = Mad(Vector.Load(a + i), Vector.Load(b + i), acc);
        }

        var s = Vector.Sum(acc);
        for (; i < n; i++) { s += a[i] * b[i]; }
        return s;
    }

    private static void AddScaled(float* dest, float* src, float scale, int n)
    {
        var vc = Vector<float>.Count;
        var sv = new Vector<float>(scale);
        var i = 0;
        for (; i <= n - vc; i += vc)
        {
            Vector.Store(Mad(Vector.Load(src + i), sv, Vector.Load(dest + i)), dest + i);
        }

        for (; i < n; i++) { dest[i] += src[i] * scale; }
    }

    private static void LayerNorm(float* src, float* dest, float* gamma, float* beta, int n, float eps)
    {
        float mean = 0;
        for (var i = 0; i < n; i++) { mean += src[i]; }
        mean /= n;
        float variance = 0;
        for (var i = 0; i < n; i++) { var d = src[i] - mean; variance += d * d; }
        var inv = 1f / MathF.Sqrt(variance / n + eps);
        for (var i = 0; i < n; i++) { dest[i] = (src[i] - mean) * inv * gamma[i] + beta[i]; }
    }

    /// <summary>exp(x) for a whole vector (Cephes expf: range reduction by ln 2, degree-5 polynomial, 2^n from the
    /// exponent bits). Relative error about 2e-7.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> VExp(Vector<float> x)
    {
        x = Vector.Min(Vector.Max(x, new Vector<float>(-87f)), new Vector<float>(88f));
        var n = Vector.Round(x * new Vector<float>(1.44269504089f));
        var r = x - n * new Vector<float>(0.693359375f) - n * new Vector<float>(-2.12194440e-4f);
        var p = new Vector<float>(1.9875691500E-4f);
        p = Mad(p, r, new Vector<float>(1.3981999507E-3f));
        p = Mad(p, r, new Vector<float>(8.3334519073E-3f));
        p = Mad(p, r, new Vector<float>(4.1665795894E-2f));
        p = Mad(p, r, new Vector<float>(1.6666665459E-1f));
        p = Mad(p, r, new Vector<float>(5.0000001201E-1f));
        var y = Mad(p * r, r, r) + Vector<float>.One;
        var pow2 = Vector.AsVectorSingle(Vector.ShiftLeft(Vector.ConvertToInt32(n) + new Vector<int>(127), 23));
        return y * pow2;
    }

    /// <summary>data[i] = exp(data[i]) in place; the tail shorter than a vector goes through a padded copy.</summary>
    private static void ExpInPlace(float* data, int n)
    {
        var vc = Vector<float>.Count;
        var i = 0;
        for (; i <= n - vc; i += vc)
        {
            Vector.Store(VExp(Vector.Load(data + i)), data + i);
        }

        if (i < n)
        {
            var tmp = stackalloc float[vc];
            for (var j = 0; j < vc; j++) { tmp[j] = i + j < n ? data[i + j] : 0f; }
            Vector.Store(VExp(Vector.Load(tmp)), tmp);
            for (var j = i; j < n; j++) { data[j] = tmp[j - i]; }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> VGelu(Vector<float> x)
    {
        // erf by Abramowitz-Stegun 7.1.26 (error below 1.5e-7), then the exact (erf) GELU.
        var z = x * new Vector<float>(0.70710678118f);
        var az = Vector.Abs(z);
        var t = Vector<float>.One / Mad(new Vector<float>(0.3275911f), az, Vector<float>.One);
        var poly = Mad(new Vector<float>(1.061405429f), t, new Vector<float>(-1.453152027f));
        poly = Mad(poly, t, new Vector<float>(1.421413741f));
        poly = Mad(poly, t, new Vector<float>(-0.284496736f));
        poly = Mad(poly, t, new Vector<float>(0.254829592f));
        var erf = Vector<float>.One - poly * t * VExp(-(az * az));
        erf = Vector.ConditionalSelect(Vector.LessThan(z, Vector<float>.Zero), -erf, erf);
        return new Vector<float>(0.5f) * x * (Vector<float>.One + erf);
    }

    private static void Gelu(float* data, int n)
    {
        var vc = Vector<float>.Count;
        var i = 0;
        for (; i <= n - vc; i += vc)
        {
            Vector.Store(VGelu(Vector.Load(data + i)), data + i);
        }

        if (i < n)
        {
            var tmp = stackalloc float[vc];
            for (var j = 0; j < vc; j++) { tmp[j] = i + j < n ? data[i + j] : 0f; }
            Vector.Store(VGelu(Vector.Load(tmp)), tmp);
            for (var j = i; j < n; j++) { data[j] = tmp[j - i]; }
        }
    }
}

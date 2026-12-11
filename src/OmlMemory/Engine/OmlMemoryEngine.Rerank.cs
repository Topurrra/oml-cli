using OmlMemory.Models;
using OmlSearch.Index;
using OmlSearch.Text;

namespace OmlMemory.Engine;

public sealed partial class OmlMemoryEngine
{
    /// <summary>Candidates a reranking recall fetches (the hybrid list is searched this deep).</summary>
    internal const int RerankPool = 120;

    /// <summary>Best hits whose next turn joins the pool when it is not already in it.</summary>
    private const int RerankSeeds = 5;

    /// <summary>
    /// Bench and tests: sees every reranked pool (record seqs, features, count) before the model scores it.
    /// </summary>
    internal Action<int[], short[], int>? RerankTap { get; set; }

    private RerankModel? _rerankModel;
    private bool _rerankModelLoaded;

    private RerankModel? ActiveRerankModel()
    {
        if (!_rerankModelLoaded)
        {
            _rerankModel = _options.RerankModel is { } bytes
                ? (bytes.Length == 0 ? null : new RerankModel(bytes))
                : RerankModel.Embedded;
            _rerankModelLoaded = true;
        }

        return _rerankModel;
    }

    internal static string EmbeddableText(MemoryRecord r) => BuildEmbeddableText(r);

    /// <summary>
    /// The terms <c>TextAnalyzer.Tokens(word, true, mode)</c> makes for one word, in order (for
    /// <see cref="RerankCache"/>).
    /// </summary>
    internal static string[] WordTermsOf(string word, AnalyzerMode mode) => WordTerms(word, mode);

    private RerankCache? _rerankCache;

    private RerankCache RerankCacheOf() =>
        _rerankCache ?? Interlocked.CompareExchange(ref _rerankCache, new RerankCache(Mode), null) ?? _rerankCache!;

    /// <summary>
    /// <see cref="MemoryOptions.Rerank"/>: re-scores the candidates of a global recall with the embedded boosted trees.
    /// The next turn of each of the best hits joins the pool first. The new score is the model's probability (0..1), so
    /// the order of the hits is the model's. Without a model (or with an empty one) the candidates keep their scores.
    /// </summary>
    private void ApplyRerank(
        List<(MemoryRecord Record, double Score, string Snippet)> scored,
        string query,
        DateTime at,
        string? scope,
        string? kind,
        int maxSeq,
        IncrementalSearchStore search)
    {
        if (scored.Count == 0) return; // the caller decided (RerankActive)
        var model = ActiveRerankModel();
        if (model is null && RerankTap is null) return;

        scored.Sort(static (a, b) => b.Score.CompareTo(a.Score));
        var inPool = new HashSet<int>(scored.Count);
        foreach (var s in scored) inPool.Add(s.Record.Seq);
        var nSearch = scored.Count;
        for (var i = 0; i < Math.Min(RerankSeeds, nSearch); i++)
        {
            var seed = scored[i].Record;
            if (_liveBySeq.TryGetValue(seed.Seq + 1, out var next)
                && !inPool.Contains(next.Seq)
                && IsLiveAt(next, at)
                && MatchesScopeKind(next, scope, kind)
                && next.TimestampUtc == seed.TimestampUtc
                && next.Kind == seed.Kind)
            {
                inPool.Add(next.Seq);
                scored.Add((next, 0.0, next.Text));
            }
        }

        var n = scored.Count;
        var recs = new MemoryRecord[n];
        var fused = new double[n];
        var injected = new bool[n];
        for (var i = 0; i < n; i++)
        {
            recs[i] = scored[i].Record;
            fused[i] = scored[i].Score;
            injected[i] = i >= nSearch;
        }

        var feat = new short[n * RerankFeatures.Total];
        RerankFeatures.Compute(
            query,
            recs,
            fused,
            injected,
            maxSeq,
            _liveBySeq.Count,
            t => (int)search.CountMatches(t),
            Mode,
            _options.SearchOptions.Embedder,
            feat,
            RerankCacheOf());
        if (RerankTap is { } tap)
        {
            var seqs = new int[n];
            for (var i = 0; i < n; i++) seqs[i] = recs[i].Seq;
            tap(seqs, feat, n);
        }

        if (model is null) return;
        for (var i = 0; i < n; i++)
        {
            var logit = model.Score(new ReadOnlySpan<short>(feat, i * RerankFeatures.Total, RerankFeatures.Total))
                / (double)RerankModel.Unit;
            var p = 1.0 / (1.0 + Math.Exp(-logit));
            scored[i] = (scored[i].Record, p, scored[i].Snippet);
        }
    }
}

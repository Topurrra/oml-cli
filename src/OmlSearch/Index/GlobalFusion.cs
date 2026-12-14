using System.Runtime.InteropServices;
using OmlSearch.Models;

namespace OmlSearch.Index;

/// <summary>
/// One lexical candidate of a segment: internal document id, tier (exact-name matches first) and score.
/// </summary>
internal readonly record struct CandidateDoc(int DocId, int Tier, double Score);

/// <summary>How a segment prepares its part of a query that a store merges across sources.</summary>
internal enum PartialMode
{
    /// <summary>One source: the segment fuses and shows its own results (the single-segment search).</summary>
    Local,

    /// <summary>Lexical search of one source of several: candidates and bounds, no hits.</summary>
    GlobalLexical,

    /// <summary>
    /// Hybrid search of one source of several: lexical candidates and semantic hits for the store to fuse once.
    /// </summary>
    GlobalHybrid,
}

/// <summary>
/// What a segment found for a query, before any hit is decoded: sorted lexical candidates (tier, score, document id),
/// bounds on what its pruned scan left out, and for hybrid the semantic hits and the quantised query vector.
/// </summary>
internal sealed class SourcePartial(SegmentSearchIndex index)
{
    public SegmentSearchIndex Index { get; } = index;

    public required AnalyzedQuery Analyzed { get; init; }

    public required Dictionary<string, double> Weights { get; init; }

    public required List<CandidateDoc> Candidates { get; set; }

    /// <summary>Lexical score before the proximity bonus (global hybrid mode only), by internal document id.</summary>
    public Dictionary<int, double>? PreScores { get; init; }

    /// <summary>
    /// Documents the pruned scan left out score strictly below this (NaN: nothing left out this way).
    /// </summary>
    public double LeftOutBelow { get; init; } = double.NaN;

    /// <summary>Documents the pruned scan evicted score at most this (NaN: none evicted).</summary>
    public double LeftOutAtMost { get; init; } = double.NaN;

    public Dictionary<int, (int Tier, double Boost)>? ExactMap { get; init; }

    public bool UseHybrid { get; init; }

    public bool ScoreFusion { get; init; }

    public List<(int DocId, float Cos)> Sem { get; init; } = [];

    public sbyte[]? QVec { get; init; }

    public float QScale { get; init; }

    public double BestLexScore { get; init; }

    public int BestLexDocId { get; init; } = -1;

    public double BestSemCos { get; init; }

    public IReadOnlyList<string>? Warnings { get; init; }

    public List<(string Term, string[] Matches)> Own { get; init; } = [];

    /// <summary>
    /// True when the candidates are the best few by score (a heap), not every match (global hybrid mode).
    /// </summary>
    public bool HeapLimited { get; init; }

    /// <summary>
    /// Ranked reciprocal-rank mode: <see cref="Candidates"/> holds the exact matches and the best plain matches only;
    /// every other plain match is in <see cref="Dense"/> (score by internal document id, NaN for none).
    /// See <see cref="RankedRrf"/>.
    /// </summary>
    public bool Ranked { get; init; }

    /// <summary>
    /// Scores of all plain matches by internal id (rented from the array pool; null when all of them are candidates).
    /// </summary>
    public double[]? Dense { get; set; }

    /// <summary>Number of documents of the source (length of the used part of <see cref="Dense"/>).</summary>
    public int DenseCount { get; init; }

    /// <summary>
    /// Score and id of the worst plain candidate when more plain matches exist (they all rank below it); NaN when none.
    /// </summary>
    public double LeftoverScore { get; init; } = double.NaN;

    public int LeftoverDoc { get; init; } = -1;

    /// <summary>Returns the dense array to the pool.</summary>
    public void ReleaseDense()
    {
        var d = Dense;
        Dense = null;
        if (d is not null) System.Buffers.ArrayPool<double>.Shared.Return(d);
    }
}

/// <summary>
/// The k-th best score seen so far over all sources of one query, readable without a lock. Sources search in
/// parallel and prune against it: a document scoring below it (less the proximity bonus it can still get) cannot be
/// among the k best of the store.
/// </summary>
[StructLayout(LayoutKind.Explicit)]
internal sealed class SharedTopK
{
    // The k best scores, ascending ([0] is the k-th best once full). Writers take _busy; _kth sits on a cache line of
    // its own, so the sources that read it for every accepted document do not lose it each time a writer takes the
    // lock.
    [FieldOffset(0)] private readonly double[] _best;
    [FieldOffset(8)] private readonly int _k;
    [FieldOffset(12)] private int _count;
    [FieldOffset(16)] private int _busy;
    [FieldOffset(88)] private double _kth;
    [FieldOffset(152)] private long _pad;

    public SharedTopK(int k)
    {
        _k = Math.Max(1, k);
        _best = new double[_k];
        _kth = double.NegativeInfinity;
        _pad = 0;
    }

    /// <summary>The k-th best score offered so far; negative infinity until k scores were offered.</summary>
    public double Kth => Volatile.Read(ref _kth);

    public void Offer(double score)
    {
        if (score <= Kth)
        {
            return;
        }

        var spin = new SpinWait();
        while (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            spin.SpinOnce(sleep1Threshold: -1);
            if (score <= Kth)
            {
                return;
            }
        }

        try
        {
            var best = _best;
            if (_count < _k)
            {
                var i = _count++;
                while (i > 0 && best[i - 1] > score)
                {
                    best[i] = best[i - 1];
                    i--;
                }

                best[i] = score;
                if (_count == _k)
                {
                    Volatile.Write(ref _kth, best[0]);
                }
            }
            else if (score > best[0])
            {
                var i = 0;
                while (i + 1 < _k && best[i + 1] < score)
                {
                    best[i] = best[i + 1];
                    i++;
                }

                best[i] = score;
                Volatile.Write(ref _kth, best[0]);
            }
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }
}

/// <summary>
/// A candidate of the fusion: a key that names the document (source and internal id), tier, lexical score and cosine.
/// </summary>
internal readonly record struct FuseItem(long Key, int Tier, double Lex, float Cos);

/// <summary>A fused document: key, tier, fused score.</summary>
internal readonly record struct FusedDoc(long Key, int Tier, double Score);

/// <summary>
/// Hybrid fusion arithmetic, shared by a single segment and by a store that fuses the candidates of all its sources
/// once, so both compute the same numbers from the same candidates.
/// </summary>
internal static class HybridFuser
{
    /// <summary>
    /// Linear / Rerank score fusion. <paramref name="items"/> holds the lexical candidates first (sorted: tier, score,
    /// key), then the semantic-only documents (lexical score 0).
    /// fused = (1 - w) * lex / bestLex + w * (cos - minCos) / (maxCos - minCos), tier kept as the primary key.
    /// </summary>
    public static List<FusedDoc> ByScore(SearchOptions options, List<FuseItem> items, int lexicalCount)
    {
        var w = Math.Clamp(options.SemanticWeight, 0.0, 1.0);
        var bestLex = 0.0;
        foreach (var it in items) bestLex = Math.Max(bestLex, it.Lex);
        var minCos = float.MaxValue;
        var maxCos = float.MinValue;
        foreach (var it in items)
        {
            minCos = Math.Min(minCos, it.Cos);
            maxCos = Math.Max(maxCos, it.Cos);
        }

        var cosRange = maxCos - minCos;
        var gatedKey = -1L;
        var gated = false;
        if (options.LexicalConfidenceGap > 0 && lexicalCount > 0 && items[0].Lex > 0)
        {
            var second = lexicalCount > 1 && items[1].Tier == items[0].Tier ? items[1].Lex : 0.0;
            if ((items[0].Lex - second) / items[0].Lex >= options.LexicalConfidenceGap)
            {
                gatedKey = items[0].Key;
                gated = true;
            }
        }

        var fused = new List<FusedDoc>(items.Count);
        foreach (var it in items)
        {
            var lexNorm = bestLex > 0 ? it.Lex / bestLex : 0.0;
            var semNorm = cosRange > 0 ? (it.Cos - minCos) / cosRange : 0.0;
            var score = gated && it.Key == gatedKey ? 2.0 : (1.0 - w) * lexNorm + w * semNorm;
            fused.Add(new FusedDoc(it.Key, it.Tier, 100.0 * score));
        }

        Sort(fused);
        return fused;
    }

    /// <summary>
    /// Weighted reciprocal-rank fusion of the lexical candidates (sorted: tier, score, key) and the semantic hits
    /// (sorted by cosine); <paramref name="exact"/> gives the exact-match boost and tier of a key.
    /// </summary>
    public static List<FusedDoc> Rrf(
        SearchOptions options,
        List<(long Key, int Tier, double Score)> lexical,
        List<(long Key, float Cos)> semantic,
        Func<long, (int Tier, double Boost)?> exact)
    {
        var lexRank = new Dictionary<long, (int Rank, int Tier, double LexScore)>(lexical.Count);
        for (var r = 0; r < lexical.Count; r++)
        {
            lexRank[lexical[r].Key] = (r, lexical[r].Tier, lexical[r].Score);
        }

        var semRank = new Dictionary<long, (int Rank, float Cos)>(semantic.Count);
        for (var r = 0; r < semantic.Count; r++)
        {
            semRank[semantic[r].Key] = (r, semantic[r].Cos);
        }

        var union = new HashSet<long>(lexRank.Count + semRank.Count);
        foreach (var k in lexRank.Keys) union.Add(k);
        foreach (var k in semRank.Keys) union.Add(k);

        var rrfK = options.HybridRrfK;
        var lexW = options.LexicalRrfWeight;
        var semW = options.SemanticRrfWeight;
        var fused = new List<FusedDoc>(union.Count);
        foreach (var key in union)
        {
            var hasLex = lexRank.TryGetValue(key, out var lexInfo);
            var hasSem = semRank.TryGetValue(key, out var semInfo);
            var lexPart = hasLex ? lexW / (rrfK + lexInfo.Rank + 1.0) : 0.0;
            var semPart = hasSem ? (semW * Math.Max(0.0, semInfo.Cos)) / (rrfK + semInfo.Rank + 1.0) : 0.0;
            var ex = exact(key);
            var exactBoost = ex?.Boost ?? 0.0;
            var tier = hasLex ? lexInfo.Tier : (ex?.Tier ?? 0);
            fused.Add(new FusedDoc(key, tier, 100.0 * (lexPart + semPart) + exactBoost));
        }

        Sort(fused);
        return fused;
    }

    internal static void Sort(List<FusedDoc> fused) =>
        fused.Sort(static (a, b) =>
        {
            var cmp = b.Tier.CompareTo(a.Tier);
            if (cmp != 0) return cmp;
            cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.Key.CompareTo(b.Key);
        });
}

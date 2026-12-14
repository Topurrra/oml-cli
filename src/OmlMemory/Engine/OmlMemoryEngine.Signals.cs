using OmlMemory.Models;
using OmlSearch.Text;

namespace OmlMemory.Engine;

public sealed partial class OmlMemoryEngine
{
    /// <summary>
    /// Margin features of a finished recall and a calibrated chance that the store holds the answer
    /// (<see cref="MemoryRecallSignals.AnswerProbability"/>). Opt-in and separate from <see cref="Recall"/>, so a plain
    /// recall pays nothing for it: it re-reads the hits, counts each query term once in the index and, with an
    /// embedder, embeds the query and the top hit.
    /// </summary>
    public MemoryRecallSignals ExplainRecall(string query, MemoryRecallResult result)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(result);
        var mode = Mode;
        var qTerms = TextAnalyzer.Terms(query ?? "", true, mode).Distinct(StringComparer.Ordinal).ToArray();
        var hits = result.Hits;
        if (qTerms.Length == 0 || hits.Count == 0)
        {
            return MemoryRecallSignals.Empty(qTerms.Length);
        }

        var top = hits[0];
        var topTerms = RecordTermSet(top.Record, mode);
        var anyTerms = new HashSet<string>(topTerms, StringComparer.Ordinal);
        for (var i = 1; i < Math.Min(hits.Count, SignalHits); i++)
        {
            anyTerms.UnionWith(RecordTermSet(hits[i].Record, mode));
        }

        var topCov = qTerms.Count(topTerms.Contains) / (double)qTerms.Length;
        var anyCov = qTerms.Count(anyTerms.Contains) / (double)qTerms.Length;

        // Rarest query term that none of the shown hits contains, as a 0..1 idf (1 = in no record at all).
        double missIdf = 0;
        _rwLock.EnterReadLock();
        try
        {
            var n = Math.Max(1, _liveBySeq.Count);
            var search = qTerms.Any(t => !anyTerms.Contains(t)) ? EnsureSearchSynced() : null;
            foreach (var t in qTerms)
            {
                if (anyTerms.Contains(t) || search is null) continue;
                var df = search.CountMatches(t);
                var idf = Math.Log(1 + n / (df + 0.5)) / Math.Log(1 + n / 0.5);
                missIdf = Math.Max(missIdf, Math.Clamp(idf, 0, 1));
            }
        }
        finally
        {
            _rwLock.ExitReadLock();
        }

        double cos = 0;
        if (_options.SearchOptions.Embedder is { Dimensions: > 0 } embedder)
        {
            var qVec = new float[embedder.Dimensions];
            var dVec = new float[embedder.Dimensions];
            embedder.Embed(query.AsSpan(), qVec);
            embedder.Embed(BuildEmbeddableText(top.Record).AsSpan(), dVec);
            cos = DotFloat(qVec, dVec);
        }

        var gap = hits.Count > 1 && top.Score > 0 ? Math.Clamp((top.Score - hits[1].Score) / top.Score, 0, 1) : 1.0;
        var records = hits.Select(static h => h.Record).ToList();
        var subject = MatchSubject(query ?? "", records, records, mode);
        return new MemoryRecallSignals(
            qTerms.Length, topCov, anyCov, missIdf, cos, gap, AnswerChance(topCov, anyCov, missIdf, cos, gap, subject),
            subject.Mismatch);
    }

    /// <summary>Hits whose terms count for <see cref="MemoryRecallSignals.AnyCoverage"/>.</summary>
    private const int SignalHits = 5;

    private static HashSet<string> RecordTermSet(MemoryRecord rec, OmlSearch.Text.AnalyzerMode mode)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in TextAnalyzer.Terms(rec.Text, true, mode)) set.Add(t);
        foreach (var t in TextAnalyzer.Terms(rec.Why, true, mode)) set.Add(t);
        foreach (var e in rec.Entities)
        {
            foreach (var t in TextAnalyzer.Terms(e, true, mode)) set.Add(t);
        }

        return set;
    }

    /// <summary>
    /// Logistic model over the margin features, fitted (class-balanced, L2) on the LongMemEval-S dev split (even
    /// question
    /// ids, 13 abstention of 252 questions, blink and potion turn records) and checked on the odd ids (RESULTS.md, M9).
    /// Of the five features only the missing-term rarity and the cosine carried weight that held up: the coverages and
    /// the
    /// gap added nothing on held-out. Balanced classes: 0.5 means even odds, not the base rate of unanswerable
    /// questions.
    /// Without an embedder the cosine is 0 and the chance is lower than with one.
    /// <para>Subject terms (M19): when the hits are chat turns of two or more speakers and the question names exactly
    /// one of
    /// them, the gap between that speaker's best content coverage and the other speakers' best, and whether the top hit
    /// is another speaker's, move the chance. Fitted on top of the terms above (kept as they were) on LoCoMo dev
    /// (conversations 0-4; adversarial questions and other conversations' questions as the unanswerable class).</para>
    /// </summary>
    internal static double AnswerChance(
        double topCov, double anyCov, double missIdf, double cos, double gap, SubjectMatch subject = default)
    {
        _ = (topCov, anyCov, gap);
        var z = 0.504 - 2.405 * missIdf + 1.852 * cos;
        if (subject.OneNamed)
        {
            z += 1.045 + 3.217 * (subject.CovSame - subject.CovOther) - 0.755 * (subject.TopIsOther ? 1 : 0);
        }

        return 1.0 / (1.0 + Math.Exp(-z));
    }
}

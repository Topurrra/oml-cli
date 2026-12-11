using OmlMemory.Models;
using OmlSearch.Semantic;
using OmlSearch.Semantic.Model2Vec;
using OmlSearch.Text;

namespace OmlMemory.Engine;

/// <summary>
/// Per-candidate features of the learned reranker (M15). Everything is computable on any text and store: the fused
/// score and rank, own BM25 and query-term coverage over the candidate pool, dense cosine, name/speaker/number match,
/// the chat-layout signals (session, neighbours) and the record's age and kind. Each feature is an integer 0..255 so
/// the tree splits are 8-bit and the model is the same everywhere. The one function serves the engine and the bench
/// dump, so training and inference cannot drift apart.
/// M16: the same numbers, computed from a <see cref="RerankCache"/> (term ids, token ids) instead of tokenising and
/// embedding every candidate again, without LINQ and with arrays instead of per-candidate collections. Every floating
/// point expression is the one of M15, in the same order, so the features are equal (a test compares both on random
/// pools).
/// </summary>
internal static class RerankFeatures
{
    public const int Count = 26;

    public static readonly string[] Names =
    [
        "fusedNorm", "fusedRank", "cos", "cosNorm", "cosRank", "bm25Norm", "bm25Rank", "cover", "idfCover", "missIdf",
        "matchIdf", "bigram", "len", "hasNames", "speaker", "nameCover", "hasNums", "numCover", "sessShare",
        "sessCount", "sessBest", "prevNorm", "nextNorm", "seedDist", "age", "qtype",
    ];

    // Kind and injected flag ride in the low bits of qtype's neighbours: kept as separate columns below.
    public const int FKind = 26;
    public const int FInjected = 27;
    public const int FNq = 28;
    public const int FHasEmb = 29;
    public const int Total = 30;

    private static readonly string[] Kinds =
        ["episode", "fact", "decision", "pref", "trap", "log", "glossary", "answer"];

    private static readonly string[] QuestionWords =
        ["what", "when", "where", "who", "which", "how", "why", "did", "does", "is", "would", "are"];

    private static short Q(double x) => (short)Math.Clamp((int)Math.Round(x * 255.0), 0, 255);

    private static short QRank(int rank, int n) => (short)Math.Clamp(rank * 255 / Math.Max(1, n - 1), 0, 255);

    /// <summary>
    /// Fills <paramref name="feat"/> (recs.Count x <see cref="Total"/>). Candidates must be sorted by fused score, best
    /// first; <paramref name="injected"/> marks records added from outside the search list (their fused score is 0). A
    /// shared <paramref name="cache"/> keeps the records' analysis between calls (the engine passes its own); without
    /// one the call uses a throwaway cache and gives the same features.
    /// </summary>
    public static void Compute(
        string query,
        IReadOnlyList<MemoryRecord> recs,
        double[] fused,
        bool[] injected,
        int maxSeq,
        int liveCount,
        Func<string, int> docFreq,
        AnalyzerMode mode,
        ITextEmbedder? embedder,
        short[] feat,
        RerankCache? cache = null)
    {
        var n = recs.Count;
        Array.Clear(feat, 0, n * Total);
        if (n == 0) return;
        cache ??= new RerankCache(mode);

        var qOrdered = TextAnalyzer.Terms(query, true, mode);
        var qTerms = new List<string>(qOrdered.Count);
        var seenTerms = new HashSet<string>(qOrdered.Count, StringComparer.Ordinal);
        foreach (var t in qOrdered)
        {
            if (seenTerms.Add(t)) qTerms.Add(t);
        }

        var nq = qTerms.Count;
        var idfN = Math.Max(1, liveCount);
        var norm = Math.Log(1 + idfN / 0.5);
        var idf = new double[nq];
        var idfRaw = new double[nq];
        double sumIdf = 0;
        for (var i = 0; i < nq; i++)
        {
            var df = docFreq(qTerms[i]);
            idfRaw[i] = Math.Log(1 + (idfN - df + 0.5) / (df + 0.5));
            idf[i] = Math.Clamp(Math.Log(1 + idfN / (df + 0.5)) / norm, 0, 1);
            sumIdf += idf[i];
        }

        var names = OmlMemoryEngine.QueryNames(query);
        var nameTermStrings = new List<string>(names.Count);
        foreach (var nm in names)
        {
            var t = TextAnalyzer.Terms(nm, true, mode);
            if (t.Count > 0) nameTermStrings.Add(t[0]);
        }

        var numTermStrings = new List<string>();
        foreach (var t in qTerms)
        {
            if (t.Length > 0 && char.IsDigit(t[0])) numTermStrings.Add(t);
        }

        // Everything that reads the cache happens under its lock, in one generation of ids.
        var m2v = embedder as Model2VecEmbedder;
        var useCache = m2v is { Dimensions: > 0 };
        var entries = new RerankCache.Entry[n];
        var tokenIds = useCache ? new int[n][] : null;
        int[] qIds, nameIds, numIds;
        var qPairs = new HashSet<long>();
        lock (cache)
        {
            cache.ResetIfFull();
            qIds = cache.Ids(qTerms);
            nameIds = cache.Ids(nameTermStrings);
            numIds = cache.Ids(numTermStrings);
            for (var i = 0; i + 1 < qOrdered.Count; i++)
            {
                qPairs.Add(((long)cache.Id(qOrdered[i]) << 32) | (uint)cache.Id(qOrdered[i + 1]));
            }

            for (var c = 0; c < n; c++)
            {
                entries[c] = cache.Get(recs[c]);
                if (useCache) tokenIds![c] = RerankCache.TokenIds(entries[c], m2v!);
            }
        }

        double avgLen = 0;
        for (var i = 0; i < n; i++) avgLen += entries[i].Terms.Length;
        avgLen = Math.Max(1, avgLen / n);

        var bm25 = new double[n];
        var cover = new double[n];
        var idfCover = new double[n];
        var missIdf = new double[n];
        var matchIdf = new double[n];
        var bigram = new double[n];
        var nameCover = new double[n];
        var numCover = new double[n];
        var qtf = new int[nq];
        var qiAt = new int[64];
        for (var c = 0; c < n; c++)
        {
            var terms = entries[c].Terms;
            if (qiAt.Length < terms.Length) qiAt = new int[terms.Length * 2];
            Array.Clear(qtf);
            for (var i = 0; i < terms.Length; i++)
            {
                var qi = nq == 0 ? -1 : new ReadOnlySpan<int>(qIds).IndexOf(terms[i]);
                qiAt[i] = qi;
                if (qi >= 0) qtf[qi]++;
            }

            double b = 0, matched = 0, matchedIdf = 0, miss = 0, best = 0;
            for (var i = 0; i < nq; i++)
            {
                var f = qtf[i];
                if (f > 0)
                {
                    b += idfRaw[i] * f * 2.2 / (f + 1.2 * (0.25 + 0.75 * terms.Length / avgLen));
                    matched++;
                    matchedIdf += idf[i];
                    best = Math.Max(best, idf[i]);
                }
                else
                {
                    miss = Math.Max(miss, idf[i]);
                }
            }

            bm25[c] = b;
            cover[c] = nq == 0 ? 0 : matched / nq;
            idfCover[c] = sumIdf > 0 ? matchedIdf / sumIdf : 0;
            missIdf[c] = miss;
            matchIdf[c] = best;
            if (qPairs.Count > 0)
            {
                var hit = 0;
                for (var i = 0; i + 1 < terms.Length; i++)
                {
                    if (qiAt[i] >= 0
                        && qiAt[i + 1] >= 0
                        && qPairs.Contains(((long)terms[i] << 32) | (uint)terms[i + 1]))
                        hit++;
                }

                bigram[c] = Math.Min(1.0, hit / (double)qPairs.Count);
            }

            if (nameIds.Length > 0) nameCover[c] = CountPresent(nameIds, terms) / (double)nameIds.Length;
            if (numIds.Length > 0) numCover[c] = CountPresent(numIds, terms) / (double)numIds.Length;
        }

        // Dense cosine of the query to each candidate (same text the index embeds).
        var cos = new double[n];
        if (embedder is { Dimensions: > 0 })
        {
            var qv = new float[embedder.Dimensions];
            var dv = new float[embedder.Dimensions];
            embedder.Embed(query.AsSpan(), qv);
            for (var c = 0; c < n; c++)
            {
                if (useCache) m2v!.EmbedTokenIds(tokenIds![c], dv);
                else embedder.Embed(OmlMemoryEngine.EmbeddableText(recs[c]).AsSpan(), dv);
                double s = 0;
                for (var k = 0; k < qv.Length; k++) s += qv[k] * dv[k];
                cos[c] = s;
            }
        }

        var cosMax = MaxOf(cos);
        var bmMax = Math.Max(1e-9, MaxOf(bm25));
        var cosRank = RankOf(cos);
        var bmRank = RankOf(bm25);
        var fMax = Math.Max(1e-12, MaxOf(fused, n));

        // Chat layout: sessions are the records sharing a timestamp (numbered here by first appearance).
        var tsIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var tsOf = new int[n];
        for (var i = 0; i < n; i++)
        {
            var ts = recs[i].TimestampUtc;
            if (!tsIds.TryGetValue(ts, out var id))
            {
                id = tsIds.Count;
                tsIds[ts] = id;
            }

            tsOf[i] = id;
        }

        var tsCount = tsIds.Count;
        var agg = new double[tsCount];
        var aggSeen = new bool[tsCount];
        var cnt = new int[tsCount];
        var bySeq = new Dictionary<int, int>(n);
        var byFused = new int[n];
        for (var i = 0; i < n; i++) byFused[i] = i;
        Array.Sort(byFused, (a, b) =>
        {
            var d = fused[b].CompareTo(fused[a]);
            return d != 0 ? d : a.CompareTo(b);
        });
        var orderLen = Math.Min(20, n);
        for (var k = 0; k < orderLen; k++)
        {
            var i = byFused[k];
            agg[tsOf[i]] += fused[i] / fMax;
            aggSeen[tsOf[i]] = true;
        }

        for (var i = 0; i < n; i++)
        {
            cnt[tsOf[i]]++;
            bySeq[recs[i].Seq] = i;
        }

        double aggMax = 1.0;
        var anyAgg = false;
        for (var t = 0; t < tsCount; t++)
        {
            if (!aggSeen[t]) continue;
            aggMax = anyAgg ? Math.Max(aggMax, agg[t]) : agg[t];
            anyAgg = true;
        }

        aggMax = anyAgg ? Math.Max(1e-9, aggMax) : 1.0;

        // Best and second best (fused / fMax) per session over the records the seq map knows, for "best other".
        var top1 = new double[tsCount];
        var top2 = new double[tsCount];
        var top1At = new int[tsCount];
        Array.Fill(top1At, -1);
        for (var j = 0; j < n; j++)
        {
            if (bySeq[recs[j].Seq] != j) continue;
            var v = fused[j] / fMax;
            var t = tsOf[j];
            if (v > top1[t])
            {
                top2[t] = top1[t];
                top1[t] = v;
                top1At[t] = j;
            }
            else if (v > top2[t])
            {
                top2[t] = v;
            }
        }

        var seedCount = Math.Min(5, n);
        var qtype = 0;
        var first = query.TrimStart();
        var w = first.Split(' ', 2)[0].ToLowerInvariant();
        var wi = Array.IndexOf(QuestionWords, w);
        if (wi >= 0) qtype = wi + 1;

        for (var c = 0; c < n; c++)
        {
            var r = recs[c];
            var o = c * Total;
            var t = tsOf[c];
            feat[o + 0] = Q(fused[c] / fMax);
            feat[o + 1] = QRank(c, n);
            feat[o + 2] = Q(cos[c]);
            feat[o + 3] = Q(cosMax > 1e-9 ? Math.Max(0, cos[c]) / cosMax : 0);
            feat[o + 4] = QRank(cosRank[c], n);
            feat[o + 5] = Q(bm25[c] / bmMax);
            feat[o + 6] = QRank(bmRank[c], n);
            feat[o + 7] = Q(cover[c]);
            feat[o + 8] = Q(idfCover[c]);
            feat[o + 9] = Q(missIdf[c]);
            feat[o + 10] = Q(matchIdf[c]);
            feat[o + 11] = Q(bigram[c]);
            feat[o + 12] = (short)Math.Min(255, entries[c].Terms.Length);
            feat[o + 13] = (short)(nameIds.Length > 0 ? 255 : 0);
            var sp = entries[c].Speaker;
            feat[o + 14] = (short)(sp is not null && names.Contains(sp) ? 255 : 0);
            feat[o + 15] = Q(nameCover[c]);
            feat[o + 16] = (short)(numIds.Length > 0 ? 255 : 0);
            feat[o + 17] = Q(numCover[c]);
            feat[o + 18] = Q(agg[t] / aggMax);
            feat[o + 19] = (short)Math.Min(255, cnt[t] * 8);
            feat[o + 20] = Q(top1At[t] == c ? top2[t] : top1[t]);
            feat[o + 21] = Q(Neighbour(bySeq, tsOf, fused, fMax, r.Seq, t, -1));
            feat[o + 22] = Q(Neighbour(bySeq, tsOf, fused, fMax, r.Seq, t, 1));
            var dist = 16;
            for (var k = 0; k < seedCount; k++)
            {
                var s = recs[byFused[k]];
                if (tsOf[byFused[k]] == t) dist = Math.Min(dist, Math.Abs(s.Seq - r.Seq));
            }

            feat[o + 23] = (short)(dist * 15);
            feat[o + 24] = Q((double)r.Seq / Math.Max(1, maxSeq));
            feat[o + 25] = (short)qtype;
            var ki = Array.IndexOf(Kinds, r.Kind);
            feat[o + FKind] = (short)(ki < 0 ? Kinds.Length : ki);
            feat[o + FInjected] = (short)(injected[c] ? 255 : 0);
            feat[o + FNq] = (short)Math.Min(32, nq);
            feat[o + FHasEmb] = (short)(embedder is not null ? 255 : 0);
        }
    }

    private static int CountPresent(int[] wanted, int[] terms)
    {
        var count = 0;
        foreach (var id in wanted)
        {
            if (new ReadOnlySpan<int>(terms).Contains(id)) count++;
        }

        return count;
    }

    private static double MaxOf(double[] v, int n = -1)
    {
        n = n < 0 ? v.Length : n;
        var max = v[0];
        for (var i = 1; i < n; i++)
        {
            if (v[i] > max || double.IsNaN(v[i])) max = v[i];
        }

        return max;
    }

    private static double Neighbour(
        Dictionary<int, int> bySeq,
        int[] tsOf,
        double[] fused,
        double fMax,
        int seq,
        int ts,
        int d)
    {
        return bySeq.TryGetValue(seq + d, out var j) && tsOf[j] == ts ? fused[j] / fMax : 0;
    }

    private static int[] RankOf(double[] v)
    {
        var idx = new int[v.Length];
        for (var i = 0; i < idx.Length; i++) idx[i] = i;
        Array.Sort(idx, (a, b) =>
        {
            var d = v[b].CompareTo(v[a]);
            return d != 0 ? d : a.CompareTo(b);
        });
        var rank = new int[v.Length];
        for (var i = 0; i < idx.Length; i++) rank[idx[i]] = i;
        return rank;
    }
}

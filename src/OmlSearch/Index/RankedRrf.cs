using OmlSearch.Models;

namespace OmlSearch.Index;

/// <summary>
/// Reciprocal-rank fusion over every match of a filtered (or otherwise exhaustive) hybrid query, without sorting or
/// keeping every match. The lexical rank of a document is its position among all matches (tier, score, source,
/// document id), so a document needs an exact rank only when it is among the best candidates or a semantic hit:
/// the best candidates come as an explicit list, the ranks of the other semantic hits are counted over the dense
/// score arrays in one pass (binary search into the sorted hit keys). Gives the fused scores the full lists give.
/// Plain matches that are neither candidates nor semantic hits rank below the explicit prefix: the caller must not show
/// anything at or below <c>atMost</c> without falling back to the exhaustive path.
/// </summary>
internal static class RankedRrf
{
    private readonly record struct Item(int Tier, double Score, int Src, int Doc);

    /// <summary>
    /// True when <paramref name="a"/> ranks before <paramref name="b"/> (tier, score descending;
    /// then source and id ascending).
    /// </summary>
    private static bool Before(in Item a, in Item b)
    {
        if (a.Tier != b.Tier) return a.Tier > b.Tier;
        if (a.Score != b.Score) return a.Score > b.Score;
        if (a.Src != b.Src) return a.Src < b.Src;
        return a.Doc < b.Doc;
    }

    /// <summary>Test switch: when set, searches take the exhaustive path (results are identical either way).</summary>
    internal static bool Disabled { get; set; }

    private static long s_fallbacks;
    private static long s_pruned;

    /// <summary>Number of fusions that left plain matches out (diagnostics for tests and benchmarks).</summary>
    public static long Pruned => Interlocked.Read(ref s_pruned);

    /// <summary>
    /// Number of ranked fusions that had to be redone on the full lists (diagnostics for tests and benchmarks).
    /// </summary>
    public static long Fallbacks => Interlocked.Read(ref s_fallbacks);

    public static void CountFallback() => Interlocked.Increment(ref s_fallbacks);

    private static long Key(int src, int doc) => ((long)src << 32) | (uint)doc;

    /// <param name="sem">
    /// Semantic hits of all sources, best first, already cut to the semantic limit (as the exhaustive fusion has them).
    /// </param>
    /// <param name="truncated">
    /// True when plain matches that are not in the result exist; they all score at most <paramref name="atMost"/>.
    /// </param>
    public static List<FusedDoc> Fuse(
        SearchOptions options,
        SourcePartial[] ps,
        List<(int Src, int DocId, float Cos)> sem,
        out bool truncated,
        out double atMost)
    {
        // Explicit candidates, best first.
        var es = new List<(Item Key, double Pre, bool Plain)>();
        for (var i = 0; i < ps.Length; i++)
        {
            foreach (var c in ps[i].Candidates)
            {
                var exact = ps[i].ExactMap is { } em && em.ContainsKey(c.DocId);
                var pre = c.Score;
                if (!exact && ps[i].PreScores is { } pres && pres.TryGetValue(c.DocId, out var v)) pre = v;
                es.Add((new Item(c.Tier, c.Score, i, c.DocId), pre, !exact));
            }
        }

        es.Sort(static (a, b) => Before(a.Key, b.Key) ? -1 : Before(b.Key, a.Key) ? 1 : 0);

        // The best key a plain match outside the candidates can have: strictly below the worst plain candidate of a
        // source that has more matches.
        var hasLeft = false;
        var lbMax = default(Item);
        for (var i = 0; i < ps.Length; i++)
        {
            if (double.IsNaN(ps[i].LeftoverScore)) continue;
            var lb = new Item(0, ps[i].LeftoverScore, i, ps[i].LeftoverDoc);
            if (!hasLeft || Before(lb, lbMax))
            {
                lbMax = lb;
                hasLeft = true;
            }
        }

        var q = es.Count;
        if (hasLeft)
        {
            q = 0;
            while (q < es.Count && Before(es[q].Key, lbMax)) q++;
        }

        // Documents whose rank is counted: candidates behind the exact prefix and matched semantic hits that are no
        // candidates.
        var pos = new Dictionary<long, int>(es.Count);
        for (var j = 0; j < es.Count; j++) pos[Key(es[j].Key.Src, es[j].Key.Doc)] = j;
        var counted = new List<Item>();
        for (var j = q; j < es.Count; j++) counted.Add(es[j].Key);
        foreach (var (src, doc, _) in sem)
        {
            if (pos.ContainsKey(Key(src, doc))) continue;
            var dense = ps[src].Dense;
            if (dense is null || double.IsNaN(dense[doc])) continue;
            counted.Add(new Item(0, dense[doc], src, doc));
        }

        var rank = new Dictionary<long, int>(es.Count + counted.Count);
        for (var j = 0; j < q; j++) rank[Key(es[j].Key.Src, es[j].Key.Doc)] = j;

        if (counted.Count > 0)
        {
            var hk = counted.ToArray();
            Array.Sort(hk, static (a, b) => Before(a, b) ? -1 : Before(b, a) ? 1 : 0);
            var better = CountBetter(ps, hk);

            // Candidates are counted once, as plain matches by their score before the proximity bonus (when their
            // source has a dense array) or not at all; put each at its real key. A key ranks before the sorted keys
            // from its insertion
            // point on, so each adds (or takes away) one from a suffix: a difference array, summed once.
            var delta = new long[hk.Length + 1];
            foreach (var (key, pre, plain) in es)
            {
                delta[FirstAfter(hk, key)]++;
                if (plain && ps[key.Src].Dense is not null)
                {
                    delta[FirstAfter(hk, new Item(0, pre, key.Src, key.Doc))]--;
                }
            }

            var run = 0L;
            for (var j = 0; j < hk.Length; j++)
            {
                run += delta[j];
                better[j] += run;
            }

            for (var j = 0; j < hk.Length; j++) rank[Key(hk[j].Src, hk[j].Doc)] = (int)better[j];
        }

        var semRank = new Dictionary<long, (int Rank, float Cos)>(sem.Count);
        for (var r = 0; r < sem.Count; r++) semRank[Key(sem[r].Src, sem[r].DocId)] = (r, sem[r].Cos);

        var union = new HashSet<long>(rank.Count + semRank.Count);
        foreach (var k in rank.Keys) union.Add(k);
        foreach (var k in semRank.Keys) union.Add(k);

        var tierOf = new Dictionary<long, int>(es.Count);
        foreach (var (key, _, _) in es) tierOf[Key(key.Src, key.Doc)] = key.Tier;

        var rrfK = options.HybridRrfK;
        var lexW = options.LexicalRrfWeight;
        var semW = options.SemanticRrfWeight;
        var fused = new List<FusedDoc>(union.Count);
        foreach (var key in union)
        {
            var hasLex = rank.TryGetValue(key, out var lexRank);
            var hasSem = semRank.TryGetValue(key, out var semInfo);
            var src = (int)(key >> 32);
            var doc = (int)(key & 0xFFFFFFFFL);
            var lexPart = hasLex ? lexW / (rrfK + lexRank + 1.0) : 0.0;
            var semPart = hasSem ? (semW * Math.Max(0.0, semInfo.Cos)) / (rrfK + semInfo.Rank + 1.0) : 0.0;
            (int Tier, double Boost)? ex = ps[src].ExactMap is { } em && em.TryGetValue(doc, out var e) ? e : null;
            var exactBoost = ex?.Boost ?? 0.0;
            var tier = hasLex ? (tierOf.TryGetValue(key, out var t) ? t : 0) : (ex?.Tier ?? 0);
            fused.Add(new FusedDoc(key, tier, 100.0 * (lexPart + semPart) + exactBoost));
        }

        HybridFuser.Sort(fused);

        if (hasLeft) Interlocked.Increment(ref s_pruned);
        truncated = hasLeft;
        atMost = hasLeft ? 100.0 * (lexW / (rrfK + q + 1.0) + 0.0) + 0.0 : double.NaN;
        return fused;
    }

    /// <summary>
    /// The first index of the sorted keys that <paramref name="x"/> ranks before (<c>hk.Length</c> when none).
    /// </summary>
    private static int FirstAfter(Item[] hk, in Item x)
    {
        var lo = 0;
        var hi = hk.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) >> 1;
            if (Before(x, hk[mid])) hi = mid;
            else lo = mid + 1;
        }

        return lo;
    }

    /// <summary>For each sorted key, how many plain matches of all sources (by dense score) rank before it.</summary>
    private static long[] CountBetter(SourcePartial[] ps, Item[] hk)
    {
        var m = hk.Length;
        var work = new List<(int Src, int From, int To)>();
        for (var s = 0; s < ps.Length; s++)
        {
            if (ps[s].Dense is null) continue;
            const int chunk = 16384;
            for (var from = 0; from < ps[s].DenseCount; from += chunk)
            {
                work.Add((s, from, Math.Min(ps[s].DenseCount, from + chunk)));
            }
        }

        var parts = new long[work.Count][];
        void Run(int w)
        {
            var (s, from, to) = work[w];
            var dense = ps[s].Dense!;
            var cnt = new long[m + 1];
            for (var d = from; d < to; d++)
            {
                var v = dense[d];
                if (double.IsNaN(v)) continue;
                var y = new Item(0, v, s, d);
                var lo = 0;
                var hi = m;
                while (lo < hi)
                {
                    var mid = (lo + hi) >> 1;
                    if (Before(hk[mid], y)) lo = mid + 1;
                    else hi = mid;
                }

                if (lo < m && hk[lo] == y) lo++;
                cnt[lo]++;
            }

            parts[w] = cnt;
        }

        if (work.Count > 1) Parallel.For(0, work.Count, Run);
        else if (work.Count == 1) Run(0);

        // A match inserted at position p ranks before the keys p.. : better[j] = number of matches inserted at p <= j.
        var better = new long[m];
        var run = 0L;
        for (var j = 0; j < m; j++)
        {
            foreach (var cnt in parts) run += cnt[j];
            better[j] = run;
        }

        return better;
    }
}

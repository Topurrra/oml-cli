using OmlSearch.Models;
using OmlSearch.Query;
using OmlSearch.Text;

namespace OmlSearch.Index;

public sealed partial class IncrementalSearchStore
{
    private static SegmentSearchIndex[] SourcesOf(SegmentEntry[] segments, SegmentSearchIndex? bufferIndex)
    {
        var n = segments.Length + (bufferIndex is not null ? 1 : 0);
        var sources = new SegmentSearchIndex[n];
        for (var i = 0; i < segments.Length; i++) sources[i] = segments[i].Index;
        if (bufferIndex is not null) sources[n - 1] = bufferIndex;
        return sources;
    }

    private GlobalSearchStats BuildGlobalStats(SegmentEntry[] segments, SegmentSearchIndex? bufferIndex, string query)
    {
        var sources = SourcesOf(segments, bufferIndex);
        var n = sources.Length;

        // Every source expands the query on its own terms (typo corrections, prefixes, synonyms differ) and counts the
        // documents of each term it found; a term another source found is looked up later only where it is missing.
        var terms = new HashSet<string>[n];
        var dfs = new Dictionary<string, int>[n];
        void Expand(int i) => ExpandForStats(sources[i], query, out terms[i], out dfs[i]);

        if (n >= 4)
        {
            Parallel.For(0, n, Expand);
        }
        else
        {
            for (var i = 0; i < n; i++) Expand(i);
        }

        return FinishGlobalStats(sources, terms, dfs, query);
    }

    /// <summary>
    /// One source's part of the store statistics: the terms it expands the query to and their document counts.
    /// </summary>
    private static void ExpandForStats(
        SegmentSearchIndex source, string query, out HashSet<string> terms, out Dictionary<string, int> dfs)
    {
        terms = new HashSet<string>(StringComparer.Ordinal);
        source.CollectQueryTerms(query, terms);
        dfs = new Dictionary<string, int>(terms.Count, StringComparer.Ordinal);
        foreach (var t in terms) dfs[t] = source.GetTermDf(t);
    }

    /// <summary>The store statistics from every source's part (<see cref="ExpandForStats"/>).</summary>
    private GlobalSearchStats FinishGlobalStats(
        SegmentSearchIndex[] sources, HashSet<string>[] terms, Dictionary<string, int>[] dfs, string query)
    {
        var n = sources.Length;
        var totalDocs = 0;
        double sumTitle = 0, sumKeys = 0, sumBody = 0;
        foreach (var s in sources)
        {
            var c = s.Count;
            totalDocs += c;
            sumTitle += c * s.AvgLenTitle;
            sumKeys += c * s.AvgLenKeys;
            sumBody += c * s.AvgLenBody;
        }

        var candidateTerms = new HashSet<string>(terms[0], StringComparer.Ordinal);
        var allSame = true;
        for (var i = 1; i < n; i++)
        {
            candidateTerms.UnionWith(terms[i]);
        }

        for (var i = 0; i < n; i++)
        {
            allSame &= terms[i].Count == candidateTerms.Count;
        }

        if (!allSame)
        {
            void Fill(int i)
            {
                foreach (var t in candidateTerms)
                {
                    if (!dfs[i].ContainsKey(t)) dfs[i][t] = sources[i].GetTermDf(t);
                }
            }

            if (n >= 4) Parallel.For(0, n, Fill);
            else for (var i = 0; i < n; i++) Fill(i);
        }

        var denom = Math.Max(1, totalDocs);
        var avgT = Math.Max(1.0, sumTitle / denom);
        var avgK = Math.Max(1.0, sumKeys / denom);
        var avgB = Math.Max(1.0, sumBody / denom);

        var globalDf = new Dictionary<string, int>(candidateTerms.Count, StringComparer.Ordinal);
        foreach (var term in candidateTerms)
        {
            var df = 0;
            for (var i = 0; i < n; i++) df += dfs[i][term];
            globalDf[term] = df;
        }

        var stats = new GlobalSearchStats(totalDocs, avgT, avgK, avgB, globalDf);
        if (n >= 2 && !LocalTypoChoice && _options.Typos)
        {
            PickGlobalTypos(sources, query, stats);
        }

        return stats;
    }

    /// <summary>
    /// A query of one plain word, in a store with at most this many live documents, runs its sources one after the
    /// other on the calling thread: its work (an early-stopping walk of one posting list per segment) is smaller than
    /// the cost of the fan-out (Parallel.For). Every other query keeps the fan-out: measured at 300k, a sequential
    /// multi-term query is 1.3 to 2.4 times slower, even when the terms are rare. Decided from the query text and the
    /// document count only, never from timing, so the result does not depend on which path ran. 0 or less: always
    /// parallel (before S16a).
    /// </summary>
    internal static int SequentialMaxDocs = 400_000;

    /// <summary>True for a query of a single plain word (letters and digits, no operator).</summary>
    private static bool IsSingleWord(ParsedQuery parsed)
    {
        if (parsed.FreeTerms.Count != 1 || parsed.HasOperators)
        {
            return false;
        }

        foreach (var c in parsed.FreeTerms[0])
        {
            if (!char.IsLetterOrDigit(c)) return false;
        }

        return true;
    }

    private static bool RunSequential(int n, int liveCount, ParsedQuery parsed) =>
        n > 1 && liveCount <= SequentialMaxDocs && IsSingleWord(parsed);

    /// <summary>Runs <paramref name="body"/> for 0..n-1: in order on this thread, or in parallel.</summary>
    private static void ForEachSource(int n, bool sequential, Action<int> body)
    {
        if (n <= 1 || sequential)
        {
            for (var i = 0; i < n; i++) body(i);
        }
        else
        {
            Parallel.For(0, n, body);
        }
    }

    /// <summary>Tests: every segment picks its own typo corrections (before S12).</summary>
    internal static bool LocalTypoChoice { get; set; }

    /// <summary>
    /// Tests and benchmarks: CountMatches builds store statistics even when they cannot change the count (before S15a).
    /// </summary>
    internal static bool LegacyCountStats { get; set; }

    /// <summary>
    /// Tests and benchmarks: lexical sources prune against the k-th best of perSegTop, not of the shown count
    /// (before S13).
    /// </summary>
    internal static bool LegacyPerSegTopBound { get; set; }

    /// <summary>
    /// A query word that no source knows is corrected by the best three candidates over all sources, ordered by edit
    /// distance, then global document count, then spelling: what one segment holding every document picks. The picks
    /// (and their document counts) go into the statistics every segment then uses.
    /// </summary>
    private static void PickGlobalTypos(SegmentSearchIndex[] sources, string query, GlobalSearchStats stats)
    {
        var byRaw = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        if (sources.Length >= 4)
            Parallel.For(0, sources.Length, i => sources[i].GatherTypoCandidates(query, stats, byRaw));
        else foreach (var s in sources) s.GatherTypoCandidates(query, stats, byRaw);
        if (byRaw.Count == 0) return;

        var picks = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (raw, cands) in byRaw)
        {
            var ranked = cands
                .Select(c => (Term: c.Key, Dist: c.Value, Df: sources.Sum(s => s.GetTermDf(c.Key))))
                .Where(static c => c.Df > 0)
                .OrderBy(static c => c.Dist)
                .ThenByDescending(static c => c.Df)
                .ThenBy(static c => c.Term, StringComparer.Ordinal)
                .Take(3)
                .ToList();
            picks[raw] = ranked.Select(static c => c.Term).ToArray();
            foreach (var c in ranked) stats.GlobalDf[c.Term] = c.Df;
        }

        stats.TypoPicks = picks;
    }

    private AnalyzedQuery AnalyzeQueryLocked(
        string query,
        SegmentEntry[] segments,
        SegmentSearchIndex? bufferIndex,
        GlobalSearchStats? globalStats)
    {
        var parsed = Query.QueryParser.Parse(query, _options.ParseOperators);
        var rawTerms = TextAnalyzer.Tokens(parsed.PositiveText, _options.Normalize, _options.Analyzer)
            .Select(static t => t.Raw)
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToArray();
        var stems = TextAnalyzer.Tokens(parsed.PositiveText, _options.Normalize, _options.Analyzer)
            .Select(static t => t.Term)
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToArray();

        if (segments.Length == 0 && bufferIndex is null)
        {
            var fallbackWeights = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var s in stems) fallbackWeights[s] = 1.0;
            return new AnalyzedQuery(query, parsed.PositiveText, rawTerms, stems, fallbackWeights, []);
        }

        var parts = new List<AnalyzedQuery>(segments.Length + 1);
        foreach (var seg in segments)
        {
            parts.Add(seg.Index.AnalyzeQueryInternal(query, globalStats));
        }

        if (bufferIndex is not null)
        {
            parts.Add(bufferIndex.AnalyzeQueryInternal(query, globalStats));
        }

        return MergeAnalyses(query, parsed.PositiveText, rawTerms, stems, parts);
    }

    /// <summary>
    /// One analysis from the analyses of every source: the largest weight of each term, the concepts once.
    /// </summary>
    private static AnalyzedQuery MergeAnalyses(
        string query, string positiveText, string[] rawTerms, string[] stems, IReadOnlyList<AnalyzedQuery> parts)
    {
        var mergedWeights = new Dictionary<string, double>(StringComparer.Ordinal);
        var mergedConcepts = new List<string>();
        var conceptSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in parts)
        {
            foreach (var (k, v) in a.WeightedTerms)
            {
                if (v > mergedWeights.GetValueOrDefault(k))
                {
                    mergedWeights[k] = v;
                }
            }

            foreach (var c in a.ConceptAdditions)
            {
                if (conceptSeen.Add(c)) mergedConcepts.Add(c);
            }
        }

        return new AnalyzedQuery(query, positiveText, rawTerms, stems, mergedWeights, mergedConcepts);
    }
}

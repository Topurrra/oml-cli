using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Query;
using OmlSearch.Storage;
using OmlSearch.Text;
namespace OmlSearch.Index;

public sealed partial class SegmentSearchIndex
{
    public AnalyzedQuery AnalyzeQuery(string query)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(query))
        {
            return new AnalyzedQuery(query ?? "", "", [], [], new Dictionary<string, double>(), []);
        }

        try
        {
            return AnalyzeQueryInternal(query, globalStats: null);
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    internal AnalyzedQuery AnalyzeQueryInternal(string query, GlobalSearchStats? globalStats)
    {
        var span = _buffer.Span;
        var parsed = QueryMemo.Parse(query, _options.ParseOperators);
        var (own, weights, _, conceptAdditions) = ExpandQuery(span, parsed, globalStats);
        var rawTerms = QueryMemo.Tokens(parsed.PositiveText, _options.Normalize, Mode)
            .Select(static t => t.Raw)
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToArray();
        return new AnalyzedQuery(
            query,
            parsed.PositiveText,
            rawTerms,
            own.Select(static o => o.Term).ToArray(),
            weights,
            conceptAdditions);
    }

    public SearchResult Search(string query, int top = 10, Func<SearchDocument, bool>? filter = null)
    {
        query = Query.QueryGuard.Cap(query, _options.MaxQueryLength, out var capWarning)!;
        try
        {
            return Query.QueryGuard.WithWarning(
                SearchWithGlobalStatsCore(query, top, SegmentCorruption.Guard(filter), globalStats: null, out _),
                capWarning);
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    /// <summary>
    /// Search with the id filter of <paramref name="scope"/> (applied before scoring). See <see cref="SearchScope"/>.
    /// </summary>
    public SearchResult Search(string query, SearchScope scope, int top = 10, Func<SearchDocument, bool>? filter = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        query = Query.QueryGuard.Cap(query, _options.MaxQueryLength, out var capWarning)!;
        var guarded = SegmentCorruption.Guard(filter);
        try
        {
            var result = SearchWithGlobalStatsCore(query, top, guarded, globalStats: null, out _, scope);
            return Query.QueryGuard.WithWarning(result, capWarning);
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    private bool? _dedupeFree;

    /// <summary>
    /// True when no document has a Parent and no two documents share an Open text, so the Parent/Open de-duplication of
    /// a result
    /// list can never drop a hit and ordering the matches first gives the same list. Computed once from the stored
    /// documents.
    /// </summary>
    private bool DedupeFree()
    {
        if (_dedupeFree is { } known)
        {
            return known;
        }

        var span = _buffer.Span;
        var opens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var free = true;
        for (var d = 0; d < _header.DocCount && free; d++)
        {
            var open = ParallelSegmentBuilder.ReadOpenAndParent(DocBlobSpan(span, d), out var hasParent);
            if (hasParent || (open.Length > 0 && !opens.Add(open)))
            {
                free = false;
            }
        }

        _dedupeFree = free;
        return free;
    }

    internal SearchResult SearchWithGlobalStatsRaw(
        string query,
        int top,
        Func<SearchDocument, bool>? filter,
        GlobalSearchStats? globalStats,
        out List<(SearchHit Hit, double RawScore)> rawScoredHits,
        SearchScope? scope = null,
        Func<string, bool>? idFilter = null) =>
        SearchWithGlobalStatsCore(query, top, filter, globalStats, out rawScoredHits, scope, idFilter);

    private static List<string>? WarningsOf(ParsedQuery parsed) =>
        parsed.Warnings is { Count: > 0 } w ? w : null;

    private SearchResult SearchWithGlobalStatsCore(
        string query,
        int top,
        Func<SearchDocument, bool>? filter,
        GlobalSearchStats? globalStats,
        out List<(SearchHit Hit, double RawScore)> rawScoredHits,
        SearchScope? scope = null,
        Func<string, bool>? idFilter = null,
        bool forceExhaustive = false)
    {
        var idFilterArg = idFilter;
        var gate = MakeIdGate(idFilter, -1, scope);
        idFilter = CombineIdFilters(idFilter, scope?.IdFilter);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var sw = Stopwatch.StartNew();
        top = Math.Max(1, top);
        rawScoredHits = [];

        if (_header.DocCount == 0 || string.IsNullOrWhiteSpace(query))
        {
            sw.Stop();
            var emptyAnalyzed = string.IsNullOrWhiteSpace(query)
                ? new AnalyzedQuery(query ?? "", "", [], [], new Dictionary<string, double>(), [])
                : AnalyzeQueryInternal(query, globalStats);
            return new SearchResult(
                query ?? "", [], true, _header.DocCount, Math.Round(sw.Elapsed.TotalMilliseconds, 3), emptyAnalyzed);
        }

        var span = _buffer.Span;
        var parsed = QueryMemo.Parse(query, _options.ParseOperators);

        if (_options.Substring)
        {
            if (idFilter is { } idf0)
            {
                var docFilter = filter;
                filter = doc => idf0(doc.Id) && (docFilter is null || docFilter(doc));
            }

            var subRes = SearchSubstring(span, parsed, query, top, filter, sw);
            rawScoredHits = subRes.Hits.Select(static h => (h, h.Score)).ToList();
            return subRes;
        }

        var partial = CollectPartial(
            span, parsed, query, top, filter, globalStats, scope, gate, forceExhaustive,
            PartialMode.Local, null);
        return FinishLocal(
            partial, span, parsed, query, top, filter, globalStats, scope, idFilterArg, sw, out rawScoredHits);
    }

    private SearchResult SearchSubstring(
        ReadOnlySpan<byte> span,
        ParsedQuery parsed,
        string rawQuery,
        int top,
        Func<SearchDocument, bool>? filter,
        Stopwatch sw)
    {
        var parts = rawQuery.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var scored = new List<(SearchDocument Doc, double Score)>();

        for (var d = 0; d < _header.DocCount; d++)
        {
            var doc = DecodeDoc(span, d);
            if (filter is not null && !filter(doc)) continue;

            var hay = (doc.Title + "\n" + doc.Keys + "\n" + doc.Body + "\n" + string.Join(" ", doc.Names))
                .ToLowerInvariant();
            var n = parts.Count(w => hay.Contains(w, StringComparison.Ordinal));
            if (n > 0)
            {
                scored.Add((doc, n));
            }
        }

        var ordered = scored
            .OrderByDescending(static x => x.Score)
            .ThenBy(static x => x.Doc.Id, StringComparer.Ordinal)
            .ToList();

        var shown = new List<(SearchDocument Doc, double Score)>(top);
        foreach (var x in ordered)
        {
            if (shown.Any(s => string.Equals(s.Doc.Parent, x.Doc.Id, StringComparison.Ordinal) ||
                               (x.Doc.Open.Length > 0
                                && string.Equals(s.Doc.Open, x.Doc.Open, StringComparison.OrdinalIgnoreCase))))
            {
                continue;
            }

            shown.Add(x);
            if (shown.Count == top) break;
        }

        var hits = shown.Select(s =>
        {
            var text = s.Doc.Shown.Length > 0 ? s.Doc.Shown : s.Doc.Body.Length > 0 ? s.Doc.Body : s.Doc.Keys;
            var snippet = PassageSnippet.Extract(text, [], _options.Normalize, int.MaxValue, Mode);
            return new SearchHit(s.Doc, Math.Round(s.Score, 2), snippet, []);
        }).ToList();

        sw.Stop();
        var subRawTerms = TextAnalyzer.Tokens(parsed.PositiveText, _options.Normalize, Mode)
            .Select(static t => t.Raw)
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToArray();
        var subStems = TextAnalyzer.Tokens(parsed.PositiveText, _options.Normalize, Mode)
            .Select(static t => t.Term)
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToArray();
        var subAnalyzed = new AnalyzedQuery(
            rawQuery, parsed.PositiveText, subRawTerms, subStems, new Dictionary<string, double>(), []);
        return new SearchResult(
            rawQuery, hits, hits.Count == 0, _header.DocCount, Math.Round(sw.Elapsed.TotalMilliseconds, 3), subAnalyzed,
            WarningsOf(parsed));
    }

    public bool IsWeak(IReadOnlyList<SearchHit> hits, string query)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (hits.Count == 0) return true;
        if (hits[0].Score >= _options.WeakScore) return false;
        return Coverage(hits[0].Document, query) < _options.WeakCoverage;
    }

    private bool IsWeakInternal(List<SearchHit> hits, List<(string Term, string[] Matches)> own)
    {
        if (hits.Count == 0) return true;
        if (hits[0].Score >= _options.WeakScore) return false;
        return CoverageWithOwn(hits[0].Document, own) < _options.WeakCoverage;
    }

    public double Coverage(SearchDocument doc, string query)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            var parsed = QueryMemo.Parse(query, _options.ParseOperators);
            var (own, _, _, _) = ExpandQuery(_buffer.Span, parsed, globalStats: null);
            return CoverageWithOwn(doc, own);
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    private double CoverageWithOwn(SearchDocument doc, List<(string Term, string[] Matches)> own)
    {
        if (own.Count == 0) return 0;

        var fields = _options.Fields
            ? new[] { doc.Title, doc.IndexedKeys, doc.Body }
            : new[] { doc.Title + "\n" + doc.IndexedKeys + "\n" + doc.Body };

        // Every term a query word may match; reading stops once the document was seen to hold all of them.
        var missing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var o in own)
        {
            foreach (var m in o.Matches) missing.Add(m);
        }

        foreach (var f in fields)
        {
            if (TextAnalyzer.RemoveTerms(f, _options.Normalize, Mode, missing))
            {
                break;
            }
        }

        return own.Count(o => o.Matches.Any(m => !missing.Contains(m))) / (double)own.Count;
    }

    private static int[] MatchedFieldsForDoc(
        SearchDocument doc, HashSet<string> queryTerms, bool useFields, bool normalize, AnalyzerMode mode)
    {
        if (queryTerms.Count == 0) return [];
        var fields = useFields
            ? new[] { doc.Title, doc.IndexedKeys, doc.Body }
            : new[] { doc.Title + "\n" + doc.IndexedKeys + "\n" + doc.Body, "", "" };

        var list = new List<int>(3);
        for (var f = 0; f < 3; f++)
        {
            if (string.IsNullOrEmpty(fields[f])) continue;
            foreach (var (_, t) in TextAnalyzer.Tokens(fields[f], normalize, mode))
            {
                if (queryTerms.Contains(t))
                {
                    list.Add(f);
                    break;
                }
            }
        }

        return list.ToArray();
    }
}

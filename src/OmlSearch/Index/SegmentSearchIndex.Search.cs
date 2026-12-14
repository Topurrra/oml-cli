using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Query;
using OmlSearch.Semantic;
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
    /// Search with metadata filters (applied before scoring) and facets (counts per value over the full lexical match
    /// set, after all filters). See <see cref="SearchScope"/>.
    /// </summary>
    public SearchResult Search(string query, SearchScope scope, int top = 10, Func<SearchDocument, bool>? filter = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ScopedSearch.Validate(scope);
        query = Query.QueryGuard.Cap(query, _options.MaxQueryLength, out var capWarning)!;
        var guarded = SegmentCorruption.Guard(filter);
        try
        {
            var result = ScopedSearch.Run(scope, top, Count, (s, n) =>
            {
                var sink = s.Facets.Count > 0 ? new FacetAccumulator(s.Facets) : null;
                var r = SearchWithGlobalStatsCore(query, n, guarded, globalStats: null, out _, s, sink);
                return sink is null ? r : r with { Facets = sink.ToResults(s.MaxFacetValues) };
            }, (s, t) =>
            {
                var sink = s.Facets.Count > 0 ? new FacetAccumulator(s.Facets) : null;
                var r = TrySearchByColumns(query, s, t, guarded, sink);
                return r is null || sink is null ? r : r with { Facets = sink.ToResults(s.MaxFacetValues) };
            });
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

    internal SearchResult SearchWithGlobalStats(
        string query, int top, Func<SearchDocument, bool>? filter, GlobalSearchStats? globalStats) =>
        SearchWithGlobalStatsCore(query, top, filter, globalStats, out _);

    internal SearchResult SearchWithGlobalStatsRaw(
        string query,
        int top,
        Func<SearchDocument, bool>? filter,
        GlobalSearchStats? globalStats,
        out List<(SearchHit Hit, double RawScore)> rawScoredHits,
        SearchScope? scope = null,
        FacetAccumulator? facetSink = null,
        Func<string, bool>? idFilter = null) =>
        SearchWithGlobalStatsCore(query, top, filter, globalStats, out rawScoredHits, scope, facetSink, idFilter);

    private ParsedQuery ApplyScope(ParsedQuery parsed, SearchScope? scope)
    {
        if (scope is null || (scope.Filters.Count == 0 && scope.Where is null))
        {
            return parsed;
        }

        // Filters the column index answers become a document bit set (see MakeIdGate); the rest are tested per
        // document.
        var plan = PlanMeta(scope);
        IReadOnlyList<MetadataFilter> filters = plan?.LeftoverFilters ?? scope.Filters;
        var where = plan is { WhereHandled: true } ? null : scope.Where;
        if (filters.Count == 0 && where is null)
        {
            return parsed;
        }

        var all = new List<FieldFilter>(parsed.Filters);
        foreach (var f in filters)
        {
            all.Add(new FieldFilter(f.Field, f.Value, f.Negated, f.Op, f.Upper, Meta: true));
        }

        if (where is not null)
        {
            all.Add(new FieldFilter("", "", false, Expr: where));
        }

        return parsed with { Filters = all };
    }

    private static List<string>? WarningsOf(ParsedQuery parsed) =>
        parsed.Warnings is { Count: > 0 } w ? w : null;

    private SearchResult SearchWithGlobalStatsCore(
        string query,
        int top,
        Func<SearchDocument, bool>? filter,
        GlobalSearchStats? globalStats,
        out List<(SearchHit Hit, double RawScore)> rawScoredHits,
        SearchScope? scope = null,
        FacetAccumulator? facetSink = null,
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
        var parsed = ApplyScope(QueryMemo.Parse(query, _options.ParseOperators), scope);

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
            span, parsed, query, top, filter, globalStats, scope, facetSink, gate, forceExhaustive,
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
            null, WarningsOf(parsed));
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

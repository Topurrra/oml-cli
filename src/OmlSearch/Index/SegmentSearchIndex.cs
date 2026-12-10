using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;

namespace OmlSearch.Index;

internal sealed class GlobalSearchStats(
    int totalDocs,
    double avgLenTitle,
    double avgLenKeys,
    double avgLenBody,
    Dictionary<string, int> globalDf)
{
    public int TotalDocs { get; } = totalDocs;
    public double AvgLenTitle { get; } = avgLenTitle;
    public double AvgLenKeys { get; } = avgLenKeys;
    public double AvgLenBody { get; } = avgLenBody;
    public Dictionary<string, int> GlobalDf { get; } = globalDf;

    /// <summary>
    /// Typo corrections chosen over all sources together (as one segment holding every document would choose them),
    /// by raw query token. Null when the query has no token to correct, or for a single segment.
    /// </summary>
    public Dictionary<string, string[]>? TypoPicks { get; set; }
}

/// <summary>
/// Phase 1 zero-copy memory-mapped search engine using OML2 binary segments,
/// delta-varint postings, Block-Max WAND early termination, positional phrases, and SymSpell fuzzy lookup.
/// </summary>
public sealed class SegmentSearchIndex : ISearchEngine
{
    private readonly MmapBuffer _buffer;
    private readonly SegmentHeader _header;
    private SearchOptions _options;
    private CompiledDomainPack _domain;
    private bool _disposed;

    private SegmentSearchIndex(MmapBuffer buffer, SegmentHeader header, SearchOptions options)
    {
        _buffer = buffer;
        _header = header;
        _options = options;
        _domain = new CompiledDomainPack(options.DomainPack);
    }

    public static SegmentSearchIndex Build(
        IReadOnlyList<SearchDocument> docs,
        SearchOptions? options = null,
        int? maxDegreeOfParallelism = null)
    {
        options ??= new SearchOptions();
        var bytes = ParallelSegmentBuilder.BuildBytes(docs, options, null, maxDegreeOfParallelism);
        return FromBytes(bytes, options);
    }

    public static SegmentSearchIndex FromBytes(
        byte[] bytes,
        SearchOptions? options = null,
        string? expectedSignatureKey = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var buf = MmapBuffer.FromBytes(bytes);
        return OpenBuffer(buf, options, expectedSignatureKey);
    }

    public static SegmentSearchIndex OpenFile(
        string path,
        SearchOptions? options = null,
        string? expectedSignatureKey = null)
    {
        var buf = MmapBuffer.OpenFile(path);
        var index = OpenBuffer(buf, options, expectedSignatureKey);
        index._path = Path.GetFullPath(path);
        return index;
    }

    /// <summary>Set when opened from a file; locates the optional SymSpell cache file.</summary>
    private string? _path;

    /// <summary>
    /// True when typo candidates can be found: the index stores its SymSpell table, or <see cref="SearchOptions.LazySymSpell"/>
    /// builds it on first use. False for an index written without the table and opened without lazy building
    /// (corrections are then off; everything else is unchanged).
    /// </summary>
    public bool TypoToleranceAvailable => !_header.NoSymTable || _options.LazySymSpell;

    private static SegmentSearchIndex OpenBuffer(
        MmapBuffer buf,
        SearchOptions? options,
        string? expectedSignatureKey)
    {
        try
        {
            var header = SegmentHeader.ReadAndValidate(buf.Span, buf.Length);
            if (expectedSignatureKey is not null)
            {
                var sigSlice = header.Section(SegmentSection.Signature);
                var sigBytes = buf.Slice(sigSlice.Offset, (int)sigSlice.Length);
                var sig = sigBytes.Length == 0 ? "" : Encoding.UTF8.GetString(sigBytes);
                if (!string.Equals(sig, expectedSignatureKey, StringComparison.Ordinal))
                {
                    buf.Dispose();
                    throw new InvalidDataException("Segment signature mismatch.");
                }
            }

            return new SegmentSearchIndex(buf, header, options ?? new SearchOptions());
        }
        catch
        {
            buf.Dispose();
            throw;
        }
    }

    /// <summary>How this segment's terms were analyzed (from the header); queries and snippets must match it.</summary>
    private AnalyzerMode Mode => _header.AnalyzerMode;

    public int Count => _header.DocCount;
    public SearchOptions Options => _options;
    internal double AvgLenTitle => _header.AvgLenTitle;
    internal double AvgLenKeys => _header.AvgLenKeys;
    internal double AvgLenBody => _header.AvgLenBody;

    /// <summary>
    /// Benchmarks: decodes every posting block of every term with at least <paramref name="minDf"/> documents once
    /// (doc ids; with <paramref name="withTf"/> the frequencies too; positions never). Returns blocks decoded and a
    /// checksum of the last ids, so the work cannot be dropped.
    /// </summary>
    internal (long Blocks, long Checksum) DecodeAllBlocksForBench(int minDf, bool withTf)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var span = _buffer.Span;
        long blocks = 0, sum = 0;
        for (var tid = 0; tid < _header.TermCount; tid++)
        {
            var meta = ReadTermMeta(span, tid);
            if (meta.Df < minDf) continue;
            using var c = new TermCursor(span, _header, tid, 1.0, 1.0, meta);
            var (b, s) = c.DecodeEveryBlock(withTf);
            blocks += b;
            sum += s;
        }

        return (blocks, sum);
    }

    internal int GetTermDf(string term)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var span = _buffer.Span;
        var tid = LookupTermId(span, term);
        return tid >= 0 ? ReadTermMeta(span, tid).Df : 0;
    }

    /// <summary>
    /// For every token of the query that no source of the store has (global document count 0) and that may be typo
    /// corrected, adds this segment's candidate corrections to <paramref name="dest"/> (raw token to term to edit
    /// distance). The store picks the best three over all segments, so a split store corrects as one segment would.
    /// </summary>
    internal void GatherTypoCandidates(string query, GlobalSearchStats stats, Dictionary<string, Dictionary<string, int>> dest)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_options.Typos || string.IsNullOrWhiteSpace(query)) return;
        var span = _buffer.Span;
        var parsed = QueryMemo.Parse(query, _options.ParseOperators);
        foreach (var (raw, term) in QueryMemo.Tokens(parsed.PositiveText, _options.Normalize, Mode).DistinctBy(static t => t.Term).Take(64))
        {
            if (stats.GlobalDf.GetValueOrDefault(term) > 0 || raw.Length < 4 || raw.Length > 24 || !raw.All(char.IsLetter) || _domain.SynonymsOf(term).Length != 0)
            {
                continue;
            }

            var all = new Dictionary<string, int>(StringComparer.Ordinal);
            _ = SymSpellCorrections(span, raw, all).ToList();
            if (all.Count == 0) continue;
            lock (dest)
            {
                if (!dest.TryGetValue(raw, out var merged)) dest[raw] = merged = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var (t, d) in all) merged[t] = d;
            }
        }
    }

    internal void CollectQueryTerms(string query, HashSet<string> dest)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(query)) return;
        var span = _buffer.Span;
        var parsed = QueryMemo.Parse(query, _options.ParseOperators);
        var (own, weights, _, conceptAdditions) = ExpandQuery(span, parsed, globalStats: null);
        foreach (var (term, matches) in own)
        {
            dest.Add(term);
            foreach (var m in matches) dest.Add(m);
            if (_options.Synonyms)
            {
                foreach (var s in _domain.SynonymsOf(term)) dest.Add(s);
            }
        }

        foreach (var w in weights.Keys)
        {
            dest.Add(w);
            if (_options.Synonyms)
            {
                foreach (var s in _domain.SynonymsOf(w)) dest.Add(s);
            }
        }

        foreach (var c in conceptAdditions) dest.Add(c);
    }

    public AnalyzedQuery AnalyzeQuery(string query)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(query))
        {
            return new AnalyzedQuery(query ?? "", "", [], [], new Dictionary<string, double>(), []);
        }

        return AnalyzeQueryInternal(query, globalStats: null);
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

    public SegmentSearchIndex WithQueryOptions(SearchOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _domain = new CompiledDomainPack(_options.DomainPack);
        return this;
    }

    /// <summary>Tests: score every matching document on the filtered / required / multi-source paths (no top-list pruning).</summary>
    internal bool ForceExhaustiveScan { get; set; }

    private static long s_exactScanFallbacks;

    /// <summary>Benchmarks: how many pruned scans had to be redone exhaustively (process-wide).</summary>
    internal static long ExactScanFallbacks => Interlocked.Read(ref s_exactScanFallbacks);

    public SearchResult Search(string query, int top = 10, Func<SearchDocument, bool>? filter = null) =>
        SearchWithGlobalStatsCore(query, top, filter, globalStats: null, out _);

    /// <summary>
    /// Search with metadata filters (applied before scoring) and facets (counts per value over the full lexical match
    /// set, after all filters). See <see cref="SearchScope"/>.
    /// </summary>
    public SearchResult Search(string query, SearchScope scope, int top = 10, Func<SearchDocument, bool>? filter = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var sink = scope.Facets.Count > 0 ? new FacetAccumulator(scope.Facets) : null;
        var result = SearchWithGlobalStatsCore(query, top, filter, globalStats: null, out _, scope, sink);
        return sink is null ? result : result with { Facets = sink.ToResults(scope.MaxFacetValues) };
    }

    /// <summary>
    /// Number of documents the query matches, without scoring or ranking: every document that holds at least one
    /// expanded query term (or is an exact-name match) and passes required words, phrases, exclusions and filters.
    /// The same set facets count (<see cref="Search(string, SearchScope, int, Func{SearchDocument, bool}?)"/>), at a
    /// fraction of the cost. In substring (grep) mode it is the number of hits of an unbounded search.
    /// </summary>
    public int CountMatches(string query, SearchScope? scope = null, Func<SearchDocument, bool>? filter = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return CountMatchesCore(query, scope, filter, null, null);
    }

    /// <summary>
    /// True when <see cref="CountMatchesCore"/> must return 0 for this query whatever the filters and statistics: no
    /// query word is left after analysis (stop words only, or only excluded words), no prefix, no phrase or required
    /// word, and no exact-name match is possible. Read from the query text and the header only (S17: a store answers
    /// such a count without its fan-out).
    /// </summary>
    internal bool CountCannotMatch(string query)
    {
        if (_header.DocCount == 0 || string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        if (_options.Substring || (_options.ConceptWeight > 0 && _domain.Concepts.Count > 0))
        {
            return false;
        }

        var parsed = QueryMemo.Parse(query, _options.ParseOperators);
        if (parsed.PrefixTerms.Count > 0 || parsed.PositivePhrases.Count > 0)
        {
            return false;
        }

        if (_options.Exact && _header.ExactKeyCount > 0 && !string.IsNullOrWhiteSpace(parsed.PositiveText))
        {
            return false;
        }

        foreach (var _ in QueryMemo.Tokens(parsed.PositiveText, _options.Normalize, Mode))
        {
            return false;
        }

        return true;
    }

    internal int CountMatchesCore(string query, SearchScope? scope, Func<SearchDocument, bool>? filter, Func<string, bool>? idFilter, GlobalSearchStats? globalStats)
    {
        if (_header.DocCount == 0 || string.IsNullOrWhiteSpace(query))
        {
            return 0;
        }

        var gate = MakeIdGate(idFilter, -1, scope);
        idFilter = CombineIdFilters(idFilter, scope?.IdFilter);
        var span = _buffer.Span;
        var parsed = ApplyScope(QueryMemo.Parse(query, _options.ParseOperators), scope);
        if (_options.Substring)
        {
            var sub = SearchWithGlobalStatsCore(query, _header.DocCount, filter, globalStats, out _, scope, null, idFilter);
            return sub.Hits.Count;
        }

        var (_, weights, _, _) = ExpandQuery(span, parsed, globalStats);
        var exactMap = _options.Exact ? CollectExactMatches(span, parsed.PositiveText) : null;
        using var excludedDocs = ComputeExcludedDocs(span, parsed);
        return VisitMatches(span, parsed, weights, exactMap, excludedDocs, filter, gate, null);
    }

    /// <summary>
    /// Walks the full lexical match set in document order (union of the weighted terms plus exact-name matches, or the
    /// conjunction of required terms when there are any; then exclusions, phrases and filters) and returns its size,
    /// adding each document's facet values to <paramref name="sink"/> when given.
    /// </summary>
    private int VisitMatches(
        ReadOnlySpan<byte> span,
        ParsedQuery parsed,
        Dictionary<string, double> weights,
        Dictionary<int, (int Tier, double Boost)>? exactMap,
        DocExclusion? excludedDocs,
        Func<SearchDocument, bool>? filter,
        IdGate? idFilter,
        FacetAccumulator? sink)
    {
        byte[][]? keyBytes = null;
        if (sink is not null)
        {
            keyBytes = new byte[sink.Fields.Length][];
            for (var i = 0; i < keyBytes.Length; i++) keyBytes[i] = Encoding.UTF8.GetBytes(sink.Fields[i]);
        }

        var filters = parsed.Filters.Count > 0 ? parsed.Filters : null;
        var hasFilters = filters is not null || filter is not null || idFilter is not null;

        var cursorList = new List<TermCursor>(weights.Count);
        foreach (var term in weights.Keys)
        {
            var tid = LookupTermId(span, term);
            if (tid < 0) continue;
            var meta = ReadTermMeta(span, tid);
            if (meta.Df <= 0 || meta.BlockCount <= 0) continue;
            cursorList.Add(new TermCursor(span, _header, tid, 1.0, 1.0, meta));
        }

        var cursors = cursorList.ToArray();
        var exact = exactMap is { Count: > 0 } ? exactMap.Keys.Order().ToArray() : [];
        using var required = parsed.PositivePhrases.Count > 0 ? RequiredMatcher.Create(this, span, parsed.PositivePhrases, cursors) : null;
        var count = 0;
        try
        {
            if (required is { Impossible: true })
            {
                return 0;
            }

            // Counts from document counts alone where the match set is one or two posting lists (no facets, filters,
            // exact-name matches or phrases): no document walk. The same number as the walk below.
            if (sink is null && !hasFilters && exact.Length == 0 && !LegacyCountWalk)
            {
                var noExclusion = excludedDocs is null || excludedDocs.Count == 0;
                var single = noExclusion ? null : excludedDocs!.SingleUnmovedTerm;
                if (required is { Cursors.Length: 1, HasPhrases: false } && Array.IndexOf(cursors, required.Cursors[0]) >= 0 && (noExclusion || single is not null))
                {
                    // Every match holds the one required term, which is also in the union: its documents, less the excluded ones.
                    var r = required.Cursors[0];
                    return r.Df - (single is null ? 0 : CountCommon(r, single));
                }

                if (required is not { Cursors.Length: > 0 } && noExclusion && cursors.Length <= 2)
                {
                    return cursors.Length switch
                    {
                        0 => 0,
                        1 => cursors[0].Df,
                        _ => cursors[0].Df + cursors[1].Df - CountCommon(cursors[0], cursors[1]),
                    };
                }
            }

            bool Passes(ReadOnlySpan<byte> s, int d) =>
                (excludedDocs is null || !excludedDocs.Contains(d)) &&
                (!hasFilters || PassesFilters(s, d, filters, filter, idFilter));

            if (required is { Cursors.Length: > 0 })
            {
                for (var d = required.Next(0); d != int.MaxValue; d = required.Next(d + 1))
                {
                    var inUnion = Array.BinarySearch(exact, d) >= 0;
                    for (var i = 0; !inUnion && i < cursors.Length; i++)
                    {
                        cursors[i].AdvanceTo(d);
                        inUnion = cursors[i].CurrentDocId == d;
                    }

                    if (inUnion && required.PhrasesMatch() && Passes(span, d))
                    {
                        count++;
                        if (sink is not null) AddFacets(span, d, sink, keyBytes!);
                    }
                }

                return count;
            }

            var ep = 0;
            while (true)
            {
                var d = ep < exact.Length ? exact[ep] : int.MaxValue;
                foreach (var c in cursors)
                {
                    if (c.CurrentDocId < d) d = c.CurrentDocId;
                }

                if (d == int.MaxValue) break;
                if (Passes(span, d))
                {
                    count++;
                    if (sink is not null) AddFacets(span, d, sink, keyBytes!);
                }

                if (ep < exact.Length && exact[ep] == d) ep++;
                foreach (var c in cursors)
                {
                    if (c.CurrentDocId == d) c.MoveNext();
                }
            }

            return count;
        }
        finally
        {
            foreach (var c in cursors) c.Dispose();
        }
    }

    /// <summary>Tests and benchmarks: CountMatches walks every matching document (before S15a).</summary>
    internal static bool LegacyCountWalk { get; set; }

    /// <summary>Tests and benchmarks: candidate lists and the scan's heap start at their full size (before S17).</summary>
    internal static bool LegacyCapacity { get; set; }

    /// <summary>Tests and benchmarks: AdvanceTo reads the block header and steps through the block one id at a time (before S17).</summary>
    internal static bool LegacyAdvance { get; set; }

    /// <summary>Tests and benchmarks: passed position lists are skipped 16 bytes at a time with a per-position loop (before S17).</summary>
    internal static bool LegacySkipPositions { get; set; }

    /// <summary>Tests and benchmarks: v6 position tables are checked but not used; positions are walked as in v5.</summary>
    internal static bool LegacyPositionTable { get; set; }

    /// <summary>Documents in both posting lists (both cursors at their start; the rarer one drives, the other skips).</summary>
    private static int CountCommon(TermCursor a, TermCursor b)
    {
        if (a.Df > b.Df)
        {
            (a, b) = (b, a);
        }

        var n = 0;
        var d = a.CurrentDocId;
        while (d != int.MaxValue)
        {
            b.AdvanceTo(d);
            var e = b.CurrentDocId;
            if (e == int.MaxValue)
            {
                break;
            }

            if (e == d)
            {
                n++;
                a.MoveNext();
            }
            else
            {
                a.AdvanceTo(e);
            }

            d = a.CurrentDocId;
        }

        return n;
    }

    internal SearchResult SearchWithGlobalStats(string query, int top, Func<SearchDocument, bool>? filter, GlobalSearchStats? globalStats) =>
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

    private static ParsedQuery ApplyScope(ParsedQuery parsed, SearchScope? scope)
    {
        if (scope is null || scope.Filters.Count == 0)
        {
            return parsed;
        }

        var all = new List<FieldFilter>(parsed.Filters);
        foreach (var f in scope.Filters)
        {
            all.Add(new FieldFilter(f.Field, f.Value, f.Negated, f.Op, f.Upper, Meta: true));
        }

        return parsed with { Filters = all };
    }

    private static IReadOnlyList<string>? WarningsOf(ParsedQuery parsed) =>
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
            return new SearchResult(query ?? "", [], true, _header.DocCount, Math.Round(sw.Elapsed.TotalMilliseconds, 3), emptyAnalyzed);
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

        var partial = CollectPartial(span, parsed, query, top, filter, globalStats, scope, facetSink, gate, forceExhaustive, PartialMode.Local, null);
        return FinishLocal(partial, span, parsed, query, top, filter, globalStats, scope, idFilterArg, sw, out rawScoredHits);
    }

    /// <summary>
    /// Runs a query up to the lexical candidates (and, for hybrid, the semantic hits) without materialising hits, so a
    /// store can merge the candidates of several sources and fuse them once. Does what the first half of the search does.
    /// </summary>
    internal SourcePartial CollectPartialCore(
        string query,
        int top,
        Func<SearchDocument, bool>? filter,
        GlobalSearchStats? globalStats,
        SearchScope? scope,
        FacetAccumulator? facetSink,
        Func<string, bool>? idFilter,
        bool forceExhaustive,
        PartialMode mode,
        SharedTopK? shared,
        long maskVersion = -1,
        int shownTop = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        top = Math.Max(1, top);
        var parsed = ApplyScope(QueryMemo.Parse(query, _options.ParseOperators), scope);
        return CollectPartial(_buffer.Span, parsed, query, top, filter, globalStats, scope, facetSink, MakeIdGate(idFilter, maskVersion, scope), forceExhaustive, mode, shared, shownTop);
    }

    private SourcePartial CollectPartial(
        ReadOnlySpan<byte> span,
        ParsedQuery parsed,
        string query,
        int top,
        Func<SearchDocument, bool>? filter,
        GlobalSearchStats? globalStats,
        SearchScope? scope,
        FacetAccumulator? facetSink,
        IdGate? idFilter,
        bool forceExhaustive,
        PartialMode mode,
        SharedTopK? shared,
        int shownTop = 0)
    {
        var globalHybrid = mode == PartialMode.GlobalHybrid;
        // How many documents the caller shows from this source's list at most (the store: its own top, not the wider
        // list it reads when duplicates leave too few); 0 means top. Only the pruning bound reads it.
        var shownCap = shownTop > 0 ? Math.Min(shownTop, top) : top;
        if (_header.DocCount == 0 || string.IsNullOrWhiteSpace(query))
        {
            return new SourcePartial(this)
            {
                Analyzed = new AnalyzedQuery(query ?? "", "", [], [], new Dictionary<string, double>(), []),
                Weights = new Dictionary<string, double>(StringComparer.Ordinal),
                Candidates = [],
                Warnings = WarningsOf(parsed),
            };
        }

        var tPhase = QueryProfiler.Start();
        var (own, weights, positivePrimaryTerms, conceptAdditions) = ExpandQuery(span, parsed, globalStats);
        var rawTerms = QueryMemo.Tokens(parsed.PositiveText, _options.Normalize, Mode)
            .Select(static t => t.Raw)
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToArray();
        var analyzed = new AnalyzedQuery(
            query,
            parsed.PositiveText,
            rawTerms,
            own.Select(static o => o.Term).ToArray(),
            weights,
            conceptAdditions);

        using var excludedDocs = ComputeExcludedDocs(span, parsed);
        var phraseReqTerms = CollectRequiredPhraseTerms(span, parsed);
        var hasFilters = parsed.Filters.Count > 0 || filter is not null || idFilter is not null;
        var hasPosPhrases = parsed.PositivePhrases.Count > 0;

        QueryProfiler.Stop(QueryProfiler.Expand, tPhase);
        tPhase = QueryProfiler.Start();

        // Collect exact-match docs upfront
        var exactMap = _options.Exact
            ? CollectExactMatches(span, parsed.PositiveText)
            : null;
        QueryProfiler.Stop(QueryProfiler.Exact, tPhase);

        if (facetSink is not null)
        {
            CollectFacets(span, parsed, weights, exactMap, excludedDocs, filter, idFilter, facetSink);
        }

        tPhase = QueryProfiler.Start();

        var avgT = globalStats?.AvgLenTitle ?? _header.AvgLenTitle;
        var avgK = globalStats?.AvgLenKeys ?? _header.AvgLenKeys;
        var avgB = globalStats?.AvgLenBody ?? _header.AvgLenBody;
        var docN = globalStats?.TotalDocs ?? _header.DocCount;

        // A large segment starts its semantic scan now, beside the lexical scan: it reads no filter (the filters run on
        // this thread once both are done), so the hits are the same.
        var semEarlyLimit = Math.Max(top * 6, 48);
        var semEarly = StartEarlySemantic(span, parsed, semEarlyLimit, excludedDocs is not null || hasPosPhrases || hasFilters);

        // Gather active cursors for all weighted terms + required phrase terms
        var cursorList = new List<TermCursor>(weights.Count);
        var idfByTerm = new Dictionary<int, double>(weights.Count);

        foreach (var (term, wq) in weights)
        {
            var tid = LookupTermId(span, term);
            if (tid < 0) continue;
            var meta = ReadTermMeta(span, tid);
            if (meta.Df <= 0 || meta.BlockCount <= 0) continue;

            var df = globalStats is not null ? globalStats.GlobalDf.GetValueOrDefault(term, meta.Df) : meta.Df;
            var idf = Math.Log(1.0 + Math.Max(0.0, docN - df + 0.5) / (df + 0.5));
            idfByTerm[tid] = idf;
            var cursor = new TermCursor(span, _header, tid, wq, idf, meta) { Order = cursorList.Count };
            if (globalStats is not null)
            {
                // Stored maxima use this segment's idf and average lengths; scale them into bounds for the global ones.
                var localIdf = Math.Log(1.0 + (_header.DocCount - meta.Df + 0.5) / (meta.Df + 0.5));
                cursor.BoundScale = localIdf > 0 ? idf / localIdf * GlobalLengthFactor(globalStats) : double.PositiveInfinity;
            }

            cursorList.Add(cursor);
        }

        var cursors = cursorList.ToArray();
        var canUseWand = globalStats is null &&
                         !hasFilters &&
                         !hasPosPhrases &&
                         (excludedDocs is null || excludedDocs.Count == 0) &&
                         ParametersMatchBuild();

        // The other paths must return exactly what scoring every matching document returns. For lexical-only searches
        // a top list of the proximity window's size is enough (checked when the hits are materialised, see below);
        // hybrid fusion reads every lexical candidate, so it keeps them all.
        var leftOut = (StrictlyBelow: double.NaN, AtMost: double.NaN);

        // Keep wide enough candidate heap to survive dedup + proximity re-ranking cleanly
        var scoreFusion = _options.Fusion != HybridFusion.Rrf &&
                          _options.Hybrid &&
                          _options.Embedder is not null &&
                          _header.HasVectors;
        var candidateLimit = Math.Max(top * (scoreFusion ? Math.Max(1, _options.FusionDepthFactor) : 8), 64);

        // A store fusing hybrid results across sources keeps, like the WAND path of one segment, the best candidateLimit
        // lexical candidates (by score before the proximity bonus) when the query has no filters, phrases or exclusions,
        // and every match otherwise. Global statistics switch the WAND path off, so the exact scan with a heap does it.
        var globalWandLike = globalHybrid && parsed.Filters.Count == 0 && filter is null && scope?.IdFilter is null &&
                             parsed.PositivePhrases.Count == 0 && parsed.NegativeTerms.Count == 0 && parsed.NegativePhrases.Count == 0 &&
                             ParametersMatchBuild();
        var exactHeap = globalHybrid
            ? (globalWandLike ? candidateLimit : 0)
            : !canUseWand && !forceExhaustive && !ForceExhaustiveScan && ParametersMatchBuild() &&
              !(_options.Hybrid && _options.Embedder is not null && _header.HasVectors)
                ? Math.Max(128, top * 8)
                : 0;
        var proxSlack = positivePrimaryTerms.Count >= 2 && _options.ProximityWeight > 0
            ? _options.ProximityWeight
            : 0.0;

        // Reciprocal-rank fusion over every match (filters, exclusions, global statistics) only needs the best lexical
        // candidates and the exact rank of each semantic hit: scores go into a dense array and RankedRrf counts.
        var rankedRrf = _options.Fusion == HybridFusion.Rrf &&
                        _options.Hybrid &&
                        _options.Embedder is not null &&
                        _header.HasVectors &&
                        !string.IsNullOrWhiteSpace(parsed.PositiveText) &&
                        !canUseWand && !forceExhaustive && !ForceExhaustiveScan && !RankedRrf.Disabled &&
                        !hasPosPhrases && exactHeap == 0 && !globalWandLike &&
                        mode != PartialMode.GlobalLexical &&
                        ParametersMatchBuild();
        double[]? dense = null;
        var leftoverScore = double.NaN;
        var leftoverDoc = -1;

        // Most sources keep a few candidates; the list grows when more are kept (S17: a 320-entry list per source and
        // query was most of a search's allocation).
        var candidateDocs = new List<CandidateDoc>(LegacyCapacity ? Math.Min(candidateLimit, _header.DocCount) : Math.Min(Math.Min(candidateLimit, _header.DocCount), 16));
        var seenExact = new HashSet<int>();

        // 1. Score exact-match candidates directly (since their +25/+6/+tier puts them outside term UB)
        if (exactMap is { Count: > 0 })
        {
            foreach (var docId in exactMap.Keys)
            {
                if (excludedDocs is not null && excludedDocs.Contains(docId)) continue;
                seenExact.Add(docId);
            }

            if (seenExact.Count > 0)
            {
                var orderedExact = seenExact.Order().ToArray();
                foreach (var docId in orderedExact)
                {
                    if (hasPosPhrases && !MatchesAllPositivePhrases(span, docId, parsed.PositivePhrases))
                    {
                        continue;
                    }

                    if (hasFilters && !PassesFilters(span, docId, parsed.Filters, filter, idFilter))
                    {
                        continue;
                    }

                    var score = exactMap[docId].Boost;
                    foreach (var c in cursors)
                    {
                        c.AdvanceTo(docId);
                        if (c.CurrentDocId == docId)
                        {
                            score += c.ScoreCurrentDoc(_options, avgT, avgK, avgB);
                        }
                    }

                    candidateDocs.Add(new CandidateDoc(docId, exactMap[docId].Tier, score));
                }

                // Rewind cursors cleanly before WAND scan
                foreach (var c in cursors)
                {
                    c.Reset();
                }
            }
        }

        // A lexical search of one segment with at most two cursors (whose sum cannot depend on the order) keeps the same
        // top candidateLimit list but prunes against the shown count's k-th best, like the store's sources; a document
        // left out that way sends the search back here with forceExhaustive (the plain WAND scan below).
        var tightWand = canUseWand && cursors.Length is > 0 and <= 2 && mode == PartialMode.Local && !forceExhaustive &&
                        !ForceExhaustiveScan && !LegacyWandScan &&
                        !(_options.Hybrid && _options.Embedder is not null && _header.HasVectors);

        // 2. Run Block-Max WAND (or exhaustive DAAT when WAND skipping disabled)
        if (tightWand)
        {
            leftOut = RunExactPath(
                span,
                parsed,
                cursors,
                candidateLimit,
                seenExact,
                excludedDocs,
                filter,
                idFilter,
                avgT,
                avgK,
                avgB,
                candidateDocs,
                Math.Max(2, _options.Reranker is not null ? Math.Max(shownCap * 3, 24) : shownCap),
                proxSlack,
                null,
                null,
                proxSlack <= 0 ? null : ProximityCursors(span, cursors, positivePrimaryTerms));
        }
        else if (cursors.Length > 0 && canUseWand)
        {
            RunDaatWand(
                span,
                cursors,
                candidateLimit,
                canUseWand,
                proxSlack,
                seenExact,
                excludedDocs,
                hasPosPhrases ? parsed.PositivePhrases : null,
                hasFilters ? parsed.Filters : null,
                filter,
                avgT,
                avgK,
                avgB,
                candidateDocs);
        }
        else if (cursors.Length > 0 && rankedRrf)
        {
            // (a source whose query terms are all absent has no matches and nothing to rank)
            dense = ArrayPool<double>.Shared.Rent(_header.DocCount);
            Array.Fill(dense, double.NaN, 0, _header.DocCount);
            var denseParts = Math.Clamp(_header.DocCount / 16384, 1, 4);
            if (denseParts >= 2 && mode != PartialMode.Local && !LegacyDenseScan)
            {
                // A store's source (whose filters are already called from several sources at once) splits the scan
                // into document ranges: every document's score is computed alone, so the array is the same.
                RunDenseScanParallel(cursors, denseParts, seenExact, excludedDocs?.Materialize(), parsed.Filters.Count > 0 ? parsed.Filters : null, filter, idFilter, avgT, avgK, avgB, dense);
            }
            else
            {
                RunExactPath(
                    span, parsed, cursors, 0, seenExact, excludedDocs, filter, idFilter, avgT, avgK, avgB,
                    candidateDocs, 0, 0.0, null, dense);
            }

            // The best plain candidates (one more than the proximity window, so its boundary is known) join the exact
            // matches; everything else stays in the dense array.
            var keep = Math.Max(128, top * 8) + 1;
            var heap = new PriorityQueue<int, MinHeapKey>(keep + 1);
            var accepted = 0;
            var thresholdKey = default(MinHeapKey);
            for (var d = 0; d < _header.DocCount; d++)
            {
                var v = dense[d];
                if (double.IsNaN(v)) continue;
                accepted++;
                var key = new MinHeapKey(v, d);
                if (heap.Count < keep)
                {
                    heap.Enqueue(d, key);
                    if (heap.Count == keep) heap.TryPeek(out _, out thresholdKey);
                }
                else if (key.CompareTo(thresholdKey) > 0)
                {
                    heap.EnqueueDequeue(d, key);
                    heap.TryPeek(out _, out thresholdKey);
                }
            }

            if (accepted > keep)
            {
                leftoverScore = thresholdKey.Score;
                leftoverDoc = thresholdKey.DocId;
            }

            while (heap.Count > 0)
            {
                heap.TryPeek(out var dd, out var kk);
                heap.Dequeue();
                candidateDocs.Add(new CandidateDoc(dd, 0, kk.Score));
            }

            if (accepted <= keep)
            {
                ArrayPool<double>.Shared.Return(dense);
                dense = null;
            }
        }
        else if (cursors.Length > 0)
        {
            leftOut = RunExactPath(
                span,
                parsed,
                cursors,
                exactHeap,
                seenExact,
                excludedDocs,
                filter,
                idFilter,
                avgT,
                avgK,
                avgB,
                candidateDocs,
                globalHybrid ? 0 : Math.Max(2, _options.Reranker is not null ? Math.Max(shownCap * 3, 24) : shownCap),
                globalHybrid ? 0.0 : proxSlack,
                shared,
                null,
                globalHybrid || proxSlack <= 0 ? null : ProximityCursors(span, cursors, positivePrimaryTerms));
        }

        foreach (var c in cursors)
        {
            c.Dispose();
        }

        QueryProfiler.Stop(QueryProfiler.Lexical, tPhase);
        tPhase = QueryProfiler.Start();

        // A store that fuses hybrid results across sources selects its candidates by the score before the bonus.
        Dictionary<int, double>? preScores = null;
        if (globalHybrid || rankedRrf)
        {
            preScores = new Dictionary<int, double>(candidateDocs.Count);
            foreach (var c in candidateDocs) preScores[c.DocId] = c.Score;
        }

        // 3. Apply soft multi-term proximity tie-breaker on top candidates (and single-candidate segments under multi-segment global stats)
        if (proxSlack > 0 &&
            (candidateDocs.Count > 1 || (globalStats is not null && candidateDocs.Count > 0)) &&
            positivePrimaryTerms.Count >= 2)
        {
            // On the pruned path (which checks bounds when showing hits) candidates that cannot reach the shown ranks
            // even with the full bonus need no positions.
            var skipRank = (exactHeap > 0 || tightWand) && !globalHybrid ? Math.Max(2, _options.Reranker is not null ? Math.Max(shownCap * 3, 24) : shownCap) : 0;
            var unboostedBelow = ApplyProximityBoost(span, candidateDocs, positivePrimaryTerms, top, skipRank, mode != PartialMode.Local ? globalStats : null, shared);
            if (!double.IsNaN(unboostedBelow))
            {
                leftOut.StrictlyBelow = double.IsNaN(leftOut.StrictlyBelow) ? unboostedBelow : Math.Max(leftOut.StrictlyBelow, unboostedBelow);
            }
        }

        // 4. Sort lexical candidates cleanly (Tier DESC, Score DESC, DocId ASC)
        candidateDocs.Sort(static (a, b) =>
        {
            var cmp = b.Tier.CompareTo(a.Tier);
            if (cmp != 0) return cmp;
            cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.DocId.CompareTo(b.DocId);
        });
        QueryProfiler.Stop(QueryProfiler.Proximity, tPhase);
        tPhase = QueryProfiler.Start();

        var useHybrid = _options.Hybrid &&
                        _options.Embedder is not null &&
                        _header.HasVectors &&
                        !string.IsNullOrWhiteSpace(parsed.PositiveText);

        var bestLexScore = candidateDocs.Count > 0 ? candidateDocs[0].Score : 0.0;
        var bestLexDocId = candidateDocs.Count > 0 ? candidateDocs[0].DocId : -1;
        var bestSemCos = 0.0;
        List<(int DocId, float Cos)> semHits = [];
        sbyte[]? qVec = null;
        var qScale = 0f;

        if (semEarly is not null)
        {
            // The scan started before the lexical scan; only the filters are left (on this thread, as before).
            (qVec, qScale) = (semEarly.QVec, semEarly.QScale);
            semHits = semEarly.Tops is not { } topsTask
                ? []
                : TakeSemanticTops(
                    span,
                    topsTask.GetAwaiter().GetResult(),
                    semEarlyLimit,
                    excludedDocs,
                    hasPosPhrases ? parsed.PositivePhrases : null,
                    hasFilters ? parsed.Filters : null,
                    filter,
                    idFilter);
            if (semHits.Count > 0)
            {
                bestSemCos = semHits[0].Cos;
            }

            QueryProfiler.Stop(QueryProfiler.Semantic, tPhase);
        }
        else if (useHybrid)
        {
            var embedder = _options.Embedder!;
            ValidateEmbedder(span, embedder);
            var semLimit = Math.Max(top * 6, 48);
            var tEmbed = QueryProfiler.Start();
            qVec = EmbedQueryInt8(parsed.PositiveText, embedder, out qScale);
            QueryProfiler.Stop(QueryProfiler.SemanticEmbed, tEmbed);
            semHits = qVec is null
                ? []
                : ScanSemanticVectors(
                    span,
                    qVec,
                    qScale,
                    semLimit,
                    excludedDocs,
                    hasPosPhrases ? parsed.PositivePhrases : null,
                    hasFilters ? parsed.Filters : null,
                    filter,
                    idFilter);

            if (semHits.Count > 0)
            {
                bestSemCos = semHits[0].Cos;
            }

            QueryProfiler.Stop(QueryProfiler.Semantic, tPhase);
        }

        return new SourcePartial(this)
        {
            Analyzed = analyzed,
            Weights = weights,
            Candidates = candidateDocs,
            PreScores = preScores,
            LeftOutBelow = leftOut.StrictlyBelow,
            LeftOutAtMost = leftOut.AtMost,
            ExactMap = exactMap,
            UseHybrid = useHybrid,
            ScoreFusion = scoreFusion,
            Sem = semHits,
            QVec = qVec,
            QScale = qScale,
            BestLexScore = bestLexScore,
            BestLexDocId = bestLexDocId,
            BestSemCos = bestSemCos,
            Warnings = WarningsOf(parsed),
            Own = own,
            HeapLimited = globalHybrid && exactHeap > 0,
            Ranked = rankedRrf,
            Dense = dense,
            DenseCount = _header.DocCount,
            LeftoverScore = leftoverScore,
            LeftoverDoc = leftoverDoc,
        };
    }

    /// <summary>Second half of a single-segment search: local fusion, then the top documents decoded, deduplicated and shown.</summary>
    private SearchResult FinishLocal(
        SourcePartial p,
        ReadOnlySpan<byte> span,
        ParsedQuery parsed,
        string query,
        int top,
        Func<SearchDocument, bool>? filter,
        GlobalSearchStats? globalStats,
        SearchScope? scope,
        Func<string, bool>? idFilterArg,
        Stopwatch sw,
        out List<(SearchHit Hit, double RawScore)> rawScoredHits)
    {
        var candidateDocs = p.Candidates;
        var weights = p.Weights;
        var own = p.Own;
        var analyzed = p.Analyzed;
        var exactMap = p.ExactMap;
        var semHits = p.Sem;
        var leftOut = (StrictlyBelow: p.LeftOutBelow, AtMost: p.LeftOutAtMost);
        var useHybrid = p.UseHybrid;
        var bestLexScore = p.BestLexScore;
        var bestLexDocId = p.BestLexDocId;
        var bestSemCos = p.BestSemCos;
        var tPhase = QueryProfiler.Start();

        if (useHybrid)
        {
            if (p.ScoreFusion)
            {
                candidateDocs = FuseByScore(span, candidateDocs, semHits, p.QVec, p.QScale, exactMap);
            }
            else if (p.Ranked)
            {
                List<FusedDoc> rf;
                bool rankedTruncated;
                double rankedAtMost;
                try
                {
                    var sem1 = new List<(int Src, int DocId, float Cos)>(semHits.Count);
                    foreach (var (docId, cos) in semHits) sem1.Add((0, docId, cos));
                    rf = RankedRrf.Fuse(_options, [p], sem1, out rankedTruncated, out rankedAtMost);
                }
                finally
                {
                    p.ReleaseDense();
                }

                var fusedLocal = new List<CandidateDoc>(rf.Count);
                foreach (var f in rf) fusedLocal.Add(new CandidateDoc((int)(f.Key & 0xFFFFFFFFL), f.Tier, f.Score));
                candidateDocs = fusedLocal;
                if (rankedTruncated) leftOut.AtMost = rankedAtMost;
            }
            else
            {

                // Fuse Lexical + Semantic ranks via Weighted RRF
                var lexRankByDoc = new Dictionary<int, (int Rank, int Tier, double LexScore)>(candidateDocs.Count);
                for (var r = 0; r < candidateDocs.Count; r++)
                {
                    lexRankByDoc[candidateDocs[r].DocId] = (r, candidateDocs[r].Tier, candidateDocs[r].Score);
                }

                var semRankByDoc = new Dictionary<int, (int Rank, float Cos)>(semHits.Count);
                for (var r = 0; r < semHits.Count; r++)
                {
                    semRankByDoc[semHits[r].DocId] = (r, semHits[r].Cos);
                }

                var unionIds = new HashSet<int>(lexRankByDoc.Count + semRankByDoc.Count);
                foreach (var docId in lexRankByDoc.Keys) unionIds.Add(docId);
                foreach (var docId in semRankByDoc.Keys) unionIds.Add(docId);

                var rrfK = _options.HybridRrfK;
                var lexW = _options.LexicalRrfWeight;
                var semW = _options.SemanticRrfWeight;

                var fused = new List<CandidateDoc>(unionIds.Count);
                foreach (var docId in unionIds)
                {
                    var hasLex = lexRankByDoc.TryGetValue(docId, out var lexInfo);
                    var hasSem = semRankByDoc.TryGetValue(docId, out var semInfo);

                    var lexPart = hasLex ? lexW / (rrfK + lexInfo.Rank + 1.0) : 0.0;
                    var semPart = hasSem ? (semW * Math.Max(0.0, semInfo.Cos)) / (rrfK + semInfo.Rank + 1.0) : 0.0;
                    var exactBoost = exactMap is not null && exactMap.TryGetValue(docId, out var ex) ? ex.Boost : 0.0;
                    var tier = hasLex ? lexInfo.Tier : (exactMap is not null && exactMap.TryGetValue(docId, out var ex2) ? ex2.Tier : 0);

                    var score = 100.0 * (lexPart + semPart) + exactBoost;
                    fused.Add(new CandidateDoc(docId, tier, score));
                }

                fused.Sort(static (a, b) =>
                {
                    var cmp = b.Tier.CompareTo(a.Tier);
                    if (cmp != 0) return cmp;
                    cmp = b.Score.CompareTo(a.Score);
                    return cmp != 0 ? cmp : a.DocId.CompareTo(b.DocId);
                });

                candidateDocs = fused;
            }

            QueryProfiler.Stop(QueryProfiler.Fusion, tPhase);
            tPhase = QueryProfiler.Start();
        }

        // 5. Decode top candidates lazily and deduplicate by Parent/Open
        var rerankCap = _options.Reranker is not null ? Math.Max(top * 3, 24) : top;
        var shown = new List<(SearchDocument Doc, int DocId, double Score, int Tier)>(rerankCap);
        var idx = 0;
        var truncated = !double.IsNaN(leftOut.StrictlyBelow) || !double.IsNaN(leftOut.AtMost);
        while (idx < candidateDocs.Count && shown.Count < rerankCap)
        {
            // Documents the scan left out end strictly below one bound or at most at the other (NaN compares false).
            if (truncated && candidateDocs[idx].Tier == 0 &&
                (candidateDocs[idx].Score < leftOut.StrictlyBelow || candidateDocs[idx].Score <= leftOut.AtMost))
            {
                // Documents the top list left out score at most the threshold: from here on they could interleave.
                Interlocked.Increment(ref s_exactScanFallbacks);
                return SearchWithGlobalStatsCore(query, top, filter, globalStats, out rawScoredHits, scope, null, idFilterArg, forceExhaustive: true);
            }

            var runEnd = idx + 1;
            while (runEnd < candidateDocs.Count &&
                   candidateDocs[runEnd].Tier == candidateDocs[idx].Tier &&
                   candidateDocs[runEnd].Score == candidateDocs[idx].Score)
            {
                runEnd++;
            }

            if (runEnd - idx == 1)
            {
                var candDoc = DecodeDoc(span, candidateDocs[idx].DocId, lazyBody: true);
                if (!IsDuplicateShown(shown, candDoc))
                {
                    shown.Add((candDoc, candidateDocs[idx].DocId, candidateDocs[idx].Score, candidateDocs[idx].Tier));
                }
            }
            else
            {
                var tied = new List<(CandidateDoc Cand, string Id)>(runEnd - idx);
                for (var t = idx; t < runEnd; t++)
                {
                    tied.Add((candidateDocs[t], DecodeDocId(span, candidateDocs[t].DocId)));
                }

                tied.Sort(static (x, y) => StringComparer.Ordinal.Compare(x.Id, y.Id));
                foreach (var item in tied)
                {
                    var candDoc = DecodeDoc(span, item.Cand.DocId, lazyBody: true);
                    if (!IsDuplicateShown(shown, candDoc))
                    {
                        shown.Add((candDoc, item.Cand.DocId, item.Cand.Score, item.Cand.Tier));
                        if (shown.Count == rerankCap) break;
                    }
                }
            }

            idx = runEnd;
        }

        if (truncated && shown.Count < rerankCap)
        {
            Interlocked.Increment(ref s_exactScanFallbacks);
            return SearchWithGlobalStatsCore(query, top, filter, globalStats, out rawScoredHits, scope, null, idFilterArg, forceExhaustive: true);
        }

        if (_options.Reranker is { } reranker && shown.Count > 1)
        {
            var reranked = reranker.Rerank(query, shown.Select(static s => s.Doc).ToArray());
            shown = reranked
                .Where(r => (uint)r.CandidateIndex < (uint)shown.Count)
                .OrderByDescending(static r => r.Score)
                .Take(top)
                .Select(r => (shown[r.CandidateIndex].Doc, shown[r.CandidateIndex].DocId, r.Score, shown[r.CandidateIndex].Tier))
                .ToList();
        }
        else if (shown.Count > top)
        {
            shown.RemoveRange(top, shown.Count - top);
        }

        var matchedTerms = weights.Keys.ToHashSet(StringComparer.Ordinal);
        var hits = new List<SearchHit>(shown.Count);
        rawScoredHits = new List<(SearchHit Hit, double RawScore)>(shown.Count);
        var normalize = _options.Normalize;
        var fields = _options.Fields;
        var mode = Mode;
        foreach (var (doc, _, score, tier) in shown)
        {
            // Snippet and matched fields tokenize the whole document: computed on first access only.
            var hit = new SearchHit(
                doc,
                Math.Round(score, 2),
                tier,
                () => PassageSnippet.Extract(doc.Shown.Length > 0 ? doc.Shown : doc.Body.Length > 0 ? doc.Body : doc.Keys, matchedTerms, normalize, int.MaxValue, mode),
                () => MatchedFieldsForDoc(doc, matchedTerms, fields, normalize, mode));
            hits.Add(hit);
            rawScoredHits.Add((hit, score));
        }

        bool weak;
        if (!useHybrid)
        {
            weak = IsWeakInternal(hits, own);
        }
        else
        {
            if (hits.Count == 0)
            {
                weak = true;
            }
            else
            {
                var bestLexDoc = bestLexDocId >= 0 ? DecodeDoc(span, bestLexDocId, lazyBody: true) : hits[0].Document;
                var lexWeak = bestLexScore < _options.WeakScore && CoverageWithOwn(bestLexDoc, own) < _options.WeakCoverage;
                var semWeak = bestSemCos < _options.SemanticStrongThreshold;
                weak = lexWeak && semWeak;
            }
        }

        QueryProfiler.Stop(QueryProfiler.Materialize, tPhase);
        sw.Stop();
        return new SearchResult(query, hits, weak, _header.DocCount, Math.Round(sw.Elapsed.TotalMilliseconds, 3), analyzed, null, WarningsOf(parsed));
    }

    /// <summary>
    /// Counts facet values over the full lexical match set: every document that holds at least one expanded query term
    /// (or is an exact-name match) and passes phrases, required words, exclusions and filters, regardless of top.
    /// </summary>
    private void CollectFacets(
        ReadOnlySpan<byte> span,
        ParsedQuery parsed,
        Dictionary<string, double> weights,
        Dictionary<int, (int Tier, double Boost)>? exactMap,
        DocExclusion? excludedDocs,
        Func<SearchDocument, bool>? userFilter,
        IdGate? idFilter,
        FacetAccumulator sink)
    {
        VisitMatches(span, parsed, weights, exactMap, excludedDocs, userFilter, idFilter, sink);
    }

    private void AddFacets(ReadOnlySpan<byte> span, int docId, FacetAccumulator sink, byte[][] keyBytes)
    {
        {
            for (var f = 0; f < sink.Fields.Length; f++)
            {
                switch (sink.Fields[f])
                {
                    case "kind":
                        sink.Add(f, DecodeKind(span, docId));
                        break;
                    case "tag":
                        var tags = DecodeDocLight(span, docId).Tags;
                        if (tags.Length == 0) sink.Add(f, null);
                        else foreach (var t in tags.Distinct(StringComparer.Ordinal)) sink.Add(f, t);
                        break;
                    default:
                        sink.Add(f, ReadMetadataValue(span, docId, keyBytes[f]));
                        break;
                }
            }
        }
    }

    private string? ReadMetadataValue(ReadOnlySpan<byte> span, int docId, ReadOnlySpan<byte> keyUtf8)
    {
        if (!_header.HasMetadata)
        {
            return null;
        }

        return ParallelSegmentBuilder.DecodeMetadataValue(DocBlobSpan(span, docId), keyUtf8);
    }

    private ReadOnlySpan<byte> DocBlobSpan(ReadOnlySpan<byte> span, int docId)
    {
        var metaOff = (int)_header.Section(SegmentSection.DocMeta).Offset + docId * 24;
        var blobOff = BinaryPrimitives.ReadInt64LittleEndian(span[metaOff..]);
        var blobLen = BinaryPrimitives.ReadInt32LittleEndian(span[(metaOff + 8)..]);
        return span.Slice((int)_header.Section(SegmentSection.DocBlob).Offset + (int)blobOff, blobLen);
    }

    /// <summary>
    /// Linear / Rerank score fusion. Input lexical candidates are sorted (Tier DESC, Score DESC, DocId ASC).
    /// fused = (1 - w) * lex / bestLex + w * (cos - minCos) / (maxCos - minCos), Tier kept as the primary key.
    /// Lexical candidates get their exact cosine; semantic-only documents (Linear) get lexical 0.
    /// </summary>
    private List<CandidateDoc> FuseByScore(
        ReadOnlySpan<byte> span,
        List<CandidateDoc> lexical,
        List<(int DocId, float Cos)> semHits,
        sbyte[]? qVec,
        float qScale,
        Dictionary<int, (int Tier, double Boost)>? exactMap)
    {
        if (qVec is null)
        {
            return lexical;
        }

        var addSemantic = _options.Fusion == HybridFusion.Linear;
        var items = new List<FuseItem>(lexical.Count + (addSemantic ? semHits.Count : 0));
        var inLex = new HashSet<int>(lexical.Count);
        foreach (var c in lexical)
        {
            inLex.Add(c.DocId);
            items.Add(new FuseItem(c.DocId, c.Tier, c.Score, CosineForDoc(span, c.DocId, qVec, qScale)));
        }

        if (addSemantic)
        {
            foreach (var (docId, cos) in semHits)
            {
                if (inLex.Contains(docId)) continue;
                items.Add(new FuseItem(docId, exactMap is not null && exactMap.TryGetValue(docId, out var ex) ? ex.Tier : 0, 0.0, cos));
            }
        }

        if (items.Count == 0)
        {
            return lexical;
        }

        var fusedDocs = HybridFuser.ByScore(_options, items, lexical.Count);
        var fused = new List<CandidateDoc>(fusedDocs.Count);
        foreach (var f in fusedDocs) fused.Add(new CandidateDoc((int)f.Key, f.Tier, f.Score));
        return fused;
    }

    /// <summary>True when the segment has vectors a hybrid query can use with this segment's options.</summary>
    internal bool CanSearchHybrid => _options.Hybrid && _options.Embedder is not null && _header.HasVectors;

    /// <summary>Cosine of one document against a quantised query (see <see cref="SourcePartial.QVec"/>).</summary>
    internal float CosineOfDoc(int docId, sbyte[] qVec, float qScale) => CosineForDoc(_buffer.Span, docId, qVec, qScale);

    /// <summary>A hit for a document this segment found, with the lazy snippet and matched fields of a search result.</summary>
    internal SearchHit MakeHit(SearchDocument doc, double score, int tier, HashSet<string> matchedTerms)
    {
        var normalize = _options.Normalize;
        var fields = _options.Fields;
        var mode = Mode;
        return new SearchHit(
            doc,
            Math.Round(score, 2),
            tier,
            () => PassageSnippet.Extract(doc.Shown.Length > 0 ? doc.Shown : doc.Body.Length > 0 ? doc.Body : doc.Keys, matchedTerms, normalize, int.MaxValue, mode),
            () => MatchedFieldsForDoc(doc, matchedTerms, fields, normalize, mode));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDuplicateShown(List<(SearchDocument Doc, int DocId, double Score, int Tier)> shown, SearchDocument candDoc)
    {
        for (var i = 0; i < shown.Count; i++)
        {
            var s = shown[i].Doc;
            if (string.Equals(s.Parent, candDoc.Id, StringComparison.Ordinal) ||
                (candDoc.Open.Length > 0 && string.Equals(s.Open, candDoc.Open, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Semantic top-list key: cosine, then the smaller document id wins a tie (it is kept, the larger is evicted).</summary>
    private readonly record struct SemKey(float Cos, int DocId) : IComparable<SemKey>
    {
        public int CompareTo(SemKey other)
        {
            var cmp = Cos.CompareTo(other.Cos);
            return cmp != 0 ? cmp : other.DocId.CompareTo(DocId);
        }
    }

    /// <summary>Tests: the semantic scan of large segments with a priority queue per shard (the code before S11).</summary>
    internal static bool LegacySemanticScan { get; set; }

    /// <summary>
    /// <see cref="SemKey"/> packed so that unsigned order is <see cref="SemKey"/> order: the cosine's bits mapped to an
    /// ordered integer (zero of either sign as +0, NaN lowest, as <see cref="float.CompareTo(float)"/> orders them), then
    /// the document id reversed (the smaller id wins a tie).
    /// </summary>
    internal static ulong SemOrderKey(float cos, int doc)
    {
        uint ordered;
        if (float.IsNaN(cos))
        {
            ordered = 0;
        }
        else
        {
            var bits = BitConverter.SingleToUInt32Bits(cos == 0f ? 0f : cos);
            ordered = (bits & 0x8000_0000u) != 0 ? ~bits : bits | 0x8000_0000u;
        }

        return ((ulong)ordered << 32) | (uint.MaxValue - (uint)doc);
    }

    internal static int DocOfSemKey(ulong key) => (int)(uint.MaxValue - (uint)key);

    /// <summary>Moves the <paramref name="k"/> largest (distinct) keys to the front, in no particular order (quickselect).</summary>
    internal static void SelectLargest(Span<ulong> a, int k)
    {
        if (k <= 0 || k >= a.Length)
        {
            return;
        }

        var target = k - 1;
        var lo = 0;
        var hi = a.Length - 1;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            ulong x = a[lo], y = a[mid], z = a[hi];
            var p = x < y ? (y < z ? y : (x < z ? z : x)) : (x < z ? x : (y < z ? z : y));
            var i = lo;
            var j = hi;
            while (i <= j)
            {
                while (a[i] > p) i++;
                while (a[j] < p) j--;
                if (i <= j)
                {
                    (a[i], a[j]) = (a[j], a[i]);
                    i++;
                    j--;
                }
            }

            if (target <= j) hi = j;
            else if (target >= i) lo = i;
            else return;
        }
    }

    private readonly record struct MinHeapKey(double Score, int DocId) : IComparable<MinHeapKey>
    {
        public int CompareTo(MinHeapKey other)
        {
            var cmp = Score.CompareTo(other.Score);
            // Larger DocId compares smaller so it sits at the min-heap root and is evicted first on score ties.
            return cmp != 0 ? cmp : other.DocId.CompareTo(DocId);
        }
    }

    private void RunDaatWand(
        ReadOnlySpan<byte> span,
        TermCursor[] cursors,
        int candidateLimit,
        bool canUseWand,
        double proxSlack,
        HashSet<int> skipDocIds,
        DocExclusion? excludedDocs,
        List<string>? positivePhrases,
        List<FieldFilter>? filters,
        Func<SearchDocument, bool>? userFilter,
        double avgT,
        double avgK,
        double avgB,
        List<CandidateDoc> results)
    {
        var active = cursors.Length;
        // Min-heap storing top candidateLimit non-exact documents with deterministic DocId tie-breaking
        var heap = new PriorityQueue<CandidateDoc, MinHeapKey>(candidateLimit + 1);
        var threshold = 0.0;
        var thresholdKey = default(MinHeapKey);

        // Also guarantee every doc when positive phrase or filter is narrow & canUseWand is false
        while (active > 0)
        {
            // Sort active cursors by CurrentDocId ASC (small insertion sort — zero alloc)
            for (var i = 1; i < active; i++)
            {
                var key = cursors[i];
                var doc = key.CurrentDocId;
                var j = i - 1;
                while (j >= 0 && cursors[j].CurrentDocId > doc)
                {
                    cursors[j + 1] = cursors[j];
                    j--;
                }

                cursors[j + 1] = key;
            }

            while (active > 0 && cursors[active - 1].CurrentDocId == int.MaxValue)
            {
                active--;
            }

            if (active == 0)
            {
                break;
            }

            // Find pivot cursor
            var pivotIdx = -1;
            double termSum = 0;

            if (!canUseWand || heap.Count < candidateLimit)
            {
                pivotIdx = 0;
            }
            else
            {
                for (var i = 0; i < active; i++)
                {
                    termSum += cursors[i].TermMax;
                    if (termSum + proxSlack > threshold)
                    {
                        pivotIdx = i;
                        break;
                    }
                }

                if (pivotIdx < 0)
                {
                    break;
                }
            }

            var pivotDoc = cursors[pivotIdx].CurrentDocId;
            while (pivotIdx + 1 < active && cursors[pivotIdx + 1].CurrentDocId == pivotDoc)
            {
                pivotIdx++;
            }

            // Block-Max WAND pruning check
            if (canUseWand && heap.Count >= candidateLimit && threshold > 0)
            {
                double blockUpper = 0;
                var minBlockLast = int.MaxValue;

                for (var i = 0; i <= pivotIdx; i++)
                {
                    var (bMax, bLast) = cursors[i].BlockMaxForDoc(pivotDoc);
                    blockUpper += bMax;
                    if (bLast < minBlockLast) minBlockLast = bLast;
                }

                if (blockUpper + proxSlack <= threshold)
                {
                    var nextDoc = minBlockLast == int.MaxValue ? int.MaxValue : minBlockLast + 1;
                    if (pivotIdx + 1 < active && cursors[pivotIdx + 1].CurrentDocId < nextDoc)
                    {
                        nextDoc = cursors[pivotIdx + 1].CurrentDocId;
                    }

                    // Advance the cursor among 0..pivotIdx with largest TermMax
                    var bestC = 0;
                    var bestTMax = cursors[0].TermMax;
                    for (var i = 1; i <= pivotIdx; i++)
                    {
                        if (cursors[i].TermMax > bestTMax)
                        {
                            bestTMax = cursors[i].TermMax;
                            bestC = i;
                        }
                    }

                    if (nextDoc <= cursors[bestC].CurrentDocId)
                    {
                        nextDoc = cursors[bestC].CurrentDocId + 1;
                    }

                    cursors[bestC].AdvanceTo(nextDoc);
                    continue;
                }
            }

            if (cursors[0].CurrentDocId == pivotDoc)
            {
                // All cursors 0..pivotIdx sit on pivotDoc -> evaluate!
                var excluded = (skipDocIds.Count > 0 && skipDocIds.Contains(pivotDoc)) ||
                               (excludedDocs is not null && excludedDocs.Contains(pivotDoc));

                if (!excluded)
                {
                    if ((positivePhrases is null || MatchesAllPositivePhrases(span, pivotDoc, positivePhrases)) &&
                        (filters is null && userFilter is null || PassesFilters(span, pivotDoc, filters, userFilter)))
                    {
                        double score = 0;
                        for (var i = 0; i <= pivotIdx; i++)
                        {
                            score += cursors[i].ScoreCurrentDoc(_options, avgT, avgK, avgB);
                        }

                        if (score > 0)
                        {
                            if (!canUseWand)
                            {
                                results.Add(new CandidateDoc(pivotDoc, 0, score));
                            }
                            else if (heap.Count < candidateLimit)
                            {
                                var key = new MinHeapKey(score, pivotDoc);
                                heap.Enqueue(new CandidateDoc(pivotDoc, 0, score), key);
                                if (heap.Count == candidateLimit && heap.TryPeek(out _, out var minKey))
                                {
                                    threshold = minKey.Score;
                                    thresholdKey = minKey;
                                }
                            }
                            else
                            {
                                var key = new MinHeapKey(score, pivotDoc);
                                if (key.CompareTo(thresholdKey) > 0)
                                {
                                    heap.EnqueueDequeue(new CandidateDoc(pivotDoc, 0, score), key);
                                    if (heap.TryPeek(out _, out var minKey))
                                    {
                                        threshold = minKey.Score;
                                        thresholdKey = minKey;
                                    }
                                }
                            }
                        }
                    }
                }

                for (var i = 0; i <= pivotIdx; i++)
                {
                    cursors[i].MoveNext();
                }
            }
            else
            {
                // Advance one cursor before pivotDoc up to pivotDoc
                var bestC = 0;
                var bestTMax = cursors[0].TermMax;
                for (var i = 1; i < active && cursors[i].CurrentDocId < pivotDoc; i++)
                {
                    if (cursors[i].TermMax > bestTMax)
                    {
                        bestTMax = cursors[i].TermMax;
                        bestC = i;
                    }
                }

                cursors[bestC].AdvanceTo(pivotDoc);
            }
        }

        if (canUseWand)
        {
            while (heap.Count > 0)
            {
                results.Add(heap.Dequeue());
            }
        }
    }

    /// <summary>The non-WAND lexical scan (kept out of the main search method so its locals and cleanup stay here).</summary>
    private (double StrictlyBelow, double AtMost) RunExactPath(
        ReadOnlySpan<byte> span,
        ParsedQuery parsed,
        TermCursor[] cursors,
        int exactHeap,
        HashSet<int> seenExact,
        DocExclusion? excludedDocs,
        Func<SearchDocument, bool>? filter,
        IdGate? idFilter,
        double avgT,
        double avgK,
        double avgB,
        List<CandidateDoc> candidateDocs,
        int shownNeeded,
        double proxSlack,
        SharedTopK? shared = null,
        double[]? dense = null,
        bool[]? primaryByOrder = null)
    {
        using var required = parsed.PositivePhrases.Count > 0 ? RequiredMatcher.Create(this, span, parsed.PositivePhrases, cursors) : null;
        if (required is { Impossible: true })
        {
            return (double.NaN, double.NaN);
        }

        return RunExactScan(
            span,
            cursors,
            exactHeap,
            seenExact,
            excludedDocs,
            required is { Cursors.Length: > 0 } ? required : null,
            parsed.Filters.Count > 0 ? parsed.Filters : null,
            filter,
            idFilter,
            avgT,
            avgK,
            avgB,
            candidateDocs,
            shownNeeded,
            proxSlack,
            shared,
            dense,
            primaryByOrder);
    }

    /// <summary>Tests: the ranked hybrid scan of a store's source on one thread (before S11).</summary>
    internal static bool LegacyDenseScan { get; set; }

    /// <summary>
    /// The ranked hybrid scan (every accepted score into <paramref name="dense"/>, nothing pruned) over
    /// <paramref name="parts"/> document ranges at once, each with its own cursors. It walks each range as
    /// <see cref="RunExactScan"/> walks the whole list without a bound: a document's score depends only on its own
    /// postings (the legacy summation order is read from the posting lists, not from the walk), so every entry is the
    /// same. Filters are asked from several threads.
    /// </summary>
    private void RunDenseScanParallel(
        TermCursor[] protos,
        int parts,
        HashSet<int> skipDocIds,
        DocExclusion? excludedDocs,
        List<FieldFilter>? filters,
        Func<SearchDocument, bool>? userFilter,
        IdGate? idFilter,
        double avgT,
        double avgK,
        double avgB,
        double[] dense)
    {
        var docCount = _header.DocCount;
        var hasFilters = filters is not null || userFilter is not null || idFilter is not null;
        Parallel.For(0, parts, p =>
        {
            var lo = (int)((long)p * docCount / parts);
            var hi = (int)((long)(p + 1) * docCount / parts);
            var span = _buffer.Span;
            var n = protos.Length;
            var cursors = new TermCursor[n];
            for (var i = 0; i < n; i++)
            {
                cursors[i] = protos[i].CloneFresh();
                cursors[i].AdvanceTo(lo);
            }

            var on = new TermCursor[n];
            LegacyOrder? legacy = null;
            try
            {
                var active = n;
                while (true)
                {
                    for (var i = 1; i < active; i++)
                    {
                        var key = cursors[i];
                        var doc = key.CurrentDocId;
                        var j = i - 1;
                        while (j >= 0 && cursors[j].CurrentDocId > doc)
                        {
                            cursors[j + 1] = cursors[j];
                            j--;
                        }

                        cursors[j + 1] = key;
                    }

                    while (active > 0 && cursors[active - 1].CurrentDocId == int.MaxValue) active--;
                    if (active == 0) break;

                    var pivotDoc = cursors[0].CurrentDocId;
                    if (pivotDoc >= hi) break;
                    var pivot = 0;
                    while (pivot + 1 < active && cursors[pivot + 1].CurrentDocId == pivotDoc) pivot++;

                    if (!skipDocIds.Contains(pivotDoc) &&
                        (excludedDocs is null || !excludedDocs.Contains(pivotDoc)) &&
                        (!hasFilters || PassesFilters(span, pivotDoc, filters, userFilter, idFilter)))
                    {
                        for (var i = 0; i <= pivot; i++) on[i] = cursors[i];
                        var score = SumLegacyOrder(on, pivot + 1, pivotDoc, ref legacy, avgT, avgK, avgB);
                        if (score > 0) dense[pivotDoc] = score;
                    }

                    for (var i = 0; i <= pivot; i++) cursors[i].MoveNext();
                }
            }
            finally
            {
                legacy?.Dispose();
                foreach (var c in cursors) c.Dispose();
            }
        });
    }

    private static Func<string, bool>? CombineIdFilters(Func<string, bool>? a, Func<string, bool>? b) =>
        a is null ? b : b is null ? a : id => a(id) && b(id);

    private IdMemo? _idMemo;

    /// <summary>Segments with more documents than this never cache their decoded ids (about 45 bytes per document).</summary>
    internal const int MaxCachedIdDocs = 262_144;

    private string[]? _decodedIds;
    private int _unkeyedGates;
    private readonly object _decodedIdsLock = new();

    /// <summary>Bytes held by the decoded id cache (0 until the second search with an unkeyed id filter).</summary>
    internal long DecodedIdCacheBytes => Volatile.Read(ref _decodedIds) is { } a ? a.Sum(static s => 24L + 2 * s.Length) + 8L * a.Length : 0;

    /// <summary>
    /// The decoded id of every document, built on the second search that passes an id filter without a key (one-off
    /// filters pay nothing, callers that repeat them stop decoding a string per candidate, about 60 ns each). Null for
    /// the first use and for segments above <see cref="MaxCachedIdDocs"/>. Segments are immutable, so it never goes stale.
    /// </summary>
    private string[]? DecodedIdsForUnkeyedUse()
    {
        var ids = Volatile.Read(ref _decodedIds);
        if (ids is not null) return ids;
        if (_header.DocCount > MaxCachedIdDocs || Interlocked.Increment(ref _unkeyedGates) < 2) return null;
        lock (_decodedIdsLock)
        {
            if (_decodedIds is { } done) return done;
            var span = _buffer.Span;
            var built = new string[_header.DocCount];
            for (var i = 0; i < built.Length; i++) built[i] = DecodeDocId(span, i);
            Volatile.Write(ref _decodedIds, built);
            return built;
        }
    }

    /// <summary>Tests: never remember id filter answers (every document asks the filter, as before S11).</summary>
    internal static bool DisableIdMemo { get; set; }

    /// <summary>
    /// The gate for the combined id filters (<paramref name="mask"/>, then the scope's). It remembers answers only when
    /// every filter present carries a key: the store's tombstone version for the mask (<paramref name="maskVersion"/>,
    /// -1 for none) and <see cref="SearchScope.IdFilterKey"/> for the scope's. One memo per segment, replaced when the
    /// key changes.
    /// </summary>
    private IdGate? MakeIdGate(Func<string, bool>? mask, long maskVersion, SearchScope? scope)
    {
        var combined = CombineIdFilters(mask, scope?.IdFilter);
        if (combined is null)
        {
            return null;
        }

        var scopeFilter = scope?.IdFilter;
        if (DisableIdMemo || (mask is not null && maskVersion < 0) || (scopeFilter is not null && scope!.IdFilterKey is null))
        {
            // No key, so answers cannot be remembered: the decoded ids can (second unkeyed use on, small segments only).
            return new IdGate(combined, null, DisableIdMemo ? null : DecodedIdsForUnkeyedUse());
        }

        var key = new IdMemoKey(mask is null ? -1 : maskVersion, scopeFilter is null ? null : scope!.IdFilterKey);
        var memo = Volatile.Read(ref _idMemo);
        if (memo is null || !memo.Key.Equals(key))
        {
            memo = new IdMemo(key, _header.DocCount);
            Volatile.Write(ref _idMemo, memo);
        }

        return new IdGate(combined, memo);
    }

    /// <summary>
    /// Bound factor for global average lengths: x/(k1+x) grows at most linearly, and a field's length normalisation
    /// grows by at most avgGlobal/avgLocal when that ratio is above 1, so stored maxima times this stay upper bounds.
    /// </summary>
    private double GlobalLengthFactor(GlobalSearchStats g)
    {
        var c = 1.0;
        if (_options.TitleWeight > 0) c = Math.Max(c, g.AvgLenTitle / _header.AvgLenTitle);
        if (_options.KeysWeight > 0) c = Math.Max(c, g.AvgLenKeys / _header.AvgLenKeys);
        if (_options.BodyWeight > 0) c = Math.Max(c, g.AvgLenBody / _header.AvgLenBody);
        return c;
    }

    /// <summary>
    /// Which cursors (by <see cref="TermCursor.Order"/>) are proximity terms, or null when a proximity term this segment
    /// holds has no cursor: then a document with one cursor term could still get the bonus. The proximity bonus needs
    /// two proximity terms in the document, so a document that can hold at most one of them is bounded without it.
    /// </summary>
    private bool[]? ProximityCursors(ReadOnlySpan<byte> span, TermCursor[] cursors, List<string> primaryTerms)
    {
        if (LegacyProximitySlack || cursors.Length == 0) return null;
        var flags = new bool[cursors.Length];
        foreach (var t in primaryTerms)
        {
            var tid = LookupTermId(span, t);
            if (tid < 0) continue;
            var found = false;
            foreach (var c in cursors)
            {
                if (c.TermId != tid) continue;
                if ((uint)c.Order >= (uint)flags.Length) return null;
                flags[c.Order] = true;
                found = true;
            }

            if (!found)
            {
                var meta = ReadTermMeta(span, tid);
                if (meta.Df > 0 && meta.BlockCount > 0) return null;
            }
        }

        return flags;
    }

    /// <summary>Tests: every pruning bound carries the full proximity bonus (before S13).</summary>
    internal static bool LegacyProximitySlack { get; set; }

    /// <summary>Tests: the pruned union scan walks WAND pivots as before S13 (no block-max MaxScore).</summary>
    internal static bool LegacyUnionScan { get; set; }

    /// <summary>Tests: decode posting blocks through bounds-checked spans only (before S13).</summary>
    internal static bool SafeDecode { get; set; }

    /// <summary>Tests and benchmarks: a cursor decodes and stores the positions of every document it passed in a block (before S15a).</summary>
    internal static bool StorePassedPositions { get; set; }

    /// <summary>How many postings ahead a cursor prefetches the document lengths that scoring reads (0 = off).</summary>
    internal static int PrefetchAhead = 6;

    /// <summary>Tests: a lexical one-segment search with one or two cursors keeps the plain WAND scan (before S13).</summary>
    internal static bool LegacyWandScan { get; set; }

    /// <summary>True when an upper bound (with a margin for float rounding of the stored maxima) cannot reach the threshold.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool BelowThreshold(double upperBound, double threshold) =>
        upperBound * (1.0 + 1e-6) + 1e-6 < threshold;

    /// <summary>
    /// Score of the cursors sitting on document <paramref name="doc"/>, summed in the exhaustive loop's order, so the
    /// double is bit for bit what that loop produced. <paramref name="order"/> is created on first need.
    /// </summary>
    private double SumLegacyOrder(TermCursor[] on, int m, int doc, ref LegacyOrder? order, double avgT, double avgK, double avgB)
    {
        if (m <= 2)
        {
            // 0 + a == a and a + b == b + a in IEEE arithmetic: the order cannot matter.
            double s = 0;
            for (var i = 0; i < m; i++) s += on[i].ScoreCurrentDoc(_options, avgT, avgK, avgB);
            return s;
        }

        Span<double> parts = m <= 64 ? stackalloc double[m] : new double[m];
        for (var i = 0; i < m; i++) parts[i] = on[i].ScoreCurrentDoc(_options, avgT, avgK, avgB);
        return SumLegacyOrder(on, parts, m, doc, ref order);
    }

    /// <summary>The same with each cursor's score part already computed (<paramref name="parts"/>[i] belongs to <paramref name="on"/>[i]).</summary>
    private static double SumLegacyOrder(TermCursor[] on, ReadOnlySpan<double> parts, int m, int doc, ref LegacyOrder? order)
    {
        if (m <= 2)
        {
            double s = 0;
            for (var i = 0; i < m; i++) s += parts[i];
            return s;
        }

        if (m == 3)
        {
            // Three terms give three possible sums; when they agree the order does not matter (the common case).
            var s01 = parts[0] + parts[1] + parts[2];
            if (s01 == parts[0] + parts[2] + parts[1] && s01 == parts[1] + parts[2] + parts[0]) return s01;
        }

        order ??= new LegacyOrder();
        Span<int> idx = m <= 64 ? stackalloc int[m] : new int[m];
        for (var i = 0; i < m; i++) idx[i] = i;
        for (var i = 1; i < m; i++)
        {
            var key = idx[i];
            var j = i - 1;
            while (j >= 0 && order.Before(on[key], on[idx[j]], doc))
            {
                idx[j + 1] = idx[j];
                j--;
            }

            idx[j + 1] = key;
        }

        double score = 0;
        for (var i = 0; i < m; i++) score += parts[idx[i]];
        return score;
    }

    /// <summary>
    /// The order in which the exhaustive DAAT loop (stable insertion sort by current document, every cursor moved one
    /// posting at a time) holds cursors that sit on the same document. For two cursors it is decided by the largest
    /// document below the current one that is in exactly one of the two posting lists: that list's cursor comes first;
    /// lists equal all the way back keep their query order. Each pair is tracked by a forward merge of the two lists
    /// from where it was last asked (documents are asked in increasing order), so a scan pays at most the two list
    /// lengths per pair, and only for pairs whose order changes a sum.
    /// </summary>
    private sealed class LegacyOrder : IDisposable
    {
        private readonly Dictionary<int, int[]> _docs = new();
        private readonly Dictionary<long, (int Ia, int Ib, int Side)> _pairs = new();

        public bool Before(TermCursor a, TermCursor b, int doc)
        {
            var swap = a.Order > b.Order;
            var lo = swap ? b : a;
            var hi = swap ? a : b;
            var key = ((long)lo.Order << 32) | (uint)hi.Order;
            if (!_pairs.TryGetValue(key, out var st))
            {
                // Usually the two lists differ within a few postings back from the current document.
                for (var k = 1; k <= 16; k++)
                {
                    var pa = a.DocBefore(k);
                    var pb = b.DocBefore(k);
                    if (pa != pb) return pa > pb;
                    if (pa < 0) return a.Order < b.Order;
                }

                // Long common runs (terms in almost every document): from now on a forward merge of the two lists.
                st = default;
            }
            var da = Docs(lo);
            var db = Docs(hi);
            int ia = st.Ia, ib = st.Ib, side = st.Side;
            int na = lo.Df, nb = hi.Df;
            while (true)
            {
                var x = ia < na ? da[ia] : int.MaxValue;
                var y = ib < nb ? db[ib] : int.MaxValue;
                if (x >= doc && y >= doc) break;
                if (x == y) { ia++; ib++; }
                else if (x < y) { side = 1; ia++; }
                else { side = -1; ib++; }
            }

            _pairs[key] = (ia, ib, side);
            var loFirst = side >= 0; // no difference: query order, lo first
            return swap ? !loFirst : loFirst;
        }

        private int[] Docs(TermCursor c)
        {
            if (!_docs.TryGetValue(c.Order, out var arr))
            {
                arr = c.RentAllDocIds();
                _docs[c.Order] = arr;
            }

            return arr;
        }

        public void Dispose()
        {
            foreach (var a in _docs.Values) ArrayPool<int>.Shared.Return(a);
            _docs.Clear();
        }
    }

    /// <summary>
    /// Scores matching documents with the same result as the exhaustive loop (every document of the union, phrases and
    /// filters checked per document): same documents, same scores bit for bit. Faster in three ways: required words and
    /// phrases drive a conjunctive (leapfrog) scan instead of the union; filters are checked only on documents that
    /// match; and with <paramref name="heapLimit"/> &gt; 0 only the top that many are kept, skipping documents and blocks
    /// whose upper bound cannot reach the k-th score (block-max WAND). Returns the k-th score when documents were left
    /// out that way (the caller checks it never needs one), or NaN when every matching document is in
    /// <paramref name="results"/>.
    /// </summary>
    private (double StrictlyBelow, double AtMost) RunExactScan(
        ReadOnlySpan<byte> span,
        TermCursor[] cursors,
        int heapLimit,
        HashSet<int> skipDocIds,
        DocExclusion? excludedDocs,
        RequiredMatcher? required,
        List<FieldFilter>? filters,
        Func<SearchDocument, bool>? userFilter,
        IdGate? idFilter,
        double avgT,
        double avgK,
        double avgB,
        List<CandidateDoc> results,
        int shownNeeded = 0,
        double boostSlack = 0,
        SharedTopK? shared = null,
        double[]? dense = null,
        bool[]? primaryByOrder = null)
    {
        var n = cursors.Length;
        var on = new TermCursor[n];
        var hasFilters = filters is not null || userFilter is not null || idFilter is not null;
        var heap = heapLimit > 0 ? new PriorityQueue<CandidateDoc, MinHeapKey>(LegacyCapacity ? heapLimit + 1 : Math.Min(heapLimit + 1, 16)) : null;
        var full = false;
        var dropped = false; // skipped by an upper bound: final score strictly below theta + boostSlack
        var evicted = false; // fell out of the full top list: final score at most the heap minimum
        var threshold = double.NegativeInfinity;
        var thresholdKey = default(MinHeapKey);
        LegacyOrder? legacy = null;

        // Pruning bound theta: below the heap minimum a document is not in the top list; below the shownNeeded-th best
        // score minus the largest proximity bonus it cannot be shown even boosted (and whatever moves into the top list
        // in its place scores lower still). Left-out documents end below theta + boostSlack: the caller checks it only
        // shows documents above that.
        var theta = double.NegativeInfinity;
        // The same bound for documents that cannot get the proximity bonus (fewer than two proximity terms; only known
        // when primaryByOrder says which cursors are proximity terms): theta0 >= theta.
        var theta0 = double.NegativeInfinity;
        var best = heap is not null && shownNeeded > 0 ? new PriorityQueue<double, double>(shownNeeded + 1) : null;

        void Accept(int doc, double score)
        {
            if (dense is not null)
            {
                // Ranked hybrid scan: every accepted score by document id, nothing is pruned (heap is null).
                dense[doc] = score;
                return;
            }

            if (heap is null)
            {
                results.Add(new CandidateDoc(doc, 0, score));
                return;
            }

            if (score < theta - 1e-9)
            {
                // Below the bound: left out like a document skipped by its upper bound (final < theta + boostSlack).
                dropped = true;
                return;
            }

            var key = new MinHeapKey(score, doc);
            if (!full)
            {
                heap.Enqueue(new CandidateDoc(doc, 0, score), key);
                if (heap.Count == heapLimit)
                {
                    full = true;
                    heap.TryPeek(out _, out thresholdKey);
                    threshold = thresholdKey.Score;
                }
            }
            else
            {
                evicted = true;
                if (key.CompareTo(thresholdKey) > 0)
                {
                    heap.EnqueueDequeue(new CandidateDoc(doc, 0, score), key);
                    heap.TryPeek(out _, out thresholdKey);
                    threshold = thresholdKey.Score;
                }
            }

            if (best is not null)
            {
                if (best.Count < shownNeeded) best.Enqueue(score, score);
                else if (score > best.Peek()) best.EnqueueDequeue(score, score);
            }

            var kthRaw = best is not null && best.Count == shownNeeded ? best.Peek() : double.NegativeInfinity;
            theta = Math.Max(full ? threshold : double.NegativeInfinity, kthRaw - boostSlack);
            theta0 = Math.Max(full ? threshold : double.NegativeInfinity, kthRaw);
            if (shared is not null)
            {
                shared.Offer(score);
                RefreshShared();
            }
        }

        // The k-th best score over all sources (k as the shared list was made with): nothing below it, minus the
        // proximity bonus a document can still get, can be among the k best of the whole store.
        void RefreshShared()
        {
            if (shared is not null)
            {
                var k = shared.Kth;
                if (k - boostSlack > theta) theta = k - boostSlack;
                if (k > theta0) theta0 = k;
            }
        }

        // The bound for a document that can hold fewer than two proximity terms: it gets no bonus, so theta0.
        double ThetaFor(int possiblePrimary) => possiblePrimary >= 2 || primaryByOrder is null ? theta : theta0;
        bool IsPrim(TermCursor c) => primaryByOrder is null || (uint)c.Order < (uint)primaryByOrder.Length && primaryByOrder[c.Order];

        if (required is not null)
        {
            // Upper bound for documents in [t, minLast] from block headers alone; int.MaxValue when nothing can score.
            int SkipBelow(int t)
            {
                while (t != int.MaxValue)
                {
                    double ub = 0;
                    var minLast = int.MaxValue;
                    var pc = 0;
                    for (var i = 0; i < n; i++)
                    {
                        var c = cursors[i];
                        var (bMax, bLast) = c.ShallowBlockMax(t);
                        if (bLast == int.MaxValue) continue;
                        ub += bMax * c.BoundScale;
                        if (IsPrim(c)) pc++;
                        if (bLast < minLast) minLast = bLast;
                    }

                    if (minLast == int.MaxValue) return int.MaxValue;
                    if (!BelowThreshold(ub, LegacyUnionScan ? theta : ThetaFor(pc))) return t;
                    dropped = true;
                    t = minLast + 1;
                }

                return t;
            }

            Span<double> rBound = n <= 64 ? stackalloc double[n] : new double[n];

            // Optional cursors (not required) by upper bound. Once the required terms plus the smallest optional bounds
            // cannot reach the threshold, a document must also hold one of the other (essential) optional terms: the
            // candidates are then the union of the essential lists, intersected with the required conjunction.
            var reqUb = 0.0;
            var reqPrim = 0;
            var optList = new List<TermCursor>(n);
            foreach (var c in cursors)
            {
                if (Array.IndexOf(required.Cursors, c) >= 0)
                {
                    reqUb += c.TermMax * c.BoundScale;
                    if (IsPrim(c)) reqPrim++;
                }
                else
                {
                    optList.Add(c);
                }
            }

            var opt = optList.ToArray();
            Array.Sort(opt, static (a, b) => (a.TermMax * a.BoundScale).CompareTo(b.TermMax * b.BoundScale));
            var optNe = -1; // -1: required-driven; else opt[optNe..] are essential
            var optSeenTheta = double.NaN;
            var optSeenTheta0 = double.NaN;

            void UpdateOptional()
            {
                if (LegacyUnionScan || (theta == optSeenTheta && theta0 == optSeenTheta0)) return;
                optSeenTheta = theta;
                optSeenTheta0 = theta0;
                var acc = reqUb;
                var pc = reqPrim;
                var k = 0;
                var ok = -1;
                while (true)
                {
                    if (!BelowThreshold(acc, ThetaFor(pc))) break;
                    ok = k;
                    if (k == opt.Length) break;
                    acc += opt[k].TermMax * opt[k].BoundScale;
                    if (IsPrim(opt[k])) pc++;
                    k++;
                }

                if (ok > optNe) optNe = ok;
            }

            // The first candidate at or after x: every required term, and (once optional terms are essential) one of them.
            int NextCandidate(int x)
            {
                while (true)
                {
                    x = required.Next(x);
                    if (x == int.MaxValue) return x;
                    if (theta == double.NegativeInfinity) return x;
                    UpdateOptional();
                    if (optNe < 0) return x;
                    if (optNe == opt.Length)
                    {
                        // Not even every term together can reach the threshold.
                        dropped = true;
                        return int.MaxValue;
                    }

                    var e = int.MaxValue;
                    for (var k = optNe; k < opt.Length; k++)
                    {
                        opt[k].AdvanceTo(x);
                        if (opt[k].CurrentDocId < e) e = opt[k].CurrentDocId;
                    }

                    if (e == x) return x;
                    dropped = true;
                    if (e == int.MaxValue) return e;
                    x = e;
                }
            }

            var d = NextCandidate(0);
            while (d != int.MaxValue)
            {
                RefreshShared();
                if (theta > double.NegativeInfinity)
                {
                    var t = SkipBelow(d);
                    if (t != d)
                    {
                        d = t == int.MaxValue ? int.MaxValue : NextCandidate(t);
                        continue;
                    }
                }

                // The cursors on the document (the required ones) are scored first; a cursor behind it is decoded at it
                // only while the exact part plus the block maxima of the others can still reach the threshold.
                var pruned = false;
                if (theta > double.NegativeInfinity && !LegacyUnionScan)
                {
                    var sum = 0.0;
                    var rest = 0.0;
                    var possible = 0;
                    for (var i = 0; i < n; i++)
                    {
                        var c = cursors[i];
                        rBound[i] = -1;
                        if (c.CurrentDocId == d)
                        {
                            sum += c.ScoreCurrentDoc(_options, avgT, avgK, avgB);
                            if (IsPrim(c)) possible++;
                        }
                        else if (c.CurrentDocId < d)
                        {
                            var (bMax, bLast) = c.ShallowBlockMax(d);
                            if (bLast == int.MaxValue) continue;
                            rBound[i] = bMax * c.BoundScale;
                            rest += rBound[i];
                            if (IsPrim(c)) possible++;
                        }
                    }

                    for (var i = 0; i < n && !pruned; i++)
                    {
                        if (BelowThreshold(sum + rest, ThetaFor(possible)))
                        {
                            pruned = true;
                            break;
                        }

                        if (rBound[i] < 0) continue;
                        var c = cursors[i];
                        c.AdvanceTo(d);
                        rest -= rBound[i];
                        if (c.CurrentDocId == d) sum += c.ScoreCurrentDoc(_options, avgT, avgK, avgB);
                        else if (IsPrim(c)) possible--;
                    }
                }

                if (pruned)
                {
                    dropped = true;
                }
                else if (!skipDocIds.Contains(d) &&
                    (excludedDocs is null || !excludedDocs.Contains(d)) &&
                    required.PhrasesMatch() &&
                    (!hasFilters || PassesFilters(span, d, filters, userFilter, idFilter)))
                {
                    var m = 0;
                    for (var i = 0; i < n; i++)
                    {
                        var c = cursors[i];
                        c.AdvanceTo(d);
                        if (c.CurrentDocId == d) on[m++] = c;
                    }

                    if (m > 0)
                    {
                        var score = SumLegacyOrder(on, m, d, ref legacy, avgT, avgK, avgB);
                        if (score > 0) Accept(d, score);
                    }
                }

                var next = d + 1;
                if (theta > double.NegativeInfinity)
                {
                    next = SkipBelow(next);
                }

                d = next == int.MaxValue ? int.MaxValue : NextCandidate(next);
            }
        }
        else if (heap is not null && !LegacyUnionScan && n <= 64)
        {
            // Block-max MaxScore. Cursors sorted by upper bound; the longest prefix whose bounds sum below the threshold
            // is non-essential: a document holding only those terms cannot reach it, so only documents of the other
            // (essential) cursors are candidates. A candidate's essential terms are scored first; each non-essential
            // cursor is decoded at the candidate only while the exact part plus the block maxima of the rest can still
            // reach the threshold. Scores are summed in the legacy order, so every accepted score is the same double.
            Span<int> byUb = stackalloc int[n];
            Span<double> ub = stackalloc double[n];
            Span<double> parts = stackalloc double[n];
            Span<double> nb = stackalloc double[n];
            Span<bool> prim = stackalloc bool[n];
            Span<bool> canHold = stackalloc bool[n];
            Span<int> partDoc = stackalloc int[n];
            for (var i = 0; i < n; i++)
            {
                partDoc[i] = -1;
                byUb[i] = i;
                ub[i] = cursors[i].TermMax * cursors[i].BoundScale;
                prim[i] = primaryByOrder is null || (uint)cursors[i].Order < (uint)primaryByOrder.Length && primaryByOrder[cursors[i].Order];
            }

            for (var i = 1; i < n; i++)
            {
                var key = byUb[i];
                var j = i - 1;
                while (j >= 0 && ub[byUb[j]] > ub[key])
                {
                    byUb[j + 1] = byUb[j];
                    j--;
                }

                byUb[j + 1] = key;
            }

            var ne = 0; // cursors byUb[0..ne) are non-essential
            var nePrim = 0;
            var neBound = 0.0;
            var seenTheta = double.NaN;
            var seenTheta0 = double.NaN;
            while (true)
            {
                RefreshShared();
                if (theta != seenTheta || theta0 != seenTheta0)
                {
                    // Thresholds only grow, so the non-essential prefix only grows.
                    seenTheta = theta;
                    seenTheta0 = theta0;
                    while (ne < n)
                    {
                        var idx = byUb[ne];
                        var acc = neBound + ub[idx];
                        var pc = nePrim + (prim[idx] ? 1 : 0);
                        if (!BelowThreshold(acc, ThetaFor(pc))) break;
                        neBound = acc;
                        nePrim = pc;
                        ne++;
                    }
                }

                var d = int.MaxValue;
                for (var k = ne; k < n; k++)
                {
                    var cd = cursors[byUb[k]].CurrentDocId;
                    if (cd < d) d = cd;
                }

                if (d == int.MaxValue)
                {
                    // Documents left only in non-essential lists were never candidates.
                    for (var k = 0; k < ne; k++)
                    {
                        if (cursors[byUb[k]].CurrentDocId != int.MaxValue)
                        {
                            dropped = true;
                            break;
                        }
                    }

                    break;
                }

                if (theta > double.NegativeInfinity && ne < n)
                {
                    // Block maxima of the essential cursors bound every document up to the first of their block ends.
                    var ubB = neBound;
                    var pc = nePrim;
                    var minLast = int.MaxValue;
                    for (var k = ne; k < n; k++)
                    {
                        var idx = byUb[k];
                        var (bMax, bLast) = cursors[idx].ShallowBlockMax(d);
                        if (bLast == int.MaxValue) continue;
                        ubB += bMax * cursors[idx].BoundScale;
                        if (prim[idx]) pc++;
                        if (bLast < minLast) minLast = bLast;
                    }

                    if (BelowThreshold(ubB, ThetaFor(pc)))
                    {
                        dropped = true;
                        var next = minLast == int.MaxValue ? int.MaxValue : minLast + 1;
                        for (var k = ne; k < n; k++) cursors[byUb[k]].AdvanceTo(next);
                        continue;
                    }
                }

                // The candidate: exact parts of the cursors on it, bounds of the non-essential ones behind it.
                var sum = 0.0;
                var present = 0;
                for (var k = ne; k < n; k++)
                {
                    var idx = byUb[k];
                    if (cursors[idx].CurrentDocId == d)
                    {
                        parts[idx] = cursors[idx].ScoreCurrentDoc(_options, avgT, avgK, avgB);
                        partDoc[idx] = d;
                        sum += parts[idx];
                        if (prim[idx]) present++;
                    }
                }

                var pruned = false;
                if (ne > 0)
                {
                    var rest = 0.0;
                    var possible = present;
                    for (var k = 0; k < ne; k++)
                    {
                        var idx = byUb[k];
                        var c = cursors[idx];
                        double b;
                        var can = true;
                        if (c.CurrentDocId == d) b = ub[idx];
                        else if (c.CurrentDocId > d)
                        {
                            b = 0;
                            can = false;
                        }
                        else
                        {
                            var (bMax, bLast) = c.ShallowBlockMax(d);
                            can = bLast != int.MaxValue;
                            b = can ? bMax * c.BoundScale : 0;
                        }

                        nb[k] = b;
                        canHold[k] = can;
                        rest += b;
                        if (can && prim[idx]) possible++;
                    }

                    if (BelowThreshold(sum + rest, ThetaFor(possible)))
                    {
                        pruned = true;
                    }
                    else
                    {
                        for (var k = ne - 1; k >= 0; k--)
                        {
                            if (!canHold[k]) continue;
                            var idx = byUb[k];
                            var c = cursors[idx];
                            c.AdvanceTo(d);
                            rest -= nb[k];
                            if (c.CurrentDocId == d)
                            {
                                parts[idx] = c.ScoreCurrentDoc(_options, avgT, avgK, avgB);
                                partDoc[idx] = d;
                                sum += parts[idx];
                            }
                            else if (prim[idx])
                            {
                                possible--;
                            }

                            if (k > 0 && BelowThreshold(sum + rest, ThetaFor(possible)))
                            {
                                pruned = true;
                                break;
                            }
                        }
                    }
                }

                if (pruned)
                {
                    dropped = true;
                }
                else if (!skipDocIds.Contains(d) &&
                         (excludedDocs is null || !excludedDocs.Contains(d)) &&
                         (!hasFilters || PassesFilters(span, d, filters, userFilter, idFilter)))
                {
                    var m = 0;
                    for (var i = 0; i < n; i++)
                    {
                        if (cursors[i].CurrentDocId == d)
                        {
                            on[m] = cursors[i];
                            nb[m] = partDoc[i] == d ? parts[i] : cursors[i].ScoreCurrentDoc(_options, avgT, avgK, avgB);
                            m++;
                        }
                    }

                    var score = SumLegacyOrder(on, nb[..m], m, d, ref legacy);
                    if (score > 0) Accept(d, score);
                }

                // Every cursor on the candidate moves past it (non-essential ones too, so a cursor left behind at the end
                // marks documents that were never candidates).
                for (var i = 0; i < n; i++)
                {
                    if (cursors[i].CurrentDocId == d) cursors[i].MoveNext();
                }
            }
        }
        else
        {
            var active = n;
            while (true)
            {
                RefreshShared();
                for (var i = 1; i < active; i++)
                {
                    var key = cursors[i];
                    var doc = key.CurrentDocId;
                    var j = i - 1;
                    while (j >= 0 && cursors[j].CurrentDocId > doc)
                    {
                        cursors[j + 1] = cursors[j];
                        j--;
                    }

                    cursors[j + 1] = key;
                }

                while (active > 0 && cursors[active - 1].CurrentDocId == int.MaxValue) active--;
                if (active == 0) break;

                var pivot = 0;
                var pruning = theta > double.NegativeInfinity;
                if (pruning)
                {
                    pivot = -1;
                    double acc = 0;
                    for (var i = 0; i < active; i++)
                    {
                        acc += cursors[i].TermMax * cursors[i].BoundScale;
                        if (!BelowThreshold(acc, theta))
                        {
                            pivot = i;
                            break;
                        }
                    }

                    if (pivot < 0)
                    {
                        dropped = true;
                        break;
                    }
                }

                var pivotDoc = cursors[pivot].CurrentDocId;
                while (pivot + 1 < active && cursors[pivot + 1].CurrentDocId == pivotDoc) pivot++;

                if (pruning)
                {
                    double ub = 0;
                    var minLast = int.MaxValue;
                    for (var i = 0; i <= pivot; i++)
                    {
                        var (bMax, bLast) = cursors[i].ShallowBlockMax(pivotDoc);
                        ub += bMax * cursors[i].BoundScale;
                        if (bLast < minLast) minLast = bLast;
                    }

                    if (BelowThreshold(ub, theta))
                    {
                        // Nothing in [pivotDoc, minLast] can reach the threshold, nor anything before pivotDoc.
                        dropped = true;
                        var next = minLast == int.MaxValue ? int.MaxValue : minLast + 1;
                        if (pivot + 1 < active && cursors[pivot + 1].CurrentDocId < next) next = cursors[pivot + 1].CurrentDocId;
                        if (next <= pivotDoc) next = pivotDoc + 1;
                        for (var i = 0; i <= pivot; i++) cursors[i].AdvanceTo(next);
                        continue;
                    }
                }

                if (cursors[0].CurrentDocId == pivotDoc)
                {
                    if (!skipDocIds.Contains(pivotDoc) &&
                        (excludedDocs is null || !excludedDocs.Contains(pivotDoc)) &&
                        (!hasFilters || PassesFilters(span, pivotDoc, filters, userFilter, idFilter)))
                    {
                        for (var i = 0; i <= pivot; i++) on[i] = cursors[i];
                        var score = SumLegacyOrder(on, pivot + 1, pivotDoc, ref legacy, avgT, avgK, avgB);
                        if (score > 0) Accept(pivotDoc, score);
                    }

                    for (var i = 0; i <= pivot; i++) cursors[i].MoveNext();
                }
                else
                {
                    // Only while pruning: documents before pivotDoc hold only terms whose maxima sum below theta.
                    dropped = true;
                    for (var i = 0; i < pivot && cursors[i].CurrentDocId < pivotDoc; i++) cursors[i].AdvanceTo(pivotDoc);
                }
            }
        }

        legacy?.Dispose();
        if (heap is not null)
        {
            while (heap.Count > 0) results.Add(heap.Dequeue());
        }

        return (dropped ? theta + boostSlack : double.NaN, evicted ? threshold : double.NaN);
    }

    /// <summary>
    /// Required words (+word) and phrases of a query as one conjunction: a cursor per distinct required term, advanced
    /// leapfrog style (rarest first), plus the positional check of each multi-word phrase on the current document.
    /// Matches exactly what <see cref="MatchesAllPositivePhrases"/> accepts.
    /// </summary>
    private sealed class RequiredMatcher : IDisposable
    {
        private readonly TermCursor[][] _phrases;
        private readonly List<TermCursor> _owned;

        private RequiredMatcher(TermCursor[] cursors, TermCursor[][] phrases, bool impossible, List<TermCursor> owned)
        {
            Cursors = cursors;
            _phrases = phrases;
            Impossible = impossible;
            _owned = owned;
        }

        /// <summary>Distinct required term cursors, rarest first.</summary>
        public TermCursor[] Cursors { get; }

        /// <summary>A required term is not in the index: nothing can match.</summary>
        public bool Impossible { get; }

        /// <param name="shared">Scoring cursors to reuse for the same terms (decoded once; they only ever move forward together).</param>
        public static RequiredMatcher Create(SegmentSearchIndex index, ReadOnlySpan<byte> span, List<string> phrases, TermCursor[]? shared = null)
        {
            var byTid = new Dictionary<int, TermCursor>();
            var owned = new List<TermCursor>();
            var sharedByTid = new Dictionary<int, TermCursor>();
            if (shared is not null)
            {
                foreach (var c in shared) sharedByTid.TryAdd(c.TermId, c);
            }

            var multi = new List<TermCursor[]>();
            foreach (var phrase in phrases)
            {
                var terms = index.PhrasePrimaryTerms(phrase);
                if (terms.Length == 0) continue;
                var seq = new TermCursor[terms.Length];
                for (var i = 0; i < terms.Length; i++)
                {
                    var tid = index.LookupTermId(span, terms[i]);
                    if (tid < 0)
                    {
                        foreach (var c in owned) c.Dispose();
                        return new RequiredMatcher([], [], impossible: true, []);
                    }

                    if (!byTid.TryGetValue(tid, out var cur))
                    {
                        if (!sharedByTid.TryGetValue(tid, out cur))
                        {
                            cur = new TermCursor(span, index._header, tid, 1.0, 1.0, index.ReadTermMeta(span, tid)) { Order = int.MaxValue };
                            owned.Add(cur);
                        }

                        byTid[tid] = cur;
                    }

                    seq[i] = cur;
                }

                if (seq.Length > 1) multi.Add(seq);
            }

            var cursors = byTid.Values.ToArray();
            Array.Sort(cursors, static (a, b) => a.Df != b.Df ? a.Df.CompareTo(b.Df) : a.TermId.CompareTo(b.TermId));
            return new RequiredMatcher(cursors, multi.ToArray(), impossible: false, owned);
        }

        /// <summary>The first document at or after <paramref name="target"/> holding every required term (int.MaxValue when none).</summary>
        public int Next(int target)
        {
            var c0 = Cursors[0];
            c0.AdvanceTo(target);
            var cand = c0.CurrentDocId;
            var i = 1;
            while (cand != int.MaxValue)
            {
                if (i == Cursors.Length) return cand;
                var c = Cursors[i];
                c.AdvanceTo(cand);
                if (c.CurrentDocId == cand)
                {
                    i++;
                    continue;
                }

                cand = c.CurrentDocId;
                if (cand == int.MaxValue) break;
                c0.AdvanceTo(cand);
                cand = c0.CurrentDocId;
                i = 1;
            }

            return int.MaxValue;
        }

        /// <summary>True when there is a phrase of two or more words (else <see cref="PhrasesMatch"/> is always true).</summary>
        public bool HasPhrases => _phrases.Length > 0;

        /// <summary>Every multi-word phrase occurs in order in the document <see cref="Next"/> returned.</summary>
        public bool PhrasesMatch()
        {
            foreach (var seq in _phrases)
            {
                if (!CheckPhraseAlignedAtCursors(seq)) return false;
            }

            return true;
        }

        public void Dispose()
        {
            foreach (var c in _owned) c.Dispose();
        }
    }

    private (List<(string Term, string[] Matches)> Own, Dictionary<string, double> Weights, List<string> PositivePrimaryTerms, List<string> ConceptAdditions) ExpandQuery(
        ReadOnlySpan<byte> span,
        ParsedQuery parsed,
        GlobalSearchStats? globalStats)
    {
        var weights = new Dictionary<string, double>(StringComparer.Ordinal);
        var own = new List<(string Term, string[] Matches)>();
        var positivePrimary = new List<string>();
        var conceptAdditions = new List<string>();

        void AddWeight(string t, double w)
        {
            if (w > weights.GetValueOrDefault(t))
            {
                weights[t] = w;
            }
        }

        foreach (var (raw, term) in QueryMemo.Tokens(parsed.PositiveText, _options.Normalize, Mode).DistinctBy(static t => t.Term).Take(64))
        {
            var termExists = LookupTermId(span, term) >= 0 ||
                             (globalStats is not null && globalStats.GlobalDf.GetValueOrDefault(term) > 0);
            var typo = _options.Typos
                       && !termExists
                       && raw.Length >= 4
                       && raw.Length <= 24
                       && raw.All(char.IsLetter)
                       && _domain.SynonymsOf(term).Length == 0;

            string[] matches = typo
                ? [term, .. (globalStats?.TypoPicks is { } picks && picks.TryGetValue(raw, out var global) ? global : SymSpellCorrections(span, raw))]
                : [term];
            own.Add((term, matches));
            positivePrimary.Add(term);

            AddWeight(term, 1.0);
            for (var i = 1; i < matches.Length; i++)
            {
                AddWeight(matches[i], _options.TypoWeight);
            }
        }

        // Prefix wildcards (token*)
        foreach (var prefix in parsed.PrefixTerms)
        {
            var lowerPrefix = prefix.ToLowerInvariant();
            foreach (var (term, _) in ExpandVocabPrefix(span, lowerPrefix, 24))
            {
                AddWeight(term, 0.9);
            }
        }

        if (_options.Synonyms)
        {
            foreach (var (t, w) in weights.ToList())
            {
                bool needSyn;
                if (globalStats is not null)
                {
                    var gdf = globalStats.GlobalDf.GetValueOrDefault(t);
                    var gidf = gdf <= 0
                        ? _options.SynonymMinIdf
                        : Math.Log(1.0 + Math.Max(0.0, globalStats.TotalDocs - gdf + 0.5) / (gdf + 0.5));
                    needSyn = gdf <= 0 || gidf >= _options.SynonymMinIdf;
                }
                else
                {
                    var tid = LookupTermId(span, t);
                    needSyn = tid < 0 || ComputeIdf(span, tid) >= _options.SynonymMinIdf;
                }

                if (needSyn)
                {
                    foreach (var s in _domain.SynonymsOf(t))
                    {
                        AddWeight(s, w * _options.SynonymWeight);
                    }
                }
            }
        }

        if (_options.ConceptWeight > 0 && _domain.Concepts.Count > 0)
        {
            var have = own.Select(static o => o.Term).ToHashSet(StringComparer.Ordinal);
            foreach (var (when, add) in _domain.Concepts)
            {
                if (when.Length >= _options.ConceptMinWords && when.All(have.Contains))
                {
                    foreach (var t in add)
                    {
                        AddWeight(t, _options.ConceptWeight);
                        if (!conceptAdditions.Contains(t, StringComparer.Ordinal))
                        {
                            conceptAdditions.Add(t);
                        }
                    }
                }
            }
        }

        return (own, weights, positivePrimary, conceptAdditions);
    }

    /// <param name="all">When given, receives every candidate within edit distance (term, distance) before the best three are picked.</param>
    private IEnumerable<string> SymSpellCorrections(ReadOnlySpan<byte> span, string raw, Dictionary<string, int>? all = null)
    {
        if (_header.VocabCount == 0)
        {
            return [];
        }

        SymTable? lazy = null;
        if (_header.SymBucketCount == 0)
        {
            // Written without a table (BuildSymSpellTable false): typo tolerance is off unless the host asked for the
            // table to be built in memory on first use.
            if (!_header.NoSymTable || !_options.LazySymSpell)
            {
                return [];
            }

            lazy = GetLazySymTable(span);
            if (lazy.BucketCount == 0)
            {
                return [];
            }
        }

        // The delete-neighborhood probe is O(len^2); the SymSpell vocab only stores words up to
        // 22 chars, so longer tokens can never match within edit distance two and must be skipped.
        if (raw.Length > 24)
        {
            return [];
        }

        var max = raw.Length >= 8 ? 2 : 1;
        var seenVocab = new HashSet<int>();

        var rawSpan = raw.AsSpan();
        ProbeSymHash(span, Varint.Fnv1a64(rawSpan), seenVocab, rawSpan, -1, -1, lazy);
        for (var i = 0; i < rawSpan.Length; i++)
        {
            ProbeSymHash(span, Varint.Fnv1a64WithSkip(rawSpan, i), seenVocab, rawSpan, i, -1, lazy);
            if (max >= 2)
            {
                for (var j = i + 1; j < rawSpan.Length; j++)
                {
                    ProbeSymHash(span, Varint.Fnv1a64WithSkip(rawSpan, i, j), seenVocab, rawSpan, i, j, lazy);
                }
            }
        }

        if (seenVocab.Count == 0)
        {
            return [];
        }

        var candidates = new Dictionary<string, (int Dist, int Df)>(StringComparer.Ordinal);
        Span<char> charBuf = stackalloc char[128];

        foreach (var vid in seenVocab)
        {
            var vocabUtf8 = GetVocabUtf8(span, vid, out var tid, out _);
            if (tid < 0 || vocabUtf8.Length == 0 || vocabUtf8.Length > 128) continue;

            var charLen = Encoding.UTF8.GetChars(vocabUtf8, charBuf);
            var wordSpan = charBuf[..charLen];
            if (wordSpan.Length < 3 || Math.Abs(wordSpan.Length - rawSpan.Length) > max) continue;

            var d = FastEditDistance.OsaDistance(wordSpan, rawSpan, max);
            if (d > max) continue;

            var term = GetTermString(span, tid);
            var df = ReadTermMeta(span, tid).Df;
            if (!candidates.TryGetValue(term, out var prev) || d < prev.Dist)
            {
                candidates[term] = (d, df);
            }
        }

        if (all is not null)
        {
            foreach (var (t, v) in candidates) all[t] = v.Dist;
        }

        return candidates
            .OrderBy(static c => c.Value.Dist)
            .ThenByDescending(static c => c.Value.Df)
            .ThenBy(static c => c.Key, StringComparer.Ordinal)
            .Take(3)
            .Select(static c => c.Key);
    }

    private SymTable? _lazySym;
    private readonly object _lazySymLock = new();

    /// <summary>
    /// The SymSpell table of a segment written without one, built from its vocabulary on first use by the same code
    /// the builder runs, so the table is byte-identical to a stored one. Thread-safe; built once.
    /// </summary>
    private SymTable GetLazySymTable(ReadOnlySpan<byte> span)
    {
        var t = Volatile.Read(ref _lazySym);
        if (t is not null) return t;
        lock (_lazySymLock)
        {
            if (_lazySym is { } done) return done;

            string? sidecar = null;
            ulong sidecarKey = 0;
            if (_options.PersistLazySymSpell && _path is not null)
            {
                var vi = _header.Section(SegmentSection.VocabIndex);
                var vb = _header.Section(SegmentSection.VocabBytes);
                sidecar = SymSidecar.PathFor(_path);
                sidecarKey = SymSidecar.KeyOf(span.Slice((int)vi.Offset, (int)vi.Length), span.Slice((int)vb.Offset, (int)vb.Length), _buffer.Length);
                if (SymSidecar.TryLoad(sidecar, sidecarKey) is { } cached)
                {
                    Volatile.Write(ref _lazySym, cached);
                    return cached;
                }
            }

            var n = _header.VocabCount;
            var words = new string[n];
            var counts = new int[n];
            var eligible = new List<int>(n);
            for (var vid = 0; vid < n; vid++)
            {
                var utf8 = GetVocabUtf8(span, vid, out var tid, out var count);
                words[vid] = Encoding.UTF8.GetString(utf8);
                counts[vid] = count;
                if (SymTableBuilder.IsEligible(tid, words[vid])) eligible.Add(vid);
            }

            var built = SymTableBuilder.Build(words, counts, eligible, null);
            if (sidecar is not null && built.BucketCount > 0)
            {
                SymSidecar.TrySave(sidecar, sidecarKey, built);
            }

            Volatile.Write(ref _lazySym, built);
            return built;
        }
    }

    private void ProbeSymHash(ReadOnlySpan<byte> span, ulong h, HashSet<int> seenVocab, ReadOnlySpan<char> raw, int skip1, int skip2, SymTable? lazy)
    {
        if (_header.Version >= 3)
        {
            ProbeSymHashV3(span, h, seenVocab, raw, skip1, skip2, lazy);
            return;
        }

        var bucketIdx = BinarySearchSymBucket(span, h);
        if (bucketIdx < 0) return;

        var bucketSec = _header.Section(SegmentSection.SymBuckets);
        var bOff = (int)bucketSec.Offset + bucketIdx * 16;
        var poolOffset = BinaryPrimitives.ReadInt32LittleEndian(span[(bOff + 8)..]);
        var poolCount = BinaryPrimitives.ReadInt32LittleEndian(span[(bOff + 12)..]);

        var poolSec = _header.Section(SegmentSection.SymPool);
        var basePool = (int)poolSec.Offset + poolOffset * 4;
        for (var i = 0; i < poolCount; i++)
        {
            var vid = BinaryPrimitives.ReadInt32LittleEndian(span[(basePool + i * 4)..]);
            seenVocab.Add(vid);
        }
    }

    private List<(string Term, int Df)> ExpandVocabPrefix(ReadOnlySpan<byte> span, string lowerPrefix, int limit)
    {
        if (_header.VocabCount == 0) return [];

        Span<byte> prefixUtf8 = stackalloc byte[Math.Min(256, Encoding.UTF8.GetMaxByteCount(lowerPrefix.Length))];
        var pLen = Encoding.UTF8.GetBytes(lowerPrefix, prefixUtf8);
        var pSlice = prefixUtf8[..pLen];

        int lo = 0, hi = _header.VocabCount - 1, start = _header.VocabCount;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var w = GetVocabUtf8(span, mid, out _, out _);
            if (w.SequenceCompareTo(pSlice) >= 0)
            {
                start = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        var terms = new Dictionary<int, int>();
        for (var i = start; i < _header.VocabCount; i++)
        {
            var w = GetVocabUtf8(span, i, out var tid, out _);
            if (!w.StartsWith(pSlice)) break;
            if (tid >= 0)
            {
                var df = ReadTermMeta(span, tid).Df;
                terms.TryAdd(tid, df);
            }

            if (terms.Count >= limit * 2) break;
        }

        var orderedTerms = terms
            .OrderByDescending(static p => p.Value)
            .ThenBy(static p => p.Key)
            .Take(limit);
        var result = new List<(string Term, int Df)>(limit);
        foreach (var p in orderedTerms)
        {
            result.Add((GetTermString(span, p.Key), p.Value));
        }

        return result;
    }

    private Dictionary<int, (int Tier, double Boost)> CollectExactMatches(ReadOnlySpan<byte> span, string positiveText)
    {
        var map = new Dictionary<int, (int Tier, double Boost)>();
        if (string.IsNullOrWhiteSpace(positiveText) || _header.ExactKeyCount == 0)
        {
            return map;
        }

        var mode = Mode;
        var q = TextAnalyzer.Norm(positiveText, mode);
        foreach (var key in new[] { q, TextAnalyzer.Stem(q, mode) }.Distinct(StringComparer.Ordinal))
        {
            if (key.Length == 0) continue;
            var docs = LookupExactPostings(span, key);
            foreach (var d in docs)
            {
                if (map.ContainsKey(d)) continue;
                var kind = DecodeKind(span, d);
                map[d] = (_domain.GetKindRank(kind), _options.ExactQuery);
            }
        }

        var parts = TextAnalyzer.Words(positiveText, mode).ToList();
        if (parts.Count >= 2)
        {
            var idWords = parts
                .Where(static w => w.Skip(1).Any(char.IsUpper) || w.Contains('.') || w.Contains('_'))
                .Select(w => TextAnalyzer.Norm(w, mode))
                .Distinct(StringComparer.Ordinal);

            foreach (var w in idWords)
            {
                if (w.Length == 0) continue;
                foreach (var d in LookupExactPostings(span, w))
                {
                    if (map.TryGetValue(d, out var prev))
                    {
                        map[d] = (prev.Tier, prev.Boost + _options.ExactWord);
                    }
                    else
                    {
                        map[d] = (0, _options.ExactWord);
                    }
                }
            }
        }

        return map;
    }

    /// <summary>Tests: build every excluded-document set up front as before S12 (no skipping).</summary>
    internal static bool EagerExclusion { get; set; }

    /// <summary>
    /// The documents a query's -terms and -"phrases" exclude. Phrases are expanded into a set as before; a -term is not:
    /// it keeps a cursor on its posting list and answers <see cref="Contains"/> by skipping to the document asked about,
    /// so the blocks of a common term that the scan never visits are never decoded. Scans ask in increasing order; an
    /// earlier document than the last asked rewinds the cursors, so any order is correct (only slower). Not thread
    /// safe: <see cref="Materialize"/> first when several threads ask.
    /// </summary>
    private sealed class DocExclusion : IDisposable
    {
        private HashSet<int>? _set;
        private List<TermCursor>? _terms;
        private int _last = -1;

        public HashSet<int> Set => _set ??= new HashSet<int>();

        public void AddTerm(TermCursor c) => (_terms ??= new List<TermCursor>()).Add(c);

        /// <summary>Non-zero exactly when some document is excluded.</summary>
        public int Count => (_set?.Count ?? 0) + (_terms?.Count ?? 0);

        /// <summary>The excluded documents are exactly one term's posting list (its cursor not yet moved).</summary>
        public TermCursor? SingleUnmovedTerm =>
            (_set is null || _set.Count == 0) && _terms is { Count: 1 } t && _last < 0 ? t[0] : null;

        public bool Contains(int doc)
        {
            if (_terms is { } terms)
            {
                if (doc < _last)
                {
                    foreach (var c in terms) c.Reset();
                }

                _last = doc;
                foreach (var c in terms)
                {
                    c.AdvanceTo(doc);
                    if (c.CurrentDocId == doc) return true;
                }
            }

            return _set is not null && _set.Contains(doc);
        }

        /// <summary>Turns the term cursors into plain set members (readable from several threads afterwards).</summary>
        public DocExclusion Materialize()
        {
            if (_terms is { } terms)
            {
                var set = Set;
                foreach (var c in terms)
                {
                    c.Reset();
                    while (c.CurrentDocId != int.MaxValue)
                    {
                        set.Add(c.CurrentDocId);
                        c.MoveNext();
                    }

                    c.Dispose();
                }

                _terms = null;
            }

            return this;
        }

        public void Dispose()
        {
            if (_terms is { } terms)
            {
                foreach (var c in terms) c.Dispose();
                _terms = null;
            }
        }
    }

    private DocExclusion? ComputeExcludedDocs(ReadOnlySpan<byte> span, ParsedQuery parsed)
    {
        if (parsed.NegativeTerms.Count == 0 && parsed.NegativePhrases.Count == 0)
        {
            return null;
        }

        var excluded = new DocExclusion();
        var seen = new HashSet<int>();
        foreach (var neg in parsed.NegativeTerms)
        {
            foreach (var term in TextAnalyzer.Terms(neg, _options.Normalize, Mode))
            {
                var tid = LookupTermId(span, term);
                if (tid < 0 || !seen.Add(tid)) continue;
                var meta = ReadTermMeta(span, tid);
                if (meta.Df <= 0 || meta.BlockCount <= 0) continue;
                excluded.AddTerm(new TermCursor(span, _header, tid, 1.0, 1.0, meta));
            }
        }

        foreach (var phrase in parsed.NegativePhrases)
        {
            CollectPhraseDocs(span, phrase, excluded.Set);
        }

        return EagerExclusion ? excluded.Materialize() : excluded;
    }

    private static List<string> CollectRequiredPhraseTerms(ReadOnlySpan<byte> span, ParsedQuery parsed)
    {
        // Note: phrase terms are already part of PositiveText, so Weights already contains them.
        return [];
    }

    private void CollectPhraseDocs(ReadOnlySpan<byte> span, string phrase, HashSet<int> dest)
    {
        var phraseTerms = PhrasePrimaryTerms(phrase);
        if (phraseTerms.Length == 0) return;

        if (phraseTerms.Length == 1)
        {
            var tid = LookupTermId(span, phraseTerms[0]);
            if (tid >= 0) CollectAllDocsForTerm(span, tid, dest);
            return;
        }

        var tids = new int[phraseTerms.Length];
        for (var i = 0; i < phraseTerms.Length; i++)
        {
            tids[i] = LookupTermId(span, phraseTerms[i]);
            if (tids[i] < 0) return;
        }

        var cursors = new TermCursor[tids.Length];
        for (var i = 0; i < tids.Length; i++)
        {
            var m = ReadTermMeta(span, tids[i]);
            cursors[i] = new TermCursor(span, _header, tids[i], 1.0, 1.0, m);
        }

        try
        {
            var doc = 0;
            while (doc < _header.DocCount)
            {
                var maxDoc = -1;
                var allSame = true;
                for (var i = 0; i < cursors.Length; i++)
                {
                    cursors[i].AdvanceTo(doc);
                    if (cursors[i].CurrentDocId == int.MaxValue) return;
                    if (cursors[i].CurrentDocId > maxDoc) maxDoc = cursors[i].CurrentDocId;
                    if (i > 0 && cursors[i].CurrentDocId != cursors[0].CurrentDocId) allSame = false;
                }

                if (!allSame)
                {
                    doc = maxDoc;
                    continue;
                }

                if (CheckPhraseAlignedAtCursors(cursors))
                {
                    dest.Add(cursors[0].CurrentDocId);
                }

                doc = cursors[0].CurrentDocId + 1;
            }
        }
        finally
        {
            foreach (var c in cursors) c.Dispose();
        }
    }

    private bool MatchesAllPositivePhrases(ReadOnlySpan<byte> span, int docId, List<string> phrases)
    {
        foreach (var phrase in phrases)
        {
            var terms = PhrasePrimaryTerms(phrase);
            if (terms.Length == 0) continue;

            if (terms.Length == 1)
            {
                var tid = LookupTermId(span, terms[0]);
                if (tid < 0 || !TermContainsDoc(span, tid, docId)) return false;
                continue;
            }

            var cursors = new TermCursor[terms.Length];
            var valid = true;
            try
            {
                for (var i = 0; i < terms.Length; i++)
                {
                    var tid = LookupTermId(span, terms[i]);
                    if (tid < 0) { valid = false; break; }
                    cursors[i] = new TermCursor(span, _header, tid, 1.0, 1.0, ReadTermMeta(span, tid));
                    cursors[i].AdvanceTo(docId);
                    if (cursors[i].CurrentDocId != docId) { valid = false; break; }
                }

                if (!valid || !CheckPhraseAlignedAtCursors(cursors)) return false;
            }
            finally
            {
                foreach (var c in cursors) c?.Dispose();
            }
        }

        return true;
    }

    private string[] PhrasePrimaryTerms(string phrase)
    {
        if (!_options.Normalize)
        {
            // Without normalisation the index holds the lower-cased words themselves at consecutive positions (no stems,
            // no stop words dropped), so a phrase or +word must be looked up the same way.
            return TextAnalyzer.Terms(phrase, normalize: false, Mode).ToArray();
        }

        var list = new List<string>();
        var mode = Mode;
        foreach (var word in TextAnalyzer.Words(phrase, mode))
        {
            foreach (var part in TextAnalyzer.Parts(word))
            {
                var lower = TextAnalyzer.Lower(part, mode);
                if (!TextAnalyzer.IsStopWord(lower))
                {
                    list.Add(TextAnalyzer.Stem(lower, mode));
                }
            }
        }

        return list.ToArray();
    }

    private static bool CheckPhraseAlignedAtCursors(TermCursor[] cursors)
    {
        var p0 = cursors[0].CurrentPositions();
        if (p0.Length == 0) return false;

        foreach (var startPos in p0)
        {
            var matched = true;
            for (var k = 1; k < cursors.Length; k++)
            {
                if (!ContainsPos(cursors[k].CurrentPositions(), startPos + k))
                {
                    matched = false;
                    break;
                }
            }

            if (matched) return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ContainsPos(ReadOnlySpan<int> positions, int target)
    {
        for (var i = 0; i < positions.Length; i++)
        {
            if (positions[i] == target) return true;
            if (positions[i] > target) return false;
        }

        return false;
    }

    /// <summary>
    /// Adds the proximity bonus to the top candidates. With <paramref name="skipRank"/> &gt; 0, a tier-0 candidate whose
    /// score plus the largest bonus stays below the skipRank-th best tier-0 score is left unboosted (it cannot reach
    /// that rank); returns that score when it skipped any, so the caller shows nothing below it, else NaN.
    /// </summary>
    private double ApplyProximityBoost(ReadOnlySpan<byte> span, List<CandidateDoc> candidates, List<string> primaryTerms, int top, int skipRank = 0, GlobalSearchStats? globalStats = null, SharedTopK? shared = null)
    {
        if (primaryTerms.Count < 2 || candidates.Count == 0) return double.NaN;

        // At most the first 8 query terms count. Under global statistics those are the first 8 terms the whole store
        // has (not this segment), so a segment scores a document as one segment holding all of them would.
        var tidList = new List<int>(8);
        var present = 0;
        foreach (var t in primaryTerms)
        {
            if (globalStats is not null)
            {
                if (globalStats.GlobalDf.GetValueOrDefault(t) <= 0) continue;
                present++;
            }

            var id = LookupTermId(span, t);
            if (id >= 0 && !tidList.Contains(id))
            {
                tidList.Add(id);
                if (globalStats is null && tidList.Count == 8) break;
            }

            if (globalStats is not null && present == 8) break;
        }

        if (tidList.Count < 2) return double.NaN;

        // Sort top candidates descending to only load positions for at most top 40
        candidates.Sort(static (a, b) =>
        {
            var cmp = b.Tier.CompareTo(a.Tier);
            if (cmp != 0) return cmp;
            cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.DocId.CompareTo(b.DocId);
        });

        var limit = Math.Min(Math.Max(128, top * 8), candidates.Count);
        var cursors = new TermCursor[tidList.Count];
        for (var i = 0; i < tidList.Count; i++)
        {
            cursors[i] = new TermCursor(span, _header, tidList[i], 1.0, 1.0, ReadTermMeta(span, tidList[i]));
        }

        var skipped = false;
        try
        {
            // Visit the top `limit` candidates in strictly ascending DocId order so each TermCursor
            // makes a single monotonic forward pass without needing resets or skipping resets on continue.
            var skipBelow = double.NegativeInfinity;
            if (skipRank > 0)
            {
                var seen = 0;
                for (var i = 0; i < candidates.Count; i++)
                {
                    if (candidates[i].Tier == 0 && ++seen == skipRank)
                    {
                        skipBelow = candidates[i].Score;
                        break;
                    }
                }

                // The k-th best score of all sources is never below this segment's own.
                if (shared is not null && shared.Kth > skipBelow)
                {
                    skipBelow = shared.Kth;
                }
            }

            var evalList = new List<int>(limit);
            for (var i = 0; i < limit; i++)
            {
                var c = candidates[i];
                if (c.Tier == 0 && c.Score + _options.ProximityWeight < skipBelow)
                {
                    skipped = true;
                    continue;
                }

                evalList.Add(i);
            }

            var evalOrder = evalList.ToArray();
            Array.Sort(evalOrder, (a, b) => candidates[a].DocId.CompareTo(candidates[b].DocId));

            // Cursors holding the candidate with at least one position; their position spans stay valid until they move.
            Span<int> withPos = stackalloc int[cursors.Length];
            foreach (var ci in evalOrder)
            {
                var docId = candidates[ci].DocId;
                var termCount = 0;

                for (var ti = 0; ti < cursors.Length; ti++)
                {
                    cursors[ti].AdvanceTo(docId);
                    if (cursors[ti].CurrentDocId == docId && cursors[ti].CurrentPositions().Length > 0)
                    {
                        withPos[termCount++] = ti;
                    }
                }

                if (termCount < 2) continue;

                // Count pairs of distinct query terms occurring within distance <= 2 in the same field
                var closePairs = 0;
                for (var a = 0; a < termCount - 1; a++)
                {
                    for (var b = a + 1; b < termCount; b++)
                    {
                        if (HasClosePair(cursors[withPos[a]].CurrentPositions(), cursors[withPos[b]].CurrentPositions(), maxDist: 2))
                        {
                            closePairs++;
                        }
                    }
                }

                if (closePairs > 0)
                {
                    var totalPairs = termCount * (termCount - 1) / 2.0;
                    var bonus = _options.ProximityWeight * (closePairs / totalPairs);
                    var old = candidates[ci];
                    candidates[ci] = new CandidateDoc(old.DocId, old.Tier, old.Score + bonus);
                }
            }

            return skipped ? skipBelow : double.NaN;
        }
        finally
        {
            foreach (var c in cursors) c.Dispose();
        }
    }

    private static bool HasClosePair(ReadOnlySpan<int> pa, ReadOnlySpan<int> pb, int maxDist)
    {
        int i = 0, j = 0;
        while (i < pa.Length && j < pb.Length)
        {
            var diff = Math.Abs(pa[i] - pb[j]);
            if (diff <= maxDist) return true;
            if (pa[i] < pb[j]) i++;
            else j++;
        }

        return false;
    }

    private bool PassesFilters(
        ReadOnlySpan<byte> span,
        int docId,
        List<FieldFilter>? filters,
        Func<SearchDocument, bool>? userFilter,
        IdGate? idFilter = null)
    {
        if (idFilter is not null && !idFilter.Accepts(this, span, docId))
        {
            return false;
        }

        SearchDocument? doc = null;
        if (userFilter is not null)
        {
            doc = DecodeDoc(span, docId);
            if (!userFilter(doc))
            {
                return false;
            }
        }

        if (filters is not null)
        {
            foreach (var f in filters)
            {
                bool match;
                if (f.Meta)
                {
                    match = MetaMatches(span, docId, f, ref doc);
                }
                else if (f.Field is "title" or "keys" or "body")
                {
                    match = ScopedTermsMatch(span, docId, f);
                }
                else
                {
                    doc ??= DecodeDocLight(span, docId);
                    match = f.Field switch
                    {
                        "kind" => string.Equals(doc.Kind, f.Value, StringComparison.OrdinalIgnoreCase),
                        "id" => doc.Id.Contains(f.Value, StringComparison.OrdinalIgnoreCase),
                        "tag" => doc.Tags.Any(t => string.Equals(t, f.Value, StringComparison.OrdinalIgnoreCase)),
                        _ => true,
                    };
                }

                if (f.Negated ? match : !match)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Metadata (or kind / id / tag) comparison for a <c>--filter</c> style filter; a missing value never matches.</summary>
    private bool MetaMatches(ReadOnlySpan<byte> span, int docId, FieldFilter f, ref SearchDocument? doc)
    {
        var mf = f.AsMetadataFilter();
        switch (f.Field)
        {
            case "kind":
                return mf.Compare(DecodeKind(span, docId));
            case "id":
                return mf.Compare(DecodeDocId(span, docId));
            case "tag":
                doc ??= DecodeDocLight(span, docId);
                return doc.Tags.Any(mf.Compare);
            default:
                var v = ReadMetadataValue(span, docId, Encoding.UTF8.GetBytes(f.Field));
                return v is not null && mf.Compare(v);
        }
    }

    /// <summary>title:/keys:/body: scope: every analysed word of the value occurs in that field of the document.</summary>
    private bool ScopedTermsMatch(ReadOnlySpan<byte> span, int docId, FieldFilter f)
    {
        var field = _header.Fields ? (f.Field == "title" ? 0 : f.Field == "keys" ? 1 : 2) : 0;
        var any = false;
        foreach (var term in TextAnalyzer.Tokens(f.Value, _options.Normalize, Mode).Select(static t => t.Term).Distinct(StringComparer.Ordinal))
        {
            any = true;
            var tid = LookupTermId(span, term);
            if (tid < 0)
            {
                return false;
            }

            using var c = new TermCursor(span, _header, tid, 1.0, 1.0, ReadTermMeta(span, tid));
            c.AdvanceTo(docId);
            if (c.CurrentDocId != docId || c.CurrentTf(field) <= 0)
            {
                return false;
            }
        }

        return any;
    }

    private bool ParametersMatchBuild() =>
        Math.Abs(_options.TitleWeight - _header.BuildTitleWeight) < 1e-9 &&
        Math.Abs(_options.KeysWeight - _header.BuildKeysWeight) < 1e-9 &&
        Math.Abs(_options.BodyWeight - _header.BuildBodyWeight) < 1e-9 &&
        Math.Abs(_options.K1 - _header.BuildK1) < 1e-9 &&
        Math.Abs(_options.TitleB - _header.BuildTitleB) < 1e-9 &&
        Math.Abs(_options.KeysB - _header.BuildKeysB) < 1e-9 &&
        Math.Abs(_options.BodyB - _header.BuildBodyB) < 1e-9;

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

            var hay = (doc.Title + "\n" + doc.Keys + "\n" + doc.Body + "\n" + string.Join(" ", doc.Names)).ToLowerInvariant();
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
                               (x.Doc.Open.Length > 0 && string.Equals(s.Doc.Open, x.Doc.Open, StringComparison.OrdinalIgnoreCase))))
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
        var subAnalyzed = new AnalyzedQuery(rawQuery, parsed.PositiveText, subRawTerms, subStems, new Dictionary<string, double>(), []);
        return new SearchResult(rawQuery, hits, hits.Count == 0, _header.DocCount, Math.Round(sw.Elapsed.TotalMilliseconds, 3), subAnalyzed, null, WarningsOf(parsed));
    }

    public bool IsWeak(IReadOnlyList<SearchHit> hits, string query)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (hits.Count == 0) return true;
        if (hits[0].Score >= _options.WeakScore) return false;
        return Coverage(hits[0].Document, query) < _options.WeakCoverage;
    }

    private bool IsWeakInternal(IReadOnlyList<SearchHit> hits, List<(string Term, string[] Matches)> own)
    {
        if (hits.Count == 0) return true;
        if (hits[0].Score >= _options.WeakScore) return false;
        return CoverageWithOwn(hits[0].Document, own) < _options.WeakCoverage;
    }

    public double Coverage(SearchDocument doc, string query)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var parsed = QueryMemo.Parse(query, _options.ParseOperators);
        var (own, _, _, _) = ExpandQuery(_buffer.Span, parsed, globalStats: null);
        return CoverageWithOwn(doc, own);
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

    private static int[] MatchedFieldsForDoc(SearchDocument doc, HashSet<string> queryTerms, bool useFields, bool normalize, AnalyzerMode mode)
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

    // ---- Low-level zero-copy mmap readers ------------------------------------------------------------------------

    /// <summary>A looked-up term and its id (-1: not in this segment); entries are replaced whole, so readers need no lock.</summary>
    private sealed class TermIdEntry(string term, int id)
    {
        public readonly string Term = term;
        public readonly int Id = id;
    }

    /// <summary>
    /// The last terms looked up, by hash slot: one query asks for the same few terms 4 to 6 times per segment (statistics,
    /// expansion, cursors, proximity, required terms). Ids depend only on the file, so a hit returns what the search gives.
    /// </summary>
    private readonly TermIdEntry?[] _termIdMemo = new TermIdEntry?[TermIdMemoSize];

    private const int TermIdMemoSize = 64;

    /// <summary>Tests and benchmarks: every term lookup searches the dictionary (before S15a).</summary>
    internal static bool NoTermIdMemo { get; set; }

    private int LookupTermId(ReadOnlySpan<byte> span, string term)
    {
        if (NoTermIdMemo || string.IsNullOrEmpty(term))
        {
            return SearchTermId(span, term);
        }

        var slot = term.GetHashCode() & (TermIdMemoSize - 1);
        var e = Volatile.Read(ref _termIdMemo[slot]);
        if (e is not null && string.Equals(e.Term, term, StringComparison.Ordinal))
        {
            return e.Id;
        }

        var id = SearchTermId(span, term);
        Volatile.Write(ref _termIdMemo[slot], new TermIdEntry(term, id));
        return id;
    }

    /// <summary>Binary search of the term dictionary: the term's id, or -1.</summary>
    private int SearchTermId(ReadOnlySpan<byte> span, string term)
    {
        if (_header.TermCount == 0 || string.IsNullOrEmpty(term)) return -1;

        var maxBytes = Encoding.UTF8.GetMaxByteCount(term.Length);
        Span<byte> stackBuf = maxBytes <= 256 ? stackalloc byte[256] : new byte[maxBytes];
        var len = Encoding.UTF8.GetBytes(term, stackBuf);
        var needle = stackBuf[..len];

        var idxBase = (int)_header.Section(SegmentSection.TermDictIndex).Offset;
        var bytesBase = (int)_header.Section(SegmentSection.TermDictBytes).Offset;

        int lo = 0, hi = _header.TermCount - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var entryOff = idxBase + mid * 8;
            var uOff = BinaryPrimitives.ReadInt32LittleEndian(span[entryOff..]);
            var uLen = BinaryPrimitives.ReadInt32LittleEndian(span[(entryOff + 4)..]);
            var candidate = span.Slice(bytesBase + uOff, uLen);

            var cmp = candidate.SequenceCompareTo(needle);
            if (cmp == 0) return mid;
            if (cmp < 0) lo = mid + 1;
            else hi = mid - 1;
        }

        return -1;
    }

    private ReadOnlySpan<int> LookupExactPostings(ReadOnlySpan<byte> span, string key)
    {
        if (_header.ExactKeyCount == 0 || string.IsNullOrEmpty(key)) return [];

        var maxBytes = Encoding.UTF8.GetMaxByteCount(key.Length);
        Span<byte> stackBuf = maxBytes <= 256 ? stackalloc byte[256] : new byte[maxBytes];
        var len = Encoding.UTF8.GetBytes(key, stackBuf);
        var needle = stackBuf[..len];

        var idxBase = (int)_header.Section(SegmentSection.ExactIndex).Offset;
        var bytesBase = (int)_header.Section(SegmentSection.ExactBytes).Offset;

        int lo = 0, hi = _header.ExactKeyCount - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var entryOff = idxBase + mid * 16;
            var uOff = BinaryPrimitives.ReadInt32LittleEndian(span[entryOff..]);
            var uLen = BinaryPrimitives.ReadInt32LittleEndian(span[(entryOff + 4)..]);
            var candidate = span.Slice(bytesBase + uOff, uLen);

            var cmp = candidate.SequenceCompareTo(needle);
            if (cmp == 0)
            {
                var pOff = BinaryPrimitives.ReadInt32LittleEndian(span[(entryOff + 8)..]);
                var cnt = BinaryPrimitives.ReadInt32LittleEndian(span[(entryOff + 12)..]);
                var postBase = (int)_header.Section(SegmentSection.ExactPostings).Offset + pOff * 4;
                var result = new int[cnt];
                for (var i = 0; i < cnt; i++)
                {
                    result[i] = BinaryPrimitives.ReadInt32LittleEndian(span[(postBase + i * 4)..]);
                }

                return result;
            }

            if (cmp < 0) lo = mid + 1;
            else hi = mid - 1;
        }

        return [];
    }

    /// <summary>
    /// v3 compact table lookup. Every bucket whose stored D + 16 hash bits equal the probe's is visited, and a vid is
    /// accepted only when the probe (raw minus skip1/skip2) is a delete variant the builder would have hashed for
    /// that word: the word itself, or one deletion (word length 4+), or two deletions (length 6+). That is exactly
    /// the membership the full 64-bit v2 bucket encoded, so the candidate set is unchanged.
    /// </summary>
    private void ProbeSymHashV3(ReadOnlySpan<byte> span, ulong h, HashSet<int> seenVocab, ReadOnlySpan<char> raw, int skip1, int skip2, SymTable? lazy)
    {
        // Either the stored sections of the file, or the table built in memory for a segment written without one.
        int n, dirBits;
        ReadOnlySpan<byte> tbl, pool;
        if (lazy is null)
        {
            n = _header.SymBucketCount;
            dirBits = _header.SymDirBits;
            var bucketSec = _header.Section(SegmentSection.SymBuckets);
            var poolSec0 = _header.Section(SegmentSection.SymPool);
            tbl = span.Slice((int)bucketSec.Offset, (int)bucketSec.Length);
            pool = span.Slice((int)poolSec0.Offset, (int)poolSec0.Length);
        }
        else
        {
            n = lazy.BucketCount;
            dirBits = lazy.DirBits;
            tbl = lazy.Buckets;
            pool = lazy.Pool.Span;
        }

        if (n == 0) return;

        var dirLen = (1 << dirBits) + 1;
        var valsOff = dirLen * 4;
        var keysOff = valsOff + n * 4;
        var prefix = SymLayout.Prefix(h, dirBits);
        var lo = BinaryPrimitives.ReadInt32LittleEndian(tbl[(prefix * 4)..]);
        var hi = BinaryPrimitives.ReadInt32LittleEndian(tbl[((prefix + 1) * 4)..]);
        if (lo < 0 || hi > n || lo >= hi) return;

        var key = SymLayout.Key(h, dirBits);
        // Lower bound of key in keys[lo..hi)
        int a = lo, b = hi;
        while (a < b)
        {
            var mid = a + ((b - a) >> 1);
            if (BinaryPrimitives.ReadUInt16LittleEndian(tbl[(keysOff + mid * 2)..]) < key) a = mid + 1;
            else b = mid;
        }

        var poolInts = pool.Length / 4;
        Span<char> wordBuf = stackalloc char[128];
        for (var i = a; i < hi && BinaryPrimitives.ReadUInt16LittleEndian(tbl[(keysOff + i * 2)..]) == key; i++)
        {
            var val = BinaryPrimitives.ReadUInt32LittleEndian(tbl[(valsOff + i * 4)..]);
            if ((val & SymLayout.PoolFlag) == 0)
            {
                AcceptIfVariant(span, (int)val, seenVocab, raw, skip1, skip2, wordBuf);
                continue;
            }

            var off = (int)(val & ~SymLayout.PoolFlag);
            if (off >= poolInts) continue;
            var cnt = BinaryPrimitives.ReadInt32LittleEndian(pool[(off * 4)..]);
            if (cnt < 0 || cnt > poolInts - off - 1) continue;
            for (var k = 0; k < cnt; k++)
            {
                var vid = BinaryPrimitives.ReadInt32LittleEndian(pool[((off + 1 + k) * 4)..]);
                AcceptIfVariant(span, vid, seenVocab, raw, skip1, skip2, wordBuf);
            }
        }
    }

    private void AcceptIfVariant(ReadOnlySpan<byte> span, int vid, HashSet<int> seenVocab, ReadOnlySpan<char> raw, int skip1, int skip2, Span<char> wordBuf)
    {
        if ((uint)vid >= (uint)_header.VocabCount || seenVocab.Contains(vid)) return;
        var utf8 = GetVocabUtf8(span, vid, out _, out _);
        if (utf8.Length == 0 || utf8.Length > wordBuf.Length) return;
        var word = wordBuf[..Encoding.UTF8.GetChars(utf8, wordBuf)];
        if (IsDeleteVariant(word, raw, skip1, skip2))
        {
            seenVocab.Add(vid);
        }
    }

    /// <summary>True when raw minus the skipped positions equals word minus 0, 1 (len 4+) or 2 (len 6+) characters.</summary>
    internal static bool IsDeleteVariant(ReadOnlySpan<char> word, ReadOnlySpan<char> raw, int skip1, int skip2)
    {
        var probeLen = raw.Length - (skip1 >= 0 ? 1 : 0) - (skip2 >= 0 ? 1 : 0);
        var dels = word.Length - probeLen;
        if (dels < 0 || dels > 2 || (dels == 1 && word.Length < 4) || (dels == 2 && word.Length < 6)) return false;

        // Subsequence check of the probe within word, allowing exactly `dels` skipped word characters.
        var wi = 0;
        var skipped = 0;
        for (var ri = 0; ri < raw.Length; ri++)
        {
            if (ri == skip1 || ri == skip2) continue;
            var c = raw[ri];
            while (wi < word.Length && word[wi] != c)
            {
                if (++skipped > dels) return false;
                wi++;
            }

            if (wi == word.Length) return false;
            wi++;
        }

        return true;
    }

    private int BinarySearchSymBucket(ReadOnlySpan<byte> span, ulong hash)
    {
        var baseOff = (int)_header.Section(SegmentSection.SymBuckets).Offset;
        int lo = 0, hi = _header.SymBucketCount - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var h = BinaryPrimitives.ReadUInt64LittleEndian(span[(baseOff + mid * 16)..]);
            if (h == hash) return mid;
            if (h < hash) lo = mid + 1;
            else hi = mid - 1;
        }

        return -1;
    }

    private ReadOnlySpan<byte> GetVocabUtf8(ReadOnlySpan<byte> span, int vid, out int termId, out int count)
    {
        var idxOff = (int)_header.Section(SegmentSection.VocabIndex).Offset + vid * 16;
        var uOff = BinaryPrimitives.ReadInt32LittleEndian(span[idxOff..]);
        var uLen = BinaryPrimitives.ReadInt32LittleEndian(span[(idxOff + 4)..]);
        termId = BinaryPrimitives.ReadInt32LittleEndian(span[(idxOff + 8)..]);
        count = BinaryPrimitives.ReadInt32LittleEndian(span[(idxOff + 12)..]);
        return span.Slice((int)_header.Section(SegmentSection.VocabBytes).Offset + uOff, uLen);
    }

    private string GetTermString(ReadOnlySpan<byte> span, int tid)
    {
        var off = (int)_header.Section(SegmentSection.TermDictIndex).Offset + tid * 8;
        var uOff = BinaryPrimitives.ReadInt32LittleEndian(span[off..]);
        var uLen = BinaryPrimitives.ReadInt32LittleEndian(span[(off + 4)..]);
        return Encoding.UTF8.GetString(span.Slice((int)_header.Section(SegmentSection.TermDictBytes).Offset + uOff, uLen));
    }

    private double ComputeIdf(ReadOnlySpan<byte> span, int tid)
    {
        var df = ReadTermMeta(span, tid).Df;
        return Math.Log(1.0 + (_header.DocCount - df + 0.5) / (df + 0.5));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private TermMetaEntry ReadTermMeta(ReadOnlySpan<byte> span, int tid)
    {
        var off = (int)_header.Section(SegmentSection.TermMeta).Offset + tid * 24;
        return new TermMetaEntry(
            BinaryPrimitives.ReadInt32LittleEndian(span[off..]),
            BinaryPrimitives.ReadSingleLittleEndian(span[(off + 4)..]),
            BinaryPrimitives.ReadInt32LittleEndian(span[(off + 8)..]),
            BinaryPrimitives.ReadInt32LittleEndian(span[(off + 12)..]),
            BinaryPrimitives.ReadInt64LittleEndian(span[(off + 16)..]));
    }

    /// <summary>Like <see cref="DecodeDoc"/> but with an empty Body: for readers of kind, tags, ids and metadata only.</summary>
    private SearchDocument DecodeDocLight(ReadOnlySpan<byte> span, int docId)
    {
        var metaOff = (int)_header.Section(SegmentSection.DocMeta).Offset + docId * 24;
        var blobOff = BinaryPrimitives.ReadInt64LittleEndian(span[metaOff..]);
        var blobLen = BinaryPrimitives.ReadInt32LittleEndian(span[(metaOff + 8)..]);
        var blobBase = (int)_header.Section(SegmentSection.DocBlob).Offset + (int)blobOff;
        return ParallelSegmentBuilder.DecodeDocBlob(span.Slice(blobBase, blobLen), _header.HasLexicalKeys, _header.CompressedBody, skipBody: true);
    }

    /// <param name="lazyBody">Hits to show: a long body is decoded on first read (see <see cref="SearchDocument.PendingBody"/>).</param>
    private SearchDocument DecodeDoc(ReadOnlySpan<byte> span, int docId, bool lazyBody = false)
    {
        var metaOff = (int)_header.Section(SegmentSection.DocMeta).Offset + docId * 24;
        var blobOff = BinaryPrimitives.ReadInt64LittleEndian(span[metaOff..]);
        var blobLen = BinaryPrimitives.ReadInt32LittleEndian(span[(metaOff + 8)..]);
        var blobBase = (int)_header.Section(SegmentSection.DocBlob).Offset + (int)blobOff;
        return ParallelSegmentBuilder.DecodeDocBlob(span.Slice(blobBase, blobLen), _header.HasLexicalKeys, _header.CompressedBody, lazyBody: lazyBody && !EagerBodies);
    }

    /// <summary>Tests and benchmarks: hits carry their body decoded (before S15a).</summary>
    internal static bool EagerBodies { get; set; }

    internal string DecodeDocIdInternal(ReadOnlySpan<byte> span, int docId) => DecodeDocId(span, docId);

    private string DecodeDocId(ReadOnlySpan<byte> span, int docId)
    {
        var metaOff = (int)_header.Section(SegmentSection.DocMeta).Offset + docId * 24;
        var blobOff = BinaryPrimitives.ReadInt64LittleEndian(span[metaOff..]);
        var blobLen = BinaryPrimitives.ReadInt32LittleEndian(span[(metaOff + 8)..]);
        var blob = span.Slice((int)_header.Section(SegmentSection.DocBlob).Offset + (int)blobOff, blobLen);
        var p = 0;
        var idLen = (int)Varint.ReadUInt32(blob, ref p);
        return idLen == 0 ? "" : Encoding.UTF8.GetString(blob.Slice(p, idLen));
    }

    private string DecodeKind(ReadOnlySpan<byte> span, int docId)
    {
        var metaOff = (int)_header.Section(SegmentSection.DocMeta).Offset + docId * 24;
        var blobOff = BinaryPrimitives.ReadInt64LittleEndian(span[metaOff..]);
        var blobLen = BinaryPrimitives.ReadInt32LittleEndian(span[(metaOff + 8)..]);
        var blob = span.Slice((int)_header.Section(SegmentSection.DocBlob).Offset + (int)blobOff, blobLen);
        var p = 0;
        var idLen = (int)Varint.ReadUInt32(blob, ref p);
        p += idLen;
        var kindLen = (int)Varint.ReadUInt32(blob, ref p);
        return kindLen == 0 ? "" : Encoding.UTF8.GetString(blob.Slice(p, kindLen));
    }

    private void CollectAllDocsForTerm(ReadOnlySpan<byte> span, int tid, HashSet<int> dest)
    {
        using var c = new TermCursor(span, _header, tid, 1.0, 1.0, ReadTermMeta(span, tid));
        while (c.CurrentDocId != int.MaxValue)
        {
            dest.Add(c.CurrentDocId);
            c.MoveNext();
        }
    }

    private bool TermContainsDoc(ReadOnlySpan<byte> span, int tid, int docId)
    {
        using var c = new TermCursor(span, _header, tid, 1.0, 1.0, ReadTermMeta(span, tid));
        c.AdvanceTo(docId);
        return c.CurrentDocId == docId;
    }

    /// <summary>Embeds and Int8-quantises the query; null when the segment has no vectors or the query embeds to zero.</summary>
    private sbyte[]? EmbedQueryInt8(string queryText, ITextEmbedder embedder, out float qScale)
    {
        qScale = 0f;
        var dim = _header.VectorDim;
        if (dim <= 0 || _header.DocCount == 0 || _header.VectorData.Length == 0)
        {
            return null;
        }

        Span<float> qFloat = dim <= 1024 ? stackalloc float[dim] : new float[dim];
        embedder.Embed(queryText.AsSpan(), qFloat);
        var qInt8 = new sbyte[dim];
        qScale = SimdVectorMath.QuantizeInt8(qFloat, qInt8);
        return qScale == 0f ? null : qInt8;
    }

    /// <summary>Cosine of one stored document vector against the quantised query (0 for an empty vector).</summary>
    private float CosineForDoc(ReadOnlySpan<byte> span, int docId, ReadOnlySpan<sbyte> qInt8, float qScale)
    {
        var dim = _header.VectorDim;
        var row = span.Slice((int)(_header.VectorData.Offset + (long)docId * (4 + dim)), 4 + dim);
        var docScale = BinaryPrimitives.ReadSingleLittleEndian(row);
        if (docScale == 0f)
        {
            return 0f;
        }

        return SimdVectorMath.DotInt8(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, sbyte>(row[4..]), docScale, qInt8, qScale);
    }

    /// <summary>A semantic scan started before the lexical scan: the query vector and the running shard scan (null when the vector is empty).</summary>
    private sealed record EarlySemantic(sbyte[]? QVec, float QScale, Task<SemanticTops>? Tops);

    /// <summary>
    /// Starts the semantic scan of a large hybrid segment on the thread pool, or returns null when the search is not
    /// hybrid or the segment is small (then the scan runs after the lexical scan, as before).
    /// </summary>
    private EarlySemantic? StartEarlySemantic(ReadOnlySpan<byte> span, ParsedQuery parsed, int semLimit, bool anyFilter)
    {
        if (!_options.Hybrid || _options.Embedder is not { } embedder || !_header.HasVectors ||
            string.IsNullOrWhiteSpace(parsed.PositiveText) || !SplitSemanticScan)
        {
            return null;
        }

        ValidateEmbedder(span, embedder);
        var tEmbed = QueryProfiler.Start();
        var qv = EmbedQueryInt8(parsed.PositiveText, embedder, out var qs);
        QueryProfiler.Stop(QueryProfiler.SemanticEmbed, tEmbed);
        if (qv is null)
        {
            return new EarlySemantic(null, qs, null);
        }

        var rawLimit = SemanticRawLimit(semLimit, anyFilter);
        return new EarlySemantic(qv, qs, Task.Run(() => ComputeSemanticTops(qv, qs, rawLimit)));
    }

    private void ValidateEmbedder(ReadOnlySpan<byte> span, Semantic.ITextEmbedder embedder)
    {
        if (embedder.Dimensions != _header.VectorDim)
        {
            throw new InvalidOperationException(
                $"Embedder dimensions ({embedder.Dimensions}) do not match segment VectorDim ({_header.VectorDim}).");
        }

        if (_header.VectorModelId.Length > 0 && !string.IsNullOrEmpty(embedder.ModelId))
        {
            var segModel = Encoding.UTF8.GetString(span.Slice((int)_header.VectorModelId.Offset, (int)_header.VectorModelId.Length));
            if (!string.IsNullOrEmpty(segModel) && !string.Equals(segModel, embedder.ModelId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Segment vectors were built with model '{segModel}', which does not match query embedder '{embedder.ModelId}'.");
            }
        }
    }

    /// <summary>
    /// How many semantic hits each shard keeps before filtering: the hit limit without filters, four times it (at least
    /// 128) with any, never more than the documents.
    /// </summary>
    private int SemanticRawLimit(int semLimit, bool anyFilter) =>
        Math.Min(_header.DocCount, anyFilter ? Math.Max(semLimit * 4, 128) : semLimit);

    /// <summary>True when the semantic scan takes the split path (<see cref="ComputeSemanticTops"/>, then <see cref="TakeSemanticTops"/>).</summary>
    private bool SplitSemanticScan => _header.DocCount >= 8192 && !LegacySemanticScan;

    /// <summary>The best <c>rawLimit</c> cosines of each shard, packed as <see cref="SemOrderKey"/>, plus every cosine by document.</summary>
    private sealed class SemanticTops(float[] cosAll, ulong[] tops, int count) : IDisposable
    {
        public float[] CosAll { get; } = cosAll;

        public ulong[] Tops { get; } = tops;

        public int Count { get; } = count;

        public void Dispose()
        {
            ArrayPool<float>.Shared.Return(CosAll);
            ArrayPool<ulong>.Shared.Return(Tops);
        }
    }

    /// <summary>
    /// First half of the semantic scan of a large segment: the same shards as the scan before S11 (one per processor),
    /// so the same candidates (a filtered search keeps the best <paramref name="rawLimit"/> of each shard before
    /// filtering, so the shards decide what survives). Each shard's best are picked by a selection over packed keys
    /// instead of a priority queue, cosines come from the exact integer dot product, and a few workers walk the shards
    /// (a task per core cost more than it saved). Reads no filter, so it may run beside the lexical scan.
    /// </summary>
    private unsafe SemanticTops ComputeSemanticTops(sbyte[] qArr, float qScale, int rawLimit)
    {
        var tScan = QueryProfiler.Start();
        var dim = _header.VectorDim;
        var docCount = _header.DocCount;
        var stride = 4 + dim;
        var vecFloor = (float)_options.SemanticFloor;
        var dop = Environment.ProcessorCount;
        var chunk = (docCount + dop - 1) / dop;
        var qSum = SimdVectorMath.SumInt8(qArr);
        var workers = Math.Clamp(docCount / 16384, 1, dop);
        var cosAll = ArrayPool<float>.Shared.Rent(docCount);
        var tops = ArrayPool<ulong>.Shared.Rent(dop * rawLimit);
        var topCounts = new int[dop];
        var span = _buffer.Span;
        fixed (byte* pSeg = span)
        fixed (sbyte* pQuery = qArr)
        {
            var baseAddr = (nint)(pSeg + _header.VectorData.Offset);
            var qAddr = (nint)pQuery;
            Parallel.For(0, workers, w =>
            {
                var keys = ArrayPool<ulong>.Shared.Rent(chunk);
                try
                {
                    var vb = (byte*)baseAddr;
                    var q = (sbyte*)qAddr;
                    var sEnd = (int)((long)(w + 1) * dop / workers);
                    for (var s = (int)((long)w * dop / workers); s < sEnd; s++)
                    {
                        var start = s * chunk;
                        var end = Math.Min(docCount, start + chunk);
                        var m = 0;
                        for (var d = start; d < end; d++)
                        {
                            var row = vb + (long)d * stride;
                            var docScale = BinaryPrimitives.ReadSingleLittleEndian(new ReadOnlySpan<byte>(row, 4));
                            if (docScale == 0f) continue;

                            // Bit for bit SimdVectorMath.DotInt8(doc, docScale, query, qScale).
                            var abScale = docScale * qScale;
                            var cos = abScale == 0f ? 0f : SimdVectorMath.DotInt8Sum((sbyte*)(row + 4), q, dim, qSum) * abScale;
                            if (cos < vecFloor) continue;

                            cosAll[d] = cos;
                            keys[m++] = SemOrderKey(cos, d);
                        }

                        if (m > rawLimit)
                        {
                            SelectLargest(keys.AsSpan(0, m), rawLimit);
                            m = rawLimit;
                        }

                        keys.AsSpan(0, m).CopyTo(tops.AsSpan(s * rawLimit, m));
                        topCounts[s] = m;
                    }
                }
                finally
                {
                    ArrayPool<ulong>.Shared.Return(keys);
                }
            });
        }

        // The shards' best side by side.
        var total = 0;
        for (var s = 0; s < dop; s++)
        {
            if (s * rawLimit != total) tops.AsSpan(s * rawLimit, topCounts[s]).CopyTo(tops.AsSpan(total));
            total += topCounts[s];
        }

        QueryProfiler.Stop(QueryProfiler.SemanticScan, tScan);
        return new SemanticTops(cosAll, tops, total);
    }

    /// <summary>
    /// Second half: the shards' best in <see cref="SemKey"/> order, only as far as the filters need (batches picked by
    /// selection, each sorted), keeping the first <paramref name="semLimit"/> that pass. The same entries in the same
    /// order as sorting all of them and filtering. Disposes <paramref name="t"/>.
    /// </summary>
    private List<(int DocId, float Cos)> TakeSemanticTops(
        ReadOnlySpan<byte> span,
        SemanticTops t,
        int semLimit,
        DocExclusion? excludedDocs,
        List<string>? positivePhrases,
        List<FieldFilter>? filters,
        Func<SearchDocument, bool>? userFilter,
        IdGate? idFilter)
    {
        using var _ = t;
        var tops = t.Tops;
        var total = t.Count;
        var anyFilter = excludedDocs is not null || positivePhrases is not null || filters is not null || userFilter is not null || idFilter is not null;
        var result = new List<(int DocId, float Cos)>(Math.Min(semLimit, total));
        var from = 0;
        var batch = Math.Max(semLimit, 64);
        while (from < total && result.Count < semLimit)
        {
            var rest = tops.AsSpan(from, total - from);
            var take = Math.Min(batch, rest.Length);
            SelectLargest(rest, take);
            var head = rest[..take];
            head.Sort();
            for (var j = take - 1; j >= 0; j--)
            {
                var docId = DocOfSemKey(head[j]);
                if (anyFilter)
                {
                    if (excludedDocs is not null && excludedDocs.Contains(docId)) continue;
                    if (positivePhrases is not null && !MatchesAllPositivePhrases(span, docId, positivePhrases)) continue;
                    if ((filters is not null || userFilter is not null || idFilter is not null) && !PassesFilters(span, docId, filters, userFilter, idFilter)) continue;
                }

                result.Add((docId, t.CosAll[docId]));
                if (result.Count == semLimit) break;
            }

            from += take;
            batch *= 2;
        }

        return result;
    }

    private unsafe List<(int DocId, float Cos)> ScanSemanticVectors(
        ReadOnlySpan<byte> span,
        sbyte[] qArr,
        float qScale,
        int semLimit,
        DocExclusion? excludedDocs,
        List<string>? positivePhrases,
        List<FieldFilter>? filters,
        Func<SearchDocument, bool>? userFilter,
        IdGate? idFilter = null)
    {
        var dim = _header.VectorDim;
        var docCount = _header.DocCount;
        var stride = 4 + dim;
        var vecFloor = (float)_options.SemanticFloor;
        var rawLimit = SemanticRawLimit(semLimit, excludedDocs is not null || positivePhrases is not null || filters is not null || userFilter is not null || idFilter is not null);
        if (SplitSemanticScan)
        {
            return TakeSemanticTops(span, ComputeSemanticTops(qArr, qScale, rawLimit), semLimit, excludedDocs, positivePhrases, filters, userFilter, idFilter);
        }

        var rawTop = new List<(int DocId, float Cos)>(rawLimit);
        var tScan = QueryProfiler.Start();

        fixed (byte* pSeg = span)
        fixed (sbyte* pQuery = qArr)
        {
            var pVecBase = pSeg + _header.VectorData.Offset;
            if (docCount < 8192)
            {
                var qSpan = new ReadOnlySpan<sbyte>(pQuery, dim);
                var pq = new PriorityQueue<(int DocId, float Cos), SemKey>(rawLimit + 1);
                var minKey = default(SemKey);

                for (var d = 0; d < docCount; d++)
                {
                    var row = pVecBase + (long)d * stride;
                    var docScale = BinaryPrimitives.ReadSingleLittleEndian(new ReadOnlySpan<byte>(row, 4));
                    if (docScale == 0f) continue;

                    var docVec = new ReadOnlySpan<sbyte>((sbyte*)(row + 4), dim);
                    var cos = SimdVectorMath.DotInt8(docVec, docScale, qSpan, qScale);
                    if (cos < vecFloor) continue;

                    if (pq.Count < rawLimit)
                    {
                        pq.Enqueue((d, cos), new SemKey(cos, d));
                        if (pq.Count == rawLimit) pq.TryPeek(out _, out minKey);
                    }
                    else if (new SemKey(cos, d).CompareTo(minKey) > 0)
                    {
                        pq.EnqueueDequeue((d, cos), new SemKey(cos, d));
                        pq.TryPeek(out _, out minKey);
                    }
                }

                while (pq.Count > 0) rawTop.Add(pq.Dequeue());
            }
            else
            {
                var dop = Environment.ProcessorCount;
                var chunk = (docCount + dop - 1) / dop;
                var shardLists = new List<(int DocId, float Cos)>[dop];
                var baseAddr = (nint)pVecBase;
                var qAddr = (nint)pQuery;

                Parallel.For(0, dop, s =>
                {
                    var start = s * chunk;
                    var end = Math.Min(docCount, start + chunk);
                    if (start >= end)
                    {
                        shardLists[s] = [];
                        return;
                    }

                    var qSpan = new ReadOnlySpan<sbyte>((sbyte*)qAddr, dim);
                    var pq = new PriorityQueue<(int DocId, float Cos), SemKey>(rawLimit + 1);
                    var minKey = default(SemKey);
                    var vb = (byte*)baseAddr;

                    for (var d = start; d < end; d++)
                    {
                        var row = vb + (long)d * stride;
                        var docScale = BinaryPrimitives.ReadSingleLittleEndian(new ReadOnlySpan<byte>(row, 4));
                        if (docScale == 0f) continue;

                        var docVec = new ReadOnlySpan<sbyte>((sbyte*)(row + 4), dim);
                        var cos = SimdVectorMath.DotInt8(docVec, docScale, qSpan, qScale);
                        if (cos < vecFloor) continue;

                        if (pq.Count < rawLimit)
                        {
                            pq.Enqueue((d, cos), new SemKey(cos, d));
                            if (pq.Count == rawLimit) pq.TryPeek(out _, out minKey);
                        }
                        else if (new SemKey(cos, d).CompareTo(minKey) > 0)
                        {
                            pq.EnqueueDequeue((d, cos), new SemKey(cos, d));
                            pq.TryPeek(out _, out minKey);
                        }
                    }

                    var local = new List<(int DocId, float Cos)>(pq.Count);
                    while (pq.Count > 0) local.Add(pq.Dequeue());
                    shardLists[s] = local;
                });

                foreach (var sl in shardLists) rawTop.AddRange(sl);
            }
        }

        QueryProfiler.Stop(QueryProfiler.SemanticScan, tScan);
        rawTop.Sort(static (a, b) =>
        {
            var cmp = b.Cos.CompareTo(a.Cos);
            return cmp != 0 ? cmp : a.DocId.CompareTo(b.DocId);
        });

        var filtered = new List<(int DocId, float Cos)>(Math.Min(semLimit, rawTop.Count));
        for (var i = 0; i < rawTop.Count; i++)
        {
            var (docId, cos) = rawTop[i];
            if (excludedDocs is not null && excludedDocs.Contains(docId)) continue;
            if (positivePhrases is not null && !MatchesAllPositivePhrases(span, docId, positivePhrases)) continue;
            if ((filters is not null || userFilter is not null || idFilter is not null) && !PassesFilters(span, docId, filters, userFilter, idFilter)) continue;

            filtered.Add((docId, cos));
            if (filtered.Count == semLimit) break;
        }

        return filtered;
    }

    /// <summary>
    /// Decodes the stored document at <paramref name="docId"/> (0-based internal segment id).
    /// </summary>
    public SearchDocument GetDocument(int docId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)docId >= (uint)_header.DocCount)
        {
            throw new ArgumentOutOfRangeException(nameof(docId));
        }

        return DecodeDoc(_buffer.Span, docId);
    }

    /// <summary>A document to show as a hit: like <see cref="GetDocument"/>, with a long body decoded on first read.</summary>
    internal SearchDocument GetHitDocument(int docId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)docId >= (uint)_header.DocCount)
        {
            throw new ArgumentOutOfRangeException(nameof(docId));
        }

        return DecodeDoc(_buffer.Span, docId, lazyBody: true);
    }

    /// <summary>
    /// Decodes only the external document id at <paramref name="docId"/> without materializing the full document.
    /// </summary>
    public string GetDocumentId(int docId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)docId >= (uint)_header.DocCount)
        {
            throw new ArgumentOutOfRangeException(nameof(docId));
        }

        return DecodeDocId(_buffer.Span, docId);
    }

    /// <summary>
    /// True when this segment was built with domain glossary expansion materialized into the document set.
    /// </summary>
    public bool GlossaryExpanded => (_header.Flags & SegmentHeader.FlagGlossaryExpanded) != 0;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _buffer.Dispose();
    }

    // ---- Internal structures & DAAT Block Cursor -----------------------------------------------------------------

    private readonly record struct TermMetaEntry(
        int Df,
        float TermMaxScore,
        int BlockStartIndex,
        int BlockCount,
        long PostingsByteOffset);


    private sealed class TermCursor : IDisposable
    {
        private readonly byte[] _backingCopy; // unused; we access via Segment pointer OR pass ReadOnlySpan on methods? Wait: span cannot be stored in field, so hold raw offsets and pass span OR store pinned pointer!
        private readonly int _docMetaBase;
        private readonly int _blockIndexBase;
        private readonly int _postingsBase;
        private readonly int _blockStart;
        private readonly int _blockCount;
        private readonly double _wq;
        private readonly double _idf;
        private readonly double _termMax;

        // Current decoded block (up to 128 postings) stored in pooled buffers
        private int _blockCursorIdx = -1;
        private int _decodedBlockIdx = -1;
        private int _inBlockCount;
        private int _inBlockPos;
        private int _currentBlockLastDocId = -1;
        private double _currentBlockMax;

        private int[] _docIds;
        private int[] _tfT;
        private int[] _tfK;
        private int[] _tfB;
        private int[] _posOffsets;
        private int[] _posCounts;
        private int[] _posData;
        private int _shallowIdx; // block header ShallowBlockMax last looked at
        private int _posBytesStart; // next undecoded position bytes of the current block
        private int _posDecodedCount; // documents of the current block whose positions are decoded
        private int _posTotal; // positions decoded so far in the current block

        private readonly unsafe byte* _basePtr;
        private readonly int _totalLen;

        // v5 bitpacked full blocks: the frequencies are unpacked on first use (most decoded blocks only serve doc-id
        // leapfrogging). _tfPackedOff is the offset of the block's title group, or -1 once unpacked / not packed.
        private readonly bool _bitpacked;
        private readonly int _docCount;
        private int _tfPackedOff = -1;
        private int _tfBitsT;
        private int _tfBitsK;
        private int _tfBitsB;

        // v6 position table of the current block (FlagPositionTable): parsed on the first positions request of a block.
        private readonly bool _posTable;
        private int _posArea = -1; // offset of the block's positions (after the table), -1 until parsed or without a table
        private int _posAreaLen;
        private int _posTableOff;
        private int _posTableBits;
        private int _posTableShift;

        public unsafe TermCursor(
            ReadOnlySpan<byte> segmentSpan,
            SegmentHeader header,
            int termId,
            double wq,
            double idf,
            TermMetaEntry meta)
        {
            _backingCopy = [];
            fixed (byte* p = segmentSpan)
            {
                _basePtr = p;
            }
            _totalLen = segmentSpan.Length;
            _docMetaBase = (int)header.Section(SegmentSection.DocMeta).Offset;
            _blockIndexBase = (int)header.Section(SegmentSection.BlockIndex).Offset;
            _postingsBase = (int)header.Section(SegmentSection.Postings).Offset + (int)meta.PostingsByteOffset;
            _blockStart = meta.BlockStartIndex;
            _blockCount = meta.BlockCount;
            _wq = wq;
            _idf = idf;
            _termMax = wq * meta.TermMaxScore;
            Df = meta.Df;
            TermId = termId;
            _bitpacked = header.BitpackedPostings;
            _docCount = header.DocCount;
            _posTable = header.PositionTable;

            _docIds = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _tfT = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _tfK = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _tfB = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _posOffsets = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _posCounts = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _posData = ArrayPool<int>.Shared.Rent(256);

            Reset();
        }

        private unsafe ReadOnlySpan<byte> Span => new(_basePtr, _totalLen);

        /// <summary>A fresh cursor on the same posting list (first posting), with the same weights and order.</summary>
        public TermCursor CloneFresh() => new(this) { Order = Order, BoundScale = BoundScale };

        private unsafe TermCursor(TermCursor src)
        {
            _backingCopy = [];
            _basePtr = src._basePtr;
            _totalLen = src._totalLen;
            _docMetaBase = src._docMetaBase;
            _blockIndexBase = src._blockIndexBase;
            _postingsBase = src._postingsBase;
            _blockStart = src._blockStart;
            _blockCount = src._blockCount;
            _wq = src._wq;
            _idf = src._idf;
            _termMax = src._termMax;
            Df = src.Df;
            TermId = src.TermId;
            _bitpacked = src._bitpacked;
            _docCount = src._docCount;
            _posTable = src._posTable;

            _docIds = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _tfT = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _tfK = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _tfB = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _posOffsets = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _posCounts = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _posData = ArrayPool<int>.Shared.Rent(256);

            Reset();
        }

        public double TermMax => _termMax;
        public int CurrentDocId { get; private set; }

        /// <summary>Documents in this term's posting list.</summary>
        public int Df { get; }

        public int TermId { get; }

        /// <summary>Position of this cursor in the query's cursor list (summation order tie-break, see <see cref="LegacyBefore"/>).</summary>
        public int Order { get; set; }

        /// <summary>Multiplier that turns the stored block / term maxima into upper bounds under global statistics.</summary>
        public double BoundScale { get; set; } = 1.0;

        private int[]? _prevDocs;
        private int _prevDocsBlock = -1;
        private int _prevDocsCount;

        /// <summary>
        /// The posting <paramref name="k"/> places before the current one (k &gt;= 1), or -1 when there is none: from the
        /// current block, else from earlier blocks (the last one decoded is cached).
        /// </summary>
        public int DocBefore(int k)
        {
            var idx = _inBlockPos - k;
            if (idx >= 0)
            {
                return _docIds[idx];
            }

            var need = -idx; // 1 = the last posting of the previous block
            var bi = _decodedBlockIdx - 1;
            var s = Span;
            while (bi >= 0)
            {
                var biOff = _blockIndexBase + (_blockStart + bi) * 16;
                if (need == 1)
                {
                    return BinaryPrimitives.ReadInt32LittleEndian(s[biOff..]);
                }

                if (_prevDocsBlock != bi)
                {
                    _prevDocs ??= new int[SegmentHeader.BlockSize];
                    var p = _postingsBase + BinaryPrimitives.ReadInt32LittleEndian(s[(biOff + 8)..]);
                    int cnt = s[p++];
                    var doc = -1;
                    var packed = _bitpacked && cnt == SegmentHeader.BlockSize;
                    if (packed)
                    {
                        UnpackDocs(p - 1, biOff, _prevDocs, 0);
                    }

                    for (var i = 0; i < cnt && !packed; i++)
                    {
                        doc += (int)Varint.ReadUInt32(s, ref p) + 1;
                        _prevDocs[i] = doc;
                        if (s[p++] == 0xFF)
                        {
                            Varint.ReadUInt32(s, ref p);
                            Varint.ReadUInt32(s, ref p);
                            Varint.ReadUInt32(s, ref p);
                        }
                    }

                    _prevDocsBlock = bi;
                    _prevDocsCount = cnt;
                }

                if (need <= _prevDocsCount)
                {
                    return _prevDocs![_prevDocsCount - need];
                }

                need -= _prevDocsCount;
                bi--;
            }

            return -1;
        }

        /// <summary>Every document id of the posting list, in order (does not move the cursor). Pooled array; length is <see cref="Df"/>.</summary>
        public int[] RentAllDocIds()
        {
            var all = ArrayPool<int>.Shared.Rent(Math.Max(1, Df));
            var s = Span;
            var n = 0;
            for (var bi = 0; bi < _blockCount; bi++)
            {
                var biOff = _blockIndexBase + (_blockStart + bi) * 16;
                var p = _postingsBase + BinaryPrimitives.ReadInt32LittleEndian(s[(biOff + 8)..]);
                int cnt = s[p++];
                var doc = -1;
                if (_bitpacked && cnt == SegmentHeader.BlockSize)
                {
                    if (n + cnt > all.Length)
                    {
                        // Only a damaged file has more postings than its document count.
                        throw CorruptBlock();
                    }

                    UnpackDocs(p - 1, biOff, all, n);
                    n += cnt;
                    continue;
                }

                for (var i = 0; i < cnt && n < all.Length; i++)
                {
                    doc += (int)Varint.ReadUInt32(s, ref p) + 1;
                    all[n++] = doc;
                    if (s[p++] == 0xFF)
                    {
                        Varint.ReadUInt32(s, ref p);
                        Varint.ReadUInt32(s, ref p);
                        Varint.ReadUInt32(s, ref p);
                    }
                }
            }

            return all;
        }

        /// <summary>Benchmarks: decodes each block once (see <see cref="DecodeAllBlocksForBench"/>); leaves the cursor exhausted.</summary>
        internal (long Blocks, long Checksum) DecodeEveryBlock(bool withTf)
        {
            long sum = 0;
            for (var bi = 0; bi < _blockCount; bi++)
            {
                DecodeBlock(bi);
                _inBlockPos = _inBlockCount - 1;
                sum += _docIds[_inBlockPos];
                if (withTf) sum += CurrentTf(2);
            }

            CurrentDocId = int.MaxValue;
            _blockCursorIdx = _blockCount;
            return (_blockCount, sum);
        }

        public void Reset()
        {
            if (_blockCount == 0)
            {
                CurrentDocId = int.MaxValue;
                _blockCursorIdx = _blockCount;
                return;
            }

            _blockCursorIdx = 0;
            _shallowIdx = 0;
            LoadBlockHeader(0);
            DecodeBlock(0);
            _inBlockPos = 0;
            CurrentDocId = _inBlockCount > 0 ? _docIds[0] : int.MaxValue;
        }

        private void LoadBlockHeader(int bi)
        {
            var s = Span;
            var off = _blockIndexBase + (_blockStart + bi) * 16;
            _currentBlockLastDocId = BinaryPrimitives.ReadInt32LittleEndian(s[off..]);
            _currentBlockMax = _wq * BinaryPrimitives.ReadSingleLittleEndian(s[(off + 4)..]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public (double BlockMax, int BlockLastDocId) BlockMaxForDoc(int targetDocId)
        {
            if (CurrentDocId == int.MaxValue) return (0, int.MaxValue);
            var bi = _blockCursorIdx;
            var s = Span;
            while (bi < _blockCount)
            {
                var off = _blockIndexBase + (_blockStart + bi) * 16;
                var last = BinaryPrimitives.ReadInt32LittleEndian(s[off..]);
                if (last >= targetDocId)
                {
                    var max = _wq * BinaryPrimitives.ReadSingleLittleEndian(s[(off + 4)..]);
                    return (max, last);
                }

                bi++;
            }

            return (0, int.MaxValue);
        }

        /// <summary>
        /// Like <see cref="BlockMaxForDoc"/>, from block headers only, but remembers how far it looked: for targets that
        /// never decrease (one scan), so skipping block after block costs one header read each.
        /// </summary>
        public (double BlockMax, int BlockLastDocId) ShallowBlockMax(int targetDocId)
        {
            if (CurrentDocId == int.MaxValue) return (0, int.MaxValue);
            var bi = Math.Max(_shallowIdx, _blockCursorIdx);
            var s = Span;
            while (bi < _blockCount)
            {
                var off = _blockIndexBase + (_blockStart + bi) * 16;
                var last = BinaryPrimitives.ReadInt32LittleEndian(s[off..]);
                if (last >= targetDocId)
                {
                    _shallowIdx = bi;
                    return (_wq * BinaryPrimitives.ReadSingleLittleEndian(s[(off + 4)..]), last);
                }

                bi++;
            }

            _shallowIdx = bi;
            return (0, int.MaxValue);
        }

        public unsafe void MoveNext()
        {
            if (CurrentDocId == int.MaxValue) return;
            _inBlockPos++;
            if (_inBlockPos < _inBlockCount)
            {
                CurrentDocId = _docIds[_inBlockPos];
                if (System.Runtime.Intrinsics.X86.Sse.IsSupported && PrefetchAhead > 0 && _inBlockPos + PrefetchAhead < _inBlockCount)
                {
                    // The lengths a later ScoreCurrentDoc reads: on large stores they are a cache miss per document.
                    System.Runtime.Intrinsics.X86.Sse.Prefetch0(_basePtr + _docMetaBase + (long)_docIds[_inBlockPos + PrefetchAhead] * 24 + 12);
                }

                return;
            }

            _blockCursorIdx++;
            if (_blockCursorIdx >= _blockCount)
            {
                CurrentDocId = int.MaxValue;
                return;
            }

            LoadBlockHeader(_blockCursorIdx);
            DecodeBlock(_blockCursorIdx);
            _inBlockPos = 0;
            CurrentDocId = _inBlockCount > 0 ? _docIds[0] : int.MaxValue;
        }

        public void AdvanceTo(int targetDocId)
        {
            if (CurrentDocId >= targetDocId || CurrentDocId == int.MaxValue) return;

            // The target lies in the decoded block when it is not past the block's last decoded id (the header walk
            // below would stop at this block too): then only the in-block search runs.
            if (LegacyAdvance || _decodedBlockIdx != _blockCursorIdx || _inBlockCount == 0 || targetDocId > _docIds[_inBlockCount - 1])
            {
                var s = Span;
                // Skip blocks whose LastDocId < targetDocId without decoding postings!
                while (_blockCursorIdx < _blockCount)
                {
                    var off = _blockIndexBase + (_blockStart + _blockCursorIdx) * 16;
                    var last = BinaryPrimitives.ReadInt32LittleEndian(s[off..]);
                    if (last >= targetDocId)
                    {
                        break;
                    }

                    _blockCursorIdx++;
                }

                if (_blockCursorIdx >= _blockCount)
                {
                    CurrentDocId = int.MaxValue;
                    return;
                }

                if (_decodedBlockIdx != _blockCursorIdx)
                {
                    LoadBlockHeader(_blockCursorIdx);
                    DecodeBlock(_blockCursorIdx);
                    _inBlockPos = 0;
                }
            }

            if (LegacyAdvance)
            {
                while (_inBlockPos < _inBlockCount && _docIds[_inBlockPos] < targetDocId)
                {
                    _inBlockPos++;
                }
            }
            else
            {
                _inBlockPos = SeekInBlock(_inBlockPos, targetDocId);
            }

            CurrentDocId = _inBlockPos < _inBlockCount ? _docIds[_inBlockPos] : int.MaxValue;
        }

        /// <summary>
        /// The first index from <paramref name="pos"/> in the decoded block whose document is at least
        /// <paramref name="target"/> (the block's count when none is): a few steps one by one (most leaps are short), then
        /// eight ids per compare (the ids rise, so the ones below the target are a prefix).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe int SeekInBlock(int pos, int target)
        {
            var ids = _docIds;
            var cnt = Math.Min(_inBlockCount, ids.Length);
            for (var k = 0; k < 4 && pos < cnt; k++, pos++)
            {
                if (ids[pos] >= target) return pos;
            }

            if (System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated)
            {
                var t = System.Runtime.Intrinsics.Vector256.Create(target);
                fixed (int* d = ids)
                {
                    while (pos + 8 <= cnt)
                    {
                        var lt = System.Runtime.Intrinsics.Vector256.ExtractMostSignificantBits(System.Runtime.Intrinsics.Vector256.LessThan(System.Runtime.Intrinsics.Vector256.Load(d + pos), t));
                        if (lt != 0xFFu) return pos + System.Numerics.BitOperations.TrailingZeroCount(~lt);
                        pos += 8;
                    }
                }
            }

            while (pos < cnt && ids[pos] < target) pos++;
            return pos;
        }

        /// <summary>The documents and frequencies of <paramref name="cnt"/> postings from byte <paramref name="p"/>; returns the offset after them.</summary>
        private unsafe int DecodeUnchecked(int p, int cnt)
        {
            var b = _basePtr + p;
            var prev = -1;
            fixed (int* docs = _docIds, tt = _tfT, tk = _tfK, tb = _tfB)
            {
                for (var i = 0; i < cnt; i++)
                {
                    prev += (int)ReadVarint(ref b) + 1;
                    docs[i] = prev;
                    uint packed = *b++;
                    if (packed != 0xFF)
                    {
                        tt[i] = (int)(packed >> 6);
                        tk[i] = (int)((packed >> 4) & 0x03);
                        tb[i] = (int)(packed & 0x0F);
                    }
                    else
                    {
                        tt[i] = (int)ReadVarint(ref b);
                        tk[i] = (int)ReadVarint(ref b);
                        tb[i] = (int)ReadVarint(ref b);
                    }
                }
            }

            return (int)(b - _basePtr);
        }

        /// <summary>The same value as <see cref="Varint.ReadUInt32"/> for a varint of at most 5 bytes (it stops after 5).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe uint ReadVarint(ref byte* b)
        {
            uint v = *b++;
            if (v < 0x80) return v;
            v &= 0x7F;
            var shift = 7;
            while (true)
            {
                uint x = *b++;
                v |= (x & 0x7F) << shift;
                if (x < 0x80 || shift >= 28) return v;
                shift += 7;
            }
        }

        private void DecodeBlock(int bi)
        {
            _decodedBlockIdx = bi;
            var s = Span;
            var biOff = _blockIndexBase + (_blockStart + bi) * 16;
            var relOff = BinaryPrimitives.ReadInt32LittleEndian(s[(biOff + 8)..]);
            var blockOff = _postingsBase + relOff;

            var p = blockOff;
            var cnt = s[p++];
            _inBlockCount = cnt;
            _tfPackedOff = -1;
            _posArea = -1;
            if (_bitpacked && cnt == SegmentHeader.BlockSize)
            {
                _posBytesStart = UnpackDocs(blockOff, biOff, _docIds, 0);
                _posDecodedCount = 0;
                _posTotal = 0;
                PrefetchFirstLengths(cnt);
                return;
            }

            var prevDoc = -1;
            // A posting takes at most 21 bytes (a 5-byte delta, the flag byte, three 5-byte frequencies): when that many
            // per posting fit before the end of the file, decode without bounds checks. The count byte of a damaged file can
            // exceed the block buffers, so it must fit them too (the checked path then throws as before).
            var i0 = 0;
            if (!SafeDecode && p + cnt * 21L <= _totalLen
                && cnt <= _docIds.Length && cnt <= _tfT.Length && cnt <= _tfK.Length && cnt <= _tfB.Length)
            {
                p = DecodeUnchecked(p, cnt);
                i0 = cnt;
            }

            for (var i = i0; i < cnt; i++)
            {
                var delta = (int)Varint.ReadUInt32(s, ref p);
                prevDoc += delta + 1;
                _docIds[i] = prevDoc;

                var packed = s[p++];
                if (packed != 0xFF)
                {
                    _tfT[i] = packed >> 6;
                    _tfK[i] = (packed >> 4) & 0x03;
                    _tfB[i] = packed & 0x0F;
                }
                else
                {
                    _tfT[i] = (int)Varint.ReadUInt32(s, ref p);
                    _tfK[i] = (int)Varint.ReadUInt32(s, ref p);
                    _tfB[i] = (int)Varint.ReadUInt32(s, ref p);
                }
            }

            PrefetchFirstLengths(cnt);

            // Positions follow the doc/tf entries of the block; most cursors never need them (only phrase and
            // proximity checks do), so they are decoded on the first CurrentPositions() call for this block.
            _posBytesStart = p;
            _posDecodedCount = 0;
            _posTotal = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe void PrefetchFirstLengths(int cnt)
        {
            if (System.Runtime.Intrinsics.X86.Sse.IsSupported)
            {
                var upTo = Math.Min(cnt, PrefetchAhead);
                for (var i = 0; i < upTo; i++) System.Runtime.Intrinsics.X86.Sse.Prefetch0(_basePtr + _docMetaBase + (long)_docIds[i] * 24 + 12);
            }
        }

        /// <summary>The builder's cap on stored positions per document and term (ParallelSegmentBuilder.MaxStoredPositionsPerDocTerm).</summary>
        private const int MaxPositionsPerPosting = 64;

        private static InvalidDataException CorruptBlock() =>
            new("Corrupted OML2 index: a bitpacked posting block is damaged. Rebuild the index: omlsearch index <folder> --out <file>.");

        /// <summary>
        /// The 128 document ids of the full bitpacked block at <paramref name="blockOff"/> (its count byte) into
        /// <paramref name="dest"/> from <paramref name="at"/>; returns the offset of the block's positions. Everything is
        /// checked before a byte is read past the widths: widths at most 32, the packed groups inside the block and the
        /// file, and the decoded ids rising to exactly the block's stored last id, below the document count. Remembers
        /// where the frequency groups are for <see cref="EnsureTf"/> when decoding into the cursor's own block.
        /// </summary>
        private unsafe int UnpackDocs(int blockOff, int biOff, int[] dest, int at)
        {
            var s = Span;
            var p = blockOff + 1;
            if (p + 4L > _totalLen || at + SegmentHeader.BlockSize > dest.Length)
            {
                throw CorruptBlock();
            }

            int bd = s[p], bt = s[p + 1], bk = s[p + 2], bb = s[p + 3];
            var blockLen = BinaryPrimitives.ReadInt32LittleEndian(s[(biOff + 12)..]);
            var lastDoc = BinaryPrimitives.ReadInt32LittleEndian(s[biOff..]);
            var end = p + 4L + BitPack.PackedBytes(bd) + BitPack.PackedBytes(bt) + BitPack.PackedBytes(bk) + BitPack.PackedBytes(bb);
            // A frequency needs at most 31 bits (it is a non-negative int); a delta may use 32.
            if ((uint)bd > 32 || (uint)bt > 31 || (uint)bk > 31 || (uint)bb > 31
                || end > _totalLen || blockLen < 0 || end > (long)blockOff + blockLen)
            {
                throw CorruptBlock();
            }

            p += 4;
            fixed (int* d0 = dest)
            {
                var last = BitPack.UnpackIds(_basePtr + p, bd, d0 + at);
                if (last != lastDoc || (uint)lastDoc >= (uint)_docCount)
                {
                    throw CorruptBlock();
                }
            }

            if (ReferenceEquals(dest, _docIds))
            {
                _tfPackedOff = p + BitPack.PackedBytes(bd);
                _tfBitsT = bt;
                _tfBitsK = bk;
                _tfBitsB = bb;
            }

            return (int)end;
        }

        /// <summary>Unpacks the frequencies of the current bitpacked block if they are still packed.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EnsureTf()
        {
            if (_tfPackedOff >= 0)
            {
                UnpackTf();
            }
        }

        private unsafe void UnpackTf()
        {
            // Bounds were checked with the doc ids (UnpackDocs).
            var p = _basePtr + _tfPackedOff;
            fixed (int* tt = _tfT, tk = _tfK, tb = _tfB)
            {
                BitPack.Unpack(p, _tfBitsT, (uint*)tt);
                p += BitPack.PackedBytes(_tfBitsT);
                BitPack.Unpack(p, _tfBitsK, (uint*)tk);
                p += BitPack.PackedBytes(_tfBitsK);
                BitPack.Unpack(p, _tfBitsB, (uint*)tb);
            }

            _tfPackedOff = -1;
        }

        /// <summary>Decodes the positions of the block's documents up to and including <paramref name="upTo"/> (they are stored in order).</summary>
        private void DecodePositions(int upTo)
        {
            if (_posTable && _inBlockCount >= SegmentHeader.PositionTableMinDocs)
            {
                if (_posArea < 0)
                {
                    ParsePositionTable();
                }

                if (!LegacyPositionTable && !StorePassedPositions)
                {
                    try
                    {
                        DecodePositionsAt(upTo);
                    }
                    catch (IndexOutOfRangeException)
                    {
                        throw CorruptTable();
                    }

                    return;
                }

                // Legacy walk over the positions that follow the table (tests and benchmarks).
                try
                {
                    DecodePositionsCore(upTo);
                }
                catch (IndexOutOfRangeException)
                {
                    throw CorruptTable();
                }

                return;
            }

            if (!_bitpacked)
            {
                DecodePositionsCore(upTo);
                return;
            }

            // v5 segments are only written by builds that know this check: a damaged position list (or a damaged
            // frequency width that moved where the positions start) reports invalid data instead of an index error.
            try
            {
                DecodePositionsCore(upTo);
            }
            catch (IndexOutOfRangeException)
            {
                throw CorruptBlock();
            }
        }

        private void DecodePositionsCore(int upTo)
        {
            var s = Span;
            var p = _posBytesStart;
            var totalPos = _posTotal;
            var first = _posDecodedCount;
            if (!SafeDecode && !StorePassedPositions && upTo > first)
            {
                // The cursor never moves back within a block, so the positions of the documents it passed are skipped,
                // not stored: each is a count and that many varints (a varint ends at a byte below 0x80).
                p = SkipPositions(p, upTo - first);
                for (var i = first; i < upTo; i++)
                {
                    _posCounts[i] = 0;
                    _posOffsets[i] = totalPos;
                }

                first = upTo;
            }

            for (var i = first; i <= upTo; i++)
            {
                var pCnt = (int)Varint.ReadUInt32(s, ref p);
                if (_bitpacked && (uint)pCnt > MaxPositionsPerPosting)
                {
                    // The writer stores at most 64 positions per document and term: more is damage, refused before
                    // the position buffer grows for it.
                    throw CorruptBlock();
                }

                _posOffsets[i] = totalPos;
                _posCounts[i] = pCnt;

                if (totalPos + pCnt > _posData.Length)
                {
                    var nextCap = Math.Max(_posData.Length * 2, totalPos + pCnt);
                    var grown = ArrayPool<int>.Shared.Rent(nextCap);
                    Array.Copy(_posData, grown, totalPos);
                    ArrayPool<int>.Shared.Return(_posData);
                    _posData = grown;
                }

                var prevPos = 0;
                for (var pi = 0; pi < pCnt; pi++)
                {
                    var posDelta = (int)Varint.ReadUInt32(s, ref p);
                    prevPos += posDelta;
                    _posData[totalPos++] = prevPos;
                }
            }

            _posBytesStart = p;
            _posTotal = totalPos;
            _posDecodedCount = upTo + 1;
        }

        private static InvalidDataException CorruptTable() =>
            new("Corrupted OML2 index: a posting block's position table is damaged. Rebuild the index: omlsearch index <folder> --out <file>.");

        /// <summary>
        /// Reads the current block's v6 position table header (at <see cref="_posBytesStart"/>): checks the width, that
        /// the table and at least one byte per posting fit in the block and the file, and that the last end offset is
        /// exactly the length of the positions (the rest of the block). Then <see cref="_posBytesStart"/> is the first
        /// position byte, as in blocks without a table.
        /// </summary>
        private void ParsePositionTable()
        {
            var s = Span;
            var t = _posBytesStart;
            var biOff = _blockIndexBase + (_blockStart + _decodedBlockIdx) * 16;
            var blockEnd = (long)_postingsBase + BinaryPrimitives.ReadInt32LittleEndian(s[(biOff + 8)..]) + BinaryPrimitives.ReadInt32LittleEndian(s[(biOff + 12)..]);
            if ((uint)t + 1L >= (uint)s.Length || blockEnd > _totalLen)
            {
                throw CorruptTable();
            }

            int bits = s[t];
            int shift = s[t + 1];
            var entries = (_inBlockCount + (1 << (shift & 7)) - 1) >> (shift & 7);
            var area = t + 2 + (((long)entries * bits) + 7) / 8;
            // Every posting stores at least its count byte, so the positions take at least cnt (>= 16) bytes: the
            // 8-byte reads of PosEnd stay inside the block.
            if (bits > 32 || shift > 7 || area + _inBlockCount > blockEnd)
            {
                throw CorruptTable();
            }

            _posTableOff = t + 2;
            _posTableBits = bits;
            _posTableShift = shift;
            _posArea = (int)area;
            _posAreaLen = (int)(blockEnd - area);
            if (PosEnd(entries - 1) != _posAreaLen)
            {
                _posArea = -1;
                throw CorruptTable();
            }

            _posBytesStart = (int)area;
        }

        /// <summary>The end offset of posting <paramref name="i"/>'s positions (from the first position byte); table parsed.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe int PosEnd(int i)
        {
            var bit = i * _posTableBits;
            var x = BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(_basePtr + _posTableOff + (bit >> 3), 8));
            return (int)((x >> (bit & 7)) & ((1UL << _posTableBits) - 1));
        }

        /// <summary>
        /// Decodes only posting <paramref name="upTo"/>'s positions, found with the table: a jump to its group, then a
        /// walk over at most the group's earlier postings. Positions must stay inside the group and the group's last
        /// posting must end exactly where the table says; anything else is damage.
        /// </summary>
        private unsafe void DecodePositionsAt(int upTo)
        {
            var g = upTo >> _posTableShift;
            var start = g == 0 ? 0 : PosEnd(g - 1);
            var end = PosEnd(g);
            if ((uint)start >= (uint)end || end > _posAreaLen)
            {
                throw CorruptTable();
            }

            var lim = _posArea + end;
            var skip = upTo & ((1 << _posTableShift) - 1);
            var last = skip == (1 << _posTableShift) - 1 || upTo == _inBlockCount - 1;
            var from = _posArea + start;
            if (skip > 0)
            {
                // SkipPositions reads inside the file; a damaged list that runs past the group is caught here.
                from = SkipPositions(from, skip);
                if (from >= lim)
                {
                    throw CorruptTable();
                }
            }

            int pCnt;
            int endAt;
            if (lim + 5L <= _totalLen)
            {
                // A varint starts only before the limit and reads at most 5 bytes: inside the file.
                var b = _basePtr + from;
                var limPtr = _basePtr + lim;
                pCnt = (int)ReadVarint(ref b);
                if ((uint)pCnt > MaxPositionsPerPosting)
                {
                    throw CorruptTable();
                }

                fixed (int* dst = _posData)
                {
                    var prevPos = 0;
                    for (var pi = 0; pi < pCnt; pi++)
                    {
                        if (b >= limPtr)
                        {
                            throw CorruptTable();
                        }

                        prevPos += (int)ReadVarint(ref b);
                        dst[pi] = prevPos;
                    }
                }

                endAt = (int)(b - _basePtr);
            }
            else
            {
                var s = Span[..lim];
                var p = from;
                try
                {
                    pCnt = (int)Varint.ReadUInt32(s, ref p);
                    if ((uint)pCnt > MaxPositionsPerPosting)
                    {
                        throw CorruptTable();
                    }

                    var prevPos = 0;
                    for (var pi = 0; pi < pCnt; pi++)
                    {
                        prevPos += (int)Varint.ReadUInt32(s, ref p);
                        _posData[pi] = prevPos;
                    }
                }
                catch (IndexOutOfRangeException)
                {
                    throw CorruptTable();
                }

                endAt = p;
            }

            // The group's last posting ends exactly at the table's offset; an earlier one leaves room for the next.
            if (last ? endAt != lim : endAt >= lim)
            {
                throw CorruptTable();
            }

            // The walking path can take over from here (a legacy switch flipped between two documents of the block).
            _posOffsets[upTo] = 0;
            _posCounts[upTo] = pCnt;
            _posTotal = pCnt;
            _posBytesStart = endAt;
            _posDecodedCount = upTo + 1;
        }

        /// <summary>The offset after the positions of <paramref name="docs"/> documents starting at byte <paramref name="p"/>.</summary>
        private unsafe int SkipPositions(int p, int docs)
        {
            var s = Span;
            var d = 0;
            if (!LegacySkipPositions && System.Runtime.Intrinsics.X86.Avx2.IsSupported)
            {
                // 64 bytes per step, one bit per byte that ends a varint, the count varint read without bounds checks.
                // Only while the count varint (at most 5 bytes read) and the step lie in the file.
                while (d < docs && (long)p + 5 + 64 <= _totalLen)
                {
                    var b = _basePtr + p;
                    var cnt = (int)ReadVarint(ref b);
                    var q = (int)(b - _basePtr);
                    while (cnt > 0 && (long)q + 64 <= _totalLen)
                    {
                        var lo = (uint)System.Runtime.Intrinsics.X86.Avx2.MoveMask(System.Runtime.Intrinsics.X86.Avx.LoadVector256(_basePtr + q));
                        var hi = (uint)System.Runtime.Intrinsics.X86.Avx2.MoveMask(System.Runtime.Intrinsics.X86.Avx.LoadVector256(_basePtr + q + 32));
                        var ends = ~(((ulong)hi << 32) | lo);
                        var n = System.Numerics.BitOperations.PopCount(ends);
                        if (n < cnt)
                        {
                            cnt -= n;
                            q += 64;
                            continue;
                        }

                        // The cnt-th end of this step (lowest set bits cleared one by one: no bit deposit, which is slow on some CPUs).
                        for (var k = 1; k < cnt; k++) ends &= ends - 1;
                        q += System.Numerics.BitOperations.TrailingZeroCount(ends) + 1;
                        cnt = 0;
                    }

                    while (cnt > 0)
                    {
                        if (s[q++] < 0x80) cnt--;
                    }

                    p = q;
                    d++;
                }
            }

            for (; d < docs; d++)
            {
                var cnt = (int)Varint.ReadUInt32(s, ref p);
                // 16 bytes at a time while they lie inside the file: one bit per byte that ends a varint.
                while (cnt > 0 && p + 16 <= _totalLen && System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated)
                {
                    var v = System.Runtime.Intrinsics.Vector128.Load(_basePtr + p);
                    var ends = ~System.Runtime.Intrinsics.Vector128.ExtractMostSignificantBits(v) & 0xFFFFu;
                    var n = System.Numerics.BitOperations.PopCount(ends);
                    if (n < cnt)
                    {
                        cnt -= n;
                        p += 16;
                        continue;
                    }

                    // The cnt-th end inside this chunk.
                    for (var k = 1; k < cnt; k++) ends &= ends - 1;
                    p += System.Numerics.BitOperations.TrailingZeroCount(ends) + 1;
                    cnt = 0;
                }

                while (cnt > 0)
                {
                    if (s[p++] < 0x80) cnt--;
                }
            }

            return p;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        /// <summary>Term frequency of the current document in a field (0 title, 1 keys, 2 body).</summary>
        public int CurrentTf(int field)
        {
            EnsureTf();
            return field == 0 ? _tfT[_inBlockPos] : field == 1 ? _tfK[_inBlockPos] : _tfB[_inBlockPos];
        }

        public double ScoreCurrentDoc(SearchOptions opts, double avgT, double avgK, double avgB)
        {
            EnsureTf();
            var docId = CurrentDocId;
            var lenOff = _docMetaBase + docId * 24 + 12;
            var s = Span;
            var lenT = BinaryPrimitives.ReadInt32LittleEndian(s[lenOff..]);
            var lenK = BinaryPrimitives.ReadInt32LittleEndian(s[(lenOff + 4)..]);
            var lenB = BinaryPrimitives.ReadInt32LittleEndian(s[(lenOff + 8)..]);

            double x = 0;
            var t = _tfT[_inBlockPos];
            var k = _tfK[_inBlockPos];
            var b = _tfB[_inBlockPos];

            if (t > 0) x += opts.TitleWeight * t / (1.0 - opts.TitleB + opts.TitleB * lenT / avgT);
            if (k > 0) x += opts.KeysWeight * k / (1.0 - opts.KeysB + opts.KeysB * lenK / avgK);
            if (b > 0) x += opts.BodyWeight * b / (1.0 - opts.BodyB + opts.BodyB * lenB / avgB);

            return _wq * _idf * x / (opts.K1 + x);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<int> CurrentPositions()
        {
            if (_inBlockPos >= _posDecodedCount)
            {
                DecodePositions(_inBlockPos);
            }

            return _posData.AsSpan(_posOffsets[_inBlockPos], _posCounts[_inBlockPos]);
        }

        public void Dispose()
        {
            ArrayPool<int>.Shared.Return(_docIds);
            ArrayPool<int>.Shared.Return(_tfT);
            ArrayPool<int>.Shared.Return(_tfK);
            ArrayPool<int>.Shared.Return(_tfB);
            ArrayPool<int>.Shared.Return(_posOffsets);
            ArrayPool<int>.Shared.Return(_posCounts);
            ArrayPool<int>.Shared.Return(_posData);
        }
    }
}

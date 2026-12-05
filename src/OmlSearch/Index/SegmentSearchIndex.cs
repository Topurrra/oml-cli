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
        return OpenBuffer(buf, options, expectedSignatureKey);
    }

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

    internal int GetTermDf(string term)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var span = _buffer.Span;
        var tid = LookupTermId(span, term);
        return tid >= 0 ? ReadTermMeta(span, tid).Df : 0;
    }

    internal void CollectQueryTerms(string query, HashSet<string> dest)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(query)) return;
        var span = _buffer.Span;
        var parsed = QueryParser.Parse(query, _options.ParseOperators);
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
        var parsed = QueryParser.Parse(query, _options.ParseOperators);
        var (own, weights, _, conceptAdditions) = ExpandQuery(span, parsed, globalStats);
        var rawTerms = TextAnalyzer.Tokens(parsed.PositiveText, _options.Normalize, Mode)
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

    internal SearchResult SearchWithGlobalStats(string query, int top, Func<SearchDocument, bool>? filter, GlobalSearchStats? globalStats) =>
        SearchWithGlobalStatsCore(query, top, filter, globalStats, out _);

    internal SearchResult SearchWithGlobalStatsRaw(
        string query,
        int top,
        Func<SearchDocument, bool>? filter,
        GlobalSearchStats? globalStats,
        out List<(SearchHit Hit, double RawScore)> rawScoredHits,
        SearchScope? scope = null,
        FacetAccumulator? facetSink = null) =>
        SearchWithGlobalStatsCore(query, top, filter, globalStats, out rawScoredHits, scope, facetSink);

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
        FacetAccumulator? facetSink = null)
    {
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
        var parsed = ApplyScope(QueryParser.Parse(query, _options.ParseOperators), scope);

        if (_options.Substring)
        {
            var subRes = SearchSubstring(span, parsed, query, top, filter, sw);
            rawScoredHits = subRes.Hits.Select(static h => (h, h.Score)).ToList();
            return subRes;
        }

        var tPhase = QueryProfiler.Start();
        var (own, weights, positivePrimaryTerms, conceptAdditions) = ExpandQuery(span, parsed, globalStats);
        var rawTerms = TextAnalyzer.Tokens(parsed.PositiveText, _options.Normalize, Mode)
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

        var excludedDocs = ComputeExcludedDocs(span, parsed);
        var phraseReqTerms = CollectRequiredPhraseTerms(span, parsed);
        var hasFilters = parsed.Filters.Count > 0 || filter is not null;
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
            CollectFacets(span, parsed, weights, exactMap, excludedDocs, filter, facetSink);
        }

        tPhase = QueryProfiler.Start();

        var avgT = globalStats?.AvgLenTitle ?? _header.AvgLenTitle;
        var avgK = globalStats?.AvgLenKeys ?? _header.AvgLenKeys;
        var avgB = globalStats?.AvgLenBody ?? _header.AvgLenBody;
        var docN = globalStats?.TotalDocs ?? _header.DocCount;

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
            cursorList.Add(new TermCursor(span, _header, tid, wq, idf, meta));
        }

        var cursors = cursorList.ToArray();
        var canUseWand = globalStats is null &&
                         !hasFilters &&
                         !hasPosPhrases &&
                         (excludedDocs is null || excludedDocs.Count == 0) &&
                         ParametersMatchBuild();

        // Keep wide enough candidate heap to survive dedup + proximity re-ranking cleanly
        var scoreFusion = _options.Fusion != HybridFusion.Rrf &&
                          _options.Hybrid &&
                          _options.Embedder is not null &&
                          _header.HasVectors;
        var candidateLimit = Math.Max(top * (scoreFusion ? Math.Max(1, _options.FusionDepthFactor) : 8), 64);
        var proxSlack = positivePrimaryTerms.Count >= 2 && _options.ProximityWeight > 0
            ? _options.ProximityWeight
            : 0.0;

        var candidateDocs = new List<CandidateDoc>(Math.Min(candidateLimit, _header.DocCount));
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

                    if (hasFilters && !PassesFilters(span, docId, parsed.Filters, filter))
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

        // 2. Run Block-Max WAND (or exhaustive DAAT when WAND skipping disabled)
        if (cursors.Length > 0)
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

        foreach (var c in cursors)
        {
            c.Dispose();
        }

        QueryProfiler.Stop(QueryProfiler.Lexical, tPhase);
        tPhase = QueryProfiler.Start();

        // 3. Apply soft multi-term proximity tie-breaker on top candidates (and single-candidate segments under multi-segment global stats)
        if (proxSlack > 0 &&
            (candidateDocs.Count > 1 || (globalStats is not null && candidateDocs.Count > 0)) &&
            positivePrimaryTerms.Count >= 2)
        {
            ApplyProximityBoost(span, candidateDocs, positivePrimaryTerms, top);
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

        if (useHybrid)
        {
            var embedder = _options.Embedder!;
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

            var semLimit = Math.Max(top * 6, 48);
            var qVec = EmbedQueryInt8(parsed.PositiveText, embedder, out var qScale);
            var semHits = qVec is null
                ? []
                : ScanSemanticVectors(
                    span,
                    qVec,
                    qScale,
                    semLimit,
                    excludedDocs,
                    hasPosPhrases ? parsed.PositivePhrases : null,
                    hasFilters ? parsed.Filters : null,
                    filter);

            if (semHits.Count > 0)
            {
                bestSemCos = semHits[0].Cos;
            }

            QueryProfiler.Stop(QueryProfiler.Semantic, tPhase);
            tPhase = QueryProfiler.Start();
            if (scoreFusion)
            {
                candidateDocs = FuseByScore(span, candidateDocs, semHits, qVec, qScale, exactMap);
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
        while (idx < candidateDocs.Count && shown.Count < rerankCap)
        {
            var runEnd = idx + 1;
            while (runEnd < candidateDocs.Count &&
                   candidateDocs[runEnd].Tier == candidateDocs[idx].Tier &&
                   candidateDocs[runEnd].Score == candidateDocs[idx].Score)
            {
                runEnd++;
            }

            if (runEnd - idx == 1)
            {
                var candDoc = DecodeDoc(span, candidateDocs[idx].DocId);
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
                    var candDoc = DecodeDoc(span, item.Cand.DocId);
                    if (!IsDuplicateShown(shown, candDoc))
                    {
                        shown.Add((candDoc, item.Cand.DocId, item.Cand.Score, item.Cand.Tier));
                        if (shown.Count == rerankCap) break;
                    }
                }
            }

            idx = runEnd;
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
                var bestLexDoc = bestLexDocId >= 0 ? DecodeDoc(span, bestLexDocId) : hits[0].Document;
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
        HashSet<int>? excludedDocs,
        Func<SearchDocument, bool>? userFilter,
        FacetAccumulator sink)
    {
        var matched = new HashSet<int>();
        foreach (var term in weights.Keys)
        {
            var tid = LookupTermId(span, term);
            if (tid >= 0)
            {
                CollectAllDocsForTerm(span, tid, matched);
            }
        }

        if (exactMap is not null)
        {
            matched.UnionWith(exactMap.Keys);
        }

        if (excludedDocs is not null)
        {
            matched.ExceptWith(excludedDocs);
        }

        var hasPhrases = parsed.PositivePhrases.Count > 0;
        var hasFilters = parsed.Filters.Count > 0 || userFilter is not null;
        var keyBytes = new byte[sink.Fields.Length][];
        for (var i = 0; i < keyBytes.Length; i++)
        {
            keyBytes[i] = Encoding.UTF8.GetBytes(sink.Fields[i]);
        }

        foreach (var docId in matched)
        {
            if (hasPhrases && !MatchesAllPositivePhrases(span, docId, parsed.PositivePhrases)) continue;
            if (hasFilters && !PassesFilters(span, docId, parsed.Filters, userFilter)) continue;

            for (var f = 0; f < sink.Fields.Length; f++)
            {
                switch (sink.Fields[f])
                {
                    case "kind":
                        sink.Add(f, DecodeKind(span, docId));
                        break;
                    case "tag":
                        var tags = DecodeDoc(span, docId).Tags;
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

        var w = Math.Clamp(_options.SemanticWeight, 0.0, 1.0);
        var addSemantic = _options.Fusion == HybridFusion.Linear;
        var count = lexical.Count + (addSemantic ? semHits.Count : 0);
        var ids = new List<int>(count);
        var lexScore = new List<double>(count);
        var tiers = new List<int>(count);
        var cosList = new List<float>(count);
        var inLex = new HashSet<int>(lexical.Count);

        foreach (var c in lexical)
        {
            inLex.Add(c.DocId);
            ids.Add(c.DocId);
            lexScore.Add(c.Score);
            tiers.Add(c.Tier);
            cosList.Add(CosineForDoc(span, c.DocId, qVec, qScale));
        }

        if (addSemantic)
        {
            foreach (var (docId, cos) in semHits)
            {
                if (inLex.Contains(docId)) continue;
                ids.Add(docId);
                lexScore.Add(0.0);
                tiers.Add(exactMap is not null && exactMap.TryGetValue(docId, out var ex) ? ex.Tier : 0);
                cosList.Add(cos);
            }
        }

        if (ids.Count == 0)
        {
            return lexical;
        }

        var bestLex = 0.0;
        foreach (var s in lexScore) bestLex = Math.Max(bestLex, s);
        var minCos = float.MaxValue;
        var maxCos = float.MinValue;
        foreach (var c in cosList)
        {
            minCos = Math.Min(minCos, c);
            maxCos = Math.Max(maxCos, c);
        }

        var cosRange = maxCos - minCos;
        var gatedDoc = -1;
        if (_options.LexicalConfidenceGap > 0 && lexical.Count > 0 && lexical[0].Score > 0)
        {
            var second = lexical.Count > 1 && lexical[1].Tier == lexical[0].Tier ? lexical[1].Score : 0.0;
            if ((lexical[0].Score - second) / lexical[0].Score >= _options.LexicalConfidenceGap)
            {
                gatedDoc = lexical[0].DocId;
            }
        }

        var fused = new List<CandidateDoc>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            var lexNorm = bestLex > 0 ? lexScore[i] / bestLex : 0.0;
            var semNorm = cosRange > 0 ? (cosList[i] - minCos) / cosRange : 0.0;
            var score = ids[i] == gatedDoc ? 2.0 : (1.0 - w) * lexNorm + w * semNorm;
            fused.Add(new CandidateDoc(ids[i], tiers[i], 100.0 * score));
        }

        fused.Sort(static (a, b) =>
        {
            var cmp = b.Tier.CompareTo(a.Tier);
            if (cmp != 0) return cmp;
            cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.DocId.CompareTo(b.DocId);
        });
        return fused;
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
        HashSet<int>? excludedDocs,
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

        foreach (var (raw, term) in TextAnalyzer.Tokens(parsed.PositiveText, _options.Normalize, Mode).DistinctBy(static t => t.Term).Take(64))
        {
            var termExists = LookupTermId(span, term) >= 0 ||
                             (globalStats is not null && globalStats.GlobalDf.GetValueOrDefault(term) > 0);
            var typo = _options.Typos
                       && !termExists
                       && raw.Length >= 4
                       && raw.Length <= 24
                       && raw.All(char.IsLetter)
                       && _domain.SynonymsOf(term).Length == 0;

            string[] matches = typo ? [term, .. SymSpellCorrections(span, raw)] : [term];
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

    private IEnumerable<string> SymSpellCorrections(ReadOnlySpan<byte> span, string raw)
    {
        if (_header.SymBucketCount == 0 || _header.VocabCount == 0)
        {
            return [];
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
        ProbeSymHash(span, Varint.Fnv1a64(rawSpan), seenVocab, rawSpan, -1, -1);
        for (var i = 0; i < rawSpan.Length; i++)
        {
            ProbeSymHash(span, Varint.Fnv1a64WithSkip(rawSpan, i), seenVocab, rawSpan, i, -1);
            if (max >= 2)
            {
                for (var j = i + 1; j < rawSpan.Length; j++)
                {
                    ProbeSymHash(span, Varint.Fnv1a64WithSkip(rawSpan, i, j), seenVocab, rawSpan, i, j);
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

        return candidates
            .OrderBy(static c => c.Value.Dist)
            .ThenByDescending(static c => c.Value.Df)
            .ThenBy(static c => c.Key, StringComparer.Ordinal)
            .Take(3)
            .Select(static c => c.Key);
    }

    private void ProbeSymHash(ReadOnlySpan<byte> span, ulong h, HashSet<int> seenVocab, ReadOnlySpan<char> raw, int skip1, int skip2)
    {
        if (_header.Version >= 3)
        {
            ProbeSymHashV3(span, h, seenVocab, raw, skip1, skip2);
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

    private HashSet<int>? ComputeExcludedDocs(ReadOnlySpan<byte> span, ParsedQuery parsed)
    {
        if (parsed.NegativeTerms.Count == 0 && parsed.NegativePhrases.Count == 0)
        {
            return null;
        }

        var excluded = new HashSet<int>();
        foreach (var neg in parsed.NegativeTerms)
        {
            foreach (var term in TextAnalyzer.Terms(neg, _options.Normalize, Mode))
            {
                var tid = LookupTermId(span, term);
                if (tid >= 0) CollectAllDocsForTerm(span, tid, excluded);
            }
        }

        foreach (var phrase in parsed.NegativePhrases)
        {
            CollectPhraseDocs(span, phrase, excluded);
        }

        return excluded;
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

    private void ApplyProximityBoost(ReadOnlySpan<byte> span, List<CandidateDoc> candidates, List<string> primaryTerms, int top)
    {
        if (primaryTerms.Count < 2 || candidates.Count == 0) return;

        var tidList = new List<int>(8);
        foreach (var t in primaryTerms)
        {
            var id = LookupTermId(span, t);
            if (id >= 0 && !tidList.Contains(id))
            {
                tidList.Add(id);
                if (tidList.Count == 8) break;
            }
        }

        if (tidList.Count < 2) return;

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

        try
        {
            // Visit the top `limit` candidates in strictly ascending DocId order so each TermCursor
            // makes a single monotonic forward pass without needing resets or skipping resets on continue.
            var evalOrder = new int[limit];
            for (var i = 0; i < limit; i++) evalOrder[i] = i;
            Array.Sort(evalOrder, (a, b) => candidates[a].DocId.CompareTo(candidates[b].DocId));

            foreach (var ci in evalOrder)
            {
                var docId = candidates[ci].DocId;
                var termPos = new List<int[]>(tidList.Count);

                for (var ti = 0; ti < cursors.Length; ti++)
                {
                    cursors[ti].AdvanceTo(docId);
                    if (cursors[ti].CurrentDocId == docId)
                    {
                        var posSpan = cursors[ti].CurrentPositions();
                        if (posSpan.Length > 0)
                        {
                            termPos.Add(posSpan.ToArray());
                        }
                    }
                }

                if (termPos.Count < 2) continue;

                // Count pairs of distinct query terms occurring within distance <= 2 in the same field
                var closePairs = 0;
                for (var a = 0; a < termPos.Count - 1; a++)
                {
                    for (var b = a + 1; b < termPos.Count; b++)
                    {
                        if (HasClosePair(termPos[a], termPos[b], maxDist: 2))
                        {
                            closePairs++;
                        }
                    }
                }

                if (closePairs > 0)
                {
                    var totalPairs = termPos.Count * (termPos.Count - 1) / 2.0;
                    var bonus = _options.ProximityWeight * (closePairs / totalPairs);
                    var old = candidates[ci];
                    candidates[ci] = new CandidateDoc(old.DocId, old.Tier, old.Score + bonus);
                }
            }
        }
        finally
        {
            foreach (var c in cursors) c.Dispose();
        }
    }

    private static bool HasClosePair(int[] pa, int[] pb, int maxDist)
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
        Func<SearchDocument, bool>? userFilter)
    {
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
                    doc ??= DecodeDoc(span, docId);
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
                doc ??= DecodeDoc(span, docId);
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
        var parsed = QueryParser.Parse(query, _options.ParseOperators);
        var (own, _, _, _) = ExpandQuery(_buffer.Span, parsed, globalStats: null);
        return CoverageWithOwn(doc, own);
    }

    private double CoverageWithOwn(SearchDocument doc, List<(string Term, string[] Matches)> own)
    {
        if (own.Count == 0) return 0;

        var fields = _options.Fields
            ? new[] { doc.Title, doc.IndexedKeys, doc.Body }
            : new[] { doc.Title + "\n" + doc.IndexedKeys + "\n" + doc.Body };

        var docTerms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in fields)
        {
            foreach (var (_, t) in TextAnalyzer.Tokens(f, _options.Normalize, Mode))
            {
                docTerms.Add(t);
            }
        }

        return own.Count(o => o.Matches.Any(docTerms.Contains)) / (double)own.Count;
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

    private int LookupTermId(ReadOnlySpan<byte> span, string term)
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
    private void ProbeSymHashV3(ReadOnlySpan<byte> span, ulong h, HashSet<int> seenVocab, ReadOnlySpan<char> raw, int skip1, int skip2)
    {
        var n = _header.SymBucketCount;
        if (n == 0) return;

        var dirBits = _header.SymDirBits;
        var bucketsOff = (int)_header.Section(SegmentSection.SymBuckets).Offset;
        var dirLen = (1 << dirBits) + 1;
        var valsOff = bucketsOff + dirLen * 4;
        var keysOff = valsOff + n * 4;
        var prefix = SymLayout.Prefix(h, dirBits);
        var lo = BinaryPrimitives.ReadInt32LittleEndian(span[(bucketsOff + prefix * 4)..]);
        var hi = BinaryPrimitives.ReadInt32LittleEndian(span[(bucketsOff + (prefix + 1) * 4)..]);
        if (lo < 0 || hi > n || lo >= hi) return;

        var key = SymLayout.Key(h, dirBits);
        // Lower bound of key in keys[lo..hi)
        int a = lo, b = hi;
        while (a < b)
        {
            var mid = a + ((b - a) >> 1);
            if (BinaryPrimitives.ReadUInt16LittleEndian(span[(keysOff + mid * 2)..]) < key) a = mid + 1;
            else b = mid;
        }

        var poolSec = _header.Section(SegmentSection.SymPool);
        var poolInts = (int)(poolSec.Length / 4);
        Span<char> wordBuf = stackalloc char[128];
        for (var i = a; i < hi && BinaryPrimitives.ReadUInt16LittleEndian(span[(keysOff + i * 2)..]) == key; i++)
        {
            var val = BinaryPrimitives.ReadUInt32LittleEndian(span[(valsOff + i * 4)..]);
            if ((val & SymLayout.PoolFlag) == 0)
            {
                AcceptIfVariant(span, (int)val, seenVocab, raw, skip1, skip2, wordBuf);
                continue;
            }

            var off = (int)(val & ~SymLayout.PoolFlag);
            if (off >= poolInts) continue;
            var cnt = BinaryPrimitives.ReadInt32LittleEndian(span[((int)poolSec.Offset + off * 4)..]);
            if (cnt < 0 || cnt > poolInts - off - 1) continue;
            for (var k = 0; k < cnt; k++)
            {
                var vid = BinaryPrimitives.ReadInt32LittleEndian(span[((int)poolSec.Offset + (off + 1 + k) * 4)..]);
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

    private SearchDocument DecodeDoc(ReadOnlySpan<byte> span, int docId)
    {
        var metaOff = (int)_header.Section(SegmentSection.DocMeta).Offset + docId * 24;
        var blobOff = BinaryPrimitives.ReadInt64LittleEndian(span[metaOff..]);
        var blobLen = BinaryPrimitives.ReadInt32LittleEndian(span[(metaOff + 8)..]);
        var blobBase = (int)_header.Section(SegmentSection.DocBlob).Offset + (int)blobOff;
        return ParallelSegmentBuilder.DecodeDocBlob(span.Slice(blobBase, blobLen), _header.HasLexicalKeys);
    }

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

    private unsafe List<(int DocId, float Cos)> ScanSemanticVectors(
        ReadOnlySpan<byte> span,
        sbyte[] qArr,
        float qScale,
        int semLimit,
        HashSet<int>? excludedDocs,
        List<string>? positivePhrases,
        List<FieldFilter>? filters,
        Func<SearchDocument, bool>? userFilter)
    {
        var dim = _header.VectorDim;
        var docCount = _header.DocCount;
        var stride = 4 + dim;
        var vecFloor = (float)_options.SemanticFloor;
        var rawLimit = Math.Min(docCount, (excludedDocs is null && positivePhrases is null && filters is null && userFilter is null)
            ? semLimit
            : Math.Max(semLimit * 4, 128));

        var rawTop = new List<(int DocId, float Cos)>(rawLimit);

        fixed (byte* pSeg = span)
        fixed (sbyte* pQuery = qArr)
        {
            var pVecBase = pSeg + _header.VectorData.Offset;
            if (docCount < 8192)
            {
                var qSpan = new ReadOnlySpan<sbyte>(pQuery, dim);
                var pq = new PriorityQueue<(int DocId, float Cos), float>(rawLimit + 1);
                var minThreshold = vecFloor;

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
                        pq.Enqueue((d, cos), cos);
                        if (pq.Count == rawLimit && pq.TryPeek(out _, out var minC)) minThreshold = Math.Max(vecFloor, minC);
                    }
                    else if (cos > minThreshold)
                    {
                        pq.EnqueueDequeue((d, cos), cos);
                        if (pq.TryPeek(out _, out var minC)) minThreshold = Math.Max(vecFloor, minC);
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
                    var pq = new PriorityQueue<(int DocId, float Cos), float>(rawLimit + 1);
                    var minThreshold = vecFloor;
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
                            pq.Enqueue((d, cos), cos);
                            if (pq.Count == rawLimit && pq.TryPeek(out _, out var minC)) minThreshold = Math.Max(vecFloor, minC);
                        }
                        else if (cos > minThreshold)
                        {
                            pq.EnqueueDequeue((d, cos), cos);
                            if (pq.TryPeek(out _, out var minC)) minThreshold = Math.Max(vecFloor, minC);
                        }
                    }

                    var local = new List<(int DocId, float Cos)>(pq.Count);
                    while (pq.Count > 0) local.Add(pq.Dequeue());
                    shardLists[s] = local;
                });

                foreach (var sl in shardLists) rawTop.AddRange(sl);
            }
        }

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
            if ((filters is not null || userFilter is not null) && !PassesFilters(span, docId, filters, userFilter)) continue;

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

    private readonly record struct CandidateDoc(int DocId, int Tier, double Score);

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
        private int _posBytesStart;
        private bool _positionsDecoded;

        private readonly unsafe byte* _basePtr;
        private readonly int _totalLen;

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

        public double TermMax => _termMax;
        public int CurrentDocId { get; private set; }

        public void Reset()
        {
            if (_blockCount == 0)
            {
                CurrentDocId = int.MaxValue;
                _blockCursorIdx = _blockCount;
                return;
            }

            _blockCursorIdx = 0;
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

        public void MoveNext()
        {
            if (CurrentDocId == int.MaxValue) return;
            _inBlockPos++;
            if (_inBlockPos < _inBlockCount)
            {
                CurrentDocId = _docIds[_inBlockPos];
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

            while (_inBlockPos < _inBlockCount && _docIds[_inBlockPos] < targetDocId)
            {
                _inBlockPos++;
            }

            CurrentDocId = _inBlockPos < _inBlockCount ? _docIds[_inBlockPos] : int.MaxValue;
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

            var prevDoc = -1;
            for (var i = 0; i < cnt; i++)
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

            // Positions follow the doc/tf entries of the block; most cursors never need them (only phrase and
            // proximity checks do), so they are decoded on the first CurrentPositions() call for this block.
            _posBytesStart = p;
            _positionsDecoded = false;
        }

        private void DecodePositions()
        {
            _positionsDecoded = true;
            var s = Span;
            var p = _posBytesStart;
            var cnt = _inBlockCount;
            var totalPos = 0;
            for (var i = 0; i < cnt; i++)
            {
                var pCnt = (int)Varint.ReadUInt32(s, ref p);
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
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        /// <summary>Term frequency of the current document in a field (0 title, 1 keys, 2 body).</summary>
        public int CurrentTf(int field) =>
            field == 0 ? _tfT[_inBlockPos] : field == 1 ? _tfK[_inBlockPos] : _tfB[_inBlockPos];

        public double ScoreCurrentDoc(SearchOptions opts, double avgT, double avgK, double avgB)
        {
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
            if (!_positionsDecoded)
            {
                DecodePositions();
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

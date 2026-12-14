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
    /// <summary>
    /// Runs a query up to the lexical candidates (and, for hybrid, the semantic hits) without materialising hits, so a
    /// store can merge the candidates of several sources and fuse them once. Does what the first half of the search
    /// does.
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
        return CollectPartial(
            _buffer.Span,
            parsed,
            query,
            top,
            filter,
            globalStats,
            scope,
            facetSink,
            MakeIdGate(idFilter, maskVersion, scope),
            forceExhaustive,
            mode,
            shared,
            shownTop);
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
        var semEarly = StartEarlySemantic(
            span, parsed, semEarlyLimit, excludedDocs is not null || hasPosPhrases || hasFilters);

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
                cursor.BoundScale = localIdf > 0
                    ? idf / localIdf * GlobalLengthFactor(globalStats)
                    : double.PositiveInfinity;
            }

            cursorList.Add(cursor);
        }

        var cursors = cursorList.ToArray();
        // A filter the column index turned into a document bit set does not stop Block-Max WAND: a document the set
        // rejects is skipped like one the bounds skip, and only accepted documents raise the threshold.
        var bitsOnly = idFilter is { BitsOnly: true } && parsed.Filters.Count == 0 && filter is null;
        var canUseWand = globalStats is null &&
                         (!hasFilters || bitsOnly) &&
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

        // A store fusing hybrid results across sources keeps, like the WAND path of one segment, the best
        // candidateLimit
        // lexical candidates (by score before the proximity bonus) when the query has no filters, phrases or
        // exclusions,
        // and every match otherwise. Global statistics switch the WAND path off, so the exact scan with a heap does it.
        var globalWandLike = globalHybrid && parsed.Filters.Count == 0 && filter is null && scope?.IdFilter is null
            && idFilter?.DocBits is null &&
                             parsed.PositivePhrases.Count == 0 && parsed.NegativeTerms.Count == 0
                                 && parsed.NegativePhrases.Count == 0 &&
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
                        !canUseWand && !forceExhaustive && !ForceExhaustiveScan &&
                        !hasPosPhrases && exactHeap == 0 && !globalWandLike &&
                        mode != PartialMode.GlobalLexical &&
                        ParametersMatchBuild();
        double[]? dense = null;
        var leftoverScore = double.NaN;
        var leftoverDoc = -1;

        // Most sources keep a few candidates; the list grows when more are kept (a 320-entry list per source and
        // query was most of a search's allocation).
        var candidateDocs = new List<CandidateDoc>(
            Math.Min(Math.Min(candidateLimit, _header.DocCount), 16));
        var seenExact = new HashSet<int>();

        // Exact-match candidates are scored directly: their +25/+6/+tier bonus puts them outside the term upper bounds.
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

                foreach (var c in cursors)
                {
                    c.Reset();
                }
            }
        }

        // A lexical search of one segment with at most two cursors (whose sum cannot depend on the order) keeps the
        // same top candidateLimit list but prunes against the shown count's k-th best, like the store's sources; a
        // document left out that way sends the search back here with forceExhaustive (the plain WAND scan below).
        var tightWand = canUseWand && cursors.Length is > 0 and <= 2 && mode == PartialMode.Local && !forceExhaustive &&
                        !ForceExhaustiveScan &&
                        !(_options.Hybrid && _options.Embedder is not null && _header.HasVectors);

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
                hasFilters && !bitsOnly ? parsed.Filters : null,
                filter,
                avgT,
                avgK,
                avgB,
                candidateDocs,
                bitsOnly ? idFilter!.DocBits : null);
        }
        else if (cursors.Length > 0 && rankedRrf)
        {
            // (a source whose query terms are all absent has no matches and nothing to rank)
            dense = ArrayPool<double>.Shared.Rent(_header.DocCount);
            Array.Fill(dense, double.NaN, 0, _header.DocCount);
            var denseParts = Math.Clamp(_header.DocCount / 16384, 1, 4);
            if (denseParts >= 2 && mode != PartialMode.Local && !_options.SingleThreadSearch)
            {
                // A store's source (whose filters are already called from several sources at once) splits the scan
                // into document ranges: every document's score is computed alone, so the array is the same.
                RunDenseScanParallel(
                    cursors,
                    denseParts,
                    seenExact,
                    excludedDocs?.Materialize(),
                    parsed.Filters.Count > 0 ? parsed.Filters : null,
                    filter,
                    idFilter,
                    avgT,
                    avgK,
                    avgB,
                    dense);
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

        // Soft multi-term proximity tie-breaker on the top candidates (also a single candidate under global
        // statistics).
        if (proxSlack > 0 &&
            (candidateDocs.Count > 1 || (globalStats is not null && candidateDocs.Count > 0)) &&
            positivePrimaryTerms.Count >= 2)
        {
            // On the pruned path (which checks bounds when showing hits) candidates that cannot reach the shown ranks
            // even with the full bonus need no positions.
            var skipRank = (exactHeap > 0 || tightWand) && !globalHybrid
                ? Math.Max(2, _options.Reranker is not null ? Math.Max(shownCap * 3, 24) : shownCap)
                : 0;
            var unboostedBelow = ApplyProximityBoost(
                span,
                candidateDocs,
                positivePrimaryTerms,
                top,
                skipRank,
                mode != PartialMode.Local ? globalStats : null,
                shared);
            if (!double.IsNaN(unboostedBelow))
            {
                leftOut.StrictlyBelow = double.IsNaN(leftOut.StrictlyBelow)
                    ? unboostedBelow
                    : Math.Max(leftOut.StrictlyBelow, unboostedBelow);
            }
        }

        // Order: tier descending, score descending, document id ascending.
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
}

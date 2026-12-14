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
    /// Second half of a single-segment search: local fusion, then the top documents decoded, deduplicated and shown.
    /// </summary>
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
                    var tier = hasLex
                        ? lexInfo.Tier
                        : (exactMap is not null && exactMap.TryGetValue(docId, out var ex2) ? ex2.Tier : 0);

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

        // Candidates are decoded lazily and deduplicated by Parent/Open.
        var rerankCap = _options.Reranker is not null ? Math.Max(top * 3, 24) : top;
        var shown = new List<(SearchDocument Doc, int DocId, double Score, int Tier)>(rerankCap);
        var shownDedup = new ShownDedup();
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
                return SearchWithGlobalStatsCore(
                    query, top, filter, globalStats, out rawScoredHits, scope, null, idFilterArg,
                    forceExhaustive: true);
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
                if (!shownDedup.IsDuplicate(shown, candDoc))
                {
                    shown.Add((candDoc, candidateDocs[idx].DocId, candidateDocs[idx].Score, candidateDocs[idx].Tier));
                    shownDedup.Added(candDoc);
                }
            }
            else
            {
                // Equal scores: by id. The ids are compared in the mapped file, so a long run costs no strings.
                AddTiedRun(span, candidateDocs, idx, runEnd, shown, shownDedup, rerankCap);
            }

            idx = runEnd;
        }

        if (truncated && shown.Count < rerankCap)
        {
            Interlocked.Increment(ref s_exactScanFallbacks);
            return SearchWithGlobalStatsCore(
                query, top, filter, globalStats, out rawScoredHits, scope, null, idFilterArg, forceExhaustive: true);
        }

        if (_options.Reranker is { } reranker && shown.Count > 1)
        {
            var reranked = reranker.Rerank(query, shown.Select(static s => s.Doc).ToArray());
            shown = reranked
                .Where(r => (uint)r.CandidateIndex < (uint)shown.Count)
                .OrderByDescending(static r => r.Score)
                .Take(top)
                .Select(r => (
                    shown[r.CandidateIndex].Doc, shown[r.CandidateIndex].DocId, r.Score, shown[r.CandidateIndex].Tier))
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
        var highlightSource = _options.Highlight is { } ho ? new HighlightSource(matchedTerms, normalize, mode, ho)
            : null;
        foreach (var (doc, _, score, tier) in shown)
        {
            // Snippet and matched fields tokenize the whole document: computed on first access only.
            var hit = new SearchHit(
                doc,
                Math.Round(score, 2),
                tier,
                () => PassageSnippet.Extract(
                    doc.Shown.Length > 0 ? doc.Shown : doc.Body.Length > 0 ? doc.Body : doc.Keys, matchedTerms,
                    normalize, int.MaxValue, mode),
                () => MatchedFieldsForDoc(doc, matchedTerms, fields, normalize, mode),
                highlightSource);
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
                var lexWeak = bestLexScore < _options.WeakScore
                    && CoverageWithOwn(bestLexDoc, own) < _options.WeakCoverage;
                var semWeak = bestSemCos < _options.SemanticStrongThreshold;
                weak = lexWeak && semWeak;
            }
        }

        QueryProfiler.Stop(QueryProfiler.Materialize, tPhase);
        sw.Stop();
        return new SearchResult(
            query, hits, weak, _header.DocCount, Math.Round(sw.Elapsed.TotalMilliseconds, 3), analyzed, null,
            WarningsOf(parsed));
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
                        if (_meta is { } meta && meta.CanHandle(sink.Fields[f]))
                        {
                            var col = meta.Find(sink.Fields[f]);
                            sink.Add(f, col < 0 ? null : meta.Value(span, col, docId));
                        }
                        else
                        {
                            sink.Add(f, ReadMetadataValue(span, docId, keyBytes[f]));
                        }

                        break;
                }
            }
        }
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
                items.Add(new FuseItem(
                    docId, exactMap is not null && exactMap.TryGetValue(docId, out var ex) ? ex.Tier : 0, 0.0, cos));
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
}

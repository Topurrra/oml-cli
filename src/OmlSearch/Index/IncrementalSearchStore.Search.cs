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

public sealed partial class IncrementalSearchStore
{

    public SearchResult Search(string query, int top = 10, Func<SearchDocument, bool>? filter = null)
    {
        query = Query.QueryGuard.Cap(query, _options.MaxQueryLength, out var capWarning)!;
        try
        {
            return Query.QueryGuard.WithWarning(
                SearchCore(query, top, SegmentCorruption.Guard(filter), null), capWarning);
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    /// <summary>
    /// Search with metadata filters (applied before scoring) and facets (counts over the full lexical match set of all
    /// live documents, after all filters; a document replaced by an upsert is counted once). See
    /// <see cref="SearchScope"/>.
    /// </summary>
    public SearchResult Search(string query, SearchScope scope, int top = 10, Func<SearchDocument, bool>? filter = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ScopedSearch.Validate(scope);
        query = Query.QueryGuard.Cap(query, _options.MaxQueryLength, out var capWarning)!;
        var guarded = SegmentCorruption.Guard(filter);
        try
        {
            var result = ScopedSearch.Run(scope, top, Count, (s, n) => SearchCore(query, n, guarded, s));
            return Query.QueryGuard.WithWarning(result, capWarning);
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    /// <summary>
    /// Runs several queries, each with its own top and optional scope, and returns the results in query order. The same
    /// as
    /// calling <c>Search</c> once per query; <paramref name="maxParallelism"/> above 1 runs queries on that many
    /// threads
    /// (results do not depend on it).
    /// </summary>
    public IReadOnlyList<SearchResult> SearchBatch(IReadOnlyList<BatchQuery> queries, int maxParallelism = 1) =>
        ScopedSearch.Batch(queries, maxParallelism, q => q.Scope is null ? Search(q.Query, q.Top)
            : Search(q.Query, q.Scope, q.Top));

    /// <summary>
    /// Number of live documents the query matches, without scoring: the set facets count (a document replaced by an
    /// upsert counted once). See <see cref="SegmentSearchIndex.CountMatches"/>.
    /// </summary>
    public int CountMatches(string query, SearchScope? scope = null, Func<SearchDocument, bool>? filter = null)
    {
        try
        {
            return CountMatchesGuarded(query, scope, SegmentCorruption.Guard(filter));
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    private int CountMatchesGuarded(string query, SearchScope? scope, Func<SearchDocument, bool>? filter)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        query = Query.QueryGuard.Cap(query, _options.MaxQueryLength, out _)!;
        if (string.IsNullOrWhiteSpace(query))
        {
            return 0;
        }

        _lock.EnterReadLock();
        try
        {
            var segments = _segments.ToArray();
            var bufferIndex = EnsureBufferIndex();
            var sourceCount = segments.Length + (bufferIndex is not null ? 1 : 0);

            // A query with nothing left to match (stop words only, say) counts 0 in every source: answered here,
            // without the fan-out (S17). Every source decides from its own options and header, as its count would.
            if (CannotMatchAll(segments, bufferIndex, query))
            {
                return 0;
            }

            // Store statistics only change which terms a query matches through typo corrections and synonyms (both
            // read global document counts) and the substring mode; without them every segment expands the query the
            // same way.
            var countNeedsStats = _options.Typos || _options.Synonyms || _options.Substring;
            var globalStats = sourceCount > 1 && countNeedsStats
                ? BuildGlobalStats(segments, bufferIndex, query)
                : null;
            var tombstones = _tombstones;
            var total = 0;
            void CountSegment(int i)
            {
                var seg = segments[i];
                Interlocked.Add(
                    ref total,
                    seg.Index.CountMatchesCore(query, scope, filter, LiveMask(seg.Id, tombstones), globalStats));
            }

            // Many segments (a split store): count them in parallel.
            if (segments.Length >= 4 && !_options.SingleThreadSearch)
            {
                Parallel.For(0, segments.Length, CountSegment);
            }
            else
            {
                for (var i = 0; i < segments.Length; i++) CountSegment(i);
            }

            if (bufferIndex is not null)
            {
                total += bufferIndex.CountMatchesCore(query, scope, filter, null, globalStats);
            }

            return total;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    private static bool CannotMatchAll(SegmentEntry[] segments, SegmentSearchIndex? bufferIndex, string query)
    {
        foreach (var s in segments)
        {
            if (!s.Index.CountCannotMatch(query)) return false;
        }

        return bufferIndex is null || bufferIndex.CountCannotMatch(query);
    }

    private SearchResult SearchCore(string query, int top, Func<SearchDocument, bool>? filter, SearchScope? scope)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var sw = Stopwatch.StartNew();
        top = Math.Max(1, top);
        _lock.EnterReadLock();
        try
        {
            var liveCount = CountLiveCore();
            if (liveCount == 0 || string.IsNullOrWhiteSpace(query))
            {
                sw.Stop();
                var emptyAnalyzed = string.IsNullOrWhiteSpace(query)
                    ? new AnalyzedQuery(query ?? "", "", [], [], new Dictionary<string, double>(), [])
                    : AnalyzeQueryLocked(query, _segments.ToArray(), EnsureBufferIndex(), globalStats: null);
                return new SearchResult(
                    query ?? "", [], true, liveCount, Math.Round(sw.Elapsed.TotalMilliseconds, 3), emptyAnalyzed);
            }

            var segments = _segments.ToArray();
            var tombstones = _tombstones;
            var bufferIndex = EnsureBufferIndex();
            var perSegTop = Math.Max(top * 4, 32);

            var sourceCount = segments.Length + (bufferIndex is not null ? 1 : 0);
            if (sourceCount > 1 && !_options.Substring)
            {
                // The statistics are built inside the sources' parallel collection (see StatsJob): one fan-out, not
                // two.
                var stats = new StatsJob(this, SourcesOf(segments, bufferIndex), query);

                return SearchMerged(query, top, filter, scope, segments, bufferIndex, tombstones, stats, liveCount, sw);
            }

            GlobalSearchStats? globalStats = null;
            if (sourceCount > 1)
            {
                var tStats = QueryProfiler.Start();
                globalStats = BuildGlobalStats(segments, bufferIndex, query);
                QueryProfiler.Stop(QueryProfiler.StoreStats, tStats);
            }

            var wantFacets = scope is { Facets.Count: > 0 };
            var segmentHits = new List<(SearchHit Hit, double RawScore)>[segments.Length];
            var segmentSinks = new FacetAccumulator?[segments.Length];
            if (segments.Length >= 2 && !_options.SingleThreadSearch)
            {
                Parallel.For(0, segments.Length, i =>
                {
                    segmentSinks[i] = wantFacets ? new FacetAccumulator(scope!.Facets) : null;
                    segmentHits[i] = SearchSegment(
                        segments[i], query, perSegTop, tombstones, filter, globalStats, scope, segmentSinks[i]);
                });
            }
            else
            {
                for (var i = 0; i < segments.Length; i++)
                {
                    segmentSinks[i] = wantFacets ? new FacetAccumulator(scope!.Facets) : null;
                    segmentHits[i] = SearchSegment(
                        segments[i], query, perSegTop, tombstones, filter, globalStats, scope, segmentSinks[i]);
                }
            }

            var all = new List<(SearchHit Hit, double RawScore)>();
            foreach (var hits in segmentHits)
            {
                all.AddRange(hits);
            }

            var facetTotal = wantFacets ? new FacetAccumulator(scope!.Facets) : null;
            foreach (var s in segmentSinks)
            {
                if (s is not null) facetTotal!.Merge(s);
            }

            if (bufferIndex is not null)
            {
                var bufSink = wantFacets ? new FacetAccumulator(scope!.Facets) : null;
                bufferIndex.SearchWithGlobalStatsRaw(
                    query, perSegTop, filter, globalStats, out var bufRaw, scope, bufSink);
                all.AddRange(bufRaw);
                if (bufSink is not null) facetTotal!.Merge(bufSink);
            }

            all.Sort(static (a, b) =>
            {
                var cmp = b.Hit.Tier.CompareTo(a.Hit.Tier);
                if (cmp != 0) return cmp;
                cmp = b.RawScore.CompareTo(a.RawScore);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Hit.Document.Id, b.Hit.Document.Id);
            });

            var rerankCap = _options.Reranker is not null ? Math.Max(top * 3, 24) : top;
            var shown = new List<SearchHit>(rerankCap);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (hit, _) in all)
            {
                if (!seenIds.Add(hit.Document.Id))
                {
                    continue;
                }

                if (IsDuplicate(shown, hit.Document))
                {
                    continue;
                }

                shown.Add(hit);
                if (shown.Count >= rerankCap)
                {
                    break;
                }
            }

            if (_options.Reranker is { } reranker && shown.Count > 1)
            {
                var reranked = reranker.Rerank(query, shown.Select(static h => h.Document).ToArray());
                shown = reranked
                    .Where(r => (uint)r.CandidateIndex < (uint)shown.Count)
                    .OrderByDescending(static r => r.Score)
                    .Take(top)
                    .Select(r => shown[r.CandidateIndex])
                    .ToList();
            }
            else if (shown.Count > top)
            {
                shown.RemoveRange(top, shown.Count - top);
            }

            var weak = shown.Count == 0 ||
                       (shown[0].Score < _options.WeakScore &&
                        CoverageOf(shown[0].Document, query) < _options.WeakCoverage);

            var analyzed = AnalyzeQueryLocked(query, segments, bufferIndex, globalStats);
            sw.Stop();
            var warnings = Query.QueryParser.Parse(query, _options.ParseOperators).Warnings;
            return new SearchResult(
                query,
                shown,
                weak,
                liveCount,
                Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                analyzed,
                facetTotal?.ToResults(scope!.MaxFacetValues),
                warnings is { Count: > 0 } ? warnings : null);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public AnalyzedQuery AnalyzeQuery(string query)
    {
        try
        {
            return AnalyzeQueryGuarded(query);
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    private AnalyzedQuery AnalyzeQueryGuarded(string query)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _lock.EnterReadLock();
        try
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return new AnalyzedQuery(query ?? "", "", [], [], new Dictionary<string, double>(), []);
            }

            var segments = _segments.ToArray();
            var bufferIndex = EnsureBufferIndex();
            var globalStats = (segments.Length + (bufferIndex is not null ? 1 : 0)) > 1
                ? BuildGlobalStats(segments, bufferIndex, query)
                : null;
            return AnalyzeQueryLocked(query, segments, bufferIndex, globalStats);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    private List<SearchHit> ApplyRerank(string query, List<SearchHit> shown, int top)
    {
        if (_options.Reranker is { } reranker && shown.Count > 1)
        {
            var reranked = reranker.Rerank(query, shown.Select(static h => h.Document).ToArray());
            return reranked
                .Where(r => (uint)r.CandidateIndex < (uint)shown.Count)
                .OrderByDescending(static r => r.Score)
                .Take(top)
                .Select(r => shown[r.CandidateIndex])
                .ToList();
        }

        if (shown.Count > top)
        {
            shown.RemoveRange(top, shown.Count - top);
        }

        return shown;
    }

    private static List<(SearchHit Hit, double RawScore)> SearchSegment(
        SegmentEntry seg,
        string query,
        int perSegTop,
        Dictionary<string, int> tombstones,
        Func<SearchDocument, bool>? filter,
        GlobalSearchStats? globalStats,
        SearchScope? scope = null,
        FacetAccumulator? facetSink = null)
    {
        var hasMasking = false;
        foreach (var t in tombstones.Values)
        {
            if (t >= seg.Id)
            {
                hasMasking = true;
                break;
            }
        }

        // Tombstones are checked on the id alone (no document decode); the caller's filter still sees whole documents.
        Func<string, bool>? live = null;
        if (hasMasking)
        {
            var segId = seg.Id;
            live = id => !(tombstones.TryGetValue(id, out var t) && t >= segId);
        }

        seg.Index.SearchWithGlobalStatsRaw(
            query, perSegTop, filter, globalStats, out var rawHits, scope, facetSink, live);
        return rawHits;
    }

    private static bool IsDuplicate(List<SearchHit> shown, SearchDocument cand)
    {
        foreach (var s in shown)
        {
            if (string.Equals(s.Document.Parent, cand.Id, StringComparison.Ordinal) ||
                (cand.Open.Length > 0 && string.Equals(s.Document.Open, cand.Open, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private double CoverageOf(SearchDocument doc, string query)
    {
        var terms = TextAnalyzer.Terms(query, _options.Normalize, _options.Analyzer)
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToArray();
        if (terms.Length == 0)
        {
            return 0;
        }

        var fields = _options.Fields
            ? new[] { doc.Title, doc.IndexedKeys, doc.Body }
            : new[] { doc.Title + "\n" + doc.IndexedKeys + "\n" + doc.Body };
        // The share of query terms the document holds; reading stops once every one was seen.
        var missing = new HashSet<string>(terms, StringComparer.Ordinal);
        foreach (var f in fields)
        {
            if (TextAnalyzer.RemoveTerms(f, _options.Normalize, _options.Analyzer, missing))
            {
                break;
            }
        }

        return (terms.Length - missing.Count) / (double)terms.Length;
    }
}

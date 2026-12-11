using System.Diagnostics;
using OmlSearch.Models;

namespace OmlSearch.Index;

public sealed partial class IncrementalSearchStore
{
    private readonly record struct MergedEntry(int Src, int DocId, int Tier, double Score);

    /// <summary>Tests and benchmarks: store statistics in their own parallel pass before the collection
    /// (before S15a).</summary>
    internal static bool SeparateStatsPass { get; set; }

    /// <summary>
    /// Store statistics built by the workers of the sources' parallel collection: a worker first expands its own
    /// source, then any source no worker has claimed yet, then waits only for parts other running workers have
    /// claimed (a few
    /// microseconds; never for work nobody runs, so it cannot deadlock), and the first to get there finishes the
    /// statistics once. The parts and the finish are those of <see cref="BuildGlobalStats"/>, so the result is the
    /// same.
    /// </summary>
    private sealed class StatsJob
    {
        private readonly IncrementalSearchStore? _store;
        private readonly SegmentSearchIndex[] _sources;
        private readonly string _query;
        private readonly HashSet<string>[] _terms;
        private readonly Dictionary<string, int>[] _dfs;
        private readonly int[] _claimed;
        private readonly object _gate = new();
        private int _done;
        private Exception? _failure;
        private GlobalSearchStats? _stats;

        public StatsJob(IncrementalSearchStore store, SegmentSearchIndex[] sources, string query)
        {
            _store = store;
            _sources = sources;
            _query = query;
            _terms = new HashSet<string>[sources.Length];
            _dfs = new Dictionary<string, int>[sources.Length];
            _claimed = new int[sources.Length];
        }

        private StatsJob(GlobalSearchStats stats)
        {
            _sources = [];
            _query = "";
            _terms = [];
            _dfs = [];
            _claimed = [];
            _stats = stats;
        }

        /// <summary>Statistics built beforehand.</summary>
        public static StatsJob Done(GlobalSearchStats stats) => new(stats);

        /// <summary>The statistics; <paramref name="preferred"/> is the caller's own source (expanded first),
        /// or -1.</summary>
        public GlobalSearchStats Get(int preferred)
        {
            if (Volatile.Read(ref _stats) is { } ready)
            {
                return ready;
            }

            if ((uint)preferred < (uint)_sources.Length)
            {
                TryRun(preferred);
            }

            for (var i = 0; i < _sources.Length; i++)
            {
                TryRun(i);
            }

            var spin = new SpinWait();
            while (Volatile.Read(ref _done) < _sources.Length)
            {
                spin.SpinOnce(sleep1Threshold: -1);
            }

            lock (_gate)
            {
                if (_failure is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(_failure);
                }

                if (_stats is null)
                {
                    Volatile.Write(ref _stats, _store!.FinishGlobalStats(_sources, _terms, _dfs, _query));
                }

                return _stats!;
            }
        }

        private void TryRun(int i)
        {
            if (Interlocked.CompareExchange(ref _claimed[i], 1, 0) != 0)
            {
                return;
            }

            try
            {
                ExpandForStats(_sources[i], _query, out _terms[i], out _dfs[i]);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref _failure, ex, null);
            }
            finally
            {
                Interlocked.Increment(ref _done);
            }
        }
    }

    private static Func<string, bool>? LiveMask(int segmentId, Dictionary<string, int> tombstones)
    {
        foreach (var t in tombstones.Values)
        {
            if (t >= segmentId)
            {
                return id => !(tombstones.TryGetValue(id, out var tt) && tt >= segmentId);
            }
        }

        return null;
    }

    /// <summary>
    /// Search over several sources (segments and the write buffer) whose scores must be comparable: every source finds
    /// its candidates under the store's global statistics (and, for hybrid, its semantic hits), then the candidates
    /// are merged, fused once when hybrid, and only the documents that are shown are decoded. Sources prune against
    /// one
    /// shared k-th best score. Gives what a single segment holding the same documents gives.
    /// </summary>
    private SearchResult SearchMerged(
        string query,
        int top,
        Func<SearchDocument, bool>? filter,
        SearchScope? scope,
        SegmentEntry[] segments,
        SegmentSearchIndex? bufferIndex,
        Dictionary<string, int> tombstones,
        StatsJob stats,
        int liveCount,
        Stopwatch sw)
    {
        var parsed = QueryMemo.Parse(query, _options.ParseOperators);
        var n = segments.Length + (bufferIndex is not null ? 1 : 0);
        var sources = new SegmentSearchIndex[n];
        var masks = new Func<string, bool>?[n];
        var tombVersion = _tombVersion;
        for (var i = 0; i < segments.Length; i++)
        {
            sources[i] = segments[i].Index;
            masks[i] = LiveMask(segments[i].Id, tombstones);
        }

        if (bufferIndex is not null)
        {
            sources[n - 1] = bufferIndex;
        }

        var hybrid = !string.IsNullOrWhiteSpace(parsed.PositiveText) && sources.All(static s => s.CanSearchHybrid);
        var scoreFusion = _options.Fusion != HybridFusion.Rrf;
        var candidateLimit = Math.Max(top * (scoreFusion ? Math.Max(1, _options.FusionDepthFactor) : 8), 64);
        var perSegTop = Math.Max(top * 4, 32);
        var mode = hybrid ? PartialMode.GlobalHybrid : PartialMode.GlobalLexical;
        var srcTop = hybrid ? top : perSegTop;
        // Lexical: sources keep perSegTop candidates (the wider list read when duplicates leave too few shown) but
        // prune against the k-th best of the shown count; documents left out that way trigger the exact fallback
        // below.
        var shownCount = _options.Reranker is not null ? Math.Max(top * 3, 24) : top;
        var shared = new SharedTopK(hybrid ? candidateLimit : (LegacyPerSegTopBound ? perSegTop : shownCount));
        var shownTop = hybrid || LegacyPerSegTopBound ? 0 : top;

        var wantFacets = scope is { Facets.Count: > 0 };
        var sinks = new FacetAccumulator?[n];
        var ps = new SourcePartial[n];
        var forceExhaustive = false;
        void Collect(int i)
        {
            var globalStats = stats.Get(i);
            sinks[i] = wantFacets ? new FacetAccumulator(scope!.Facets) : null;
            ps[i] = sources[i].CollectPartialCore(
                query, srcTop, filter, globalStats, scope, sinks[i], masks[i], forceExhaustive, mode, shared,
                tombVersion, shownTop);
        }

        var sequential = RunSequential(n, liveCount, parsed);
        var tCollect = QueryProfiler.Start();
        ForEachSource(n, sequential, Collect);
        if (ps.Any(static p => p.Ranked) && !ps.All(static p => p.Ranked))
        {
            // The ranked fusion needs every source ranked: redo the whole collection the exhaustive way.
            foreach (var p in ps) p.ReleaseDense();
            forceExhaustive = true;
            ForEachSource(n, sequential, Collect);
        }

        QueryProfiler.Stop(QueryProfiler.StoreCollect, tCollect);
        var tMerge = QueryProfiler.Start();

        var facetTotal = wantFacets ? new FacetAccumulator(scope!.Facets) : null;
        foreach (var s in sinks)
        {
            if (s is not null) facetTotal!.Merge(s);
        }

        var rerankCap = _options.Reranker is not null ? Math.Max(top * 3, 24) : top;
        var matched = new HashSet<string>?[n];
        List<SearchHit> shown;
        if (hybrid)
        {
            var fused = FuseMerged(
                ps, sources, top, candidateLimit, scoreFusion, out var rankedTruncated, out var rankedAtMost);
            SortMerged(fused, sources);
            shown = ConsumeMerged(
                fused, sources, ps, matched, rerankCap, double.NaN, rankedTruncated ? rankedAtMost : double.NaN,
                out var rankedFallback);
            if (rankedFallback)
            {
                // A plain match outside the ranked candidates could rank among the shown ones: the full lists decide.
                RankedRrf.CountFallback();
                forceExhaustive = true;
                ForEachSource(n, sequential, Collect);
                matched = new HashSet<string>?[n];
                fused = FuseMerged(ps, sources, top, candidateLimit, scoreFusion, out _, out _);
                SortMerged(fused, sources);
                shown = ConsumeMerged(fused, sources, ps, matched, rerankCap, double.NaN, double.NaN, out _);
            }
        }
        else
        {
            // Each source's best rerankCap candidates are enough unless duplicates among them leave too few shown;
            // then the wider list (perSegTop each) is used.
            var width = Math.Min(rerankCap, perSegTop);
            while (true)
            {
                var entries = new List<MergedEntry>();
                var below = double.NaN;
                var atMost = double.NaN;
                var cut = false;
                for (var i = 0; i < n; i++)
                {
                    var c = ps[i].Candidates;
                    var take = Math.Min(width, c.Count);
                    cut |= take < c.Count;
                    while (take > 0 && take < c.Count && c[take].Tier == c[take - 1].Tier
                        && c[take].Score == c[take - 1].Score)
                    {
                        take++;
                    }

                    for (var j = 0; j < take; j++)
                    {
                        entries.Add(new MergedEntry(i, c[j].DocId, c[j].Tier, c[j].Score));
                    }

                    if (!double.IsNaN(ps[i].LeftOutBelow))
                        below = double.IsNaN(below) ? ps[i].LeftOutBelow : Math.Max(below, ps[i].LeftOutBelow);
                    if (!double.IsNaN(ps[i].LeftOutAtMost))
                        atMost = double.IsNaN(atMost) ? ps[i].LeftOutAtMost : Math.Max(atMost, ps[i].LeftOutAtMost);
                }

                SortMerged(entries, sources);
                shown = ConsumeMerged(entries, sources, ps, matched, rerankCap, below, atMost, out var fallback);
                if (shown.Count < rerankCap && cut && width < perSegTop)
                {
                    width = perSegTop;
                    continue;
                }

                if (!fallback)
                {
                    break;
                }

                // Documents a pruned scan left out could interleave with the ones shown: rescan those sources in full.
                for (var i = 0; i < n; i++)
                {
                    if (!double.IsNaN(ps[i].LeftOutBelow) || !double.IsNaN(ps[i].LeftOutAtMost))
                    {
                        ps[i] = sources[i].CollectPartialCore(
                            query, srcTop, filter, stats.Get(-1), scope, null, masks[i], true, mode, null,
                            tombVersion);
                    }
                }
            }
        }

        QueryProfiler.Stop(QueryProfiler.StoreMerge, tMerge);
        var tFinish = QueryProfiler.Start();
        shown = ApplyRerank(query, shown, top);
        var weak = shown.Count == 0 ||
                   (shown[0].Score < _options.WeakScore
                    && CoverageOf(shown[0].Document, query) < _options.WeakCoverage);
        var analyzed = MergeAnalyses(
            query,
            parsed.PositiveText,
            QueryMemo.Tokens(parsed.PositiveText, _options.Normalize, _options.Analyzer)
                .Select(static t => t.Raw)
                .Distinct(StringComparer.Ordinal)
                .Take(64)
                .ToArray(),
            QueryMemo.Tokens(parsed.PositiveText, _options.Normalize, _options.Analyzer)
                .Select(static t => t.Term)
                .Distinct(StringComparer.Ordinal)
                .Take(64)
                .ToArray(),
            ps.Select(static p => p.Analyzed).ToArray());
        QueryProfiler.Stop(QueryProfiler.StoreFinish, tFinish);
        sw.Stop();
        return new SearchResult(
            query,
            shown,
            weak,
            liveCount,
            Math.Round(sw.Elapsed.TotalMilliseconds, 3),
            analyzed,
            facetTotal?.ToResults(scope!.MaxFacetValues),
            parsed.Warnings is { Count: > 0 } w ? w : null);
    }

    /// <summary>Orders entries by tier, then score, then external document id (the order a single segment
    /// shows).</summary>
    private static void SortMerged(List<MergedEntry> entries, SegmentSearchIndex[] sources) =>
        entries.Sort((a, b) =>
        {
            var cmp = b.Tier.CompareTo(a.Tier);
            if (cmp != 0) return cmp;
            cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(sources[a.Src].GetDocumentId(a.DocId), sources[b.Src].GetDocumentId(b.DocId));
        });

    /// <summary>
    /// Decodes entries in order until <paramref name="rerankCap"/> documents are shown, skipping ids already shown and
    /// documents a shown one makes a duplicate. <paramref name="fallback"/> is set when a document the pruned scans
    /// left
    /// out (bounds <paramref name="below"/> and <paramref name="atMost"/>) could rank among the ones shown.
    /// </summary>
    private static List<SearchHit> ConsumeMerged(
        List<MergedEntry> entries,
        SegmentSearchIndex[] sources,
        SourcePartial[] ps,
        HashSet<string>?[] matched,
        int rerankCap,
        double below,
        double atMost,
        out bool fallback)
    {
        fallback = false;
        var truncated = !double.IsNaN(below) || !double.IsNaN(atMost);
        var shown = new List<SearchHit>(rerankCap);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (truncated && e.Tier == 0 && (e.Score < below || e.Score <= atMost))
            {
                fallback = true;
                return shown;
            }

            var doc = sources[e.Src].GetHitDocument(e.DocId);
            if (!seenIds.Add(doc.Id) || IsDuplicate(shown, doc))
            {
                continue;
            }

            matched[e.Src] ??= ps[e.Src].Weights.Keys.ToHashSet(StringComparer.Ordinal);
            shown.Add(sources[e.Src].MakeHit(doc, e.Score, e.Tier, matched[e.Src]!));
            if (shown.Count >= rerankCap)
            {
                break;
            }
        }

        fallback = truncated && shown.Count < rerankCap;
        return shown;
    }

    /// <summary>
    /// Hybrid fusion over the candidates of every source, as one segment fuses its own: the best lexical candidates of
    /// the store (by score before the proximity bonus) plus every exact-name match, the best semantic hits of the
    /// store, one normalisation (best lexical score, minimum and maximum cosine) for all of them.
    /// </summary>
    private List<MergedEntry> FuseMerged(
        SourcePartial[] ps,
        SegmentSearchIndex[] sources,
        int top,
        int candidateLimit,
        bool scoreFusion,
        out bool truncated,
        out double atMost)
    {
        static long Key(int src, int docId) => ((long)src << 32) | (uint)docId;

        var plain = new List<(int Src, CandidateDoc C, double Pre)>();
        var lexical = new List<(int Src, CandidateDoc C)>();
        var limited = false;
        for (var i = 0; i < ps.Length; i++)
        {
            limited |= ps[i].HeapLimited;
            foreach (var c in ps[i].Candidates)
            {
                if (ps[i].ExactMap is { } em && em.ContainsKey(c.DocId))
                {
                    lexical.Add((i, c));
                }
                else
                {
                    plain.Add((i, c, ps[i].PreScores is { } pre && pre.TryGetValue(c.DocId, out var v) ? v : c.Score));
                }
            }
        }

        if (limited && plain.Count > candidateLimit)
        {
            plain.Sort(static (a, b) =>
            {
                var cmp = b.Pre.CompareTo(a.Pre);
                if (cmp != 0) return cmp;
                cmp = a.Src.CompareTo(b.Src);
                return cmp != 0 ? cmp : a.C.DocId.CompareTo(b.C.DocId);
            });
            plain.RemoveRange(candidateLimit, plain.Count - candidateLimit);
        }

        foreach (var p in plain) lexical.Add((p.Src, p.C));
        lexical.Sort(static (a, b) =>
        {
            var cmp = b.C.Tier.CompareTo(a.C.Tier);
            if (cmp != 0) return cmp;
            cmp = b.C.Score.CompareTo(a.C.Score);
            if (cmp != 0) return cmp;
            cmp = a.Src.CompareTo(b.Src);
            return cmp != 0 ? cmp : a.C.DocId.CompareTo(b.C.DocId);
        });

        var semLimit = Math.Max(top * 6, 48);
        var sem = new List<(int Src, int DocId, float Cos)>();
        sbyte[]? qVec = null;
        var qScale = 0f;
        for (var i = 0; i < ps.Length; i++)
        {
            foreach (var (docId, cos) in ps[i].Sem) sem.Add((i, docId, cos));
            if (qVec is null && ps[i].QVec is not null)
            {
                qVec = ps[i].QVec;
                qScale = ps[i].QScale;
            }
        }

        sem.Sort(static (a, b) =>
        {
            var cmp = b.Cos.CompareTo(a.Cos);
            if (cmp != 0) return cmp;
            cmp = a.Src.CompareTo(b.Src);
            return cmp != 0 ? cmp : a.DocId.CompareTo(b.DocId);
        });
        if (sem.Count > semLimit)
        {
            sem.RemoveRange(semLimit, sem.Count - semLimit);
        }

        List<FusedDoc> fused;
        truncated = false;
        atMost = double.NaN;
        if (ps.Length > 0 && ps.All(static p => p.Ranked))
        {
            try
            {
                fused = RankedRrf.Fuse(_options, ps, sem, out truncated, out atMost);
            }
            finally
            {
                foreach (var p in ps) p.ReleaseDense();
            }
        }
        else if (scoreFusion)
        {
            if (qVec is null)
            {
                fused = lexical.Select(static l => new FusedDoc(Key(l.Src, l.C.DocId), l.C.Tier, l.C.Score)).ToList();
            }
            else
            {
                var items = new List<FuseItem>(lexical.Count + sem.Count);
                var inLex = new HashSet<long>(lexical.Count);
                foreach (var (src, c) in lexical)
                {
                    inLex.Add(Key(src, c.DocId));
                    items.Add(new FuseItem(
                        Key(src, c.DocId), c.Tier, c.Score, sources[src].CosineOfDoc(c.DocId, qVec, qScale)));
                }

                if (_options.Fusion == HybridFusion.Linear)
                {
                    foreach (var (src, docId, cos) in sem)
                    {
                        if (inLex.Contains(Key(src, docId))) continue;
                        var tier = ps[src].ExactMap is { } em && em.TryGetValue(docId, out var ex) ? ex.Tier : 0;
                        items.Add(new FuseItem(Key(src, docId), tier, 0.0, cos));
                    }
                }

                fused = items.Count == 0
                    ? []
                    : HybridFuser.ByScore(_options, items, lexical.Count);
            }
        }
        else
        {
            fused = HybridFuser.Rrf(
                _options,
                lexical.Select(static l => (Key(l.Src, l.C.DocId), l.C.Tier, l.C.Score)).ToList(),
                sem.Select(static s => (Key(s.Src, s.DocId), s.Cos)).ToList(),
                key =>
                {
                    var src = (int)(key >> 32);
                    var docId = (int)(key & 0xFFFFFFFFL);
                    return ps[src].ExactMap is { } em && em.TryGetValue(docId, out var ex) ? ex : null;
                });
        }

        return fused
            .Select(static f => new MergedEntry((int)(f.Key >> 32), (int)(f.Key & 0xFFFFFFFFL), f.Tier, f.Score))
            .ToList();
    }
}

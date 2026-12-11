using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using OmlMemory.Compression;
using OmlMemory.Contradiction;
using OmlMemory.Extraction;
using OmlMemory.Graph;
using OmlMemory.Models;
using OmlMemory.Storage;
using OmlSearch.Index;
using OmlSearch.Models;

namespace OmlMemory.Engine;

public sealed partial class OmlMemoryEngine
{
    public MemoryRecallResult Recall(
        string query,
        string? scope = null,
        string? kind = null,
        int top = 3,
        DateTime? asOfUtc = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new MemoryException("Give the recall question in words.", 2);
        }

        var sw = Stopwatch.StartNew();
        top = Math.Clamp(top, 1, 20);
        var at = asOfUtc ?? DateTime.UtcNow;

        _rwLock.EnterReadLock();
        try
        {
            if (RecordCountUnlocked == 0 || LiveCountUnlocked == 0)
            {
                sw.Stop();
                return new MemoryRecallResult(
                    query, [], [], Weak: true, TotalSearched: 0,
                    Math.Round(sw.Elapsed.TotalMilliseconds, 3), PromptInjectionNotice);
            }

            if (scope is not null)
            {
                if (!HasLiveInScope(scope) && !HasLiveInScope(""))
                {
                    sw.Stop();
                    var emptyWarn = _badCount == 0
                        ? null
                        : $"{_badCount} record(s) failed the hash check and are not shown (the first is #{_firstBad}).";
                    return new MemoryRecallResult(
                        query, [], [], Weak: true, TotalSearched: 0,
                        Math.Round(sw.Elapsed.TotalMilliseconds, 3), PromptInjectionNotice, emptyWarn);
                }

                return RecallScopedCore(query, scope, kind, top, at, sw);
            }

            EnsureAllRecordsLoaded();

            // Looks at the document id alone, so it runs as a SearchScope.IdFilter: OmlSearch checks the id without
            // decoding the stored document.
            bool IdLive(string docId)
            {
                if (!ParentSeq(docId, out var id))
                {
                    return false;
                }

                if (!_liveBySeq.TryGetValue(id, out var rec))
                {
                    return false;
                }

                if (!IsLiveAt(rec, at))
                {
                    return false;
                }

                if (kind is not null && !string.Equals(rec.Kind, kind, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                return true;
            }

            var rerank = RerankActive;
            var candidateTop = rerank ? RerankPool : Math.Min(Math.Max(top * 6, 30), 120);
            var search = EnsureSearchSynced();
            // IdLive answers the same for the same live map and kind when no live record has a validity window
            // (then the time does not matter): OmlSearch may then remember its answers between recalls.
            var liveScope = new SearchScope
            {
                IdFilter = IdLive,
                IdFilterKey = _boundedLiveCount == 0
                    ? new LiveFilterKey(Interlocked.Read(ref _liveVersion), kind)
                    : null,
            };
            SearchResult sr;
            var searchQuery = _options.QueryFocus ? QueryFocus.Rewrite(query) : query;
            if (CanSkipLiveFilter(kind, search))
            {
                sr = search.Search(searchQuery, candidateTop);
                if (sr.TotalDocuments != _liveBySeq.Count)
                {
                    sr = search.Search(searchQuery, liveScope, candidateTop);
                }
                else
                {
                    Interlocked.Increment(ref _liveFilterSkips);
                }
            }
            else
            {
                sr = search.Search(searchQuery, liveScope, candidateTop);
            }

            var maxSeq = Math.Max(1, _nextExpectedSeq - 1);

            var scored = new List<(MemoryRecord Record, double Score, string Snippet)>(sr.Hits.Count);
            Dictionary<int, int>? scoredIdx = null; // only when fact documents can put one record in the hits twice
            // A reranking pool is long and only the final hits show a snippet: the snippets of the others are not made.
            Dictionary<int, SearchHit>? hitBySeq = rerank ? new Dictionary<int, SearchHit>(sr.Hits.Count) : null;
            foreach (var hit in sr.Hits)
            {
                if (!ParentSeq(hit.Document.Id, out var id))
                {
                    continue;
                }

                if (!_liveBySeq.TryGetValue(id, out var rec))
                {
                    continue;
                }

                var recencyFactor = 1.0 + 0.02 * ((double)rec.Seq / maxSeq);
                var confFactor = 0.96 + 0.04 * (Math.Clamp(rec.Confidence, 0, 100) / 100.0);
                var adjusted = hit.Score * recencyFactor * confFactor;
                if (_options.IndexFacts)
                {
                    scoredIdx ??= new Dictionary<int, int>();
                    if (scoredIdx.TryGetValue(id, out var at0))
                    {
                        // The record and one of its facts both matched: the better score counts, once.
                        if (adjusted > scored[at0].Score)
                        {
                            if (hitBySeq is not null) hitBySeq[id] = hit;
                            scored[at0] = (rec, adjusted, hitBySeq is not null ? LazySnippet : hit.Snippet);
                        }

                        continue;
                    }

                    scoredIdx[id] = scored.Count;
                }

                if (hitBySeq is not null) hitBySeq[id] = hit;
                scored.Add((rec, adjusted, hitBySeq is not null ? LazySnippet : hit.Snippet));
            }

            var graphActivated = false;
            var graphByQuery = _options.EnableGraphRecall &&
                MemoryGraphIndex.HasAnyMatchingEntity(query, _knownEntityNames);
            if (graphByQuery)
            {
                EnsureGraphBuilt();
                if (_graph.EntityCount > 0)
                {
                    var queryEntities = _graph.ExtractQueryEntities(query);
                    if (queryEntities.Count > 0)
                    {
                        var seedRecs = scored.Take(3).Select(static s => s.Record.Seq).ToList();
                        var trapIntent = HasTrapIntent(query);
                        var graphScores = _graph.SpreadActivation(
                            queryEntities,
                            seedRecs,
                            seq => _liveBySeq.TryGetValue(seq, out var rec) && IsLiveAt(rec, at) &&
                                MatchesScopeKind(rec, scope, kind) ? rec : null,
                            trapIntent);

                        if (graphScores.Count > 0)
                        {
                            var anchor = scored.Count > 0 ? scored.Max(static s => s.Score) : 1.0;
                            var trapWanted = trapIntent &&
                                !(scored.Count > 0 &&
                                    scored.MaxBy(static s => s.Score).Record.Kind == MemoryKinds.Trap);
                            var maxGraph = Math.Max(1e-9, graphScores.Values.Max());
                            var bySeqIdx = new Dictionary<int, int>(scored.Count);
                            for (var si = 0; si < scored.Count; si++)
                            {
                                bySeqIdx[scored[si].Record.Seq] = si;
                            }

                            foreach (var (gSeq, gRaw) in graphScores)
                            {
                                if (!_liveBySeq.TryGetValue(gSeq, out var gRec) || !IsLiveAt(gRec, at) ||
                                    !MatchesScopeKind(gRec, scope, kind))
                                {
                                    continue;
                                }

                                var normG = (gRaw / maxGraph) * anchor;
                                var recency = 1.0 + 0.02 * ((double)gRec.Seq / maxSeq);
                                var conf = 0.96 + 0.04 * (Math.Clamp(gRec.Confidence, 0, 100) / 100.0);
                                var injectMult = trapWanted && gRec.Kind == MemoryKinds.Trap ? 1.45 : 0.85;
                                var graphCandidateScore = normG * injectMult * recency * conf;

                                if (bySeqIdx.TryGetValue(gSeq, out var existingIdx))
                                {
                                    var cur = scored[existingIdx];
                                    var boosted = CapGraphBoost(cur.Score + 0.15 * normG, cur.Score);
                                    if (graphCandidateScore > boosted)
                                    {
                                        boosted = graphCandidateScore;
                                        graphActivated = true;
                                    }

                                    scored[existingIdx] = (cur.Record, boosted, cur.Snippet);
                                }
                                else
                                {
                                    scored.Add((gRec, graphCandidateScore, gRec.Text));
                                    graphActivated = true;
                                }
                            }
                        }
                    }
                }
            }

            if (_options.ExpandViaEntities && _options.EnableGraphRecall && !graphByQuery && scored.Count > 0)
            {
                ExpandAlongEntities(scored, at, scope, kind, maxSeq);
            }

            if (rerank) ApplyRerank(scored, query, at, scope, kind, maxSeq, search);
            else ApplyChatLevers(scored, query, at, scope, kind);

            var kept = ResolveOverrides(scored, query, at);

            var finalHits = kept
                .OrderByDescending(static k => k.Score)
                .ThenByDescending(static k => k.Record.Seq)
                .Take(top)
                .Select(k => new MemoryHit(
                    MaskRecord(k.Record, _options.Redactor),
                    k.Score,
                    k.Overrides.ToArray(),
                    _options.Redactor.Mask(
                        ReferenceEquals(k.Snippet, LazySnippet) ? hitBySeq![k.Record.Seq].Snippet : k.Snippet)))
                .ToList();

            var weak = !graphActivated && ComputeWeak(query, finalHits, sr);

            var traps = new List<MemoryRecord>();
            if (kind is null or MemoryKinds.Trap)
            {
                var shownIds = finalHits.Select(static h => h.Record.Seq)
                    .Concat(finalHits.SelectMany(static h => h.Overrides))
                    .ToHashSet();

                bool Pick(MemoryRecord t)
                {
                    if (shownIds.Contains(t.Seq)) return false;
                    if (!IsLiveAt(t, at)) return false;
                    if (scope is not null && t.Scope.Length > 0 &&
                        !string.Equals(t.Scope, scope, StringComparison.OrdinalIgnoreCase)) return false;
                    traps.Add(MaskRecord(t, _options.Redactor));
                    return true;
                }

                // The newest traps first. Only the first TrapsShown + shownIds.Count are sorted out of the whole list
                // (each shown id can skip one); the full sort runs only if records outside their validity window
                // skipped more than that. Same traps, same order as sorting the whole list.
                var newest = TopSorted(
                    _liveTraps,
                    TrapsShown + shownIds.Count,
                    static (a, b) => b.Seq.CompareTo(a.Seq));
                foreach (var t in newest)
                {
                    if (traps.Count >= TrapsShown) break;
                    Pick(t);
                }

                if (traps.Count < TrapsShown && newest.Count < _liveTraps.Count)
                {
                    traps.Clear();
                    foreach (var t in _liveTraps.OrderByDescending(static r => r.Seq))
                    {
                        if (traps.Count >= TrapsShown) break;
                        Pick(t);
                    }
                }
            }

            var searchedCount = _liveBySeq.Count;
            var warning = _badCount == 0
                ? null
                : $"{_badCount} record(s) failed the hash check and are not shown (the first is #{_firstBad}).";

            sw.Stop();
            return new MemoryRecallResult(
                query,
                finalHits,
                traps,
                weak,
                searchedCount,
                Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                PromptInjectionNotice,
                warning);
        }
        finally
        {
            _rwLock.ExitReadLock();
        }
    }

    /// <summary>
    /// Whether a global recall may search without its live filter and get exactly the same result. The filter costs a
    /// decoded document per scored document (all of them for a word like "the"), and it accepts every document when:
    /// no kind is asked for, no live record has a validity window, no record failed its hash, there are no fact
    /// documents, and the index holds exactly the live records (checked after the search: its live document count must
    /// equal the live record count, else the caller searches again with the filter). The search must also not be
    /// hybrid (the semantic scan keeps a shorter list without a filter, which can break exact-score ties differently)
    /// and must already be exhaustive, i.e. the index has more than one segment or a buffer (one segment alone takes
    /// the block-max path without a filter). Small stores keep the plain call: the check is not worth it there.
    /// </summary>
    private bool CanSkipLiveFilter(string? kind, IncrementalSearchStore search)
    {
        if (kind is not null || _liveBySeq.Count < LiveFilterSkipMinRecords || _boundedLiveCount != 0 ||
            _badCount != 0 || _options.IndexFacts)
        {
            return false;
        }

        var opts = _options.SearchOptions;
        if (opts.Hybrid && opts.Embedder is not null)
        {
            return false;
        }

        // The segment layout only changes when this engine writes to the index (each write bumps _indexEpoch), so it is
        // read once per index state: GetStats counts every document and touches every segment file.
        var probe = Volatile.Read(ref _sourceProbe);
        var epoch = Volatile.Read(ref _indexEpoch);
        if (probe is null || !ReferenceEquals(probe.Store, search) || probe.Epoch != epoch)
        {
            var stats = search.GetStats();
            probe = new SourceProbe(search, epoch, stats.SegmentCount + (stats.BufferedCount > 0 ? 1 : 0) > 1);
            Volatile.Write(ref _sourceProbe, probe);
        }

        return probe.MultiSource;
    }

    private sealed record SourceProbe(IncrementalSearchStore Store, long Epoch, bool MultiSource);

    private SourceProbe? _sourceProbe;

    // Bumped (under the write lock) before every change this engine makes to the search index.
    private long _indexEpoch;

    /// <summary>
    /// Smallest store that tries <see cref="CanSkipLiveFilter"/>. Either path gives the same result, so tests lower it
    /// to cover the skip on small stores.
    /// </summary>
    internal static int LiveFilterSkipMinRecords = 2048;

    private int _liveFilterSkips;

    /// <summary>Global recalls that searched without the live filter (tests).</summary>
    internal int LiveFilterSkips => Volatile.Read(ref _liveFilterSkips);

    // Bumped on every change to _liveBySeq (each one goes through CountBounded): the live filter's key.
    private long _liveVersion;

    private readonly record struct LiveFilterKey(long Version, string? Kind);

    private void CountBounded(MemoryRecord r, int delta)
    {
        Interlocked.Increment(ref _liveVersion);
        if (string.Equals(r.Kind, MemoryKinds.Episode, StringComparison.Ordinal)) _episodeLiveCount += delta;
        if (r.ValidFrom is not null || r.ValidUntil is not null)
        {
            _boundedLiveCount += delta;
        }
    }

    /// <summary>
    /// The co-activation boost of a record that has direct (lexical) evidence is at most
    /// <see cref="MemoryOptions.GraphBoostCap"/> of it.
    /// </summary>
    private double CapGraphBoost(double boostedScore, double lexicalScore) =>
        _options.GraphBoostCap < 0
            ? boostedScore
            : Math.Min(boostedScore, lexicalScore * (1.0 + _options.GraphBoostCap));

    private MemoryRecallResult RecallScopedCore(
        string query,
        string scope,
        string? kind,
        int top,
        DateTime at,
        Stopwatch sw)
    {
        EnsureScopeHydrated(scope);

        var scopedAllLive = new List<MemoryRecord>();
        var scopedMap = new Dictionary<int, MemoryRecord>();
        var scopedKindFiltered = new List<MemoryRecord>();

        foreach (var rec in EnumerateLiveInScopeAndGlobal(scope))
        {
            if (!IsLiveAt(rec, at)) continue;
            scopedAllLive.Add(rec);
            scopedMap[rec.Seq] = rec;
            if (kind is null || string.Equals(rec.Kind, kind, StringComparison.OrdinalIgnoreCase))
            {
                scopedKindFiltered.Add(rec);
            }
        }

        if (scopedKindFiltered.Count == 0)
        {
            sw.Stop();
            var emptyWarn = _badCount == 0
                ? null
                : $"{_badCount} record(s) failed the hash check and are not shown (the first is #{_firstBad}).";
            return new MemoryRecallResult(
                query, [], [], Weak: true, TotalSearched: 0,
                Math.Round(sw.Elapsed.TotalMilliseconds, 3), PromptInjectionNotice, emptyWarn);
        }

        var candidateTop = Math.Min(Math.Max(top * 6, 30), 120);
        var searchOpts = BuildSearchOptions(_options);
        var maxSeq = Math.Max(1, _nextExpectedSeq - 1);

        // Candidates are classes (not value tuples) and sorted by our own code: on a cold ReadyToRun process this
        // avoids JIT-compiling List/LINQ/sort instantiations over value tuples, which cost more than the work.
        List<OverrideCandidate> scored;
        bool lexicalWeak;
        if (searchOpts.Embedder is null && searchOpts.DomainPack.Concepts.Count == 0)
        {
            var (rawScored, rawWeak) = ScoreScopedDirect(query, scopedKindFiltered, candidateTop, searchOpts);
            lexicalWeak = rawWeak;
            scored = new List<OverrideCandidate>(rawScored.Count);
            foreach (var match in rawScored)
            {
                var rec = match.Rec;
                var recencyFactor = 1.0 + 0.02 * ((double)rec.Seq / maxSeq);
                var confFactor = 0.96 + 0.04 * (Math.Clamp(rec.Confidence, 0, 100) / 100.0);
                scored.Add(new OverrideCandidate(
                    rec, match.Score * recencyFactor * confFactor, rec.Text, Mode, Analysis(rec)));
            }
        }
        else
        {
            var scopedEntry = AcquireScopedIndex(scopedKindFiltered, searchOpts);
            SearchResult sr;
            try
            {
                sr = scopedEntry.Index.Search(query, candidateTop);
            }
            finally
            {
                ReleaseScopedIndex(scopedEntry);
            }

            lexicalWeak = sr.Weak;
            scored = new List<OverrideCandidate>(sr.Hits.Count);
            foreach (var hit in sr.Hits)
            {
                if (!int.TryParse(hit.Document.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                {
                    continue;
                }

                if (!scopedMap.TryGetValue(id, out var rec))
                {
                    continue;
                }

                var recencyFactor = 1.0 + 0.02 * ((double)rec.Seq / maxSeq);
                var confFactor = 0.96 + 0.04 * (Math.Clamp(rec.Confidence, 0, 100) / 100.0);
                var adjusted = hit.Score * recencyFactor * confFactor;
                scored.Add(new OverrideCandidate(rec, adjusted, hit.Snippet, Mode, Analysis(rec)));
            }
        }

        var graphActivated = false;
        if (_options.EnableGraphRecall && MemoryGraphIndex.HasAnyMatchingEntity(query, _knownEntityNames))
        {
            var scopedGraph = new MemoryGraphIndex();
            foreach (var rec in scopedAllLive)
            {
                if (_snapPreEntities.TryGetValue(rec.Seq, out var preEnts))
                {
                    scopedGraph.IndexRecordPreExtracted(rec.Seq, preEnts);
                }
                else
                {
                    scopedGraph.IndexRecord(rec);
                }
            }

            if (scopedGraph.EntityCount > 0)
            {
                var queryEntities = scopedGraph.ExtractQueryEntities(query);
                if (queryEntities.Count > 0)
                {
                    var seedRecs = new List<int>(3);
                    for (var si = 0; si < scored.Count && si < 3; si++)
                    {
                        seedRecs.Add(scored[si].Record.Seq);
                    }

                    var trapIntent = HasTrapIntent(query);
                    var graphScores = scopedGraph.SpreadActivationRanked(
                        queryEntities,
                        seedRecs,
                        seq => scopedMap.TryGetValue(seq, out var rec) &&
                            MatchesScopeKind(rec, scope, kind) ? rec : null,
                        trapIntent);

                    if (graphScores.Count > 0)
                    {
                        var anchor = 1.0;
                        var trapWanted = trapIntent;
                        if (scored.Count > 0)
                        {
                            anchor = scored[0].Score;
                            var best = scored[0];
                            for (var si = 1; si < scored.Count; si++)
                            {
                                if (scored[si].Score > anchor)
                                {
                                    anchor = scored[si].Score;
                                    best = scored[si];
                                }
                            }

                            // The trap preference only fills a gap: a best direct hit that already is a trap meets it.
                            if (best.Record.Kind == MemoryKinds.Trap) trapWanted = false;
                        }

                        // Ranked highest first, so the first score is the maximum.
                        var maxGraph = Math.Max(1e-9, graphScores[0].Score);
                        var bySeqIdx = new Dictionary<int, int>(scored.Count);
                        for (var si = 0; si < scored.Count; si++)
                        {
                            bySeqIdx[scored[si].Record.Seq] = si;
                        }

                        foreach (var activation in graphScores)
                        {
                            var gSeq = activation.Seq;
                            var gRaw = activation.Score;
                            if (!scopedMap.TryGetValue(gSeq, out var gRec) || !MatchesScopeKind(gRec, scope, kind))
                            {
                                continue;
                            }

                            var normG = (gRaw / maxGraph) * anchor;
                            var recency = 1.0 + 0.02 * ((double)gRec.Seq / maxSeq);
                            var conf = 0.96 + 0.04 * (Math.Clamp(gRec.Confidence, 0, 100) / 100.0);
                            var injectMult = trapWanted && gRec.Kind == MemoryKinds.Trap ? 1.45 : 0.85;
                            var graphCandidateScore = normG * injectMult * recency * conf;

                            if (bySeqIdx.TryGetValue(gSeq, out var existingIdx))
                            {
                                var cur = scored[existingIdx];
                                var boosted = CapGraphBoost(cur.Score + 0.15 * normG, cur.Score);
                                if (graphCandidateScore > boosted)
                                {
                                    boosted = graphCandidateScore;
                                    graphActivated = true;
                                }

                                cur.Score = boosted;
                            }
                            else
                            {
                                scored.Add(new OverrideCandidate(
                                    gRec, graphCandidateScore, gRec.Text, Mode, Analysis(gRec)));
                                graphActivated = true;
                            }
                        }
                    }
                }
            }
        }

        ApplyTimeIntent(scored, query, at);
        var kept = ResolveOverrideCandidates(scored);

        var finalHits = BuildFinalHits(kept, top);

        var weak = !graphActivated && ComputeWeakFromLexicalFlag(query, finalHits, lexicalWeak);

        var traps = new List<MemoryRecord>();
        if (kind is null or MemoryKinds.Trap)
        {
            var shownIds = new HashSet<int>();
            foreach (var h in finalHits)
            {
                shownIds.Add(h.Record.Seq);
            }

            foreach (var h in finalHits)
            {
                foreach (var o in h.Overrides)
                {
                    shownIds.Add(o);
                }
            }

            var scopeTraps = new List<MemoryRecord>();
            foreach (var r in scopedAllLive)
            {
                if (r.Kind == MemoryKinds.Trap) scopeTraps.Add(r);
            }

            // Newest first; at most TrapsShown + shownIds.Count are ever looked at (each shown id skips one).
            var newestTraps = TopSorted(
                scopeTraps,
                TrapsShown + shownIds.Count,
                static (a, b) => b.Seq.CompareTo(a.Seq));
            foreach (var t in newestTraps)
            {
                if (traps.Count >= TrapsShown) break;
                if (shownIds.Contains(t.Seq)) continue;
                traps.Add(MaskRecord(t, _options.Redactor));
            }
        }

        var warning = _badCount == 0
            ? null
            : $"{_badCount} record(s) failed the hash check and are not shown (the first is #{_firstBad}).";

        sw.Stop();
        return new MemoryRecallResult(
            query,
            finalHits,
            traps,
            weak,
            scopedAllLive.Count,
            Math.Round(sw.Elapsed.TotalMilliseconds, 3),
            PromptInjectionNotice,
            warning);
    }
}

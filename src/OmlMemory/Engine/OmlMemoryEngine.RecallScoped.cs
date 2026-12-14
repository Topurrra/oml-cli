using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
using OmlSearch.Text;
namespace OmlMemory.Engine;

public sealed partial class OmlMemoryEngine
{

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
            var (rawScored, rawWeak) = ScopedProfiles && searchOpts.Normalize
                ? ScoreScopedProfiled(query, scopedKindFiltered, candidateTop, searchOpts)
                : ScoreScopedDirect(query, scopedKindFiltered, candidateTop, searchOpts);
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
        if (_options.EnableGraphRecall &&
            (MemoryGraphIndex.HasAnyMatchingEntity(query, _knownEntityNames) ||
             (_options.EntityAliases && QueryMayHoldEntityAlias(query))))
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
                var queryEntities = scopedGraph.ExtractQueryEntities(query, _options.EntityAliases);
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
        ApplyPreferenceIntent(scored, query);
        ApplyEvidenceBoost(scored);
        var kept = ResolveOverrideCandidates(scored);

        var finalHits = BuildFinalHits(kept, top);

        var weak = !graphActivated && ComputeWeakFromLexicalFlag(query, finalHits, lexicalWeak);
        if (!weak && SubjectCheckActive)
        {
            var best = kept.OrderByDescending(static k => k.Score).ThenByDescending(static k => k.Record.Seq)
                .Take(SubjectCheckHits).Select(static k => k.Record).ToList();
            weak = SubjectMismatch(query, best, scored.Select(static c => c.Record));
        }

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

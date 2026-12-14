using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using OmlMemory.Compression;
using OmlMemory.Contradiction;
using OmlMemory.Extraction;
using OmlMemory.Models;
using OmlMemory.Storage;
using OmlSearch.Index;
using OmlSearch.Models;
using OmlSearch.Semantic;
using OmlSearch.Text;
namespace OmlMemory.Engine;

public sealed partial class OmlMemoryEngine
{

    // Apply contradiction override deduplication & knowledge-update slot resolution (newer wins same-entity slot
    // updates).
    private List<(MemoryRecord Record, double Score, string Snippet, List<int> Overrides)> ResolveOverrides(
        List<(MemoryRecord Record, double Score, string Snippet)> scored, string query, DateTime at)
    {
        var candidates = new List<OverrideCandidate>(scored.Count);
        foreach (var s in scored)
        {
            candidates.Add(new OverrideCandidate(s.Record, s.Score, s.Snippet, Mode, Analysis(s.Record)));
        }

        ApplyTimeIntent(candidates, query, at);
        ApplyPreferenceIntent(candidates, query);
        ApplyEvidenceBoost(candidates);
        var kept = ResolveOverrideCandidates(candidates);
        var result = new List<(MemoryRecord Record, double Score, string Snippet, List<int> Overrides)>(kept.Count);
        foreach (var k in kept)
        {
            result.Add((k.Record, k.Score, k.Snippet, k.Overrides));
        }

        return result;
    }

    // Days each record's text mentions (relative dates resolved against its own timestamp), computed on the first
    // time-aware query that has the record among its candidates and kept for the engine's lifetime.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, DateSpan[]> _mentionCache = new();

    /// <summary>
    /// Preference-aware recall (Phase 4): soft multipliers on a preference-shaped question only (see
    /// <see cref="PreferenceIntent"/>), so statements that merely contain "like" never trigger and a query with no
    /// preference shape leaves the scores untouched.
    /// </summary>
    private void ApplyPreferenceIntent(List<OverrideCandidate> candidates, string query)
    {
        if (!_options.PreferenceAware || candidates.Count == 0) return;
        if (!PreferenceIntent.Detect(query)) return;

        foreach (var c in candidates)
        {
            var factor = 1.0;
            if (c.Record.Kind == MemoryKinds.Preference) factor *= _options.PrefKindBoost;
            if (PreferenceIntent.TextStatesPreference(c.Record.Text)) factor *= _options.PrefTextBoost;
            c.Score *= factor;
        }
    }

    /// <summary>
    /// Evidence boost (Phase 6): a consolidated record backed by many sources scores slightly higher than a
    /// comparable single record (Hindsight boosts observations by proof count). Off (0) by default; capped so it
    /// stays a tie-breaker between comparable matches, never a way past a clearly stronger one.
    /// </summary>
    private void ApplyEvidenceBoost(List<OverrideCandidate> candidates)
    {
        if (_options.EvidenceBoost <= 0 || candidates.Count == 0) return;
        foreach (var c in candidates)
        {
            var ev = c.Record.Evidence.Length;
            if (ev == 0) continue;
            c.Score *= 1.0 + Math.Min(_options.EvidenceBoostCap, _options.EvidenceBoost * Math.Log2(1 + ev));
        }
    }

    /// <summary>
    /// Time-aware recall: a query that names a time window ("in March", "last week", "before 2021-06-01") or prefers
    /// the
    /// newest or oldest record ("latest", "first time") reorders its candidates. Soft multipliers only, so a strong
    /// match
    /// outside the window can still win; no time words in the query leaves the scores untouched.
    /// </summary>
    private void ApplyTimeIntent(List<OverrideCandidate> candidates, string query, DateTime at)
    {
        if (!_options.TimeAware || candidates.Count == 0) return;
        if (TimeIntent.Parse(query, DateOnly.FromDateTime(at)) is not { } intent) return;

        var days = new DateOnly?[candidates.Count];
        DateOnly? lo = null, hi = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            days[i] = TextExtractor.ReferenceDay(candidates[i].Record.TimestampUtc);
            if (days[i] is { } d)
            {
                if (lo is null || d < lo) lo = d;
                if (hi is null || d > hi) hi = d;
            }
        }

        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            var factor = 1.0;
            if (intent.HasWindow)
            {
                if (days[i] is { } d && intent.Contains(d))
                {
                    factor *= _options.TimeWindowBoost;
                }
                else
                {
                    var mentioned = _mentionCache.GetOrAdd(c.Record.Seq, static (_, r) =>
                        TextExtractor.Dates(
                            r.Text,
                            TextExtractor.ReferenceDay(r.TimestampUtc) ??
                                DateOnly.FromDateTime(DateTime.UtcNow)).ToArray(),
                        c.Record);
                    var hit = false;
                    foreach (var m in mentioned)
                    {
                        if (intent.Overlaps(m)) { hit = true; break; }
                    }

                    factor *= hit ? _options.TimeMentionBoost : _options.TimeWindowPenalty;
                }
            }

            if (intent.Recency != RecencyPreference.None && days[i] is { } day && lo is { } l0 && hi is { } h0 &&
                h0 > l0)
            {
                var t = (day.DayNumber - l0.DayNumber) / (double)(h0.DayNumber - l0.DayNumber);
                factor *= 1.0 + _options.TimeRecencyStrength *
                          (intent.Recency == RecencyPreference.Newest ? t : 1.0 - t);
            }

            c.Score *= factor;
        }
    }

    /// <summary>Stable insertion sort (small lists only); our own code so ReadyToRun precompiles it.</summary>
    internal static void InsertionSort<T>(T[] items, Comparison<T> compare)
    {
        for (var i = 1; i < items.Length; i++)
        {
            var x = items[i];
            var j = i - 1;
            while (j >= 0 && compare(items[j], x) > 0)
            {
                items[j + 1] = items[j];
                j--;
            }

            items[j + 1] = x;
        }
    }

    /// <summary>
    /// The first <paramref name="top"/> items of a stable sort by <paramref name="compare"/>, in order, in O(n*top):
    /// the same items and order as OrderBy(...).Take(top).
    /// </summary>
    internal static List<T> TopSorted<T>(IReadOnlyList<T> items, int top, Comparison<T> compare)
    {
        var best = new List<T>(Math.Min(items.Count, top) + 1);
        if (top <= 0) return best;
        for (var i = 0; i < items.Count; i++)
        {
            var x = items[i];
            var pos = best.Count;
            while (pos > 0 && compare(best[pos - 1], x) > 0)
            {
                pos--;
            }

            if (pos >= top) continue;
            best.Insert(pos, x);
            if (best.Count > top)
            {
                best.RemoveAt(top);
            }
        }

        return best;
    }

    private List<MemoryHit> BuildFinalHits(List<OverrideCandidate> kept, int top)
    {
        var ordered = TopSorted(kept, top, static (a, b) =>
        {
            var c = b.Score.CompareTo(a.Score);
            return c != 0 ? c : b.Record.Seq.CompareTo(a.Record.Seq);
        });
        var hits = new List<MemoryHit>(ordered.Count);
        foreach (var k in ordered)
        {
            hits.Add(new MemoryHit(
                MaskRecord(k.Record, _options.Redactor), k.Score, k.Overrides.ToArray(),
                _options.Redactor.Mask(k.Snippet), IsStaleConsolidated(k.Record)));
        }

        return hits;
    }

    private List<OverrideCandidate> ResolveOverrideCandidates(List<OverrideCandidate> candidates)
    {
        var detector = _options.ContradictionDetector;
        var lexical = ReferenceEquals(detector, LexicalContradictionDetector.Instance);
        var bySeqDesc = candidates.ToArray();
        InsertionSort(bySeqDesc, static (a, b) => b.Record.Seq.CompareTo(a.Record.Seq));
        var kept = new List<OverrideCandidate>(bySeqDesc.Length);

        // A list of more than two is compared by token ids: the two early exits of Classify (a text longer than a
        // claim;
        // nothing in common), which almost every pair takes, are decided from array reads, and only a pair that passes
        // them goes to Classify. Same pairs, same answers.
        byte[]? idFlags = null;
        var marks = lexical && bySeqDesc.Length > IdPrefilterMin ? AssignClaimIds(bySeqDesc, out idFlags) : null;
        // With the antonym masks, the whole of Classify is decided from the ids (the add-time scans' rule, see
        // ScanClashesById): no token sets are built and Classify is not called. Otherwise the ids only prefilter.
        var byIds = marks is not null && ClassifyByIds && LexicalContradictionDetector.MasksAvailable;
        var stamp = 0;
        foreach (var item in bySeqDesc)
        {
            OverrideCandidate? newer = null;
            if (marks is not null)
            {
                stamp++;
                foreach (var id in item.ClaimIds!) marks[id] = stamp;
            }

            foreach (var k in kept)
            {
                if (SameScope(k.Record, item.Record) &&
                    detector.WindowsOverlap(
                        k.Record.ValidFrom, k.Record.ValidUntil, item.Record.ValidFrom, item.Record.ValidUntil) &&
                    (byIds
                        ? ContradictsByIds(k, item, marks!, stamp, idFlags!)
                        : (marks is not null && !MayClassify(k, item, marks, stamp)
                            ? ContradictionRelation.Neutral
                            : lexical
                                ? LexicalContradictionDetector.Classify(k.Prepared, item.Prepared)
                                : detector.Classify(k.Record.Text,
                                    item.Record.Text)) == ContradictionRelation.Contradiction))
                {
                    newer = k;
                    break;
                }
            }

            if (newer is not null)
            {
                newer.Overrides.Add(item.Record.Seq);
                continue;
            }

            var itemScore = item.Score;
            // IsSameSlotUpdate needs entities on both records: an item without any skips the loop (same result).
            for (var ki = item.Record.Entities.Length == 0 ? kept.Count : 0; ki < kept.Count; ki++)
            {
                var k = kept[ki];
                if (SameScope(k.Record, item.Record) &&
                    detector.WindowsOverlap(
                        k.Record.ValidFrom, k.Record.ValidUntil, item.Record.ValidFrom, item.Record.ValidUntil) &&
                    IsSameSlotUpdate(k, item))
                {
                    if (k.Score <= itemScore * 1.08)
                    {
                        k.Score = itemScore * 1.08;
                    }

                    itemScore *= 0.88;
                }
            }

            item.Score = itemScore;
            kept.Add(item);
        }

        return kept;
    }

    /// <summary>
    /// Stands in for a search hit's snippet until a hit is shown (compared by reference; never a real snippet).
    /// </summary>
    private static readonly string LazySnippet = new("\u0001lazy snippet".AsSpan());

    /// <summary>
    /// Lists longer than this compare claim tokens by id before calling Classify. Was 40 (rerank pools only); the
    /// default
    /// 30-candidate list pays off too: 435 pairs, nearly all decided from arrays (scoped recall at 50k notes 1.47 ->
    /// 1.08 ms,
    /// chat 1.50 -> 1.19 ms median). Tests set it high to compare with the plain pairwise path.
    /// </summary>
    internal static int IdPrefilterMin = 2;

    /// <summary>
    /// Gives each distinct claim token of the candidates an id (local to this call) and sets
    /// <see cref="OverrideCandidate.ClaimIds"/>; returns the mark array (one slot per id) or null when a candidate has
    /// no analysis.
    /// </summary>
    private static int[]? AssignClaimIds(OverrideCandidate[] candidates, out byte[] flags)
    {
        var vocab = new Dictionary<string, int>(StringComparer.Ordinal);
        var flagList = new List<byte>(256);
        flags = [];
        foreach (var c in candidates)
        {
            if (c.ClaimTokens is not { } tokens || c.Polarity is null
                || c.ClaimTokenFlags is not { } tokenFlags) return null;
            var ids = new int[tokens.Length];
            for (var i = 0; i < ids.Length; i++)
            {
                if (!vocab.TryGetValue(tokens[i], out var id))
                {
                    id = vocab.Count;
                    vocab[tokens[i]] = id;
                    flagList.Add(tokenFlags[i]);
                }

                ids[i] = id;
            }

            c.ClaimIds = ids;
        }

        flags = [.. flagList];
        return new int[vocab.Count];
    }

    /// <summary>Test switch: false keeps the id prefilter but calls Classify for the pairs that pass it (the
    /// reference).</summary>
    internal static bool ClassifyByIds = true;

    /// <summary>
    /// <c>Classify(k.Prepared, item.Prepared) == Contradiction</c> from the call-local claim ids (<paramref
    /// name="marks"/>
    /// holds <paramref name="stamp"/> at the ids of <paramref name="item"/>; <paramref name="flags"/> are the ids'
    /// <see cref="LexicalContradictionDetector.TokenInfo"/> flags) and the two records' polarity signatures: Classify's
    /// steps in order, each from counts, as the add-time scans decide it.
    /// </summary>
    private static bool ContradictsByIds(
        OverrideCandidate k, OverrideCandidate item, int[] marks, int stamp, byte[] flags)
    {
        var kp = k.Polarity!;
        var ip = item.Polarity!;
        if (!LexicalContradictionDetector.PolaritySignature.MayContradict(ip, kp)) return false;
        var a = k.ClaimIds!;
        var bCount = item.ClaimIds!.Length;
        if (a.Length > LexicalContradictionDetector.MaxClaimTokens
            || bCount > LexicalContradictionDetector.MaxClaimTokens) return false;
        int inter = 0, shared = 0, coreShared = 0;
        foreach (var id in a)
        {
            if (marks[id] != stamp) continue;
            inter++;
            var f = flags[id];
            if ((f & LexicalContradictionDetector.TokenFunction) == 0) shared++;
            if ((f & LexicalContradictionDetector.TokenPolarity) == 0) coreShared++;
        }

        var overlap = a.Length == 0 || bCount == 0 ? 0 : inter / (double)(a.Length + bCount - inter);
        if (overlap < LexicalContradictionDetector.SubjectOverlap && inter < 2) return false;
        var sameSubject = overlap >= LexicalContradictionDetector.SubjectOverlap && shared >= 1;
        if (!sameSubject && shared < 2) return false;
        var crossed = ((kp.A & ip.B) | (kp.B & ip.A)) != 0;
        if (!crossed && (!sameSubject || kp.Negation == ip.Negation)) return false;
        return LexicalContradictionDetector.SameClaimCoreCounts(
            a.Length, bCount, k.ClaimCore, item.ClaimCore, coreShared);
    }

    /// <summary>False when Classify is not Contradiction for the pair (its early exits, or no polarity to clash);
    /// <paramref name="marks"/> holds <paramref name="stamp"/> at the ids of <paramref name="item"/>.</summary>
    private static bool MayClassify(OverrideCandidate k, OverrideCandidate item, int[] marks, int stamp)
    {
        // The polarity test first: two ANDs, and false for most pairs (both conditions are needed, so the order is
        // free).
        if (!LexicalContradictionDetector.PolaritySignature.MayContradict(item.Polarity!, k.Polarity!)) return false;
        var other = k.ClaimIds!;
        var inter = 0;
        foreach (var id in other)
        {
            if (marks[id] == stamp) inter++;
        }

        // The other necessary condition (the polarity one above: an antonym pair across the two texts, or one negated;
        // the add path tests it the same way).
        return LexicalContradictionDetector.PassesEarlyExits(item.ClaimIds!.Length, other.Length, inter);
    }

    private static bool IsSameSlotUpdate(OverrideCandidate newerCand, OverrideCandidate olderCand)
    {
        var newer = newerCand.Record;
        var older = olderCand.Record;
        if (newer.Entities.Length == 0 || older.Entities.Length == 0)
        {
            return false;
        }

        var sharedEntity = false;
        foreach (var e in newer.Entities)
        {
            foreach (var o in older.Entities)
            {
                if (string.Equals(e, o, StringComparison.OrdinalIgnoreCase))
                {
                    sharedEntity = true;
                    break;
                }
            }

            if (sharedEntity) break;
        }

        if (!sharedEntity)
        {
            return false;
        }

        var aTerms = newerCand.Terms;
        var bTerms = olderCand.Terms;
        if (aTerms.Count < 2 || bTerms.Count < 2)
        {
            return false;
        }

        // Distinct sets: the union has |A| + |B| - |A and B| members (no union set built per pair).
        var intersection = 0;
        foreach (var t in aTerms)
        {
            if (bTerms.Contains(t)) intersection++;
        }

        var union = aTerms.Count + bTerms.Count - intersection;
        if (union == 0) return false;
        var threshold = newer.Kind == older.Kind && intersection >= 2 ? 0.35 : 0.45;
        return (intersection / (double)union) >= threshold;
    }
}

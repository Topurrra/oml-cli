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
using OmlMemory.Graph;
using OmlMemory.Models;
using OmlMemory.Storage;
using OmlSearch.Index;
using OmlSearch.Models;
using OmlSearch.Text;
namespace OmlMemory.Engine;

public sealed partial class OmlMemoryEngine
{

    private List<MemoryRecord> FindClashes(
        string scope,
        string text,
        int supersedes,
        DateTime? validFrom,
        DateTime? validUntil,
        DateTime now)
    {
        if (LiveCountUnlocked == 0) return [];
        if (scope.Length > 0 && !HasLiveInScope(scope) && !HasLiveInScope(""))
        {
            return [];
        }

        var useSearch = _options.FastContradictionCheck &&
            (Volatile.Read(ref _search) is not null || (scope.Length == 0 && _totalLiveCount > 1500));

        IEnumerable<MemoryRecord> candidates;
        if (useSearch)
        {
            EnsureAllRecordsLoaded();
            // The test only reads the document id, so it runs as a SearchScope.IdFilter: OmlSearch gates on the id
            // string without decoding the stored document (the same mechanism the recall live filter uses). Same
            // accepted set, order and scores as the document filter did; unkeyed, because the answer depends on
            // 'now' and the live map, which change between calls.
            var clashScope = new SearchScope
            {
                IdFilter = docId =>
                    int.TryParse(docId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                    id != supersedes &&
                    _liveBySeq.TryGetValue(id, out var r) &&
                    r.Kind is not (MemoryKinds.Log or MemoryKinds.Answer) &&
                    IsLiveAt(r, now) &&
                    (scope.Length == 0 || r.Scope.Length == 0
                        || string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)),
            };
            var sr = OnSearch(EnsureSearchSynced(), s => s.Search(text, clashScope, top: 8));

            candidates = sr.Hits
                .Select(h =>
                    int.TryParse(h.Document.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                    _liveBySeq.TryGetValue(id, out var r) ? r : null)
                .OfType<MemoryRecord>();
        }
        else if (scope.Length > 0)
        {
            candidates = EnumerateLiveInScopeAndGlobal(scope).Where(r =>
                r.Seq != supersedes &&
                r.Kind is not (MemoryKinds.Log or MemoryKinds.Answer) &&
                IsLiveAt(r, now));
        }
        else
        {
            EnsureAllRecordsLoaded();
            candidates = _liveBySeq.Values.Where(r =>
                r.Seq != supersedes &&
                r.Kind is not (MemoryKinds.Log or MemoryKinds.Answer) &&
                IsLiveAt(r, now));
        }

        // The built-in detector compares prepared texts: the new text is tokenized once, each record's tokens come
        // from the analysis cache (same result as Classify(text, r.Text), which tokenizes both on every pair).
        var detector = _options.ContradictionDetector;
        var mine = ReferenceEquals(detector, LexicalContradictionDetector.Instance)
            ? new LexicalContradictionDetector.PreparedText(text)
            : null;
        // Only a pair with crossed antonym words or a negation on one side can be a contradiction: a record whose
        // signature rules both out is skipped before the full test (same clashes, same order). Only on the scan of the
        // whole scope: the search path checks 8 candidates, where making their signatures costs more than it saves
        // (phase2 warm add at 50k +0.2 ms with it).
        var tooLong = mine is not null && mine.TokenSet.Count > LexicalContradictionDetector.MaxClaimTokens;
        var tier = useSearch ? 0 : ScanTier(scope);
        if (mine is not null && !tooLong && tier > 0 && LexicalContradictionDetector.MasksAvailable)
        {
            // The scan of the whole scope on word ids: from the scan table when it applies, else over the candidates.
            return (tier == 2 ? ClashesFromTable(scope, mine, supersedes, validFrom, validUntil, now) : null)
                ?? ScanClashesById(candidates, mine, detector, validFrom, validUntil);
        }

        var mySig = mine is null || tooLong || useSearch ? null : LexicalContradictionDetector.Signature(mine);

        var clashes = new List<MemoryRecord>(3);
        foreach (var r in candidates)
        {
            if (!detector.WindowsOverlap(validFrom, validUntil, r.ValidFrom, r.ValidUntil))
            {
                continue;
            }

            ContradictionRelation relation;
            if (tooLong)
            {
                break; // the new text is longer than a claim: Classify is Neutral for every record
            }

            if (mine is not null && mySig is null)
            {
                relation = LexicalContradictionDetector.Classify(mine, Analysis(r).ClaimTokens, r.Text, ClaimScratch());
            }
            else if (mine is not null && mySig is not null)
            {
                // Two necessary conditions, cheapest first: a record whose signature is already made is tested on it
                // (two ANDs) before the token count; otherwise the count-only early exits run first.
                // The signature is made the second time a record passes them: it pays off only for a record
                // that new texts are compared with again and again (chat turns in one scope), not for a one-off check.
                var an = Analysis(r);
                var tokens = an.ClaimTokens;
                if (an.PolarityIfMade is { } known)
                {
                    if (!LexicalContradictionDetector.PolaritySignature.MayContradict(mySig, known) ||
                        !LexicalContradictionDetector.PassesEarlyExits(mine, tokens))
                    {
                        continue;
                    }
                }
                else if (!LexicalContradictionDetector.PassesEarlyExits(mine, tokens) ||
                         (an.NoteEarlyPass() &&
                          !LexicalContradictionDetector.PolaritySignature.MayContradict(mySig, an.Polarity)))
                {
                    continue;
                }

                var scratch = ClaimScratch();
                scratch.Clear();
                foreach (var tok in tokens)
                {
                    scratch.Add(tok);
                }

                relation = LexicalContradictionDetector.Classify(
                    mine, new LexicalContradictionDetector.PreparedText(r.Text, scratch));
            }
            else
            {
                relation = detector.Classify(text, r.Text);
            }

            if (relation == ContradictionRelation.Contradiction)
            {
                clashes.Add(r);
                if (clashes.Count == 3) break;
            }
        }

        return clashes;
    }

    private List<MemoryRecord> FindSimilar(
        string scope,
        string text,
        int supersedes,
        List<MemoryRecord> clashes,
        DateTime now)
    {
        var mode = Mode;
        var mine = ClearedTermScratch();
        foreach (var term in TextAnalyzer.Terms(text, true, mode))
        {
            mine.Add(term);
        }

        if (mine.Count < 3 || LiveCountUnlocked == 0) return [];
        if (scope.Length > 0 && !HasLiveInScope(scope) && !HasLiveInScope(""))
        {
            return [];
        }

        var clashSeqs = clashes.Count == 0 ? null : clashes.Select(static c => c.Seq).ToHashSet();
        var useSearch = _options.FastContradictionCheck &&
            (Volatile.Read(ref _search) is not null || (scope.Length == 0 && _totalLiveCount > 1500));

        IEnumerable<MemoryRecord> pool;
        if (useSearch)
        {
            EnsureAllRecordsLoaded();
            // Id-gated like FindClashes above: the test reads the document id only, so no stored document is decoded
            // per candidate. Same accepted set, order and scores as the document filter did.
            var simScope = new SearchScope
            {
                IdFilter = docId =>
                    int.TryParse(docId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                    id != supersedes &&
                    (clashSeqs is null || !clashSeqs.Contains(id)) &&
                    _liveBySeq.TryGetValue(id, out var r) &&
                    r.Kind != MemoryKinds.Log &&
                    IsLiveAt(r, now) &&
                    (scope.Length == 0 || r.Scope.Length == 0
                        || string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)),
            };
            var sr = OnSearch(EnsureSearchSynced(), s => s.Search(text, simScope, top: 8));

            pool = sr.Hits
                .Select(h =>
                    int.TryParse(h.Document.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                    _liveBySeq.TryGetValue(id, out var r) ? r : null)
                .OfType<MemoryRecord>();
        }
        else if (scope.Length > 0)
        {
            pool = EnumerateLiveInScopeAndGlobal(scope).Where(r =>
                r.Seq != supersedes &&
                (clashSeqs is null || !clashSeqs.Contains(r.Seq)) &&
                r.Kind != MemoryKinds.Log &&
                IsLiveAt(r, now));
        }
        else
        {
            EnsureAllRecordsLoaded();
            pool = _liveBySeq.Values.Where(r =>
                r.Seq != supersedes &&
                (clashSeqs is null || !clashSeqs.Contains(r.Seq)) &&
                r.Kind != MemoryKinds.Log &&
                IsLiveAt(r, now));
        }

        // Jaccard share of distinct terms: |T and M| / |T or M|, the union counted as |T| + |M| - |T and M| (the same
        // integers as building the union set), each record's terms from the analysis cache.
        var tier = useSearch ? 0 : ScanTier(scope);
        var similar = tier > 0
            ? (tier == 2 ? SimilarFromTable(scope, mine, supersedes, clashSeqs, now) : null)
                ?? ScanSimilarById(pool, mine)
            : SimilarByStrings(pool, mine);
        if (!useSearch && ScanCandidates(scope) >= ScanMinCandidates) NoteBigScan(scope);

        return similar
            .OrderByDescending(static x => x.Share)
            .ThenByDescending(static x => x.Record.Seq)
            .Take(3)
            .Select(static x => x.Record)
            .ToList();
    }

    /// <summary>
    /// The similar loop of <c>FindSimilar</c> on string sets (the search path's 8 candidates; the reference for the
    /// id scans).
    /// </summary>
    private List<(MemoryRecord Record, double Share)> SimilarByStrings(
        IEnumerable<MemoryRecord> pool,
        HashSet<string> mine)
    {
        var similar = new List<(MemoryRecord Record, double Share)>();
        foreach (var r in pool)
        {
            var terms = Analysis(r).Terms;
            if (terms.Length < 3) continue;
            // The share is at most min/max of the two term counts (all of the smaller set shared): computed exactly as
            // the share below would be for that case, so a record skipped here could never reach SimilarShare.
            var (lo, hi) = terms.Length < mine.Count ? (terms.Length, mine.Count) : (mine.Count, terms.Length);
            if (lo / (double)hi < SimilarShare) continue;
            var inter = 0;
            foreach (var t in terms)
            {
                if (mine.Contains(t)) inter++;
            }

            var share = inter / (double)(terms.Length + mine.Count - inter);
            if (share >= SimilarShare)
            {
                similar.Add((r, share));
            }
        }

        return similar;
    }
}

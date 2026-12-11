using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using OmlMemory.Compression;
using OmlMemory.Contradiction;
using OmlMemory.Graph;
using OmlMemory.Models;
using OmlMemory.Storage;
using OmlSearch.Models;
using OmlSearch.Text;

namespace OmlMemory.Engine;

public sealed partial class OmlMemoryEngine
{
    public MemoryAddResult Add(
        string text,
        string? kind = null,
        string? scope = null,
        string[]? entities = null,
        string[]? tags = null,
        string? why = null,
        int supersedes = -1,
        int confidence = 80,
        string source = "agent",
        DateTime? validFrom = null,
        DateTime? validUntil = null,
        MemoryScopeTier scopeTier = MemoryScopeTier.Project,
        DateTime? timestampUtc = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var cleanText = LegacyLogFormat.Sanitize(text);
        if (cleanText.Length == 0)
        {
            throw new MemoryException("The record has no text.", 2);
        }

        var cleanWhy = LegacyLogFormat.Sanitize(why ?? "");
        var cleanKind = kind?.ToLowerInvariant();
        if (cleanKind == MemoryKinds.Retract)
        {
            throw new MemoryException("A retraction must be written via Retract(id, why).", 2);
        }

        if (cleanKind is not null && !MemoryKinds.IsValidAddKind(cleanKind))
        {
            throw new MemoryException($"Memory kind must be one of: {string.Join(", ", MemoryKinds.AllAddKinds)}.", 2);
        }

        var cleanEntities = (entities ?? [])
            .Where(static e => !string.IsNullOrWhiteSpace(e))
            .Select(static e => e.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var cleanTags = (tags ?? [])
            .Where(static t => !string.IsNullOrWhiteSpace(t))
            .Select(static t => t.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var cleanSource = LegacyLogFormat.Sanitize(string.IsNullOrWhiteSpace(source) ? "agent" : source)
            .Replace(' ', '-')
            .Replace(',', '-');
        var cleanScope = scope is null ? null : scope.Trim();

        if (confidence is < 0 or > 100)
        {
            throw new MemoryException("Confidence must be between 0 and 100.", 2);
        }

        if (validFrom is not null && validUntil is not null && validUntil <= validFrom)
        {
            throw new MemoryException("ValidUntil must be after ValidFrom.", 2);
        }

        ValidateAndCheckSecrets(cleanText, cleanWhy, cleanScope, cleanEntities, cleanTags, cleanSource);

        return _wal.WithLock(() =>
        {
            _rwLock.EnterWriteLock();
            try
            {
                var sealOk = BeginOwnWrite();
                var repaired = TailMayBeTorn(sealOk) ? _wal.RepairTail() : null;
                if (repaired is not null)
                {
                    _tailBytes = 0;
                    _snapshotDirty = true;
                }

                var now = DateTime.UtcNow;
                MemoryRecord? target = null;

                if (supersedes >= 0)
                {
                    target = GetRecordBySeq(supersedes);
                    if (target is null)
                    {
                        throw new MemoryException($"No record {supersedes} to supersede.", 1);
                    }

                    if (target.Kind == MemoryKinds.Retract && !IsLegacyTombstone(target))
                    {
                        throw new MemoryException($"Record {supersedes} is a retraction. Nothing to supersede.", 1);
                    }

                    if (_replaced.TryGetValue(supersedes, out var by))
                    {
                        throw new MemoryException(
                            $"Record {supersedes} is already {(by.ByKind == MemoryKinds.Retract ? "retracted" : "superseded")} by record {by.By}.",
                            1);
                    }
                }

                var resolvedKind = cleanKind
                    ?? (target is not null && !IsLegacyTombstone(target) ? target.Kind : MemoryKinds.Fact);
                var resolvedScope = cleanScope ?? "";

                if (_lazyFromSnap)
                {
                    if (resolvedScope.Length > 0)
                    {
                        EnsureScopeHydrated(resolvedScope);
                    }
                    else
                    {
                        EnsureAllRecordsLoaded();
                    }
                }

                if (target is null &&
                    _dedupIndex.TryGetValue(
                        (resolvedScope.ToLowerInvariant(), NormText(cleanText)),
                        out var existingSeq) &&
                    GetLiveRecord(existingSeq) is { } same &&
                    IsLiveAt(same, now))
                {
                    return new MemoryAddResult(
                        MaskRecord(same, _options.Redactor),
                        Duplicate: true,
                        Contradicts: [],
                        Similar: [],
                        RepairedFile: repaired?.SavedTo,
                        RepairedBytes: repaired?.Bytes ?? 0);
                }

                var clashes = resolvedKind == MemoryKinds.Log
                    ? []
                    : FindClashes(resolvedScope, cleanText, supersedes, validFrom, validUntil, now);

                var similar = resolvedKind == MemoryKinds.Log
                    ? []
                    : FindSimilar(resolvedScope, cleanText, supersedes, clashes, now);

                var seq = _nextExpectedSeq;
                var record = new MemoryRecord
                {
                    Seq = seq,
                    TimestampUtc = timestampUtc is { } eventTime
                        ? LegacyLogFormat.FormatIso(eventTime)
                        : LegacyLogFormat.NowIso(),
                    Kind = resolvedKind,
                    Confidence = confidence,
                    Supersedes = supersedes,
                    Source = cleanSource,
                    Method = target is null ? "add" : "supersede",
                    Tags = cleanTags,
                    ValidFrom = validFrom,
                    ValidUntil = validUntil,
                    Scope = resolvedScope,
                    ScopeTier = scopeTier,
                    Entities = cleanEntities,
                    Text = cleanText,
                    Why = cleanWhy,
                };

                (_lastHash, _lastFrameOffset, _prevOfLastHash) = _wal.AppendTracked(record, _lastHash);
                SealOwnWrite(sealOk);
                _nextExpectedSeq = record.Seq + 1;
                _snapshotDirty = true;
                _unflushedTailCount++;
                ApplyRecordToState(record, updateSearchIndex: true);
                if (_search is not null)
                {
                    _lastSyncedSeq = record.Seq;
                }

                return new MemoryAddResult(
                    MaskRecord(record, _options.Redactor),
                    Duplicate: false,
                    Contradicts: clashes.Select(c => MaskRecord(c, _options.Redactor)).ToList(),
                    Similar: similar.Select(s => MaskRecord(s, _options.Redactor)).ToList(),
                    RepairedFile: repaired?.SavedTo,
                    RepairedBytes: repaired?.Bytes ?? 0);
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        });
    }

    public MemoryRecord Retract(int seq, string why = "", string source = "agent")
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var cleanWhy = LegacyLogFormat.Sanitize(why);
        if (cleanWhy.Length == 0)
        {
            throw new MemoryException("Give the reason for retracting in --why.", 2);
        }

        if (_options.Redactor.FindFirst(cleanWhy) is { } secret)
        {
            throw new MemoryException($"--why holds what looks like a secret ({secret}).", 2);
        }

        var cleanSource = LegacyLogFormat.Sanitize(string.IsNullOrWhiteSpace(source) ? "agent" : source)
            .Replace(' ', '-')
            .Replace(',', '-');

        return _wal.WithLock(() =>
        {
            _rwLock.EnterWriteLock();
            try
            {
                var sealOk = BeginOwnWrite();
                if (TailMayBeTorn(sealOk))
                {
                    _wal.RepairTail();
                }

                var target = GetRecordBySeq(seq);
                if (target is null)
                {
                    throw new MemoryException($"Record {seq} not found.", 1);
                }

                if (target.Kind == MemoryKinds.Retract && !IsLegacyTombstone(target))
                {
                    throw new MemoryException($"Record {seq} is itself a retraction.", 1);
                }

                if (_replaced.TryGetValue(seq, out var by))
                {
                    throw new MemoryException(
                        $"Record {seq} is already {(by.ByKind == MemoryKinds.Retract ? "retracted" : "superseded")} by record {by.By}.",
                        1);
                }

                var nextSeq = _nextExpectedSeq;
                var rec = new MemoryRecord
                {
                    Seq = nextSeq,
                    TimestampUtc = LegacyLogFormat.NowIso(),
                    Kind = MemoryKinds.Retract,
                    Confidence = 100,
                    Supersedes = seq,
                    Source = cleanSource,
                    Method = "retract",
                    Scope = target.Scope,
                    ScopeTier = target.ScopeTier,
                    Entities = target.Entities,
                    Tags = target.Tags,
                    Text = "retracted " + seq,
                    Why = cleanWhy,
                };

                (_lastHash, _lastFrameOffset, _prevOfLastHash) = _wal.AppendTracked(rec, _lastHash);
                SealOwnWrite(sealOk);
                _nextExpectedSeq = rec.Seq + 1;
                _snapshotDirty = true;
                _unflushedTailCount++;
                ApplyRecordToState(rec, updateSearchIndex: true);
                if (_search is not null)
                {
                    _lastSyncedSeq = rec.Seq;
                }

                return MaskRecord(rec, _options.Redactor);
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        });
    }

    private void ApplyRecordToState(MemoryRecord r, bool updateSearchIndex, bool extractEntities = true)
    {
        if (_lazyFromSnap)
        {
            _tailAppendedRecords.Add(r);
        }
        else
        {
            _allRecords.Add(r);
        }

        _totalRecordCount++;
        _bySeq[r.Seq] = r;

        if (r.Supersedes >= 0)
        {
            _replaced[r.Supersedes] = (r.Seq, r.Kind);
            _liveTrapSeqs.Remove(r.Supersedes);
            if (_liveBySeq.Remove(r.Supersedes, out var superseded))
            {
                NoteNotLive(r.Supersedes);
                CountBounded(superseded, -1);
                if (_liveByScope.TryGetValue(superseded.Scope, out var oldScopeSet))
                {
                    oldScopeSet.Remove(superseded.Seq);
                }

                if (_liveCountByScope.TryGetValue(superseded.Scope, out var curCnt) && curCnt > 0)
                {
                    _liveCountByScope[superseded.Scope] = curCnt - 1;
                    _totalLiveCount--;
                }

                if (superseded.Kind == MemoryKinds.Trap)
                {
                    if (_liveTrapsListed.Remove(superseded.Seq))
                    {
                        _liveTraps.RemoveAll(t => t.Seq == superseded.Seq);
                    }
                }

                if (_dedupIndex.TryGetValue(
                        (superseded.Scope.ToLowerInvariant(), NormText(superseded.Text)),
                        out var dseq) &&
                    dseq == superseded.Seq)
                {
                    _dedupIndex.Remove((superseded.Scope.ToLowerInvariant(), NormText(superseded.Text)));
                }
            }
            else if (_lazyFromSnap && GetRecordBySeq(r.Supersedes) is { } lazySup)
            {
                if (_liveByScope.TryGetValue(lazySup.Scope, out var oldScopeSet))
                {
                    oldScopeSet.Remove(lazySup.Seq);
                }

                if (_liveCountByScope.TryGetValue(lazySup.Scope, out var curCnt) && curCnt > 0)
                {
                    _liveCountByScope[lazySup.Scope] = curCnt - 1;
                    _totalLiveCount--;
                }
            }

            if (updateSearchIndex && _search is { } sDel)
            {
                _indexEpoch++;
                sDel.Delete(r.Supersedes.ToString(CultureInfo.InvariantCulture));
            }

            if (Volatile.Read(ref _graphBuilt))
            {
                lock (_graphLock)
                {
                    _graph.RemoveRecord(r.Supersedes);
                    _graphDirty = true;
                }
            }
        }

        if (r.Kind != MemoryKinds.Retract && !_replaced.ContainsKey(r.Seq))
        {
            if (_liveBySeq.TryGetValue(r.Seq, out var previous))
            {
                CountBounded(previous, -1);
            }

            _liveBySeq[r.Seq] = r;
            NoteLive(r);
            CountBounded(r, 1);
            if (!_liveByScope.TryGetValue(r.Scope, out var scopeSet))
            {
                _liveByScope[r.Scope] = scopeSet = [];
            }

            if (scopeSet.Add(r.Seq))
            {
                _liveCountByScope[r.Scope] = _liveCountByScope.GetValueOrDefault(r.Scope) + 1;
                _totalLiveCount++;
            }

            _dedupIndex[(r.Scope.ToLowerInvariant(), NormText(r.Text))] = r.Seq;
            if (r.Kind == MemoryKinds.Trap)
            {
                _liveTraps.Add(r);
                _liveTrapsListed.Add(r.Seq);
                _liveTrapSeqs.Add(r.Seq);
            }

            if (extractEntities)
            {
                foreach (var e in MemoryGraphIndex.ExtractEntities(r))
                {
                    _knownEntityNames.Add(e);
                }
            }

            if (updateSearchIndex && _search is { } sUp)
            {
                _indexEpoch++;
                sUp.Upsert(IndexDocument(r));
                foreach (var fact in FactDocuments(r)) sUp.Upsert(fact);
            }

            if (Volatile.Read(ref _graphBuilt))
            {
                lock (_graphLock)
                {
                    _graph.IndexRecord(r);
                    _graphDirty = true;
                }
            }
        }
    }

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
            var search = EnsureSearchSynced();
            var sr = search.Search(text, top: 8, filter: doc =>
                int.TryParse(doc.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                id != supersedes &&
                _liveBySeq.TryGetValue(id, out var r) &&
                r.Kind is not (MemoryKinds.Log or MemoryKinds.Answer) &&
                IsLiveAt(r, now) &&
                (scope.Length == 0 || r.Scope.Length == 0 ||
                    string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)));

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
                relation = LexicalContradictionDetector.Classify(mine, Analysis(r).ClaimTokens, r.Text);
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

                relation = LexicalContradictionDetector.Classify(
                    mine,
                    new LexicalContradictionDetector.PreparedText(
                        r.Text,
                        new HashSet<string>(tokens, StringComparer.Ordinal)));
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
        var mine = TextAnalyzer.Terms(text, true, mode).ToHashSet(StringComparer.Ordinal);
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
            var search = EnsureSearchSynced();
            var sr = search.Search(text, top: 8, filter: doc =>
                int.TryParse(doc.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                id != supersedes &&
                (clashSeqs is null || !clashSeqs.Contains(id)) &&
                _liveBySeq.TryGetValue(id, out var r) &&
                r.Kind != MemoryKinds.Log &&
                IsLiveAt(r, now) &&
                (scope.Length == 0 || r.Scope.Length == 0 ||
                    string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)));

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

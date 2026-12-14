using System.Buffers;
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
using OmlMemory.Security;
using OmlMemory.Storage;
using OmlSearch.Models;
using OmlSearch.Semantic;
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

        // Opt-in redact mode: replace secret spans with explicit markers instead of losing the whole memory
        // (Hindsight Memory Defense "redact"). The scope stays structural and is never redacted; a secret there,
        // an unscannable text, or any residue still fails closed in ValidateAndCheckSecrets below.
        if (_options.SecretMode == SecretMode.Redact)
        {
            cleanText = RedactSpans("text", cleanText);
            cleanWhy = RedactSpans("--why", cleanWhy);
            cleanSource = RedactSpans("--src", cleanSource);
            cleanEntities = DropSecretEntries(cleanEntities);
            cleanTags = DropSecretEntries(cleanTags);
        }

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
                            $"Record {supersedes} is already " +
                                $"{(by.ByKind == MemoryKinds.Retract ? "retracted" : "superseded")} by record {by.By}.",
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

        if (_options.SecretMode == SecretMode.Redact)
        {
            cleanWhy = RedactSpans("--why", cleanWhy);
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
                        $"Record {seq} is already {(by.ByKind == MemoryKinds.Retract ? "retracted" : "superseded")} " +
                            $"by record {by.By}.",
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

        var groupKey = (Scope: r.Scope.ToLowerInvariant(), Kind: r.Kind);
        if (r.Seq > _maxSeqByScopeKind.GetValueOrDefault(groupKey))
        {
            _maxSeqByScopeKind[groupKey] = r.Seq;
        }

        if (r.Kind != MemoryKinds.Summary && r.Seq > _maxSeqByScope.GetValueOrDefault(groupKey.Scope))
        {
            _maxSeqByScope[groupKey.Scope] = r.Seq;
        }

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
}

using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using OmlMemory.Contradiction;
using OmlMemory.Graph;
using OmlMemory.Models;
using OmlMemory.Security;
using OmlMemory.Storage;
using OmlSearch.Models;
using OmlSearch.Text;

namespace OmlMemory.Engine;

public sealed partial class OmlMemoryEngine
{
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_snapshotDirty && (!_hasValidSnapFile || _unflushedTailCount >= 64 || _badCount > 0 || _tailBytes > 0))
            {
                SaveSnapshot();
            }

            if (_graphDirty && Volatile.Read(ref _graphBuilt))
            {
                SaveGraphCache();
            }

            if (_options.FlushOnDispose && _search is not null)
            {
                _indexEpoch++;
                _search.Flush();
                SaveSyncMeta();
            }
        }
        catch { } // broad: Dispose must not throw; a missed flush is rebuilt from the WAL

        CloseSnapHandle();
        DisposeScopedIndexes();
        _search?.Dispose();
        _rwLock.Dispose();
    }

    /// <summary>Runs the tokenizer and the duplicate/contradiction comparison once on two throw-away records.</summary>
    private static void WarmRankingCode()
    {
        _ = TextAnalyzer.Tokens(WarmText);
        var a = new OverrideCandidate(
            new MemoryRecord { Seq = 1, Text = WarmText, Entities = ["CheckoutService", "LedgerWriter"] }, 1.0, "");
        var b = new OverrideCandidate(
            new MemoryRecord { Seq = 2, Text = WarmText + " not", Entities = ["LedgerWriter"] }, 1.0, "");
        _ = LexicalContradictionDetector.Classify(a.Prepared, b.Prepared);
        _ = IsSameSlotUpdate(a, b);
    }

    private static int _warmupStarted;

    // Ordinary record-like text (words, digits, an identifier, a hash sign, a hyphenated word) with no secret in it.
    private const string WarmText =
        "CheckoutService in Module17 retries dead-letter queue batches after 503 responses via LedgerWriter endpoint #00017, see contract 12.";

    /// <summary>
    /// Once per process, builds the default secret redactor (its regexes) on a short worker, so the first recall that
    /// masks its hits does not pay for it (about 3 ms) on the calling thread. The result is never needed by the caller,
    /// and a custom redactor is left alone.
    /// </summary>
    private static void StartColdWarmup(MemoryOptions options)
    {
        if (!ReferenceEquals(options.Redactor, DefaultSecretRedactor.Instance) ||
            Interlocked.Exchange(ref _warmupStarted, 1) != 0)
        {
            return;
        }

        new Thread(static () =>
        {
            try
            {
                WarmRankingCode();
                _ = DefaultSecretRedactor.Instance.Mask(WarmText);
            }
            catch { } // broad: an exception on this thread ends the process; a warm-up is optional
        })
        { IsBackground = true }.Start();
    }

    private void LoadAndSync()
    {
        LastOpenWalFramesRead = 0;

        // The WAL length and mtime are read on a short worker while this thread reads the snapshot header: the first
        // FileSystemInfo timestamp in a process initializes the local time zone (about 2.5 ms), which nothing else
        // waits for.
        long walLen = 0, walMtime = 0;
        Exception? statError = null;
        var statWorker = new Thread(() =>
        {
            try
            {
                _wal.CurrentStat(out walLen, out walMtime);
            }
            catch (Exception e)
            {
                statError = e;
            }
        })
        { IsBackground = true };
        statWorker.Start();
        StartColdWarmup(_options);

        var okMeta = MemorySnapshotCodec.TryOpenMetadata(_wal.SnapshotPath, out var meta, out var snapHandle);
        statWorker.Join();
        if (statError is not null)
        {
            snapHandle?.Dispose();
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(statError).Throw();
        }

        if (okMeta)
        {
            // Chain-head verification: each WAL frame stores SHA256(prevHash || payload)[..16], chaining transitively
            // back to frame 0. An attacker who edits an earlier frame and recomputes every following hash alters
            // the final frame's hash (LastHash), while an un-rechained in-place edit changes the WAL
            // mtime (or fails full chain verification on scan). Reading ONLY the boundary frame at
            // LastFrameOffset lets Open() verify integrity with a single frame read on untouched stores
            // (and single-frame verification before tail scanning on appends) while falling back to a
            // full verified scan whenever any mismatch is detected.
            if (walLen == meta.WalLength && walMtime == meta.WalMtimeTicks)
            {
                var expectedEnd = walLen - meta.TailBytes;
                var expectedSeq = meta.BadCount == 0 ? meta.NextSeq - 1 : -1;
                if (_wal.VerifyFrameAt(
                        meta.LastFrameOffset, expectedEnd, expectedSeq, meta.PrevOfLastHash, meta.LastHash,
                        out var boundaryReads))
                {
                    LastOpenWalFramesRead = boundaryReads;
                    _trustLen = walLen;
                    _trustMtime = walMtime;
                    HydrateFromSnapshotMetadata(meta, snapHandle!);
                    return;
                }
            }

            // Growth since the snapshot: the tail is scanned and the prefix trusted ONLY when the WAL's length
            // and mtime equal the seal this engine (or another engine, under the WAL lock) wrote after its last append,
            // i.e. the growth was ours. A same-size in-place edit of an earlier frame changes the mtime, so it fails
            // this test and falls through to the full verified scan below. The threat model is at WalSeal in
            // MemoryWalStore.
            if (walLen > meta.WalLength && meta.TailBytes == 0 && meta.BadCount == 0 && meta.WalLength >= 12
                && _wal.TryReadSeal(out var seal) && seal.Length == walLen && seal.MtimeTicks == walMtime)
            {
                var expectedSeq = meta.NextSeq - 1;
                if (_wal.VerifyFrameAt(
                        meta.LastFrameOffset, meta.WalLength, expectedSeq, meta.PrevOfLastHash, meta.LastHash,
                        out var boundaryReads)
                    && _wal.ScanFromDetailed(meta.WalLength, meta.NextSeq, meta.LastHash) is var tailScan
                    && tailScan.LastFrameOffset == seal.LastFrameOffset
                    && tailScan.LastHash.AsSpan().SequenceEqual(seal.LastHash))
                {
                    var (tailRecs, tailProbs, endSeq, tailBytes, tailHash, _, tailLastOffset, tailPrevOfLast,
                        tailReads) = tailScan;
                    _trustLen = walLen;
                    _trustMtime = walMtime;
                    HydrateFromSnapshotMetadata(meta, snapHandle!);
                    LastOpenWalFramesRead = boundaryReads + tailReads;
                    _problems.AddRange(tailProbs);
                    _badCount += tailProbs.Count;
                    if (_firstBad < 0 && tailProbs.Count > 0)
                    {
                        _firstBad = tailProbs[0].Seq;
                    }

                    _tailBytes = tailBytes;
                    _lastHash = tailHash;
                    if (tailLastOffset >= 0)
                    {
                        _lastFrameOffset = tailLastOffset;
                        _prevOfLastHash = tailPrevOfLast;
                    }

                    _nextExpectedSeq = endSeq;

                    foreach (var r in tailRecs)
                    {
                        ApplyRecordToState(r, updateSearchIndex: false, extractEntities: true);
                    }

                    _unflushedTailCount += tailRecs.Count;
                    if (tailProbs.Count > 0)
                    {
                        _forceSearchRebuild = true;
                    }

                    if (tailRecs.Count >= 64 || tailProbs.Count > 0 || _tailBytes > 0)
                    {
                        SaveSnapshot();
                    }
                    else
                    {
                        _snapshotDirty = true;
                    }

                    return;
                }
            }

            snapHandle?.Dispose();
            _forceSearchRebuild = true;
        }

        var (records, problems, total, scanTailBytes, lastHash, lastFrameOffset, prevOfLastHash, fullReads) =
            _wal.ScanDetailed();
        LastOpenWalFramesRead = fullReads;
        _problems.AddRange(problems);
        _badCount = problems.Count;
        _firstBad = problems.Count > 0 ? problems[0].Seq : -1;
        _tailBytes = scanTailBytes;
        _lastHash = lastHash;
        _lastFrameOffset = lastFrameOffset;
        _prevOfLastHash = prevOfLastHash;
        _nextExpectedSeq = total;
        _lazyFromSnap = false;

        foreach (var r in records)
        {
            ApplyRecordToState(r, updateSearchIndex: false, extractEntities: true);
        }

        // The state now comes from a fully verified scan of the WAL as it was when this open began, so that WAL
        // state is sealed. If the file changed meanwhile the stat no longer matches and the next open scans again.
        if (walLen > 0)
        {
            _trustLen = walLen;
            _trustMtime = walMtime;
        }

        SaveSnapshot();
        if (walLen > 0)
        {
            _wal.WriteSeal(walLen, walMtime, _lastFrameOffset, _lastHash);
        }
    }

    // Seal bookkeeping for this engine's own WAL writes. The engine only seals when the WAL is exactly the
    // verified state it last knew: checked under the WAL lock just before it writes, so a file edited behind its back
    // is never sealed over.
    private long _trustLen = -1;
    private long _trustMtime;

    private bool BeginOwnWrite()
    {
        if (_trustLen < 0)
        {
            return false;
        }

        _wal.CurrentStat(out var len, out var mtime);
        return len == _trustLen && mtime == _trustMtime;
    }

    /// <summary>
    /// Whether a write must first look for torn trailing bytes (<see cref="MemoryWalStore.RepairTail"/> reads the
    /// whole WAL). Not when the WAL is exactly the state this engine verified or wrote itself
    /// (<paramref name="sealOk"/>: same length and last-write time as after its last verified scan or own append,
    /// checked under the WAL lock) and that state had no torn tail: every frame of it was verified or written whole,
    /// so the scan would find nothing to repair.
    /// </summary>
    private bool TailMayBeTorn(bool sealOk) => !sealOk || _tailBytes != 0;

    private void SealOwnWrite(bool trusted)
    {
        if (!trusted)
        {
            _trustLen = -1;
            return;
        }

        _wal.CurrentStat(out var len, out var mtime);
        _wal.WriteSeal(len, mtime, _lastFrameOffset, _lastHash);
        _trustLen = len;
        _trustMtime = mtime;
    }

    private void HydrateFromSnapshotMetadata(SnapshotMetadata meta, SafeFileHandle handle)
    {
        _snapMeta = meta;
        _snapRecIndex = null;
        _snapHandle = handle;
        _lazyFromSnap = true;
        _hasValidSnapFile = true;

        _problems.AddRange(meta.Problems);
        _badCount = meta.BadCount;
        _firstBad = meta.FirstBad;
        _tailBytes = meta.TailBytes;
        _lastHash = meta.LastHash;
        _lastFrameOffset = meta.LastFrameOffset;
        _prevOfLastHash = meta.PrevOfLastHash;
        _nextExpectedSeq = meta.NextSeq;
        _totalRecordCount = meta.RecordCount;
        _totalLiveCount = meta.LiveCount;

        foreach (var e in meta.KnownEntities)
        {
            _knownEntityNames.Add(e);
        }

        foreach (var (seq, by) in meta.Replaced)
        {
            _replaced[seq] = by;
        }

        foreach (var tSeq in meta.TrapSeqs)
        {
            _liveTrapSeqs.Add(tSeq);
        }

        foreach (var (scope, info) in meta.ScopeDirectory)
        {
            if (info.LiveCount > 0)
            {
                _liveCountByScope[scope] = info.LiveCount;
            }
        }
    }

    private void CloseSnapHandle()
    {
        if (_snapHandle is { } h)
        {
            _snapHandle = null;
            if (!h.IsClosed)
            {
                h.Dispose();
            }
        }
    }

    private MemoryRecord? GetRecordBySeq(int seq)
    {
        lock (_hydrateLock)
        {
            if (_bySeq.TryGetValue(seq, out var cached))
            {
                return cached;
            }

            if (!_lazyFromSnap || _snapMeta is null || _snapHandle is null || _snapHandle.IsInvalid)
            {
                return null;
            }

            var recIndex = MemorySnapshotCodec.EnsureRecordIndexLoaded(_snapHandle, _snapMeta, ref _snapRecIndex);
            if (!recIndex.TryLookupSlot(seq, out var relOff, out var blobLen))
            {
                return null;
            }

            var rec = MemorySnapshotCodec.ReadRecordAt(_snapHandle, _snapMeta.DataOffset, relOff, blobLen);
            SnapshotRecordsHydratedCount++;
            _bySeq[seq] = rec;
            return rec;
        }
    }

    private MemoryRecord? GetLiveRecord(int seq)
    {
        if (_replaced.ContainsKey(seq))
        {
            return null;
        }

        lock (_hydrateLock)
        {
            if (_liveBySeq.TryGetValue(seq, out var live))
            {
                return live;
            }

            var rec = GetRecordBySeq(seq);
            if (rec is null || rec.Kind == MemoryKinds.Retract || _replaced.ContainsKey(seq))
            {
                return null;
            }

            _liveBySeq[seq] = rec;
            DropScanTable();
            CountBounded(rec, 1);
            _dedupIndex[(rec.Scope.ToLowerInvariant(), NormText(rec.Text))] = rec.Seq;
            if (rec.Kind == MemoryKinds.Trap && _liveTrapsListed.Add(rec.Seq))
            {
                _liveTraps.Add(rec);
            }

            return rec;
        }
    }

    private void EnsureScopeHydrated(string scope)
    {
        if (!_lazyFromSnap)
        {
            return;
        }

        lock (_hydrateLock)
        {
            if (!_lazyFromSnap || _snapMeta is null || _snapHandle is null || _snapHandle.IsInvalid)
            {
                return;
            }

            var needGlobal = !_hydratedScopes.Contains("");
            var needScope = scope.Length > 0 && !_hydratedScopes.Contains(scope);
            if (!needGlobal && !needScope)
            {
                return;
            }

            var loaded = new List<MemoryRecord>();
            if (needGlobal && _snapMeta.ScopeDirectory.TryGetValue("", out var gChunk))
            {
                MemorySnapshotCodec.ReadScopeChunk(
                    _snapHandle, _snapMeta, gChunk, _bySeq, _snapPreEntities, _replaced, loaded, out var gh);
                SnapshotRecordsHydratedCount += gh;
            }

            if (needScope && _snapMeta.ScopeDirectory.TryGetValue(scope, out var sChunk))
            {
                MemorySnapshotCodec.ReadScopeChunk(
                    _snapHandle, _snapMeta, sChunk, _bySeq, _snapPreEntities, _replaced, loaded, out var sh);
                SnapshotRecordsHydratedCount += sh;
            }

            foreach (var rec in loaded)
            {
                if (rec.Kind != MemoryKinds.Retract && !_replaced.ContainsKey(rec.Seq))
                {
                    if (!_liveByScope.TryGetValue(rec.Scope, out var scopeSet))
                    {
                        _liveByScope[rec.Scope] = scopeSet = [];
                    }

                    scopeSet.Add(rec.Seq);
                    if (_liveBySeq.TryAdd(rec.Seq, rec))
                    {
                        DropScanTable();
                        CountBounded(rec, 1);
                        (_dedupPending ??= []).Add(rec);
                        if (rec.Kind == MemoryKinds.Trap && _liveTrapsListed.Add(rec.Seq))
                        {
                            _liveTraps.Add(rec);
                        }
                    }
                }
            }

            _hydratedScopes.Add("");
            if (scope.Length > 0)
            {
                _hydratedScopes.Add(scope);
            }
        }
    }

    private void EnsureAllRecordsLoaded()
    {
        if (!_lazyFromSnap)
        {
            return;
        }

        lock (_hydrateLock)
        {
            if (!_lazyFromSnap)
            {
                return;
            }

            if (_snapMeta is { } meta && _snapHandle is { } handle && !handle.IsInvalid)
            {
                var allSnap = MemorySnapshotCodec.ReadAllRecords(
                    handle, meta, ref _snapRecIndex, _bySeq, out var newlyHydrated);
                SnapshotRecordsHydratedCount += newlyHydrated;
                foreach (var rec in allSnap)
                {
                    _bySeq.TryAdd(rec.Seq, rec);
                    if (rec.Kind != MemoryKinds.Retract && !_replaced.ContainsKey(rec.Seq))
                    {
                        if (!_liveByScope.TryGetValue(rec.Scope, out var scopeSet))
                        {
                            _liveByScope[rec.Scope] = scopeSet = [];
                        }

                        scopeSet.Add(rec.Seq);
                        if (_liveBySeq.TryAdd(rec.Seq, rec))
                        {
                            DropScanTable();
                            CountBounded(rec, 1);
                            // Queued like a scoped hydration: a read never needs the duplicate index, and the first
                            // write that does adds the queue in this order, so its content is the same.
                            (_dedupPending ??= []).Add(rec);
                            if (rec.Kind == MemoryKinds.Trap && _liveTrapsListed.Add(rec.Seq))
                            {
                                _liveTraps.Add(rec);
                            }
                        }
                    }
                }
            }

            _allRecords.Clear();
            foreach (var kv in _bySeq.OrderBy(static p => p.Key))
            {
                _allRecords.Add(kv.Value);
            }

            _tailAppendedRecords.Clear();
            _lazyFromSnap = false;
            CloseSnapHandle();
        }
    }

    private bool HasLiveInScope(string scope) =>
        _liveCountByScope.TryGetValue(scope, out var cnt) && cnt > 0;

    private IEnumerable<MemoryRecord> EnumerateLiveInScopeAndGlobal(string scope)
    {
        if (_liveByScope.TryGetValue(scope, out var sSet))
        {
            foreach (var seq in sSet)
            {
                if (_liveBySeq.TryGetValue(seq, out var r)) yield return r;
            }
        }

        if (scope.Length > 0 && _liveByScope.TryGetValue("", out var gSet))
        {
            foreach (var seq in gSet)
            {
                if (_liveBySeq.TryGetValue(seq, out var r)) yield return r;
            }
        }
    }

    private void SaveSnapshot()
    {
        EnsureAllRecordsLoaded();
        CloseSnapHandle();

        if (Volatile.Read(ref _graphBuilt))
        {
            _knownEntityNames.Clear();
            foreach (var e in _graph.KnownEntityNames)
            {
                _knownEntityNames.Add(e);
            }
        }

        var snap = new SnapshotState
        {
            // The snapshot is stamped with the WAL state this engine VERIFIED or wrote itself, never with a
            // fresh stat: a WAL edited behind this engine's back must not be blessed by a snapshot written from
            // the older in-memory state. With no trusted stat the mtime is -1, which never matches, so the next open
            // scans the WAL in full.
            WalLength = _trustLen >= 0 ? _trustLen : _wal.CurrentLength,
            WalMtimeTicks = _trustLen >= 0 ? _trustMtime : -1,
            LastFrameOffset = _lastFrameOffset,
            PrevOfLastHash = _prevOfLastHash.Length == 16 ? _prevOfLastHash : new byte[16],
            LastHash = _lastHash.Length == 16 ? _lastHash : new byte[16],
            NextSeq = _nextExpectedSeq,
            BadCount = _badCount,
            FirstBad = _firstBad,
            TailBytes = _tailBytes,
            Problems = _problems.ToList(),
            KnownEntities = _knownEntityNames.ToArray(),
            Replaced = new Dictionary<int, (int By, string ByKind)>(_replaced),
            TrapSeqs = _liveTrapSeqs.Order().ToArray(),
            Records = _allRecords.ToList(),
        };
        MemorySnapshotCodec.WriteAtomic(_wal.SnapshotPath, snap);
        _hasValidSnapFile = true;
        _unflushedTailCount = 0;
        _snapshotDirty = false;
    }

    private void SaveGraphCache()
    {
        if (_badCount != 0)
        {
            return;
        }

        var state = new GraphSnapshotState
        {
            WalLength = _wal.CurrentLength,
            WalMtimeTicks = _wal.CurrentMtimeTicks,
            LastHash = _lastHash.Length == 16 ? _lastHash : new byte[16],
            NextSeq = _nextExpectedSeq,
            Records = _graph.ExportCompact(),
        };
        MemoryGraphCodec.WriteAtomic(_wal.GraphPath, state);
        _graphDirty = false;
    }
}

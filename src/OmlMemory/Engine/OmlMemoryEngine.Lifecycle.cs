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
using OmlMemory.Graph;
using OmlMemory.Models;
using OmlMemory.Security;
using OmlMemory.Storage;
using OmlSearch.Index;
using OmlSearch.Semantic;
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
        "CheckoutService in Module17 retries dead-letter queue batches after 503 responses via LedgerWriter endpoint " +
            "#00017, see contract 12.";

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

    /// <summary>
    /// Runs <paramref name="query"/> on the search store. The search folder is derived data: a damaged segment found
    /// while it is read (OmlSearch reports it as <see cref="InvalidDataException"/>) drops the folder, rebuilds it from
    /// the records and runs <paramref name="query"/> once more, as a folder found damaged on open already is.
    /// </summary>
    private T OnSearch<T>(IncrementalSearchStore search, Func<IncrementalSearchStore, T> query)
    {
        try
        {
            return query(search);
        }
        catch (InvalidDataException)
        {
            DropSearchStore(search);
        }
        catch (ObjectDisposedException) when (!ReferenceEquals(Volatile.Read(ref _search), search))
        {
            // Another reader found the store damaged and dropped it while this one used it.
        }

        return query(EnsureSearchSynced());
    }

    /// <summary>Forgets a damaged search store (unless another reader already replaced it); the next use rebuilds the
    /// folder.</summary>
    private void DropSearchStore(IncrementalSearchStore broken)
    {
        lock (_searchInitLock)
        {
            if (!ReferenceEquals(_search, broken)) return;
            Volatile.Write(ref _search, null);
            _forceSearchRebuild = true;
            try { broken.Dispose(); } catch (Exception ex) when (ex is IOException or InvalidDataException) { }
        }
    }
}

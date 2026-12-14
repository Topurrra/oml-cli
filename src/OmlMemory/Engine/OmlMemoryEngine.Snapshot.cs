using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using OmlMemory.Contradiction;
using OmlMemory.Extraction;
using OmlMemory.Graph;
using OmlMemory.Models;
using OmlMemory.Storage;
using OmlSearch.Models;
using OmlSearch.Semantic;
using OmlSearch.Text;
namespace OmlMemory.Engine;

public sealed partial class OmlMemoryEngine
{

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

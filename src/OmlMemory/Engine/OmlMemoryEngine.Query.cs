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
using OmlMemory.Compression;
using OmlMemory.Extraction;
using OmlMemory.Graph;
using OmlMemory.Models;
using OmlMemory.Storage;
using OmlSearch.Index;
using OmlSearch.Models;
using OmlSearch.Semantic;
using OmlSearch.Text;
namespace OmlMemory.Engine;

public sealed partial class OmlMemoryEngine
{
    public IReadOnlyList<(MemoryRecord Record, string Status)> List(
        string? scope = null, string? kind = null, bool includeAll = false, int top = 200)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _rwLock.EnterReadLock();
        try
        {
            var now = DateTime.UtcNow;
            if (!includeAll && scope is not null)
            {
                EnsureScopeHydrated(scope);
                return EnumerateLiveInScopeAndGlobal(scope)
                    .Where(r =>
                        IsLiveAt(r, now) &&
                        (kind is null || string.Equals(r.Kind, kind, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(static r => r.Seq)
                    .Take(top)
                    .Select(r => (MaskRecord(r, _options.Redactor), "live"))
                    .ToList();
            }

            EnsureAllRecordsLoaded();
            if (includeAll)
            {
                return _allRecords
                    .Where(r =>
                        (scope is null || r.Scope.Length == 0 ||
                         string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)) &&
                        (kind is null || string.Equals(r.Kind, kind, StringComparison.OrdinalIgnoreCase)))
                    .Take(top)
                    .Select(r => (MaskRecord(r, _options.Redactor), StatusOf(r, now)))
                    .ToList();
            }

            return _liveBySeq.Values
                .Where(r =>
                    IsLiveAt(r, now) &&
                    (kind is null || string.Equals(r.Kind, kind, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(static r => r.Seq)
                .Take(top)
                .Select(r => (MaskRecord(r, _options.Redactor), "live"))
                .ToList();
        }
        finally
        {
            _rwLock.ExitReadLock();
        }
    }

    public (MemoryRecord Record, string Status)? Show(int seq)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _rwLock.EnterReadLock();
        try
        {
            var rec = GetRecordBySeq(seq);
            if (rec is null)
            {
                return null;
            }

            return (MaskRecord(rec, _options.Redactor), StatusOf(rec, DateTime.UtcNow));
        }
        finally
        {
            _rwLock.ExitReadLock();
        }
    }

    public IReadOnlyList<(MemoryRecord Record, string Status)> History(int seq)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _rwLock.EnterReadLock();
        try
        {
            EnsureAllRecordsLoaded();
            if (!_bySeq.ContainsKey(seq))
            {
                throw new MemoryException($"Record {seq} not found or failed integrity verification.", 1);
            }

            var root = seq;
            while (_bySeq.TryGetValue(root, out var cur) && cur.Supersedes >= 0 && _bySeq.ContainsKey(cur.Supersedes))
            {
                root = cur.Supersedes;
            }

            var children = _allRecords
                .Where(static r => r.Supersedes >= 0)
                .GroupBy(static r => r.Supersedes)
                .ToDictionary(static g => g.Key, static g => g.OrderBy(static r => r.Seq).ToList());

            var chain = new List<(MemoryRecord, string)>();
            var queue = new Queue<int>();
            queue.Enqueue(root);
            var now = DateTime.UtcNow;

            while (queue.Count > 0)
            {
                var id = queue.Dequeue();
                if (!_bySeq.TryGetValue(id, out var r)) continue;
                chain.Add((MaskRecord(r, _options.Redactor), StatusOf(r, now)));
                if (children.TryGetValue(id, out var next))
                {
                    foreach (var n in next) queue.Enqueue(n.Seq);
                }
            }

            return chain;
        }
        finally
        {
            _rwLock.ExitReadLock();
        }
    }

    public MemoryDoctorResult Doctor()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _rwLock.EnterReadLock();
        try
        {
            EnsureAllRecordsLoaded();
            var (_, problems, total, tailBytes, _) = _wal.Scan();
            var now = DateTime.UtcNow;
            var liveNowCount = _liveBySeq.Values.Count(r => IsLiveAt(r, now));
            var torn = _wal.TornFiles();

            return new MemoryDoctorResult(
                TotalRecords: total,
                LiveRecords: liveNowCount,
                RetractedOrSuperseded: _replaced.Count,
                BadRecords: problems.Count,
                FirstBadRecord: problems.Count > 0 ? problems[0].Seq : -1,
                TailBytes: tailBytes,
                TornFiles: torn,
                Problems: problems);
        }
        finally
        {
            _rwLock.ExitReadLock();
        }
    }

    public IReadOnlyList<TrapMatch> FindTraps(string command, string? scope = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(command)) return [];

        _rwLock.EnterReadLock();
        try
        {
            var now = DateTime.UtcNow;
            List<MemoryRecord> traps;
            if (_lazyFromSnap)
            {
                if (scope is not null)
                {
                    EnsureScopeHydrated(scope);
                    traps = EnumerateLiveInScopeAndGlobal(scope)
                        .Where(r => r.Kind == MemoryKinds.Trap && IsLiveAt(r, now))
                        .ToList();
                }
                else
                {
                    traps = new List<MemoryRecord>(_liveTrapSeqs.Count);
                    foreach (var tSeq in _liveTrapSeqs)
                    {
                        if (GetLiveRecord(tSeq) is { } tr && IsLiveAt(tr, now))
                        {
                            traps.Add(tr);
                        }
                    }
                }
            }
            else
            {
                traps = _liveTraps
                    .Where(r => IsLiveAt(r, now) &&
                                (scope is null || r.Scope.Length == 0 ||
                                 string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }

            if (traps.Count == 0) return [];

            var names = new HashSet<string>(StringComparer.Ordinal);
            var cmdMode = Mode;
            foreach (var w in TextAnalyzer.Words(command, cmdMode))
            {
                names.Add(TextAnalyzer.Norm(w, cmdMode));
                foreach (var part in w.Split('.')) names.Add(TextAnalyzer.Norm(part, cmdMode));
            }

            var cmdWords = TrapTerms(command);
            var found = new List<TrapMatch>();

            foreach (var t in traps)
            {
                var ignore = TrapTerms(t.Scope);
                if (!string.IsNullOrEmpty(scope)) ignore.UnionWith(TrapTerms(scope));

                var matchedEntities = t.Entities
                    .Select(static e => e[(e.LastIndexOfAny(['/', '.']) + 1)..])
                    .Where(e => e.Length > 0 && names.Contains(TextAnalyzer.Norm(e, cmdMode)))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var shared = TrapTerms(t.Text)
                    .Where(term => term.Length >= 3 && !term.All(char.IsDigit) && !ignore.Contains(term) &&
                                   cmdWords.Contains(term))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();

                if (matchedEntities.Length == 0 && shared.Length < 2) continue;
                found.Add(new TrapMatch(
                    MaskRecord(t, _options.Redactor), matchedEntities.Concat(shared).ToArray(),
                    matchedEntities.Length * 10 + shared.Length));
            }

            return found
                .OrderByDescending(static m => m.Score)
                .ThenByDescending(static m => m.Trap.Seq)
                .ToList();
        }
        finally
        {
            _rwLock.ExitReadLock();
        }
    }

    public PackedMemoryContext RecallPacked(
        string query,
        PackOptions? packOptions = null,
        string? scope = null,
        string? kind = null,
        int top = 10,
        DateTime? asOfUtc = null)
    {
        var recall = Recall(query, scope, kind, Math.Clamp(top, 1, 20), asOfUtc);
        return MemoryContextCompressor.Pack(recall, packOptions);
    }

    public IReadOnlyList<GraphNeighbor> GraphNeighbors(string entity, int maxDepth = 2, DateTime? asOfUtc = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var at = asOfUtc ?? DateTime.UtcNow;
        _rwLock.EnterReadLock();
        try
        {
            EnsureGraphBuilt();
            return _graph.GetNeighbors(
                entity, seq => GetLiveRecord(seq) is { } rec && IsLiveAt(rec, at), maxDepth,
                aliases: _options.EntityAliases);
        }
        finally
        {
            _rwLock.ExitReadLock();
        }
    }
}

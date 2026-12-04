using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OmlMemory.Compression;
using OmlMemory.Contradiction;
using OmlMemory.Graph;
using OmlMemory.Models;
using OmlMemory.Security;
using OmlMemory.Storage;
using OmlSearch.Index;
using OmlSearch.Models;
using OmlSearch.Text;

namespace OmlMemory.Engine;

/// <summary>
/// Phase 1 persistent cognitive memory engine backed by a variable-length hash-chained WAL
/// (<see cref="MemoryWalStore"/>) and <see cref="IncrementalSearchStore"/> (<c>OML2</c> mmap + optional Model2Vec hybrid RRF).
/// </summary>
public sealed partial class OmlMemoryEngine : IMemoryEngine
{
    public const string PromptInjectionNotice = BaselineMemoryEngine.PromptInjectionNotice;

    private const double SimilarShare = 0.6;
    private const int TrapsShown = 3;

    private readonly MemoryWalStore _wal;
    private readonly string _searchDir;
    private readonly string _syncMetaPath;
    private readonly MemoryOptions _options;
    private readonly ReaderWriterLockSlim _rwLock = new(LockRecursionPolicy.NoRecursion);

    private IncrementalSearchStore? _search;
    private readonly object _searchInitLock = new();
    private readonly object _graphLock = new();

    private readonly List<MemoryRecord> _allRecords = [];
    private readonly Dictionary<int, MemoryRecord> _bySeq = [];
    private readonly Dictionary<int, (int By, string ByKind)> _replaced = [];
    private readonly Dictionary<int, MemoryRecord> _liveBySeq = [];
    private readonly Dictionary<string, HashSet<int>> _liveByScope = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string ScopeLower, string NormText), int> _dedupIndex = [];
    private readonly List<MemoryRecord> _liveTraps = [];
    private readonly List<(int Seq, string Reason)> _problems = [];
    private readonly MemoryGraphIndex _graph = new();

    private byte[] _lastHash = new byte[16];
    private long _tailBytes;
    private int _badCount;
    private int _firstBad = -1;
    private int _nextExpectedSeq;
    private int _lastSyncedSeq = -1;
    private bool _graphBuilt;
    private bool _snapshotDirty;
    private bool _disposed;

    [GeneratedRegex(@"^[\p{L}\p{N}_.\-]+$")]
    private static partial Regex NameFormRegex();

    [GeneratedRegex(@"^[\p{L}\p{N}_.\-]+( [\p{L}\p{N}_.\-]+)*$")]
    private static partial Regex ScopeFormRegex();

    private static readonly HashSet<string> TrapIntentWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "trap", "traps", "gotcha", "gotchas", "pitfall", "pitfalls", "warning", "warnings", "warn",
        "bug", "bugs", "fail", "fails", "failure", "error", "errors", "crash", "deadlock",
        "issue", "issues", "problem", "problems", "avoid", "never", "risk", "danger", "careful", "caveat", "limit"
    };

    private OmlMemoryEngine(MemoryWalStore wal, MemoryOptions options, int importedFromLegacy)
    {
        _wal = wal;
        _options = options;
        ImportedFromLegacyCount = importedFromLegacy;
        _searchDir = Path.Combine(wal.MemoryDir, "search");
        _syncMetaPath = Path.Combine(_searchDir, "sync.meta");

        LoadAndSync();
    }

    public string StoreWalPath => _wal.WalPath;
    public string SearchStoreDir => _searchDir;
    public int ImportedFromLegacyCount { get; }

    public int RecordCount
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _rwLock.EnterReadLock();
            try
            {
                return _allRecords.Count;
            }
            finally
            {
                _rwLock.ExitReadLock();
            }
        }
    }

    public int LiveCount
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _rwLock.EnterReadLock();
            try
            {
                return _liveBySeq.Count;
            }
            finally
            {
                _rwLock.ExitReadLock();
            }
        }
    }

    public static OmlMemoryEngine Init(string directory, MemoryOptions? options = null)
    {
        var full = Path.GetFullPath(directory);
        if (!Directory.Exists(full))
        {
            throw new MemoryException($"Folder not found: {full}", 2);
        }

        var wal = MemoryWalStore.OpenOrCreate(full, out var imported);
        return new OmlMemoryEngine(wal, options ?? new MemoryOptions(), imported);
    }

    public static OmlMemoryEngine Open(string directory, MemoryOptions? options = null)
    {
        var full = Path.GetFullPath(directory);
        if (MemoryWalStore.Open(full) is null && LegacyMemoryStore.Open(full) is null)
        {
            throw new MemoryException($"No memory store in {full}.", 1, "Run 'init' first.");
        }

        var wal = MemoryWalStore.OpenOrCreate(full, out var imported);
        return new OmlMemoryEngine(wal, options ?? new MemoryOptions(), imported);
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _rwLock.EnterWriteLock();
        try
        {
            if (_search is null && (_allRecords.Count > 0 || Directory.Exists(_searchDir)))
            {
                _ = EnsureSearchSynced();
            }

            if (_search is { } s)
            {
                s.Flush();
                SaveSyncMeta();
            }

            if (_snapshotDirty)
            {
                SaveSnapshot();
            }
        }
        finally
        {
            _rwLock.ExitWriteLock();
        }
    }

    public void Compact()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _rwLock.EnterWriteLock();
        try
        {
            var s = EnsureSearchSynced();
            s.Compact();
            SaveSyncMeta();
            SaveSnapshot();
        }
        finally
        {
            _rwLock.ExitWriteLock();
        }
    }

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
        MemoryScopeTier scopeTier = MemoryScopeTier.Project)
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

        var cleanEntities = (entities ?? []).Where(static e => !string.IsNullOrWhiteSpace(e)).Select(static e => e.Trim()).Distinct(StringComparer.Ordinal).ToArray();
        var cleanTags = (tags ?? []).Where(static t => !string.IsNullOrWhiteSpace(t)).Select(static t => t.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray();
        var cleanSource = LegacyLogFormat.Sanitize(string.IsNullOrWhiteSpace(source) ? "agent" : source).Replace(' ', '-').Replace(',', '-');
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
                var repaired = _wal.RepairTail();
                if (repaired is not null)
                {
                    _tailBytes = 0;
                    _snapshotDirty = true;
                }

                var now = DateTime.UtcNow;
                MemoryRecord? target = null;

                if (supersedes >= 0)
                {
                    if (!_bySeq.TryGetValue(supersedes, out target))
                    {
                        throw new MemoryException($"No record {supersedes} to supersede.", 1);
                    }

                    if (target.Kind == MemoryKinds.Retract)
                    {
                        throw new MemoryException($"Record {supersedes} is a retraction. Nothing to supersede.", 1);
                    }

                    if (_replaced.TryGetValue(supersedes, out var by))
                    {
                        throw new MemoryException($"Record {supersedes} is already {(by.ByKind == MemoryKinds.Retract ? "retracted" : "superseded")} by record {by.By}.", 1);
                    }
                }

                var resolvedKind = cleanKind ?? target?.Kind ?? MemoryKinds.Fact;
                var resolvedScope = cleanScope ?? "";

                if (target is null && _dedupIndex.TryGetValue((resolvedScope.ToLowerInvariant(), NormText(cleanText)), out var existingSeq) &&
                    _liveBySeq.TryGetValue(existingSeq, out var same) &&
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

                var seq = _allRecords.Count > 0 ? Math.Max(_allRecords.Count, _allRecords[^1].Seq + 1) : 0;
                var record = new MemoryRecord
                {
                    Seq = seq,
                    TimestampUtc = LegacyLogFormat.NowIso(),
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

                _lastHash = _wal.Append(record, _lastHash);
                _nextExpectedSeq = record.Seq + 1;
                _snapshotDirty = true;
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

        var cleanSource = LegacyLogFormat.Sanitize(string.IsNullOrWhiteSpace(source) ? "agent" : source).Replace(' ', '-').Replace(',', '-');

        return _wal.WithLock(() =>
        {
            _rwLock.EnterWriteLock();
            try
            {
                _wal.RepairTail();

                if (!_bySeq.TryGetValue(seq, out var target))
                {
                    throw new MemoryException($"Record {seq} not found.", 1);
                }

                if (target.Kind == MemoryKinds.Retract)
                {
                    throw new MemoryException($"Record {seq} is itself a retraction.", 1);
                }

                if (_replaced.TryGetValue(seq, out var by))
                {
                    throw new MemoryException($"Record {seq} is already {(by.ByKind == MemoryKinds.Retract ? "retracted" : "superseded")} by record {by.By}.", 1);
                }

                var nextSeq = _allRecords.Count > 0 ? Math.Max(_allRecords.Count, _allRecords[^1].Seq + 1) : 0;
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

                _lastHash = _wal.Append(rec, _lastHash);
                _nextExpectedSeq = rec.Seq + 1;
                _snapshotDirty = true;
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
            if (_liveBySeq.Count == 0)
            {
                sw.Stop();
                return new MemoryRecallResult(query, [], [], Weak: true, TotalSearched: 0, Math.Round(sw.Elapsed.TotalMilliseconds, 3), PromptInjectionNotice);
            }

            if (scope is not null)
            {
                var hasScoped = _liveByScope.TryGetValue(scope, out var sSet) && sSet.Count > 0;
                var hasGlobal = _liveByScope.TryGetValue("", out var gSet) && gSet.Count > 0;
                if (!hasScoped && !hasGlobal)
                {
                    sw.Stop();
                    var emptyWarn = _badCount == 0
                        ? null
                        : $"{_badCount} record(s) failed the hash check and are not shown (the first is #{_firstBad}).";
                    return new MemoryRecallResult(query, [], [], Weak: true, TotalSearched: 0, Math.Round(sw.Elapsed.TotalMilliseconds, 3), PromptInjectionNotice, emptyWarn);
                }
            }

            bool Filter(SearchDocument doc)
            {
                if (!int.TryParse(doc.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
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

                if (scope is not null && rec.Scope.Length > 0 && !string.Equals(rec.Scope, scope, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (kind is not null && !string.Equals(rec.Kind, kind, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                return true;
            }

            var candidateTop = Math.Min(Math.Max(top * 6, 30), 120);
            var search = EnsureSearchSynced();
            var sr = search.Search(query, candidateTop, Filter);
            var maxSeq = Math.Max(1, _allRecords.Count - 1);

            var scored = new List<(MemoryRecord Record, double Score, string Snippet)>(sr.Hits.Count);
            foreach (var hit in sr.Hits)
            {
                if (!int.TryParse(hit.Document.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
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
                scored.Add((rec, adjusted, hit.Snippet));
            }

            var graphActivated = false;
            if (_options.EnableGraphRecall)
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
                        seq => _liveBySeq.TryGetValue(seq, out var rec) && IsLiveAt(rec, at) && MatchesScopeKind(rec, scope, kind) ? rec : null,
                        trapIntent);

                    if (graphScores.Count > 0)
                    {
                        var anchor = scored.Count > 0 ? scored.Max(static s => s.Score) : 1.0;
                        var maxGraph = Math.Max(1e-9, graphScores.Values.Max());
                        var bySeqIdx = new Dictionary<int, int>(scored.Count);
                        for (var si = 0; si < scored.Count; si++)
                        {
                            bySeqIdx[scored[si].Record.Seq] = si;
                        }

                        foreach (var (gSeq, gRaw) in graphScores)
                        {
                            if (!_liveBySeq.TryGetValue(gSeq, out var gRec) || !IsLiveAt(gRec, at) || !MatchesScopeKind(gRec, scope, kind))
                            {
                                continue;
                            }

                            var normG = (gRaw / maxGraph) * anchor;
                            var recency = 1.0 + 0.02 * ((double)gRec.Seq / maxSeq);
                            var conf = 0.96 + 0.04 * (Math.Clamp(gRec.Confidence, 0, 100) / 100.0);
                            var injectMult = trapIntent && gRec.Kind == MemoryKinds.Trap ? 1.45 : 0.85;
                            var graphCandidateScore = normG * injectMult * recency * conf;

                            if (bySeqIdx.TryGetValue(gSeq, out var existingIdx))
                            {
                                var cur = scored[existingIdx];
                                var boosted = cur.Score + 0.15 * normG;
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

            // Apply contradiction override deduplication & knowledge-update slot resolution (newer wins same-entity slot updates)
            var kept = new List<(MemoryRecord Record, double Score, string Snippet, List<int> Overrides)>(scored.Count);
            foreach (var item in scored.OrderByDescending(static s => s.Record.Seq))
            {
                var newer = kept.FirstOrDefault(k =>
                    SameScope(k.Record, item.Record) &&
                    _options.ContradictionDetector.WindowsOverlap(k.Record.ValidFrom, k.Record.ValidUntil, item.Record.ValidFrom, item.Record.ValidUntil) &&
                    _options.ContradictionDetector.Classify(k.Record.Text, item.Record.Text) == ContradictionRelation.Contradiction);

                if (newer.Record is not null)
                {
                    newer.Overrides.Add(item.Record.Seq);
                    continue;
                }

                var itemScore = item.Score;
                for (var ki = 0; ki < kept.Count; ki++)
                {
                    var k = kept[ki];
                    if (SameScope(k.Record, item.Record) &&
                        _options.ContradictionDetector.WindowsOverlap(k.Record.ValidFrom, k.Record.ValidUntil, item.Record.ValidFrom, item.Record.ValidUntil) &&
                        IsSameSlotUpdate(k.Record, item.Record))
                    {
                        if (k.Score <= itemScore * 1.08)
                        {
                            kept[ki] = (k.Record, itemScore * 1.08, k.Snippet, k.Overrides);
                        }

                        itemScore *= 0.88;
                    }
                }

                kept.Add((item.Record, itemScore, item.Snippet, []));
            }

            var finalHits = kept
                .OrderByDescending(static k => k.Score)
                .ThenByDescending(static k => k.Record.Seq)
                .Take(top)
                .Select(k => new MemoryHit(MaskRecord(k.Record, _options.Redactor), k.Score, k.Overrides.ToArray(), _options.Redactor.Mask(k.Snippet)))
                .ToList();

            var weak = !graphActivated && ComputeWeak(query, finalHits, sr);

            var traps = new List<MemoryRecord>();
            if (kind is null or MemoryKinds.Trap)
            {
                var shownIds = finalHits.Select(static h => h.Record.Seq)
                    .Concat(finalHits.SelectMany(static h => h.Overrides))
                    .ToHashSet();

                foreach (var t in _liveTraps.OrderByDescending(static r => r.Seq))
                {
                    if (traps.Count >= TrapsShown) break;
                    if (shownIds.Contains(t.Seq)) continue;
                    if (!IsLiveAt(t, at)) continue;
                    if (scope is not null && t.Scope.Length > 0 && !string.Equals(t.Scope, scope, StringComparison.OrdinalIgnoreCase)) continue;
                    traps.Add(MaskRecord(t, _options.Redactor));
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

    public IReadOnlyList<(MemoryRecord Record, string Status)> List(string? scope = null, string? kind = null, bool includeAll = false, int top = 200)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _rwLock.EnterReadLock();
        try
        {
            var now = DateTime.UtcNow;
            if (includeAll)
            {
                return _allRecords
                    .Where(r =>
                        (scope is null || r.Scope.Length == 0 || string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)) &&
                        (kind is null || string.Equals(r.Kind, kind, StringComparison.OrdinalIgnoreCase)))
                    .Take(top)
                    .Select(r => (MaskRecord(r, _options.Redactor), StatusOf(r, now)))
                    .ToList();
            }

            return _liveBySeq.Values
                .Where(r =>
                    IsLiveAt(r, now) &&
                    (scope is null || r.Scope.Length == 0 || string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)) &&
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
            if (!_bySeq.TryGetValue(seq, out var rec))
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
            var traps = _liveTraps
                .Where(r => IsLiveAt(r, now) && (scope is null || r.Scope.Length == 0 || string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (traps.Count == 0) return [];

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var w in TextAnalyzer.Words(command))
            {
                names.Add(TextAnalyzer.Norm(w));
                foreach (var part in w.Split('.')) names.Add(TextAnalyzer.Norm(part));
            }

            var cmdWords = TrapTerms(command);
            var found = new List<TrapMatch>();

            foreach (var t in traps)
            {
                var ignore = TrapTerms(t.Scope);
                if (!string.IsNullOrEmpty(scope)) ignore.UnionWith(TrapTerms(scope));

                var matchedEntities = t.Entities
                    .Select(static e => e[(e.LastIndexOfAny(['/', '.']) + 1)..])
                    .Where(e => e.Length > 0 && names.Contains(TextAnalyzer.Norm(e)))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var shared = TrapTerms(t.Text)
                    .Where(term => term.Length >= 3 && !term.All(char.IsDigit) && !ignore.Contains(term) && cmdWords.Contains(term))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();

                if (matchedEntities.Length == 0 && shared.Length < 2) continue;
                found.Add(new TrapMatch(MaskRecord(t, _options.Redactor), matchedEntities.Concat(shared).ToArray(), matchedEntities.Length * 10 + shared.Length));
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_snapshotDirty)
            {
                SaveSnapshot();
            }

            if (_options.FlushOnDispose && _search is not null)
            {
                _search.Flush();
                SaveSyncMeta();
            }
        }
        catch
        {
            // Dispose must not throw
        }

        _search?.Dispose();
        _rwLock.Dispose();
    }

    private void LoadAndSync()
    {
        var walLen = _wal.CurrentLength;
        if (MemorySnapshotCodec.TryRead(_wal.SnapshotPath, out var snap))
        {
            if (walLen == snap.WalLength)
            {
                HydrateFromSnapshot(snap);
                return;
            }

            if (walLen > snap.WalLength && snap.TailBytes == 0 && snap.BadCount == 0 && snap.WalLength >= 12)
            {
                HydrateFromSnapshot(snap);
                var (tailRecs, tailProbs, endSeq, tailBytes, tailHash, _) =
                    _wal.ScanFrom(snap.WalLength, snap.NextSeq, snap.LastHash);
                _problems.AddRange(tailProbs);
                _badCount += tailProbs.Count;
                if (_firstBad < 0 && tailProbs.Count > 0)
                {
                    _firstBad = tailProbs[0].Seq;
                }

                _tailBytes = tailBytes;
                _lastHash = tailHash;
                _nextExpectedSeq = endSeq;

                foreach (var r in tailRecs)
                {
                    ApplyRecordToState(r, updateSearchIndex: false);
                }

                SaveSnapshot();
                return;
            }
        }

        var (records, problems, total, scanTailBytes, lastHash) = _wal.Scan();
        _problems.AddRange(problems);
        _badCount = problems.Count;
        _firstBad = problems.Count > 0 ? problems[0].Seq : -1;
        _tailBytes = scanTailBytes;
        _lastHash = lastHash;
        _nextExpectedSeq = total;

        foreach (var r in records)
        {
            ApplyRecordToState(r, updateSearchIndex: false);
        }

        SaveSnapshot();
    }

    private void HydrateFromSnapshot(SnapshotState snap)
    {
        _problems.AddRange(snap.Problems);
        _badCount = snap.BadCount;
        _firstBad = snap.FirstBad;
        _tailBytes = snap.TailBytes;
        _lastHash = snap.LastHash;
        _nextExpectedSeq = snap.NextSeq;

        foreach (var r in snap.Records)
        {
            ApplyRecordToState(r, updateSearchIndex: false);
        }
    }

    private void SaveSnapshot()
    {
        var snap = new SnapshotState
        {
            WalLength = _wal.CurrentLength,
            LastHash = _lastHash.Length == 16 ? _lastHash : new byte[16],
            NextSeq = _nextExpectedSeq,
            BadCount = _badCount,
            FirstBad = _firstBad,
            TailBytes = _tailBytes,
            Problems = _problems.ToList(),
            Records = _allRecords.ToList(),
        };
        MemorySnapshotCodec.WriteAtomic(_wal.SnapshotPath, snap);
        _snapshotDirty = false;
    }

    private IncrementalSearchStore EnsureSearchSynced()
    {
        var existing = Volatile.Read(ref _search);
        if (existing is not null)
        {
            return existing;
        }

        lock (_searchInitLock)
        {
            if (_search is not null)
            {
                return _search;
            }

            Directory.CreateDirectory(_searchDir);
            var search = IncrementalSearchStore.OpenOrCreate(_searchDir, BuildSearchOptions(_options));
            search.AutoFlushThreshold = Math.Max(1, _options.AutoFlushThreshold);

            var (syncedSeq, syncedModelId) = ReadSyncMeta();
            var curModelId = CurrentModelId();
            var maxAllSeq = _allRecords.Count > 0 ? _allRecords[^1].Seq : -1;

            var needFullRebuild =
                !string.Equals(syncedModelId, curModelId, StringComparison.Ordinal) ||
                (_allRecords.Count > 0 && syncedSeq < 0) ||
                (maxAllSeq >= 0 && syncedSeq > maxAllSeq) ||
                (_liveBySeq.Count > 0 && search.Count == 0);

            if (needFullRebuild)
            {
                search.Dispose();
                if (Directory.Exists(_searchDir))
                {
                    Directory.Delete(_searchDir, recursive: true);
                }

                Directory.CreateDirectory(_searchDir);
                search = IncrementalSearchStore.OpenOrCreate(_searchDir, BuildSearchOptions(_options));
                search.AutoFlushThreshold = Math.Max(1, _options.AutoFlushThreshold);

                if (_liveBySeq.Count > 0)
                {
                    var docs = _liveBySeq.Values.Select(ToSearchDocument).ToList();
                    search.UpsertBatch(docs);
                    search.Flush();
                }

                _lastSyncedSeq = maxAllSeq;
                Volatile.Write(ref _search, search);
                SaveSyncMeta();
            }
            else if (maxAllSeq >= 0 && syncedSeq < maxAllSeq)
            {
                var batch = new List<SearchDocument>();
                var toDelete = new List<string>();
                foreach (var r in _allRecords)
                {
                    if (r.Seq <= syncedSeq) continue;
                    if (r.Supersedes >= 0) toDelete.Add(r.Supersedes.ToString(CultureInfo.InvariantCulture));
                    if (_liveBySeq.ContainsKey(r.Seq)) batch.Add(ToSearchDocument(r));
                }

                if (toDelete.Count > 0) search.DeleteBatch(toDelete);
                if (batch.Count > 0) search.UpsertBatch(batch);
                search.Flush();
                _lastSyncedSeq = maxAllSeq;
                Volatile.Write(ref _search, search);
                SaveSyncMeta();
            }
            else
            {
                _lastSyncedSeq = syncedSeq;
                Volatile.Write(ref _search, search);
            }

            return search;
        }
    }

    private void EnsureGraphBuilt()
    {
        if (Volatile.Read(ref _graphBuilt))
        {
            return;
        }

        lock (_graphLock)
        {
            if (_graphBuilt)
            {
                return;
            }

            foreach (var rec in _liveBySeq.Values)
            {
                _graph.IndexRecord(rec);
            }

            Volatile.Write(ref _graphBuilt, true);
        }
    }

    private void ApplyRecordToState(MemoryRecord r, bool updateSearchIndex)
    {
        _allRecords.Add(r);
        _bySeq[r.Seq] = r;

        if (r.Supersedes >= 0)
        {
            _replaced[r.Supersedes] = (r.Seq, r.Kind);
            if (_liveBySeq.Remove(r.Supersedes, out var superseded))
            {
                if (_liveByScope.TryGetValue(superseded.Scope, out var oldScopeSet))
                {
                    oldScopeSet.Remove(superseded.Seq);
                }

                if (superseded.Kind == MemoryKinds.Trap)
                {
                    _liveTraps.RemoveAll(t => t.Seq == superseded.Seq);
                }

                if (_dedupIndex.TryGetValue((superseded.Scope.ToLowerInvariant(), NormText(superseded.Text)), out var dseq) && dseq == superseded.Seq)
                {
                    _dedupIndex.Remove((superseded.Scope.ToLowerInvariant(), NormText(superseded.Text)));
                }
            }

            if (updateSearchIndex && _search is { } sDel)
            {
                sDel.Delete(r.Supersedes.ToString(CultureInfo.InvariantCulture));
            }

            if (Volatile.Read(ref _graphBuilt))
            {
                lock (_graphLock)
                {
                    _graph.RemoveRecord(r.Supersedes);
                }
            }
        }

        if (r.Kind != MemoryKinds.Retract && !_replaced.ContainsKey(r.Seq))
        {
            _liveBySeq[r.Seq] = r;
            if (!_liveByScope.TryGetValue(r.Scope, out var scopeSet))
            {
                _liveByScope[r.Scope] = scopeSet = [];
            }
            scopeSet.Add(r.Seq);

            _dedupIndex[(r.Scope.ToLowerInvariant(), NormText(r.Text))] = r.Seq;
            if (r.Kind == MemoryKinds.Trap)
            {
                _liveTraps.Add(r);
            }

            if (updateSearchIndex && _search is { } sUp)
            {
                sUp.Upsert(ToSearchDocument(r));
            }

            if (Volatile.Read(ref _graphBuilt))
            {
                lock (_graphLock)
                {
                    _graph.IndexRecord(r);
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
        if (_liveBySeq.Count == 0) return [];
        if (scope.Length > 0 &&
            (!_liveByScope.TryGetValue(scope, out var sSet) || sSet.Count == 0) &&
            (!_liveByScope.TryGetValue("", out var gSet) || gSet.Count == 0))
        {
            return [];
        }

        IEnumerable<MemoryRecord> candidates;
        if (_options.FastContradictionCheck && _liveBySeq.Count > 32)
        {
            var search = EnsureSearchSynced();
            var sr = search.Search(text, top: 8, filter: doc =>
                int.TryParse(doc.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                id != supersedes &&
                _liveBySeq.TryGetValue(id, out var r) &&
                r.Kind is not (MemoryKinds.Log or MemoryKinds.Answer) &&
                IsLiveAt(r, now) &&
                (scope.Length == 0 || r.Scope.Length == 0 || string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)));

            candidates = sr.Hits
                .Select(h => int.TryParse(h.Document.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && _liveBySeq.TryGetValue(id, out var r) ? r : null)
                .OfType<MemoryRecord>();
        }
        else
        {
            candidates = _liveBySeq.Values.Where(r =>
                r.Seq != supersedes &&
                r.Kind is not (MemoryKinds.Log or MemoryKinds.Answer) &&
                IsLiveAt(r, now) &&
                (scope.Length == 0 || r.Scope.Length == 0 || string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)));
        }

        return candidates
            .Where(r => _options.ContradictionDetector.WindowsOverlap(validFrom, validUntil, r.ValidFrom, r.ValidUntil) &&
                        _options.ContradictionDetector.Classify(text, r.Text) == ContradictionRelation.Contradiction)
            .Take(3)
            .ToList();
    }

    private List<MemoryRecord> FindSimilar(
        string scope,
        string text,
        int supersedes,
        List<MemoryRecord> clashes,
        DateTime now)
    {
        var mine = TextAnalyzer.Terms(text).ToHashSet(StringComparer.Ordinal);
        if (mine.Count < 3 || _liveBySeq.Count == 0) return [];
        if (scope.Length > 0 &&
            (!_liveByScope.TryGetValue(scope, out var sSet) || sSet.Count == 0) &&
            (!_liveByScope.TryGetValue("", out var gSet) || gSet.Count == 0))
        {
            return [];
        }

        var clashSeqs = clashes.Count == 0 ? null : clashes.Select(static c => c.Seq).ToHashSet();

        IEnumerable<MemoryRecord> pool;
        if (_options.FastContradictionCheck && _liveBySeq.Count > 32)
        {
            var search = EnsureSearchSynced();
            var sr = search.Search(text, top: 8, filter: doc =>
                int.TryParse(doc.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                id != supersedes &&
                (clashSeqs is null || !clashSeqs.Contains(id)) &&
                _liveBySeq.TryGetValue(id, out var r) &&
                r.Kind != MemoryKinds.Log &&
                IsLiveAt(r, now) &&
                (scope.Length == 0 || r.Scope.Length == 0 || string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)));

            pool = sr.Hits
                .Select(h => int.TryParse(h.Document.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && _liveBySeq.TryGetValue(id, out var r) ? r : null)
                .OfType<MemoryRecord>();
        }
        else
        {
            pool = _liveBySeq.Values.Where(r =>
                r.Seq != supersedes &&
                (clashSeqs is null || !clashSeqs.Contains(r.Seq)) &&
                r.Kind != MemoryKinds.Log &&
                IsLiveAt(r, now) &&
                (scope.Length == 0 || r.Scope.Length == 0 || string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)));
        }

        return pool
            .Select(r => (Record: r, Terms: TextAnalyzer.Terms(r.Text).ToHashSet(StringComparer.Ordinal)))
            .Where(static x => x.Terms.Count >= 3)
            .Select(x => (x.Record, Share: x.Terms.Count(mine.Contains) / (double)x.Terms.Union(mine).Count()))
            .Where(static x => x.Share >= SimilarShare)
            .OrderByDescending(static x => x.Share)
            .ThenByDescending(static x => x.Record.Seq)
            .Take(3)
            .Select(static x => x.Record)
            .ToList();
    }

    private bool ComputeWeak(string query, List<MemoryHit> hits, SearchResult sr)
    {
        if (hits.Count == 0) return true;

        var topRec = hits[0].Record;
        var lexicalCov = ComputeLexicalCoverage(query, topRec);
        if (lexicalCov >= _options.SearchOptions.WeakCoverage)
        {
            return false;
        }

        if (_options.SearchOptions.Embedder is { } embedder)
        {
            var dim = embedder.Dimensions;
            if (dim > 0)
            {
                var qVec = new float[dim];
                var dVec = new float[dim];
                embedder.Embed(query.AsSpan(), qVec);
                var docText = BuildEmbeddableText(topRec);
                embedder.Embed(docText.AsSpan(), dVec);
                var cos = DotFloat(qVec, dVec);
                return cos < _options.SemanticStrongThreshold;
            }
        }

        return sr.Weak;
    }

    private static double ComputeLexicalCoverage(string query, MemoryRecord rec)
    {
        var qTerms = TextAnalyzer.Terms(query).ToArray();
        if (qTerms.Length == 0)
        {
            qTerms = TextAnalyzer.Words(query).Select(TextAnalyzer.Norm).Where(static w => w.Length > 0).ToArray();
        }

        if (qTerms.Length == 0) return 0.0;

        var docTerms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in TextAnalyzer.Terms(rec.Text)) docTerms.Add(t);
        foreach (var t in TextAnalyzer.Terms(rec.Why)) docTerms.Add(t);
        foreach (var t in TextAnalyzer.Terms(rec.Scope)) docTerms.Add(t);
        foreach (var e in rec.Entities)
        {
            foreach (var t in TextAnalyzer.Terms(e)) docTerms.Add(t);
        }

        var matched = qTerms.Count(docTerms.Contains);
        return matched / (double)qTerms.Length;
    }

    private static string BuildEmbeddableText(MemoryRecord r)
    {
        var sb = new StringBuilder(r.Text.Length + 64);
        sb.Append(r.Text);
        if (r.Scope.Length > 0) sb.Append(' ').Append(r.Scope);
        foreach (var e in r.Entities) sb.Append(' ').Append(e);
        if (r.Why.Length > 0) sb.Append(' ').Append(r.Why);
        return sb.ToString();
    }

    private static double DotFloat(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var n = Math.Min(a.Length, b.Length);
        var i = 0;
        var vLen = Vector<float>.Count;
        double sum = 0;

        if (Vector.IsHardwareAccelerated && n >= vLen)
        {
            var acc = Vector<float>.Zero;
            for (; i <= n - vLen; i += vLen)
            {
                var va = new Vector<float>(a.Slice(i, vLen));
                var vb = new Vector<float>(b.Slice(i, vLen));
                acc += va * vb;
            }

            sum = Vector.Sum(acc);
        }

        for (; i < n; i++)
        {
            sum += a[i] * b[i];
        }

        return sum;
    }

    private SearchOptions BuildSearchOptions(MemoryOptions options) =>
        options.SearchOptions with { Reranker = null };

    private string CurrentModelId() =>
        _options.SearchOptions.Embedder?.ModelId ?? "";

    private (int Seq, string ModelId) ReadSyncMeta()
    {
        if (!File.Exists(_syncMetaPath)) return (-1, "");
        try
        {
            var lines = File.ReadAllLines(_syncMetaPath);
            var seq = lines.Length > 0 && int.TryParse(lines[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : -1;
            var model = lines.Length > 1 ? lines[1].Trim() : "";
            return (seq, model);
        }
        catch
        {
            return (-1, "");
        }
    }

    private void SaveSyncMeta()
    {
        Directory.CreateDirectory(_searchDir);
        File.WriteAllText(_syncMetaPath, $"{_lastSyncedSeq}\n{CurrentModelId()}", new UTF8Encoding(false));
    }

    private void ValidateAndCheckSecrets(
        string text,
        string why,
        string? scope,
        string[] entities,
        string[] tags,
        string source)
    {
        if (scope is not null && scope.Length > 0 && !ScopeFormRegex().IsMatch(scope))
        {
            throw new MemoryException("Scope must contain letters, digits, _ . - and single inner spaces.", 2);
        }

        if (entities.Any(e => !NameFormRegex().IsMatch(e.Replace("/", ""))))
        {
            throw new MemoryException("Entities contain invalid characters.", 2);
        }

        if (tags.Any(t => !NameFormRegex().IsMatch(t)))
        {
            throw new MemoryException("Tags contain invalid characters.", 2);
        }

        foreach (var (field, value) in new[]
                 {
                     ("text", text), ("--why", why), ("--tags", string.Join(',', tags)),
                     ("--entities", string.Join(',', entities)), ("--scope", scope ?? ""), ("--src", source),
                 })
        {
            if (_options.Redactor.FindFirst(value) is { } secret)
            {
                throw new MemoryException(
                    $"The {field} holds what looks like a secret ({secret}). Memory refuses storing secrets cleanly.",
                    2,
                    "Write the environment variable name instead (e.g. 'API token is read from SERVICE_API_TOKEN').");
            }
        }
    }

    internal static SearchDocument ToSearchDocument(MemoryRecord r) => new()
    {
        Id = r.Id,
        Kind = r.Kind,
        Title = r.Text,
        Open = "",
        TitleIsName = false,
        Keys = string.Join(' ', new[] { r.Scope }.Concat(r.Entities).Append(r.Kind).Concat(r.Tags).Where(static s => s.Length > 0)),
        Body = r.Why,
        Shown = r.Text,
        Names = new[] { r.Scope }.Concat(r.Entities).Where(static s => s.Length > 0).ToArray(),
        Tags = r.Tags,
        TimestampUtc = DateTimeOffset.TryParse(r.TimestampUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto) ? dto : null,
    };

    private string StatusOf(MemoryRecord r, DateTime now)
    {
        if (_replaced.TryGetValue(r.Seq, out var by))
            return by.ByKind == MemoryKinds.Retract ? "retracted" : "superseded";
        if (r.Kind == MemoryKinds.Retract) return "retraction";
        if (r.ValidFrom is { } f && f > now) return "not yet valid";
        if (r.ValidUntil is { } u && u <= now) return "expired";
        return "live";
    }

    private static bool IsLiveAt(MemoryRecord r, DateTime at) =>
        (r.ValidFrom is null || r.ValidFrom <= at) && (r.ValidUntil is null || at < r.ValidUntil);

    private static bool SameScope(MemoryRecord a, MemoryRecord b) =>
        a.Scope.Length == 0 || b.Scope.Length == 0 || string.Equals(a.Scope, b.Scope, StringComparison.OrdinalIgnoreCase);

    private static bool IsSameSlotUpdate(MemoryRecord newer, MemoryRecord older)
    {
        if (newer.Entities.Length == 0 || older.Entities.Length == 0)
        {
            return false;
        }

        var sharedEntity = newer.Entities.Any(e => older.Entities.Contains(e, StringComparer.OrdinalIgnoreCase));
        if (!sharedEntity)
        {
            return false;
        }

        var aTerms = TextAnalyzer.Terms(newer.Text).ToHashSet(StringComparer.Ordinal);
        var bTerms = TextAnalyzer.Terms(older.Text).ToHashSet(StringComparer.Ordinal);
        if (aTerms.Count < 2 || bTerms.Count < 2)
        {
            return false;
        }

        var intersection = aTerms.Count(bTerms.Contains);
        var union = aTerms.Union(bTerms).Count();
        if (union == 0) return false;
        var threshold = newer.Kind == older.Kind && intersection >= 2 ? 0.35 : 0.45;
        return (intersection / (double)union) >= threshold;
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
            return _graph.GetNeighbors(entity, seq => _liveBySeq.TryGetValue(seq, out var rec) && IsLiveAt(rec, at), maxDepth);
        }
        finally
        {
            _rwLock.ExitReadLock();
        }
    }

    public ConsolidationResult Consolidate(ConsolidationOptions? options = null, IMemorySummarizer? summarizer = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        options ??= new ConsolidationOptions();

        return _wal.WithLock(() =>
        {
            _rwLock.EnterWriteLock();
            try
            {
                var now = DateTime.UtcNow;
                var candidates = _liveBySeq.Values
                    .Where(r => IsLiveAt(r, now) &&
                                (options.IncludeLogs || r.Kind != MemoryKinds.Log))
                    .OrderBy(static r => r.Seq)
                    .ToList();

                var clusters = new List<List<MemoryRecord>>();
                foreach (var group in candidates.GroupBy(static r => (Scope: r.Scope.ToLowerInvariant(), r.Kind)))
                {
                    var thresh = group.Key.Kind is MemoryKinds.Trap or MemoryKinds.Decision
                        ? Math.Max(0.85, options.SimilarityThreshold)
                        : options.SimilarityThreshold;

                    var items = group.ToList();
                    var terms = items.Select(r => TextAnalyzer.Terms(r.Text).ToHashSet(StringComparer.Ordinal)).ToArray();
                    var assigned = new bool[items.Count];

                    for (var i = 0; i < items.Count; i++)
                    {
                        if (assigned[i] || terms[i].Count < 2) continue;
                        var cluster = new List<MemoryRecord> { items[i] };

                        for (var j = i + 1; j < items.Count; j++)
                        {
                            if (assigned[j]) continue;
                            if (!_options.ContradictionDetector.WindowsOverlap(items[i].ValidFrom, items[i].ValidUntil, items[j].ValidFrom, items[j].ValidUntil)) continue;
                            if (MemoryContextCompressor.Jaccard(terms[i], terms[j]) >= thresh)
                            {
                                assigned[j] = true;
                                cluster.Add(items[j]);
                            }
                        }

                        if (cluster.Count >= options.MinClusterSize)
                        {
                            assigned[i] = true;
                            clusters.Add(cluster);
                        }
                    }
                }

                var reported = new List<ConsolidationCluster>(clusters.Count);
                var totalSuperseded = 0;
                var tokensSaved = 0;

                foreach (var cluster in clusters)
                {
                    var scope = cluster[0].Scope;
                    var rawMerged = summarizer?.SummarizeCluster(scope, cluster) ?? ExtractiveMerge(cluster);
                    var cleanMerged = LegacyLogFormat.Sanitize(rawMerged);
                    if (_options.Redactor.FindFirst(cleanMerged) is not null)
                    {
                        continue;
                    }

                    var mergedEntities = cluster.SelectMany(static r => r.Entities).Distinct(StringComparer.Ordinal).ToArray();
                    var mergedTags = cluster.SelectMany(static r => r.Tags).Distinct(StringComparer.Ordinal).ToArray();
                    var mergedWhy = string.Join("; ", cluster.Select(static r => r.Why).Where(static w => w.Length > 0).Distinct(StringComparer.Ordinal));

                    var beforeTokens = cluster.Sum(static r => MemoryContextCompressor.EstimateTokens(r.Text + " " + r.Why));
                    var afterTokens = MemoryContextCompressor.EstimateTokens(cleanMerged + " " + mergedWhy);
                    tokensSaved += Math.Max(0, beforeTokens - afterTokens);

                    var newest = cluster[^1];
                    var canonicalSeq = newest.Seq;

                    if (!options.DryRun)
                    {
                        var nextSeq = _allRecords.Count > 0 ? Math.Max(_allRecords.Count, _allRecords[^1].Seq + 1) : 0;
                        var canonical = new MemoryRecord
                        {
                            Seq = nextSeq,
                            TimestampUtc = LegacyLogFormat.NowIso(),
                            Kind = newest.Kind,
                            Confidence = cluster.Max(static r => r.Confidence),
                            Supersedes = newest.Seq,
                            Source = "dream",
                            Method = "consolidate",
                            Scope = newest.Scope,
                            ScopeTier = newest.ScopeTier,
                            Entities = mergedEntities,
                            Tags = mergedTags,
                            ValidFrom = newest.ValidFrom,
                            ValidUntil = newest.ValidUntil,
                            Text = cleanMerged,
                            Why = mergedWhy,
                        };

                        _lastHash = _wal.Append(canonical, _lastHash);
                        _nextExpectedSeq = canonical.Seq + 1;
                        _snapshotDirty = true;
                        ApplyRecordToState(canonical, updateSearchIndex: true);
                        if (_search is not null) _lastSyncedSeq = canonical.Seq;
                        canonicalSeq = canonical.Seq;
                        totalSuperseded++;

                        for (var ci = 0; ci < cluster.Count - 1; ci++)
                        {
                            var old = cluster[ci];
                            var rSeq = _allRecords[^1].Seq + 1;
                            var retractRec = new MemoryRecord
                            {
                                Seq = rSeq,
                                TimestampUtc = LegacyLogFormat.NowIso(),
                                Kind = MemoryKinds.Retract,
                                Confidence = 100,
                                Supersedes = old.Seq,
                                Source = "dream",
                                Method = "consolidate",
                                Scope = old.Scope,
                                ScopeTier = old.ScopeTier,
                                Entities = old.Entities,
                                Tags = old.Tags,
                                Text = "consolidated into #" + canonicalSeq,
                                Why = "Merged redundant memories into #" + canonicalSeq,
                            };

                            _lastHash = _wal.Append(retractRec, _lastHash);
                            _nextExpectedSeq = retractRec.Seq + 1;
                            _snapshotDirty = true;
                            ApplyRecordToState(retractRec, updateSearchIndex: true);
                            if (_search is not null) _lastSyncedSeq = retractRec.Seq;
                            totalSuperseded++;
                        }
                    }
                    else
                    {
                        totalSuperseded += cluster.Count - 1;
                    }

                    reported.Add(new ConsolidationCluster(canonicalSeq, cluster.Select(static r => r.Seq).ToArray(), scope, cleanMerged));
                }

                if (!options.DryRun && reported.Count > 0)
                {
                    if (_search is { } s)
                    {
                        s.Flush();
                        SaveSyncMeta();
                    }

                    SaveSnapshot();
                }

                return new ConsolidationResult(candidates.Count, reported.Count, totalSuperseded, tokensSaved, reported);
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        });
    }

    private static string ExtractiveMerge(IReadOnlyList<MemoryRecord> cluster)
    {
        var newest = cluster[^1];
        var baseText = newest.Text.Trim();
        var seenTerms = TextAnalyzer.Terms(baseText).ToHashSet(StringComparer.Ordinal);
        var extras = new List<string>();

        foreach (var r in cluster)
        {
            if (r.Seq == newest.Seq) continue;
            var novel = TextAnalyzer.Words(r.Text)
                .Where(w => char.IsDigit(w[0]) || w.Any(char.IsUpper))
                .Where(w => !baseText.Contains(w, StringComparison.OrdinalIgnoreCase) && seenTerms.Add(TextAnalyzer.Norm(w)))
                .ToArray();
            if (novel.Length > 0)
            {
                extras.Add(string.Join(", ", novel));
            }
        }

        return extras.Count == 0
            ? baseText
            : $"{baseText} ({string.Join("; ", extras)})";
    }

    private static bool MatchesScopeKind(MemoryRecord rec, string? scope, string? kind) =>
        (scope is null || rec.Scope.Length == 0 || string.Equals(rec.Scope, scope, StringComparison.OrdinalIgnoreCase)) &&
        (kind is null || string.Equals(rec.Kind, kind, StringComparison.OrdinalIgnoreCase));

    private static bool HasTrapIntent(string query)
    {
        foreach (var w in TextAnalyzer.Words(query))
        {
            if (TrapIntentWords.Contains(w)) return true;
        }

        return false;
    }

    private static MemoryRecord MaskRecord(MemoryRecord r, IRedactionProvider redactor) => new()
    {
        Seq = r.Seq,
        TimestampUtc = r.TimestampUtc,
        Kind = r.Kind,
        Confidence = r.Confidence,
        Supersedes = r.Supersedes,
        Source = r.Source,
        Method = r.Method,
        Scope = redactor.Mask(r.Scope),
        ScopeTier = r.ScopeTier,
        Entities = r.Entities.Select(redactor.Mask).ToArray(),
        Tags = r.Tags,
        ValidFrom = r.ValidFrom,
        ValidUntil = r.ValidUntil,
        Hash = r.Hash,
        Text = redactor.Mask(r.Text),
        Why = redactor.Mask(r.Why),
    };

    /// <summary>
    /// Publicly imports records from a legacy fixed-width <c>memory.log</c> into <c>memory.wal</c>,
    /// preserving original record numbers and reporting any legacy records that failed integrity checks.
    /// </summary>
    public static LegacyImportResult ImportLegacy(string directory, bool overwriteExistingWal = false)
    {
        var full = Path.GetFullPath(directory);
        var legacy = LegacyMemoryStore.Open(full)
                     ?? throw new MemoryException($"No legacy memory.log found in {full}.", 1);

        var walPath = MemoryWalStore.WalPathOf(full);
        if (File.Exists(walPath) && !overwriteExistingWal)
        {
            throw new MemoryException($"WAL store already exists at '{walPath}'.", 1, "Pass overwriteExistingWal: true to replace it.");
        }

        if (overwriteExistingWal)
        {
            if (File.Exists(walPath)) File.Delete(walPath);
            var snapPath = Path.Combine(Path.GetDirectoryName(walPath)!, "memory.snap");
            if (File.Exists(snapPath)) File.Delete(snapPath);
        }

        var (records, rawProblems, total, tailBytes) = legacy.Scan();
        var probs = rawProblems.Select(static p => new LegacyImportProblem(p.Id, p.What)).ToList();

        var wal = MemoryWalStore.Create(full);
        var prev = new byte[16];
        var toWrite = new List<MemoryRecord>(total);
        var expectedSeq = 0;

        foreach (var rec in records)
        {
            // Fill any gap created by a corrupted legacy entry with a non-live tombstone placeholder
            // so surviving valid records keep their exact original Seq numbers.
            while (expectedSeq < rec.Seq)
            {
                toWrite.Add(new MemoryRecord
                {
                    Seq = expectedSeq,
                    TimestampUtc = rec.TimestampUtc,
                    Kind = MemoryKinds.Retract,
                    Confidence = 0,
                    Supersedes = -1,
                    Source = "import",
                    Method = "legacy-corrupt",
                    Text = $"Legacy record #{expectedSeq} omitted (failed integrity check)",
                    Why = "legacy-corrupt",
                });
                expectedSeq++;
            }

            if (rec.Seq == expectedSeq)
            {
                toWrite.Add(rec);
                expectedSeq++;
            }
        }

        if (toWrite.Count > 0)
        {
            wal.AppendBatch(toWrite, ref prev);
        }

        return new LegacyImportResult(records.Count, total, probs, tailBytes);
    }

    /// <summary>
    /// Exports valid memory records to a git-mergeable JSONL file (one compact JSON line per record, UTF-8 no BOM).
    /// </summary>
    public int ExportJsonl(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrEmpty(path);

        List<MemoryRecord> snapshot;
        _rwLock.EnterReadLock();
        try
        {
            snapshot = _allRecords
                .Where(static r => !string.Equals(r.Method, "legacy-corrupt", StringComparison.Ordinal))
                .OrderBy(static r => r.Seq)
                .ToList();
        }
        finally
        {
            _rwLock.ExitReadLock();
        }

        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var count = 0;
        try
        {
            using (var ms = new MemoryStream(Math.Max(256, snapshot.Count * 160)))
            {
                foreach (var r in snapshot)
                {
                    using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
                    {
                        w.WriteStartObject();
                        w.WriteNumber("seq", r.Seq);
                        w.WriteString("timestampUtc", r.TimestampUtc);
                        w.WriteString("kind", r.Kind);
                        w.WriteNumber("confidence", r.Confidence);
                        w.WriteNumber("supersedes", r.Supersedes);
                        w.WriteString("source", r.Source);
                        w.WriteString("method", r.Method);
                        w.WriteString("scope", r.Scope);
                        w.WriteNumber("scopeTier", (int)r.ScopeTier);
                        w.WriteStartArray("entities");
                        foreach (var e in r.Entities) w.WriteStringValue(e);
                        w.WriteEndArray();
                        w.WriteStartArray("tags");
                        foreach (var t in r.Tags) w.WriteStringValue(t);
                        w.WriteEndArray();
                        if (r.ValidFrom is { } vf) w.WriteString("validFrom", vf.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                        if (r.ValidUntil is { } vu) w.WriteString("validUntil", vu.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                        w.WriteString("text", r.Text);
                        w.WriteString("why", r.Why);
                        w.WriteEndObject();
                    }

                    ms.WriteByte((byte)'\n');
                    count++;
                }

                File.WriteAllBytes(temp, ms.GetBuffer().AsSpan(0, (int)ms.Length).ToArray());
            }

            File.Move(temp, full, overwrite: true);
            return count;
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { /* ignore */ }
            }
        }
    }

    /// <summary>
    /// Rebuilds a fresh hash-chained <c>memory.wal</c> from a git-mergeable JSONL export file.
    /// </summary>
    public static int ImportJsonl(string jsonlPath, string targetDirectory, bool overwriteExistingWal = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(jsonlPath);
        ArgumentException.ThrowIfNullOrEmpty(targetDirectory);

        var fullJsonl = Path.GetFullPath(jsonlPath);
        if (!File.Exists(fullJsonl))
        {
            throw new MemoryException($"JSONL file not found: {fullJsonl}.", 1);
        }

        var fullDir = Path.GetFullPath(targetDirectory);
        var walPath = MemoryWalStore.WalPathOf(fullDir);
        if (File.Exists(walPath) && !overwriteExistingWal)
        {
            throw new MemoryException($"WAL store already exists at '{walPath}'.", 1, "Pass overwriteExistingWal: true to replace it.");
        }

        if (overwriteExistingWal)
        {
            if (File.Exists(walPath)) File.Delete(walPath);
            var memDir = Path.GetDirectoryName(walPath)!;
            var snapPath = Path.Combine(memDir, "memory.snap");
            if (File.Exists(snapPath)) File.Delete(snapPath);
            var searchDir = Path.Combine(memDir, "search");
            if (Directory.Exists(searchDir)) Directory.Delete(searchDir, recursive: true);
        }

        var parsed = new List<MemoryRecord>();
        foreach (var rawLine in File.ReadLines(fullJsonl, new UTF8Encoding(false)))
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            var trimmed = rawLine.Trim();
            if (trimmed.StartsWith("<<<<<<<", StringComparison.Ordinal) ||
                trimmed.StartsWith("=======", StringComparison.Ordinal) ||
                trimmed.StartsWith(">>>>>>>", StringComparison.Ordinal))
            {
                throw new MemoryException("JSONL file contains unresolved git conflict markers.", 2);
            }

            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            var entities = root.TryGetProperty("entities", out var entEl) && entEl.ValueKind == JsonValueKind.Array
                ? entEl.EnumerateArray().Select(static x => x.GetString() ?? "").Where(static s => s.Length > 0).ToArray()
                : [];
            var tags = root.TryGetProperty("tags", out var tagEl) && tagEl.ValueKind == JsonValueKind.Array
                ? tagEl.EnumerateArray().Select(static x => x.GetString() ?? "").Where(static s => s.Length > 0).ToArray()
                : [];

            DateTime? vf = root.TryGetProperty("validFrom", out var vfEl) && vfEl.ValueKind == JsonValueKind.String
                ? DateTime.Parse(vfEl.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal)
                : null;
            DateTime? vu = root.TryGetProperty("validUntil", out var vuEl) && vuEl.ValueKind == JsonValueKind.String
                ? DateTime.Parse(vuEl.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal)
                : null;

            parsed.Add(new MemoryRecord
            {
                Seq = root.TryGetProperty("seq", out var sqEl) ? sqEl.GetInt32() : parsed.Count,
                TimestampUtc = root.TryGetProperty("timestampUtc", out var tsEl) ? tsEl.GetString() ?? LegacyLogFormat.NowIso() : LegacyLogFormat.NowIso(),
                Kind = root.TryGetProperty("kind", out var kEl) ? kEl.GetString() ?? MemoryKinds.Fact : MemoryKinds.Fact,
                Confidence = root.TryGetProperty("confidence", out var cEl) ? cEl.GetInt32() : 80,
                Supersedes = root.TryGetProperty("supersedes", out var suEl) ? suEl.GetInt32() : -1,
                Source = root.TryGetProperty("source", out var srEl) ? srEl.GetString() ?? "agent" : "agent",
                Method = root.TryGetProperty("method", out var mEl) ? mEl.GetString() ?? "add" : "add",
                Scope = root.TryGetProperty("scope", out var scEl) ? scEl.GetString() ?? "" : "",
                ScopeTier = root.TryGetProperty("scopeTier", out var stEl) ? (MemoryScopeTier)stEl.GetInt32() : MemoryScopeTier.Project,
                Entities = entities,
                Tags = tags,
                ValidFrom = vf,
                ValidUntil = vu,
                Text = root.TryGetProperty("text", out var txEl) ? txEl.GetString() ?? "" : "",
                Why = root.TryGetProperty("why", out var wEl) ? wEl.GetString() ?? "" : "",
            });
        }

        // Preserve exact Seq if strictly contiguous 0..N-1; otherwise sort chronologically and assign 0..N-1
        var isContiguous = parsed.Count > 0;
        for (var i = 0; i < parsed.Count; i++)
        {
            if (parsed[i].Seq != i || parsed[i].Supersedes >= i)
            {
                isContiguous = false;
                break;
            }
        }

        if (!isContiguous && parsed.Count > 0)
        {
            parsed = parsed
                .OrderBy(static r => r.TimestampUtc, StringComparer.Ordinal)
                .ThenBy(static r => r.Seq)
                .ToList();
            for (var i = 0; i < parsed.Count; i++)
            {
                parsed[i].Seq = i;
                if (parsed[i].Supersedes >= i) parsed[i].Supersedes = -1;
            }
        }

        var wal = MemoryWalStore.Create(fullDir);
        var prev = new byte[16];
        if (parsed.Count > 0)
        {
            wal.AppendBatch(parsed, ref prev);
        }

        return parsed.Count;
    }

    private static string NormText(string s) =>
        string.Join(' ', s.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static HashSet<string> TrapTerms(string text) =>
        TextAnalyzer.Words(text)
            .SelectMany(TextAnalyzer.Parts)
            .Select(static p => p.ToLowerInvariant())
            .Where(static p => !TextAnalyzer.IsStopWord(p))
            .Select(TextAnalyzer.Stem)
            .ToHashSet(StringComparer.Ordinal);
}

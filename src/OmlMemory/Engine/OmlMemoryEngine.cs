using System.Diagnostics;
using System.Globalization;
using System.Numerics;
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
    private readonly object _hydrateLock = new();

    private readonly List<MemoryRecord> _allRecords = [];
    private readonly Dictionary<int, MemoryRecord> _bySeq = [];
    private readonly Dictionary<int, (int By, string ByKind)> _replaced = [];
    private readonly Dictionary<int, MemoryRecord> _liveBySeq = [];
    private readonly Dictionary<string, HashSet<int>> _liveByScope = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _liveCountByScope = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, string[]> _snapPreEntities = [];
    // The duplicate-text index is only needed by writes, so it is created on first use and the records a scoped read
    // hydrates are queued (in order) and added when a write first needs it: same content as eager inserts.
    private Dictionary<(string ScopeLower, string NormText), int>? _dedupIndexBacking;
    private List<MemoryRecord>? _dedupPending;

    private Dictionary<(string ScopeLower, string NormText), int> _dedupIndex
    {
        get
        {
            var index = _dedupIndexBacking ??= [];
            if (_dedupPending is { } pending)
            {
                _dedupPending = null;
                foreach (var rec in pending)
                {
                    index[(rec.Scope.ToLowerInvariant(), NormText(rec.Text))] = rec.Seq;
                }
            }

            return index;
        }
    }
    private readonly List<MemoryRecord> _liveTraps = [];
    // The seqs in _liveTraps, so "already listed?" is a lookup instead of a scan of the list (hydration was quadratic in traps).
    private readonly HashSet<int> _liveTrapsListed = [];
    private readonly HashSet<int> _liveTrapSeqs = [];
    private readonly HashSet<string> _hydratedScopes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MemoryRecord> _tailAppendedRecords = [];
    private readonly List<(int Seq, string Reason)> _problems = [];
    private readonly HashSet<string> _knownEntityNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly MemoryGraphIndex _graph = new();

    private SnapshotMetadata? _snapMeta;
    private SnapshotRecordIndex? _snapRecIndex;
    private SafeFileHandle? _snapHandle;
    private bool _lazyFromSnap;
    private bool _hasValidSnapFile;
    private int _totalRecordCount;
    private int _totalLiveCount;
    // Records in _liveBySeq with a validity window (ValidFrom or ValidUntil): while there are none, every live record
    // is live at any time, which lets a global recall skip the per-document live filter (see CanSkipLiveFilter).
    private int _boundedLiveCount;
    // Live records of kind "episode" (kept with CountBounded): more than half of the live records makes the store chat-shaped (MemoryOptions.Rerank auto).
    private int _episodeLiveCount;

    /// <summary>True when more than half of the live records are of kind "episode" (a chat import); read after the records are loaded (a global recall loads them).</summary>
    public bool IsChatShaped
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _rwLock.EnterReadLock();
            try
            {
                EnsureAllRecordsLoaded();
                return _liveBySeq.Count > 0 && (long)_episodeLiveCount * 2 > _liveBySeq.Count;
            }
            finally
            {
                _rwLock.ExitReadLock();
            }
        }
    }

    private bool RerankActive => _options.Rerank ?? (_liveBySeq.Count > 0 && (long)_episodeLiveCount * 2 > _liveBySeq.Count);
    private int _unflushedTailCount;

    private byte[] _lastHash = new byte[16];
    private byte[] _prevOfLastHash = new byte[16];
    private long _lastFrameOffset = -1;
    private long _tailBytes;
    private int _badCount;
    private int _firstBad = -1;
    private int _nextExpectedSeq;
    private int _lastSyncedSeq = -1;
    private bool _graphBuilt;
    private bool _graphDirty;
    private bool _snapshotDirty;
    private bool _forceSearchRebuild;
    private bool _disposed;

    internal int LastOpenWalFramesRead { get; private set; }
    internal int GraphLoadOrBuildCount { get; private set; }
    internal int SnapshotRecordsHydratedCount { get; private set; }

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

    private int RecordCountUnlocked => _lazyFromSnap ? _totalRecordCount : _allRecords.Count;
    private int LiveCountUnlocked => _lazyFromSnap ? _totalLiveCount : _liveBySeq.Count;

    public int RecordCount
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _rwLock.EnterReadLock();
            try
            {
                return RecordCountUnlocked;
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
                return LiveCountUnlocked;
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
            if (_search is null && (_totalRecordCount > 0 || Directory.Exists(_searchDir)))
            {
                EnsureAllRecordsLoaded();
                _ = EnsureSearchSynced();
            }

            if (_search is { } s)
            {
                _indexEpoch++;
                s.Flush();
                SaveSyncMeta();
            }

            if (_snapshotDirty)
            {
                SaveSnapshot();
            }

            if (_graphDirty && Volatile.Read(ref _graphBuilt))
            {
                SaveGraphCache();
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
            EnsureAllRecordsLoaded();
            var s = EnsureSearchSynced();
            _indexEpoch++;
            s.Compact();
            SaveSyncMeta();
            SaveSnapshot();
            if (_graphDirty && Volatile.Read(ref _graphBuilt))
            {
                SaveGraphCache();
            }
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
                        throw new MemoryException($"Record {supersedes} is already {(by.ByKind == MemoryKinds.Retract ? "retracted" : "superseded")} by record {by.By}.", 1);
                    }
                }

                var resolvedKind = cleanKind ?? (target is not null && !IsLegacyTombstone(target) ? target.Kind : MemoryKinds.Fact);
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

                if (target is null && _dedupIndex.TryGetValue((resolvedScope.ToLowerInvariant(), NormText(cleanText)), out var existingSeq) &&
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
                    TimestampUtc = timestampUtc is { } eventTime ? LegacyLogFormat.FormatIso(eventTime) : LegacyLogFormat.NowIso(),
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

        var cleanSource = LegacyLogFormat.Sanitize(string.IsNullOrWhiteSpace(source) ? "agent" : source).Replace(' ', '-').Replace(',', '-');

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
                    throw new MemoryException($"Record {seq} is already {(by.ByKind == MemoryKinds.Retract ? "retracted" : "superseded")} by record {by.By}.", 1);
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
            if (RecordCountUnlocked == 0 || LiveCountUnlocked == 0)
            {
                sw.Stop();
                return new MemoryRecallResult(query, [], [], Weak: true, TotalSearched: 0, Math.Round(sw.Elapsed.TotalMilliseconds, 3), PromptInjectionNotice);
            }

            if (scope is not null)
            {
                if (!HasLiveInScope(scope) && !HasLiveInScope(""))
                {
                    sw.Stop();
                    var emptyWarn = _badCount == 0
                        ? null
                        : $"{_badCount} record(s) failed the hash check and are not shown (the first is #{_firstBad}).";
                    return new MemoryRecallResult(query, [], [], Weak: true, TotalSearched: 0, Math.Round(sw.Elapsed.TotalMilliseconds, 3), PromptInjectionNotice, emptyWarn);
                }

                return RecallScopedCore(query, scope, kind, top, at, sw);
            }

            EnsureAllRecordsLoaded();

            // Looks at the document id alone, so it runs as a SearchScope.IdFilter: OmlSearch checks the id without
            // decoding the stored document.
            bool IdLive(string docId)
            {
                if (!ParentSeq(docId, out var id))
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

                if (kind is not null && !string.Equals(rec.Kind, kind, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                return true;
            }

            var rerank = RerankActive;
            var candidateTop = rerank ? RerankPool : Math.Min(Math.Max(top * 6, 30), 120);
            var search = EnsureSearchSynced();
            // IdLive answers the same for the same live map and kind when no live record has a validity window (then the
            // time does not matter): OmlSearch may then remember its answers between recalls.
            var liveScope = new SearchScope
            {
                IdFilter = IdLive,
                IdFilterKey = _boundedLiveCount == 0 ? new LiveFilterKey(Interlocked.Read(ref _liveVersion), kind) : null,
            };
            SearchResult sr;
            var searchQuery = _options.QueryFocus ? QueryFocus.Rewrite(query) : query;
            if (CanSkipLiveFilter(kind, search))
            {
                sr = search.Search(searchQuery, candidateTop);
                if (sr.TotalDocuments != _liveBySeq.Count)
                {
                    sr = search.Search(searchQuery, liveScope, candidateTop);
                }
                else
                {
                    Interlocked.Increment(ref _liveFilterSkips);
                }
            }
            else
            {
                sr = search.Search(searchQuery, liveScope, candidateTop);
            }

            var maxSeq = Math.Max(1, _nextExpectedSeq - 1);

            var scored = new List<(MemoryRecord Record, double Score, string Snippet)>(sr.Hits.Count);
            Dictionary<int, int>? scoredIdx = null; // only when fact documents can put one record in the hits twice
            // A reranking pool is long and only the final hits show a snippet: the snippets of the others are not made.
            Dictionary<int, SearchHit>? hitBySeq = rerank ? new Dictionary<int, SearchHit>(sr.Hits.Count) : null;
            foreach (var hit in sr.Hits)
            {
                if (!ParentSeq(hit.Document.Id, out var id))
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
                if (_options.IndexFacts)
                {
                    scoredIdx ??= new Dictionary<int, int>();
                    if (scoredIdx.TryGetValue(id, out var at0))
                    {
                        // The record and one of its facts both matched: the better score counts, once.
                        if (adjusted > scored[at0].Score)
                        {
                            if (hitBySeq is not null) hitBySeq[id] = hit;
                            scored[at0] = (rec, adjusted, hitBySeq is not null ? LazySnippet : hit.Snippet);
                        }

                        continue;
                    }

                    scoredIdx[id] = scored.Count;
                }

                if (hitBySeq is not null) hitBySeq[id] = hit;
                scored.Add((rec, adjusted, hitBySeq is not null ? LazySnippet : hit.Snippet));
            }

            var graphActivated = false;
            var graphByQuery = _options.EnableGraphRecall && MemoryGraphIndex.HasAnyMatchingEntity(query, _knownEntityNames);
            if (graphByQuery)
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
                            var trapWanted = trapIntent && !(scored.Count > 0 && scored.MaxBy(static s => s.Score).Record.Kind == MemoryKinds.Trap);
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

            if (_options.ExpandViaEntities && _options.EnableGraphRecall && !graphByQuery && scored.Count > 0)
            {
                ExpandAlongEntities(scored, at, scope, kind, maxSeq);
            }

            if (rerank) ApplyRerank(scored, query, at, scope, kind, maxSeq, search);
            else ApplyChatLevers(scored, query, at, scope, kind);

            // Apply contradiction override deduplication & knowledge-update slot resolution (newer wins same-entity slot updates)
            var kept = ResolveOverrides(scored, query, at);

            var finalHits = kept
                .OrderByDescending(static k => k.Score)
                .ThenByDescending(static k => k.Record.Seq)
                .Take(top)
                .Select(k => new MemoryHit(MaskRecord(k.Record, _options.Redactor), k.Score, k.Overrides.ToArray(), _options.Redactor.Mask(ReferenceEquals(k.Snippet, LazySnippet) ? hitBySeq![k.Record.Seq].Snippet : k.Snippet)))
                .ToList();

            var weak = !graphActivated && ComputeWeak(query, finalHits, sr);

            var traps = new List<MemoryRecord>();
            if (kind is null or MemoryKinds.Trap)
            {
                var shownIds = finalHits.Select(static h => h.Record.Seq)
                    .Concat(finalHits.SelectMany(static h => h.Overrides))
                    .ToHashSet();

                bool Pick(MemoryRecord t)
                {
                    if (shownIds.Contains(t.Seq)) return false;
                    if (!IsLiveAt(t, at)) return false;
                    if (scope is not null && t.Scope.Length > 0 && !string.Equals(t.Scope, scope, StringComparison.OrdinalIgnoreCase)) return false;
                    traps.Add(MaskRecord(t, _options.Redactor));
                    return true;
                }

                // The newest traps first. Only the first TrapsShown + shownIds.Count are sorted out of the whole list
                // (each shown id can skip one); the full sort runs only if records outside their validity window
                // skipped more than that. Same traps, same order as sorting the whole list.
                var newest = TopSorted(_liveTraps, TrapsShown + shownIds.Count, static (a, b) => b.Seq.CompareTo(a.Seq));
                foreach (var t in newest)
                {
                    if (traps.Count >= TrapsShown) break;
                    Pick(t);
                }

                if (traps.Count < TrapsShown && newest.Count < _liveTraps.Count)
                {
                    traps.Clear();
                    foreach (var t in _liveTraps.OrderByDescending(static r => r.Seq))
                    {
                        if (traps.Count >= TrapsShown) break;
                        Pick(t);
                    }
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

    /// <summary>
    /// Whether a global recall may search without its live filter and get exactly the same result. The filter costs a
    /// decoded document per scored document (all of them for a word like "the"), and it accepts every document when:
    /// no kind is asked for, no live record has a validity window, no record failed its hash, there are no fact
    /// documents, and the index holds exactly the live records (checked after the search: its live document count must
    /// equal the live record count, else the caller searches again with the filter). The search must also not be
    /// hybrid (the semantic scan keeps a shorter list without a filter, which can break exact-score ties differently)
    /// and must already be exhaustive, i.e. the index has more than one segment or a buffer (one segment alone takes
    /// the block-max path without a filter). Small stores keep the plain call: the check is not worth it there.
    /// </summary>
    private bool CanSkipLiveFilter(string? kind, IncrementalSearchStore search)
    {
        if (kind is not null || _liveBySeq.Count < LiveFilterSkipMinRecords || _boundedLiveCount != 0 || _badCount != 0 || _options.IndexFacts)
        {
            return false;
        }

        var opts = _options.SearchOptions;
        if (opts.Hybrid && opts.Embedder is not null)
        {
            return false;
        }

        // The segment layout only changes when this engine writes to the index (each write bumps _indexEpoch), so it is
        // read once per index state: GetStats counts every document and touches every segment file.
        var probe = Volatile.Read(ref _sourceProbe);
        var epoch = Volatile.Read(ref _indexEpoch);
        if (probe is null || !ReferenceEquals(probe.Store, search) || probe.Epoch != epoch)
        {
            var stats = search.GetStats();
            probe = new SourceProbe(search, epoch, stats.SegmentCount + (stats.BufferedCount > 0 ? 1 : 0) > 1);
            Volatile.Write(ref _sourceProbe, probe);
        }

        return probe.MultiSource;
    }

    private sealed record SourceProbe(IncrementalSearchStore Store, long Epoch, bool MultiSource);

    private SourceProbe? _sourceProbe;

    // Bumped (under the write lock) before every change this engine makes to the search index.
    private long _indexEpoch;

    /// <summary>Smallest store that tries <see cref="CanSkipLiveFilter"/>. Either path gives the same result, so tests lower it to cover the skip on small stores.</summary>
    internal static int LiveFilterSkipMinRecords = 2048;

    private int _liveFilterSkips;

    /// <summary>Global recalls that searched without the live filter (tests).</summary>
    internal int LiveFilterSkips => Volatile.Read(ref _liveFilterSkips);

    // Bumped on every change to _liveBySeq (each one goes through CountBounded): the live filter's key.
    private long _liveVersion;

    private readonly record struct LiveFilterKey(long Version, string? Kind);

    private void CountBounded(MemoryRecord r, int delta)
    {
        Interlocked.Increment(ref _liveVersion);
        if (string.Equals(r.Kind, MemoryKinds.Episode, StringComparison.Ordinal)) _episodeLiveCount += delta;
        if (r.ValidFrom is not null || r.ValidUntil is not null)
        {
            _boundedLiveCount += delta;
        }
    }

    /// <summary>The co-activation boost of a record that has direct (lexical) evidence is at most <see cref="MemoryOptions.GraphBoostCap"/> of it.</summary>
    private double CapGraphBoost(double boostedScore, double lexicalScore) =>
        _options.GraphBoostCap < 0 ? boostedScore : Math.Min(boostedScore, lexicalScore * (1.0 + _options.GraphBoostCap));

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
            return new MemoryRecallResult(query, [], [], Weak: true, TotalSearched: 0, Math.Round(sw.Elapsed.TotalMilliseconds, 3), PromptInjectionNotice, emptyWarn);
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
            var (rawScored, rawWeak) = ScoreScopedDirect(query, scopedKindFiltered, candidateTop, searchOpts);
            lexicalWeak = rawWeak;
            scored = new List<OverrideCandidate>(rawScored.Count);
            foreach (var match in rawScored)
            {
                var rec = match.Rec;
                var recencyFactor = 1.0 + 0.02 * ((double)rec.Seq / maxSeq);
                var confFactor = 0.96 + 0.04 * (Math.Clamp(rec.Confidence, 0, 100) / 100.0);
                scored.Add(new OverrideCandidate(rec, match.Score * recencyFactor * confFactor, rec.Text, Mode, Analysis(rec)));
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
        if (_options.EnableGraphRecall && MemoryGraphIndex.HasAnyMatchingEntity(query, _knownEntityNames))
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
                var queryEntities = scopedGraph.ExtractQueryEntities(query);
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
                        seq => scopedMap.TryGetValue(seq, out var rec) && MatchesScopeKind(rec, scope, kind) ? rec : null,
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

                        // Ranked highest first, so the first score is the maximum (as Values.Max() was).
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
                                scored.Add(new OverrideCandidate(gRec, graphCandidateScore, gRec.Text, Mode, Analysis(gRec)));
                                graphActivated = true;
                            }
                        }
                    }
                }
            }
        }

        ApplyTimeIntent(scored, query, at);
        var kept = ResolveOverrideCandidates(scored);

        var finalHits = BuildFinalHits(kept, top);

        var weak = !graphActivated && ComputeWeakFromLexicalFlag(query, finalHits, lexicalWeak);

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
            var newestTraps = TopSorted(scopeTraps, TrapsShown + shownIds.Count, static (a, b) => b.Seq.CompareTo(a.Seq));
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

    public IReadOnlyList<(MemoryRecord Record, string Status)> List(string? scope = null, string? kind = null, bool includeAll = false, int top = 200)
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
                        (scope is null || r.Scope.Length == 0 || string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)) &&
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
                    .Where(r => IsLiveAt(r, now) && (scope is null || r.Scope.Length == 0 || string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)))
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
        catch
        {
            // Dispose must not throw
        }

        CloseSnapHandle();
        DisposeScopedIndexes();
        _search?.Dispose();
        _rwLock.Dispose();
    }

    /// <summary>Runs the tokenizer and the duplicate/contradiction comparison once on two throw-away records.</summary>
    private static void WarmRankingCode()
    {
        _ = TextAnalyzer.Tokens(WarmText);
        var a = new OverrideCandidate(new MemoryRecord { Seq = 1, Text = WarmText, Entities = ["CheckoutService", "LedgerWriter"] }, 1.0, "");
        var b = new OverrideCandidate(new MemoryRecord { Seq = 2, Text = WarmText + " not", Entities = ["LedgerWriter"] }, 1.0, "");
        _ = LexicalContradictionDetector.Classify(a.Prepared, b.Prepared);
        _ = IsSameSlotUpdate(a, b);
    }

    private static int _warmupStarted;

    // Ordinary record-like text (words, digits, an identifier, a hash sign, a hyphenated word) with no secret in it.
    private const string WarmText = "CheckoutService in Module17 retries dead-letter queue batches after 503 responses via LedgerWriter endpoint #00017, see contract 12.";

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
            catch
            {
                // a warm-up only
            }
        })
        { IsBackground = true }.Start();
    }

    private void LoadAndSync()
    {
        LastOpenWalFramesRead = 0;

        // The WAL length and mtime are read on a short worker while this thread reads the snapshot header: the first
        // FileSystemInfo timestamp in a process initializes the local time zone (about 2.5 ms), which nothing else waits for.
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
            // Chain-head verification rationale (Item A):
            // Each WAL frame stores SHA256(prevHash || payload)[..16], chaining transitively back to
            // frame 0. An attacker who edits an earlier frame and recomputes every following hash alters
            // the final frame's hash (LastHash), while an un-rechained in-place edit changes the WAL
            // mtime (or fails full chain verification on scan). Reading ONLY the boundary frame at
            // LastFrameOffset lets Open() verify integrity with a single frame read on untouched stores
            // (and single-frame verification before tail scanning on appends) while falling back to a
            // full verified scan whenever any mismatch is detected.
            if (walLen == meta.WalLength && walMtime == meta.WalMtimeTicks)
            {
                var expectedEnd = walLen - meta.TailBytes;
                var expectedSeq = meta.BadCount == 0 ? meta.NextSeq - 1 : -1;
                if (_wal.VerifyFrameAt(meta.LastFrameOffset, expectedEnd, expectedSeq, meta.PrevOfLastHash, meta.LastHash, out var boundaryReads))
                {
                    LastOpenWalFramesRead = boundaryReads;
                    _trustLen = walLen;
                    _trustMtime = walMtime;
                    HydrateFromSnapshotMetadata(meta, snapHandle!);
                    return;
                }
            }

            // Growth since the snapshot (item 45): the tail is scanned and the prefix trusted ONLY when the WAL's length
            // and mtime equal the seal this engine (or another engine, under the WAL lock) wrote after its last append,
            // i.e. the growth was ours. A same-size in-place edit of an earlier frame changes the mtime, so it fails
            // this test and falls through to the full verified scan below. The threat model is at WalSeal in MemoryWalStore.
            if (walLen > meta.WalLength && meta.TailBytes == 0 && meta.BadCount == 0 && meta.WalLength >= 12
                && _wal.TryReadSeal(out var seal) && seal.Length == walLen && seal.MtimeTicks == walMtime)
            {
                var expectedSeq = meta.NextSeq - 1;
                if (_wal.VerifyFrameAt(meta.LastFrameOffset, meta.WalLength, expectedSeq, meta.PrevOfLastHash, meta.LastHash, out var boundaryReads)
                    && _wal.ScanFromDetailed(meta.WalLength, meta.NextSeq, meta.LastHash) is var tailScan
                    && tailScan.LastFrameOffset == seal.LastFrameOffset
                    && tailScan.LastHash.AsSpan().SequenceEqual(seal.LastHash))
                {
                    var (tailRecs, tailProbs, endSeq, tailBytes, tailHash, _, tailLastOffset, tailPrevOfLast, tailReads) = tailScan;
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

        var (records, problems, total, scanTailBytes, lastHash, lastFrameOffset, prevOfLastHash, fullReads) = _wal.ScanDetailed();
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

    // Seal bookkeeping for this engine's own WAL writes (item 45). The engine only seals when the WAL is exactly the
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
    /// Whether a write must first look for torn trailing bytes (<see cref="MemoryWalStore.RepairTail"/> reads the whole WAL).
    /// Not when the WAL is exactly the state this engine verified or wrote itself (<paramref name="sealOk"/>: same length
    /// and last-write time as after its last verified scan or own append, checked under the WAL lock) and that state
    /// had no torn tail: every frame of it was verified or written whole, so the scan would find nothing to repair.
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
                MemorySnapshotCodec.ReadScopeChunk(_snapHandle, _snapMeta, gChunk, _bySeq, _snapPreEntities, _replaced, loaded, out var gh);
                SnapshotRecordsHydratedCount += gh;
            }

            if (needScope && _snapMeta.ScopeDirectory.TryGetValue(scope, out var sChunk))
            {
                MemorySnapshotCodec.ReadScopeChunk(_snapHandle, _snapMeta, sChunk, _bySeq, _snapPreEntities, _replaced, loaded, out var sh);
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
                var allSnap = MemorySnapshotCodec.ReadAllRecords(handle, meta, ref _snapRecIndex, _bySeq, out var newlyHydrated);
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
            // The snapshot is stamped with the WAL state this engine VERIFIED or wrote itself (item 45), never with a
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
            IncrementalSearchStore search;
            try
            {
                search = IncrementalSearchStore.OpenOrCreate(_searchDir, BuildSearchOptions(_options));
            }
            catch (InvalidDataException)
            {
                // The search folder is derived data (rebuilt from the WAL records below). One this build cannot read, such
                // as a newer index format written by a later build or a damaged segment, is dropped and rebuilt instead
                // of failing every recall.
                Directory.Delete(_searchDir, recursive: true);
                Directory.CreateDirectory(_searchDir);
                search = IncrementalSearchStore.OpenOrCreate(_searchDir, BuildSearchOptions(_options));
                _forceSearchRebuild = true;
            }

            search.AutoFlushThreshold = Math.Max(1, _options.AutoFlushThreshold);

            var (syncedSeq, syncedModelId) = ReadSyncMeta();
            var curModelId = CurrentModelId();
            var maxAllSeq = _allRecords.Count > 0 ? _allRecords[^1].Seq : -1;

            var needFullRebuild =
                _forceSearchRebuild ||
                !string.Equals(syncedModelId, curModelId, StringComparison.Ordinal) ||
                (_allRecords.Count > 0 && syncedSeq < 0) ||
                (maxAllSeq >= 0 && syncedSeq > maxAllSeq) ||
                (_liveBySeq.Count > 0 && search.Count == 0);

            if (needFullRebuild)
            {
                _forceSearchRebuild = false;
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
                    var docs = _liveBySeq.Values.SelectMany(IndexDocuments).ToList();
                    search.BulkUpsert(docs);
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
                    if (_liveBySeq.ContainsKey(r.Seq)) batch.AddRange(IndexDocuments(r));
                }

                if (toDelete.Count > 0) search.DeleteBatch(toDelete);
                if (batch.Count > 0) search.BulkUpsert(batch);
                else search.Flush();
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

            GraphLoadOrBuildCount++;
            var curWalLen = _wal.CurrentLength;
            var curWalMtime = _wal.CurrentMtimeTicks;
            var loaded = false;
            var needSave = false;

            if (_badCount == 0 && MemoryGraphCodec.TryRead(_wal.GraphPath, out var gs))
            {
                if (gs.WalLength == curWalLen &&
                    gs.WalMtimeTicks == curWalMtime &&
                    gs.LastHash.AsSpan().SequenceEqual(_lastHash) &&
                    gs.NextSeq == _nextExpectedSeq)
                {
                    _graph.LoadCompact(gs.Records);
                    loaded = true;
                }
                else if (gs.WalLength > 12 &&
                         gs.WalLength <= curWalLen &&
                         gs.NextSeq > 0 &&
                         gs.NextSeq <= _nextExpectedSeq &&
                         GetRecordBySeq(gs.NextSeq - 1) is { } boundaryRec &&
                         string.Equals(boundaryRec.Hash, Convert.ToHexString(gs.LastHash).ToLowerInvariant(), StringComparison.Ordinal))
                {
                    _graph.LoadCompact(gs.Records);
                    if (_lazyFromSnap && gs.NextSeq < (_nextExpectedSeq - _tailAppendedRecords.Count))
                    {
                        EnsureAllRecordsLoaded();
                    }

                    var tailSource = _lazyFromSnap ? _tailAppendedRecords : _allRecords;
                    foreach (var r in tailSource)
                    {
                        if (r.Seq < gs.NextSeq) continue;
                        if (r.Supersedes >= 0) _graph.RemoveRecord(r.Supersedes);
                        if (!_replaced.ContainsKey(r.Seq) && r.Kind != MemoryKinds.Retract) _graph.IndexRecord(r);
                    }

                    loaded = true;
                    needSave = true;
                }
            }

            if (!loaded)
            {
                EnsureAllRecordsLoaded();
                foreach (var rec in _liveBySeq.Values)
                {
                    _graph.IndexRecord(rec);
                }

                needSave = _badCount == 0;
            }

            _knownEntityNames.Clear();
            foreach (var e in _graph.KnownEntityNames)
            {
                _knownEntityNames.Add(e);
            }

            if (needSave)
            {
                SaveGraphCache();
            }

            Volatile.Write(ref _graphBuilt, true);
        }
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

                if (_dedupIndex.TryGetValue((superseded.Scope.ToLowerInvariant(), NormText(superseded.Text)), out var dseq) && dseq == superseded.Seq)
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
                (scope.Length == 0 || r.Scope.Length == 0 || string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)));

            candidates = sr.Hits
                .Select(h => int.TryParse(h.Document.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && _liveBySeq.TryGetValue(id, out var r) ? r : null)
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
        var mine = ReferenceEquals(detector, LexicalContradictionDetector.Instance) ? new LexicalContradictionDetector.PreparedText(text) : null;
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
                // (two ANDs) before the token count; otherwise the count-only early exits run first (as before the
                // prefilter). The signature is made the second time a record passes them: it pays off only for a record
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
                         (an.NoteEarlyPass() && !LexicalContradictionDetector.PolaritySignature.MayContradict(mySig, an.Polarity)))
                {
                    continue;
                }

                relation = LexicalContradictionDetector.Classify(mine, new LexicalContradictionDetector.PreparedText(r.Text, new HashSet<string>(tokens, StringComparer.Ordinal)));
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
                (scope.Length == 0 || r.Scope.Length == 0 || string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)));

            pool = sr.Hits
                .Select(h => int.TryParse(h.Document.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && _liveBySeq.TryGetValue(id, out var r) ? r : null)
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
            ? (tier == 2 ? SimilarFromTable(scope, mine, supersedes, clashSeqs, now) : null) ?? ScanSimilarById(pool, mine)
            : SimilarByStrings(pool, mine);
        if (!useSearch && ScanCandidates(scope) >= ScanMinCandidates) NoteBigScan(scope);

        return similar
            .OrderByDescending(static x => x.Share)
            .ThenByDescending(static x => x.Record.Seq)
            .Take(3)
            .Select(static x => x.Record)
            .ToList();
    }

    /// <summary>The similar loop of <c>FindSimilar</c> on string sets (the search path's 8 candidates; the reference for the id scans).</summary>
    private List<(MemoryRecord Record, double Share)> SimilarByStrings(IEnumerable<MemoryRecord> pool, HashSet<string> mine)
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

    private bool ComputeWeakFromLexicalFlag(string query, List<MemoryHit> hits, bool lexicalWeak)
    {
        if (hits.Count == 0) return true;

        var topRec = hits[0].Record;
        var lexicalCov = ComputeLexicalCoverage(query, topRec, Mode);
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
                // A fused score alone is not evidence. Semantic similarity decides when the hit shares no query
                // term (pure paraphrase) or when lexical overlap is substantial. A hit that shares only a stray
                // word or two while missing nearly every other query term is a topical lure (same "warehouse",
                // different subject): there the lexical side disagrees, so the semantic score must clear a higher bar.
                var need = _options.SemanticStrongThreshold;
                if (lexicalCov > 0 && lexicalCov < _options.LexicalAgreementFloor)
                {
                    need += _options.LexicalDisagreementMargin;
                }

                return cos < need;
            }
        }

        return lexicalWeak;
    }

    /// <summary>One scoped BM25F candidate (a class, so the cold path uses shared generic code).</summary>
    private sealed class ScopedMatch(MemoryRecord rec, int[] tf0, int[] tf1, int[] tf2, int len0, int len1, int len2, double exactBonus, int matchedDistinct)
    {
        public MemoryRecord Rec { get; } = rec;
        public int[] Tf0 { get; } = tf0;
        public int[] Tf1 { get; } = tf1;
        public int[] Tf2 { get; } = tf2;
        public int Len0 { get; } = len0;
        public int Len1 { get; } = len1;
        public int Len2 { get; } = len2;
        public double ExactBonus { get; } = exactBonus;
        public int MatchedDistinct { get; } = matchedDistinct;
        public double Score { get; set; }
    }

    /// <summary>The tokens of one word: how many, and the query-term index of each one that matches the query.</summary>
    private sealed class WordMatch(int count, int[] queryIdx)
    {
        public int Count { get; } = count;
        public int[] QueryIdx { get; } = queryIdx;
    }

    private static (List<ScopedMatch> Hits, bool Weak) ScoreScopedDirect(
        string query,
        IReadOnlyList<MemoryRecord> candidates,
        int candidateTop,
        SearchOptions opts)
    {
        var mode = opts.Analyzer;
        var qTokens = TextAnalyzer.Tokens(query, opts.Normalize, mode);
        if (qTokens.Count == 0 || candidates.Count == 0)
        {
            return ([], true);
        }

        var qStems = new List<string>(qTokens.Count);
        var qSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, norm) in qTokens)
        {
            if (qSeen.Add(norm)) qStems.Add(norm);
        }

        var m = qStems.Count;
        if (m == 0) return ([], true);

        var qLookup = m > 6 ? new Dictionary<string, int>(m, StringComparer.Ordinal) : null;
        if (qLookup is not null)
        {
            for (var i = 0; i < m; i++) qLookup[qStems[i]] = i;
        }

        var qLower = opts.Exact ? query.Trim().ToLowerInvariant() : "";
        var qRawWords = opts.Exact && m > 1
            ? TextAnalyzer.Words(query, mode).Select(static w => w.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray()
            : [];

        var df = new int[m];
        long sumLen0 = 0, sumLen1 = 0, sumLen2 = 0;
        var matched = new List<ScopedMatch>(Math.Min(candidates.Count, 128));

        var scratchTf0 = new int[m];
        var scratchTf1 = new int[m];
        var scratchTf2 = new int[m];
        var matchedFlag = new bool[m];

        // The same tokens as TextAnalyzer.Tokens(text, normalize: true) (words, then identifier parts, then the joined
        // form), but each distinct word is split, stemmed and matched against the query once per call, and words are
        // looked up as spans: a scope repeats a small vocabulary, so most words cost one hash lookup, no allocation.
        Dictionary<string, WordMatch>? wordCache = null;
        Dictionary<string, WordMatch>.AlternateLookup<ReadOnlySpan<char>> wordLookup = default;

        int FindQueryStem(string norm)
        {
            if (qLookup is not null)
            {
                return qLookup.TryGetValue(norm, out var found) ? found : -1;
            }

            for (var k = 0; k < m; k++)
            {
                if (string.Equals(qStems[k], norm, StringComparison.Ordinal)) return k;
            }

            return -1;
        }

        WordMatch AnalyzeWord(string word)
        {
            var parts = TextAnalyzer.Parts(word);
            var queryIdx = new List<int>(2);
            var count = 0;
            foreach (var part in parts)
            {
                var lower = TextAnalyzer.Lower(part, mode);
                if (TextAnalyzer.IsStopWord(lower)) continue;
                count++;
                var qi = FindQueryStem(TextAnalyzer.Stem(lower, mode));
                if (qi >= 0) queryIdx.Add(qi);
            }

            if (parts.Count > 1)
            {
                count++;
                var qi = FindQueryStem(TextAnalyzer.Stem(TextAnalyzer.Norm(word, mode), mode));
                if (qi >= 0) queryIdx.Add(qi);
            }

            return new WordMatch(count, queryIdx.ToArray());
        }

        void CountField(string text, int[] dest, ref int totalLen)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (opts.Normalize)
            {
                if (wordCache is null)
                {
                    wordCache = new Dictionary<string, WordMatch>(256, StringComparer.Ordinal);
                    wordLookup = wordCache.GetAlternateLookup<ReadOnlySpan<char>>();
                }

                // Text with letters the script rules act on (Greek and beyond: CJK, Georgian) takes the analyzer's own word
                // scan; Latin and Cyrillic text keeps the span fast path below, which gives the same words.
                if (mode != AnalyzerMode.None && text.AsSpan().ContainsAnyExceptInRange('\0', 'ͯ'))
                {
                    foreach (var w in TextAnalyzer.Words(text, mode))
                    {
                        if (!wordCache.TryGetValue(w, out var wmScript))
                        {
                            wmScript = AnalyzeWord(w);
                            wordCache[w] = wmScript;
                        }

                        totalLen += wmScript.Count;
                        foreach (var qi in wmScript.QueryIdx)
                        {
                            dest[qi]++;
                            matchedFlag[qi] = true;
                        }
                    }

                    return;
                }

                // Word boundaries exactly as TextAnalyzer.Words.
                var start = -1;
                for (var i = 0; i <= text.Length; i++)
                {
                    var c = i < text.Length ? text[i] : ' ';
                    var inner = c is '.' or '_' or '#' or '-' && start >= 0 && i + 1 < text.Length && char.IsLetterOrDigit(text[i + 1]);
                    if (char.IsLetterOrDigit(c) || inner)
                    {
                        if (start < 0) start = i;
                        continue;
                    }

                    if (start >= 0)
                    {
                        var span = text.AsSpan(start, i - start);
                        if (!wordLookup.TryGetValue(span, out var wm))
                        {
                            wm = AnalyzeWord(span.ToString());
                            wordLookup[span] = wm;
                        }

                        totalLen += wm.Count;
                        foreach (var qi in wm.QueryIdx)
                        {
                            dest[qi]++;
                            matchedFlag[qi] = true;
                        }

                        start = -1;
                    }
                }

                return;
            }

            var toks = TextAnalyzer.Tokens(text, opts.Normalize, mode);
            totalLen += toks.Count;
            foreach (var (_, norm) in toks)
            {
                var qi = -1;
                if (qLookup is not null)
                {
                    if (!qLookup.TryGetValue(norm, out qi)) continue;
                }
                else
                {
                    for (var k = 0; k < m; k++)
                    {
                        if (string.Equals(qStems[k], norm, StringComparison.Ordinal))
                        {
                            qi = k;
                            break;
                        }
                    }

                    if (qi < 0) continue;
                }

                dest[qi]++;
                matchedFlag[qi] = true;
            }
        }

        foreach (var rec in candidates)
        {
            Array.Clear(scratchTf0);
            Array.Clear(scratchTf1);
            Array.Clear(scratchTf2);
            Array.Clear(matchedFlag);

            int l0 = 0, l1 = 0, l2 = 0;
            if (opts.Fields)
            {
                CountField(rec.Text, scratchTf0, ref l0);
                CountField(rec.Scope, scratchTf1, ref l1);
                foreach (var e in rec.Entities) CountField(e, scratchTf1, ref l1);
                CountField(rec.Kind, scratchTf1, ref l1);
                foreach (var t in rec.Tags) CountField(t, scratchTf1, ref l1);
                CountField(rec.Why, scratchTf2, ref l2);
            }
            else
            {
                CountField(rec.Text, scratchTf0, ref l0);
                CountField(rec.Scope, scratchTf0, ref l0);
                foreach (var e in rec.Entities) CountField(e, scratchTf0, ref l0);
                CountField(rec.Kind, scratchTf0, ref l0);
                foreach (var t in rec.Tags) CountField(t, scratchTf0, ref l0);
                CountField(rec.Why, scratchTf0, ref l0);
            }

            sumLen0 += l0;
            sumLen1 += l1;
            sumLen2 += l2;

            var distinctHit = 0;
            for (var qi = 0; qi < m; qi++)
            {
                if (matchedFlag[qi])
                {
                    df[qi]++;
                    distinctHit++;
                }
            }

            if (distinctHit == 0) continue;

            double exactBonus = 0;
            if (opts.Exact && qLower.Length > 0)
            {
                if (rec.Text.Contains(qLower, StringComparison.OrdinalIgnoreCase) ||
                    rec.Why.Contains(qLower, StringComparison.OrdinalIgnoreCase) ||
                    rec.Scope.Contains(qLower, StringComparison.OrdinalIgnoreCase))
                {
                    exactBonus += opts.ExactQuery;
                }

                if (qRawWords.Length > 0)
                {
                    var exactWordsHit = 0;
                    foreach (var w in qRawWords)
                    {
                        if (rec.Text.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                            rec.Scope.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                            rec.Entities.Any(e => e.Equals(w, StringComparison.OrdinalIgnoreCase)))
                        {
                            exactWordsHit++;
                        }
                    }

                    exactBonus += exactWordsHit * opts.ExactWord;
                }
            }

            matched.Add(new ScopedMatch(rec, (int[])scratchTf0.Clone(), (int[])scratchTf1.Clone(), (int[])scratchTf2.Clone(), l0, l1, l2, exactBonus, distinctHit));
        }

        if (matched.Count == 0) return ([], true);

        double n = candidates.Count;
        var avg0 = Math.Max(1.0, sumLen0 / n);
        var avg1 = Math.Max(1.0, sumLen1 / n);
        var avg2 = Math.Max(1.0, sumLen2 / n);
        var idf = new double[m];
        for (var qi = 0; qi < m; qi++)
        {
            idf[qi] = Math.Log(1.0 + (n - df[qi] + 0.5) / (df[qi] + 0.5));
        }

        var k1 = opts.K1;
        foreach (var c in matched)
        {
            var score = c.ExactBonus;
            for (var qi = 0; qi < m; qi++)
            {
                double normTf = 0;
                if (c.Tf0[qi] > 0) normTf += opts.TitleWeight * c.Tf0[qi] / (1.0 - opts.TitleB + opts.TitleB * (c.Len0 / avg0));
                if (c.Tf1[qi] > 0) normTf += opts.KeysWeight * c.Tf1[qi] / (1.0 - opts.KeysB + opts.KeysB * (c.Len1 / avg1));
                if (c.Tf2[qi] > 0) normTf += opts.BodyWeight * c.Tf2[qi] / (1.0 - opts.BodyB + opts.BodyB * (c.Len2 / avg2));
                if (normTf > 0)
                {
                    score += idf[qi] * ((normTf * (k1 + 1.0)) / (normTf + k1));
                }
            }

            c.Score = score;
        }

        // Same items and order as OrderByDescending(Score).ThenBy(Seq).Take(candidateTop).
        var topHits = TopSorted(matched, candidateTop, static (a, b) =>
        {
            var c = b.Score.CompareTo(a.Score);
            return c != 0 ? c : a.Rec.Seq.CompareTo(b.Rec.Seq);
        });

        var topCov = topHits[0].MatchedDistinct / (double)m;
        var weak = topHits[0].Score < opts.WeakScore && topCov < opts.WeakCoverage;
        return (topHits, weak);
    }

    private bool ComputeWeak(string query, List<MemoryHit> hits, SearchResult sr) =>
        ComputeWeakFromLexicalFlag(query, hits, sr.Weak);

    private static double ComputeLexicalCoverage(string query, MemoryRecord rec, AnalyzerMode mode)
    {
        var qTerms = TextAnalyzer.Terms(query, true, mode).ToArray();
        if (qTerms.Length == 0)
        {
            qTerms = TextAnalyzer.Words(query, mode).Select(w => TextAnalyzer.Norm(w, mode)).Where(static w => w.Length > 0).ToArray();
        }

        if (qTerms.Length == 0) return 0.0;

        var docTerms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in TextAnalyzer.Terms(rec.Text, true, mode)) docTerms.Add(t);
        foreach (var t in TextAnalyzer.Terms(rec.Why, true, mode)) docTerms.Add(t);
        foreach (var t in TextAnalyzer.Terms(rec.Scope, true, mode)) docTerms.Add(t);
        foreach (var e in rec.Entities)
        {
            foreach (var t in TextAnalyzer.Terms(e, true, mode)) docTerms.Add(t);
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

    /// <summary>
    /// Query expansion along entity links, for a query that names no known entity: the entities of the best hits seed the
    /// graph's activation, and the records it reaches that the direct pass did not find join the list, scored below the
    /// best direct hit by <see cref="MemoryOptions.ExpansionWeight"/>. Records already found keep their score.
    /// </summary>
    private void ExpandAlongEntities(
        List<(MemoryRecord Record, double Score, string Snippet)> scored,
        DateTime at,
        string? scope,
        string? kind,
        int maxSeq)
    {
        EnsureGraphBuilt();
        if (_graph.EntityCount == 0) return;

        var seeds = scored
            .OrderByDescending(static s => s.Score)
            .Take(Math.Max(1, _options.ExpansionSeeds))
            .Select(static s => s.Record.Seq)
            .ToList();
        var anchor = scored.Max(static s => s.Score);
        var activation = _graph.SpreadActivation(
            [],
            seeds,
            seq => _liveBySeq.TryGetValue(seq, out var rec) && IsLiveAt(rec, at) && MatchesScopeKind(rec, scope, kind) ? rec : null,
            trapIntent: false);
        if (activation.Count == 0) return;

        var have = new HashSet<int>(scored.Select(static s => s.Record.Seq));
        var maxGraph = Math.Max(1e-9, activation.Values.Max());
        var added = 0;
        foreach (var (seq, raw) in activation.OrderByDescending(static kv => kv.Value).ThenByDescending(static kv => kv.Key))
        {
            if (added >= _options.ExpansionMax) break;
            if (have.Contains(seq) || !_liveBySeq.TryGetValue(seq, out var rec)) continue;
            var recency = 1.0 + 0.02 * ((double)rec.Seq / maxSeq);
            var conf = 0.96 + 0.04 * (Math.Clamp(rec.Confidence, 0, 100) / 100.0);
            scored.Add((rec, anchor * _options.ExpansionWeight * (raw / maxGraph) * recency * conf, rec.Text));
            added++;
        }
    }

    /// <summary>How this engine's search index analyzes text; memory's own matching (overlap, coverage, contradiction) follows it.</summary>
    private AnalyzerMode Mode => _options.SearchOptions.Analyzer;

    private SearchOptions BuildSearchOptions(MemoryOptions options) =>
        options.SearchOptions with { Reranker = null };

    // The sync stamp names everything that changes what the persistent index holds, so a store indexed under other
    // settings (or by an older exe, which wrote no extraction stamp) is re-indexed once.
    private string CurrentModelId() =>
        (_options.SearchOptions.Embedder?.ModelId ?? "") +
        (_options.ExtractAtAdd ? "|x" + TextExtractor.Version.ToString(CultureInfo.InvariantCulture) + (_options.IndexEntities ? "e" : "") + (_options.ExtractedKeysLexicalOnly ? "l" : "") : "") +
        (_options.IndexFacts ? "|f" + _options.FactMinChars.ToString(CultureInfo.InvariantCulture) : "");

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

    /// <summary>The persistent-index document of a record: <see cref="ToSearchDocument(MemoryRecord, string)"/> plus the extracted entity and date keys.</summary>
    private SearchDocument IndexDocument(MemoryRecord r)
    {
        if (!_options.ExtractAtAdd) return ToSearchDocument(r, "");
        var keys = ExtractedKeys(r);
        if (!_options.ExtractedKeysLexicalOnly) return ToSearchDocument(r, keys);
        var doc = ToSearchDocument(r, "");
        return keys.Length == 0 ? doc : new SearchDocument
        {
            Id = doc.Id,
            Kind = doc.Kind,
            Title = doc.Title,
            Open = doc.Open,
            TitleIsName = doc.TitleIsName,
            Keys = doc.Keys,
            LexicalKeys = keys,
            Body = doc.Body,
            Shown = doc.Shown,
            Names = doc.Names,
            Tags = doc.Tags,
            TimestampUtc = doc.TimestampUtc,
        };
    }

    /// <summary>
    /// Entities and date tokens found in the record's text (see <see cref="TextExtractor"/>), dates resolved against the
    /// record's own timestamp. Derived, never stored. Dropped as a whole when the redactor sees a secret in it.
    /// </summary>
    private string ExtractedKeys(MemoryRecord r)
    {
        var keys = TextExtractor.IndexKeys(r.Text, TextExtractor.ReferenceDay(r.TimestampUtc), _options.IndexEntities);
        return keys.Length == 0 || _options.Redactor.FindFirst(keys) is not null ? "" : keys;
    }

    /// <summary>
    /// Extra index documents for a long record, one per atomic fact (sentence group), id "seq:k". They only widen what a
    /// query can match; a hit on one counts for its parent record (see <see cref="ParentSeq"/>).
    /// </summary>
    private IEnumerable<SearchDocument> FactDocuments(MemoryRecord r)
    {
        if (!_options.IndexFacts || r.Text.Length < _options.FactMinChars) yield break;
        var k = 0;
        foreach (var fact in TextExtractor.SplitFacts(r.Text))
        {
            yield return new SearchDocument
            {
                Id = r.Id + ":" + (k++).ToString(CultureInfo.InvariantCulture),
                Kind = r.Kind,
                Title = fact,
                Open = "",
                TitleIsName = false,
                Keys = "",
                Body = "",
                Shown = fact,
                Names = [],
                Tags = [],
            };
        }
    }

    private IEnumerable<SearchDocument> IndexDocuments(MemoryRecord r)
    {
        yield return IndexDocument(r);
        foreach (var f in FactDocuments(r)) yield return f;
    }

    /// <summary>The record seq of an index document id: "12" or the fact id "12:3". False for anything else.</summary>
    internal static bool ParentSeq(string docId, out int seq)
    {
        // The plain record id first: it is the only shape unless fact documents are indexed.
        if (int.TryParse(docId, NumberStyles.None, CultureInfo.InvariantCulture, out seq)) return true;
        var colon = docId.IndexOf(':');
        return colon > 0 && int.TryParse(docId.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out seq);
    }

    internal static SearchDocument ToSearchDocument(MemoryRecord r) => ToSearchDocument(r, "");

    internal static SearchDocument ToSearchDocument(MemoryRecord r, string extraKeys) => new()
    {
        Id = r.Id,
        Kind = r.Kind,
        Title = r.Text,
        Open = "",
        TitleIsName = false,
        Keys = string.Join(' ', new[] { r.Scope }.Concat(r.Entities).Append(r.Kind).Concat(r.Tags).Append(extraKeys).Where(static s => s.Length > 0)),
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

    /// <summary>
    /// One candidate in contradiction/slot-update resolution; caches the per-record text analysis so the
    /// pairwise comparisons tokenize each record once instead of once per pair.
    /// </summary>
    private sealed class OverrideCandidate(MemoryRecord record, double score, string snippet, AnalyzerMode mode = AnalyzerMode.None, RecordAnalysis? analysis = null)
    {
        private LexicalContradictionDetector.PreparedText? _prepared;
        private HashSet<string>? _terms;

        public MemoryRecord Record { get; } = record;

        public double Score { get; set; } = score;

        public string Snippet { get; } = snippet;

        public List<int> Overrides { get; } = [];

        /// <summary>The claim tokens as ids local to one resolution (see ResolveOverrideCandidates), or null.</summary>
        public int[]? ClaimIds;

        public string[]? ClaimTokens => analysis?.ClaimTokens;

        /// <summary>The polarity signature of the text (kept on the record's analysis), or null without an analysis.</summary>
        public LexicalContradictionDetector.PolaritySignature? Polarity => analysis?.Polarity;

        public LexicalContradictionDetector.PreparedText Prepared => _prepared ??= analysis is not null
            ? new LexicalContradictionDetector.PreparedText(Record.Text, new HashSet<string>(analysis.ClaimTokens, StringComparer.Ordinal))
            : new LexicalContradictionDetector.PreparedText(Record.Text);

        public HashSet<string> Terms => _terms ??= analysis is not null
            ? new HashSet<string>(analysis.Terms, StringComparer.Ordinal)
            : TextAnalyzer.Terms(Record.Text, true, mode).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// A record's text analysis for the pairwise checks (contradiction tokens, distinct search terms), computed on first
    /// use and kept in a bounded cache, so repeated adds into one scope and repeated recalls do not tokenize the same
    /// records again. Pure functions of the text (and of the engine's fixed analyzer mode); read only, races are benign.
    /// </summary>
    private sealed class RecordAnalysis(string text, OmlMemoryEngine owner)
    {
        private string[]? _claimTokens;
        private string[]? _terms;

        public string Text { get; } = text;

        /// <summary>The members of the contradiction detector's token set of the text (distinct).</summary>
        public string[] ClaimTokens => _claimTokens ??= [.. owner.PrepareClaim(Text).TokenSet];

        /// <summary>The distinct search terms of the text.</summary>
        public string[] Terms => _terms ??= [.. owner.DistinctTerms(Text)];

        private LexicalContradictionDetector.PolaritySignature? _polarity;

        /// <summary>What of the text can take part in a contradiction (antonym sides, negation), from the claim tokens (an immutable object, so the benign race publishes it whole).</summary>
        public LexicalContradictionDetector.PolaritySignature Polarity =>
            _polarity ??= LexicalContradictionDetector.Signature(ClaimTokens, Text);

        /// <summary>The signature if it is already made, else null (nothing is computed).</summary>
        public LexicalContradictionDetector.PolaritySignature? PolarityIfMade => Volatile.Read(ref _polarity);

        /// <summary>The words as ids for the add-time scans (see OmlMemoryEngine.IdScan.cs).</summary>
        internal RecordIds? Ids;

        private int _earlyPasses;

        /// <summary>Counts a pass of the clash early exits; true from the second one on (then the signature is worth making).</summary>
        public bool NoteEarlyPass() => Interlocked.Increment(ref _earlyPasses) >= 2;
    }

    // Word-level caches behind RecordAnalysis: a word's contradiction tokens and its search terms (parts, stop words,
    // stems) are made once; texts are then split and looked up. Both are pure functions of the word (and of the
    // engine's fixed analyzer mode). They start over when they grow past WordCacheMax distinct words.
    private const int WordCacheMax = 65536;
    private readonly Dictionary<string, string[]> _claimWordCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string[]> _termWordCache = new(StringComparer.Ordinal);

    /// <summary>Same as <c>new PreparedText(text)</c>, with the words' tokens from the word cache.</summary>
    internal LexicalContradictionDetector.PreparedText PrepareClaim(string text)
    {
        HashSet<string> tokens;
        lock (_claimWordCache)
        {
            if (_claimWordCache.Count > WordCacheMax) _claimWordCache.Clear();
            tokens = LexicalContradictionDetector.Tokens(text, _claimWordCache);
        }

        return new LexicalContradictionDetector.PreparedText(text, tokens);
    }

    /// <summary>
    /// The set of <c>TextAnalyzer.Terms(text, true, Mode)</c>: the words found exactly as TextAnalyzer.Words finds them
    /// (the span scan below for text the script rules do not touch, the analyzer's own scan otherwise, as the scoped
    /// scorer does), each word's terms made once as TextAnalyzer.Tokens makes them and kept in the word cache.
    /// </summary>
    internal HashSet<string> DistinctTerms(string text)
    {
        var mode = Mode;
        var set = new HashSet<string>(StringComparer.Ordinal);
        lock (_termWordCache)
        {
            if (_termWordCache.Count > WordCacheMax) _termWordCache.Clear();
            if (mode != AnalyzerMode.None && text.AsSpan().ContainsAnyExceptInRange('\0', 'ͯ'))
            {
                foreach (var w in TextAnalyzer.Words(text, mode))
                {
                    if (!_termWordCache.TryGetValue(w, out var wt))
                    {
                        wt = WordTerms(w, mode);
                        _termWordCache[w] = wt;
                    }

                    foreach (var t in wt) set.Add(t);
                }

                return set;
            }

            var lookup = _termWordCache.GetAlternateLookup<ReadOnlySpan<char>>();
            var start = -1;
            for (var i = 0; i <= text.Length; i++)
            {
                var c = i < text.Length ? text[i] : ' ';
                var inner = c is '.' or '_' or '#' or '-' && start >= 0 && i + 1 < text.Length && char.IsLetterOrDigit(text[i + 1]);
                if (char.IsLetterOrDigit(c) || inner)
                {
                    if (start < 0) start = i;
                    continue;
                }

                if (start >= 0)
                {
                    var span = text.AsSpan(start, i - start);
                    if (!lookup.TryGetValue(span, out var wt))
                    {
                        var w = span.ToString();
                        wt = WordTerms(w, mode);
                        _termWordCache[w] = wt;
                    }

                    foreach (var t in wt) set.Add(t);
                    start = -1;
                }
            }
        }

        return set;
    }

    /// <summary>The terms TextAnalyzer.Tokens(text, normalize: true, mode) makes for one word, in order.</summary>
    private static string[] WordTerms(string word, AnalyzerMode mode)
    {
        var parts = TextAnalyzer.Parts(word);
        var terms = new List<string>(parts.Count + 1);
        foreach (var part in parts)
        {
            var lower = TextAnalyzer.Lower(part, mode);
            if (TextAnalyzer.IsStopWord(lower)) continue;
            terms.Add(TextAnalyzer.Stem(lower, mode));
        }

        if (parts.Count > 1)
        {
            terms.Add(TextAnalyzer.Stem(TextAnalyzer.Norm(word, mode), mode));
        }

        return [.. terms];
    }

    // At most this many records' analyses are kept (a few MB); the cache starts over when it is full.
    /// <summary>A scoped recall's own search index over exactly <see cref="Seqs"/> (in that order), shared by recalls that see the same records.</summary>
    private sealed class ScopedIndexEntry(int[] seqs, ISearchEngine index)
    {
        public int[] Seqs { get; } = seqs;

        public ISearchEngine Index { get; } = index;

        public int Refs { get; set; }

        public bool Evicted { get; set; }
    }

    // The hybrid (or domain-pack) scoped recall builds an index of the scope's records for each query, which embeds
    // every record again. The last few are kept, keyed by the exact record list: the same records in the same order
    // give the same documents and so the same index and the same results; any change to the scope gives a new list.
    private const int ScopedIndexCacheMax = 8;
    private readonly List<ScopedIndexEntry> _scopedIndexes = [];
    private int _scopedIndexBuilds;

    /// <summary>Scoped indexes built so far (tests).</summary>
    internal int ScopedIndexBuilds => Volatile.Read(ref _scopedIndexBuilds);

    private ScopedIndexEntry AcquireScopedIndex(List<MemoryRecord> records, SearchOptions searchOpts)
    {
        var seqs = new int[records.Count];
        for (var i = 0; i < seqs.Length; i++)
        {
            seqs[i] = records[i].Seq;
        }

        lock (_scopedIndexes)
        {
            for (var i = 0; i < _scopedIndexes.Count; i++)
            {
                var e = _scopedIndexes[i];
                if (e.Seqs.AsSpan().SequenceEqual(seqs))
                {
                    _scopedIndexes.RemoveAt(i);
                    _scopedIndexes.Insert(0, e);
                    e.Refs++;
                    return e;
                }
            }
        }

        var docs = new List<SearchDocument>(records.Count);
        foreach (var r in records)
        {
            docs.Add(ToSearchDocument(r));
        }

        ISearchEngine index = searchOpts.Embedder is null
            ? new BaselineSearchIndex(docs, searchOpts)
            : SegmentSearchIndex.Build(docs, searchOpts);
        Interlocked.Increment(ref _scopedIndexBuilds);
        var entry = new ScopedIndexEntry(seqs, index) { Refs = 1 };
        lock (_scopedIndexes)
        {
            _scopedIndexes.Insert(0, entry);
            while (_scopedIndexes.Count > ScopedIndexCacheMax)
            {
                var old = _scopedIndexes[^1];
                _scopedIndexes.RemoveAt(_scopedIndexes.Count - 1);
                old.Evicted = true;
                if (old.Refs == 0)
                {
                    old.Index.Dispose();
                }
            }
        }

        return entry;
    }

    private void ReleaseScopedIndex(ScopedIndexEntry entry)
    {
        lock (_scopedIndexes)
        {
            entry.Refs--;
            if (entry.Evicted && entry.Refs == 0)
            {
                entry.Index.Dispose();
            }
        }
    }

    private void DisposeScopedIndexes()
    {
        lock (_scopedIndexes)
        {
            foreach (var e in _scopedIndexes)
            {
                e.Evicted = true;
                if (e.Refs == 0)
                {
                    e.Index.Dispose();
                }
            }

            _scopedIndexes.Clear();
        }
    }

    // A plain dictionary under a lock (recalls run in parallel under the read lock): it shares its compiled code with
    // the engine's other Dictionary<int, class> maps, which matters for a cold ReadyToRun process. At most this many
    // records' analyses are kept (two small string arrays each, about 9 MB when full, the strings themselves shared
    // through the word caches); the cache starts over when it is full.
    private const int AnalysisCacheMax = 32768;
    private readonly Dictionary<int, RecordAnalysis> _analysis = [];

    private RecordAnalysis Analysis(MemoryRecord r)
    {
        lock (_analysis)
        {
            if (_analysis.TryGetValue(r.Seq, out var a) && ReferenceEquals(a.Text, r.Text))
            {
                return a;
            }

            if (_analysis.Count >= AnalysisCacheMax)
            {
                _analysis.Clear();
            }

            a = new RecordAnalysis(r.Text, this);
            _analysis[r.Seq] = a;
            return a;
        }
    }

    // Apply contradiction override deduplication & knowledge-update slot resolution (newer wins same-entity slot updates).
    private List<(MemoryRecord Record, double Score, string Snippet, List<int> Overrides)> ResolveOverrides(
        List<(MemoryRecord Record, double Score, string Snippet)> scored, string query, DateTime at)
    {
        var candidates = new List<OverrideCandidate>(scored.Count);
        foreach (var s in scored)
        {
            candidates.Add(new OverrideCandidate(s.Record, s.Score, s.Snippet, Mode, Analysis(s.Record)));
        }

        ApplyTimeIntent(candidates, query, at);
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
    /// Time-aware recall: a query that names a time window ("in March", "last week", "before 2021-06-01") or prefers the
    /// newest or oldest record ("latest", "first time") reorders its candidates. Soft multipliers only, so a strong match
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
                        TextExtractor.Dates(r.Text, TextExtractor.ReferenceDay(r.TimestampUtc) ?? DateOnly.FromDateTime(DateTime.UtcNow)).ToArray(), c.Record);
                    var hit = false;
                    foreach (var m in mentioned)
                    {
                        if (intent.Overlaps(m)) { hit = true; break; }
                    }

                    factor *= hit ? _options.TimeMentionBoost : _options.TimeWindowPenalty;
                }
            }

            if (intent.Recency != RecencyPreference.None && days[i] is { } day && lo is { } l0 && hi is { } h0 && h0 > l0)
            {
                var t = (day.DayNumber - l0.DayNumber) / (double)(h0.DayNumber - l0.DayNumber);
                factor *= 1.0 + _options.TimeRecencyStrength * (intent.Recency == RecencyPreference.Newest ? t : 1.0 - t);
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
            hits.Add(new MemoryHit(MaskRecord(k.Record, _options.Redactor), k.Score, k.Overrides.ToArray(), _options.Redactor.Mask(k.Snippet)));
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

        // A long list (a reranking pool) is compared by token ids: the two early exits of Classify (a text longer than a
        // claim; nothing in common), which almost every pair takes, are decided from array reads, and only a pair that
        // passes them goes to Classify. Same pairs, same answers.
        var marks = lexical && bySeqDesc.Length > IdPrefilterMin ? AssignClaimIds(bySeqDesc) : null;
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
                    detector.WindowsOverlap(k.Record.ValidFrom, k.Record.ValidUntil, item.Record.ValidFrom, item.Record.ValidUntil) &&
                    (marks is not null && !MayClassify(k, item, marks, stamp)
                        ? ContradictionRelation.Neutral
                        : lexical
                            ? LexicalContradictionDetector.Classify(k.Prepared, item.Prepared)
                            : detector.Classify(k.Record.Text, item.Record.Text)) == ContradictionRelation.Contradiction)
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
            foreach (var k in kept)
            {
                if (SameScope(k.Record, item.Record) &&
                    detector.WindowsOverlap(k.Record.ValidFrom, k.Record.ValidUntil, item.Record.ValidFrom, item.Record.ValidUntil) &&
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

    /// <summary>Stands in for a search hit's snippet until a hit is shown (compared by reference; never a real snippet).</summary>
    private static readonly string LazySnippet = new("\u0001lazy snippet".AsSpan());

    /// <summary>Lists longer than this compare claim tokens by id before calling Classify.</summary>
    internal static int IdPrefilterMin = 40;

    /// <summary>
    /// Gives each distinct claim token of the candidates an id (local to this call) and sets <see cref="OverrideCandidate.ClaimIds"/>;
    /// returns the mark array (one slot per id) or null when a candidate has no analysis.
    /// </summary>
    private static int[]? AssignClaimIds(OverrideCandidate[] candidates)
    {
        var vocab = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in candidates)
        {
            if (c.ClaimTokens is not { } tokens || c.Polarity is null) return null;
            var ids = new int[tokens.Length];
            for (var i = 0; i < ids.Length; i++)
            {
                if (!vocab.TryGetValue(tokens[i], out var id))
                {
                    id = vocab.Count;
                    vocab[tokens[i]] = id;
                }

                ids[i] = id;
            }

            c.ClaimIds = ids;
        }

        return new int[vocab.Count];
    }

    /// <summary>False when Classify is not Contradiction for the pair (its early exits, or no polarity to clash); <paramref name="marks"/> holds <paramref name="stamp"/> at the ids of <paramref name="item"/>.</summary>
    private static bool MayClassify(OverrideCandidate k, OverrideCandidate item, int[] marks, int stamp)
    {
        var other = k.ClaimIds!;
        var inter = 0;
        foreach (var id in other)
        {
            if (marks[id] == stamp) inter++;
        }

        // The second necessary condition for a Contradiction (an antonym pair across the two texts, or one negated): the
        // add path tests it the same way.
        return LexicalContradictionDetector.PassesEarlyExits(item.ClaimIds!.Length, other.Length, inter) &&
               LexicalContradictionDetector.PolaritySignature.MayContradict(item.Polarity!, k.Polarity!);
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
            return _graph.GetNeighbors(entity, seq => GetLiveRecord(seq) is { } rec && IsLiveAt(rec, at), maxDepth);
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
                var sealOk = BeginOwnWrite();
                var seqBefore = _nextExpectedSeq;
                EnsureAllRecordsLoaded();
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
                        var nextSeq = _nextExpectedSeq;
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

                        (_lastHash, _lastFrameOffset, _prevOfLastHash) = _wal.AppendTracked(canonical, _lastHash);
                        _nextExpectedSeq = canonical.Seq + 1;
                        _snapshotDirty = true;
                        ApplyRecordToState(canonical, updateSearchIndex: true);
                        if (_search is not null) _lastSyncedSeq = canonical.Seq;
                        canonicalSeq = canonical.Seq;
                        totalSuperseded++;

                        for (var ci = 0; ci < cluster.Count - 1; ci++)
                        {
                            var old = cluster[ci];
                            var rSeq = _nextExpectedSeq;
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

                            (_lastHash, _lastFrameOffset, _prevOfLastHash) = _wal.AppendTracked(retractRec, _lastHash);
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

                if (_nextExpectedSeq != seqBefore)
                {
                    SealOwnWrite(sealOk);
                }

                if (!options.DryRun && reported.Count > 0)
                {
                    if (_search is { } s)
                    {
                        _indexEpoch++;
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

    /// <summary>
    /// A placeholder written for an unreadable legacy record. It is not live, but a person may acknowledge it
    /// with <see cref="Retract"/> or annotate/replace it with <c>Add(supersedes: seq)</c> (for example the recovered text).
    /// </summary>
    private static bool IsLegacyTombstone(MemoryRecord r) =>
        string.Equals(r.Method, MemoryWalStore.LegacyTombstoneMethod, StringComparison.Ordinal);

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
        StableId = r.StableId,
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

        var (records, rawProblems, total, tailBytes) = legacy.Scan();
        var probs = rawProblems.Select(static p => new LegacyImportProblem(p.Id, p.What)).ToList();

        // Every place 0..total-1 gets a frame (unreadable ones become tombstones that carry the reason),
        // so a new record can never reuse the number of a lost one, trailing places included.
        var toWrite = MemoryWalStore.LegacyToWalRecords(records, rawProblems, total);

        // Temp file + fsync + atomic move under the WAL lock: no memory.wal, or a complete one.
        MemoryWalStore.InstallAtomically(full, toWrite, overwriteExistingWal);

        return new LegacyImportResult(records.Count, total, probs, tailBytes);
    }

    /// <summary>
    /// Exports every frame (tombstones included) to a git-mergeable JSONL file (one compact JSON line per record,
    /// UTF-8 no BOM). Each line has a stable <c>id</c> and, when it replaces or retracts a record, a
    /// <c>supersedesId</c>; <c>seq</c>/<c>supersedes</c> are the local numbers at export time.
    /// </summary>
    public int ExportJsonl(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrEmpty(path);

        List<MemoryRecord> snapshot;
        _rwLock.EnterReadLock();
        try
        {
            EnsureAllRecordsLoaded();
            // Every frame is exported, legacy-corrupt tombstones included, so numbering and links survive.
            snapshot = _allRecords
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
            var ids = StableRecordIds.AssignUnique(snapshot);
            var idBySeq = new Dictionary<int, string>(snapshot.Count);
            for (var i = 0; i < snapshot.Count; i++) idBySeq[snapshot[i].Seq] = ids[i];

            using (var ms = new MemoryStream(Math.Max(256, snapshot.Count * 200)))
            {
                for (var ri = 0; ri < snapshot.Count; ri++)
                {
                    var r = snapshot[ri];
                    using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
                    {
                        w.WriteStartObject();
                        // "id" and "supersedesId" are the stable references; "seq" and "supersedes" are the
                        // local numbers at export time, kept for readers of the old format and for humans.
                        w.WriteString("id", ids[ri]);
                        if (r.Supersedes >= 0 && idBySeq.TryGetValue(r.Supersedes, out var supId)) w.WriteString("supersedesId", supId);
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
        return ImportJsonlCore([jsonlPath], targetDirectory, overwriteExistingWal, mergeByTimestamp: false);
    }

    /// <summary>
    /// Merges the JSONL exports of several branches into one fresh WAL: the union by stable id (the first copy
    /// of an id wins), ordered by timestamp, with local record numbers assigned on import and every
    /// reference remapped. Returns the number of records written.
    /// </summary>
    public static int MergeJsonl(IReadOnlyList<string> jsonlPaths, string targetDirectory, bool overwriteExistingWal = false)
    {
        ArgumentNullException.ThrowIfNull(jsonlPaths);
        if (jsonlPaths.Count == 0) throw new MemoryException("Give at least one JSONL file to merge.", 2);
        return ImportJsonlCore(jsonlPaths, targetDirectory, overwriteExistingWal, mergeByTimestamp: true);
    }

    private sealed class JsonlLine
    {
        public required MemoryRecord Record { get; init; }
        public required string Id { get; init; }
        public string? SupersedesId { get; init; }
        public int File { get; init; }
        public int Position { get; init; }
        public int NewSeq { get; set; } = -1;
    }

    private static int ImportJsonlCore(IReadOnlyList<string> jsonlPaths, string targetDirectory, bool overwriteExistingWal, bool mergeByTimestamp)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetDirectory);

        var fullDir = Path.GetFullPath(targetDirectory);
        var walPath = MemoryWalStore.WalPathOf(fullDir);
        if (File.Exists(walPath) && !overwriteExistingWal)
        {
            throw new MemoryException($"WAL store already exists at '{walPath}'.", 1, "Pass overwriteExistingWal: true to replace it.");
        }

        // Parse everything first: a bad file must not destroy an existing store.
        var lines = new List<JsonlLine>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        for (var fi = 0; fi < jsonlPaths.Count; fi++)
        {
            var fullJsonl = Path.GetFullPath(jsonlPaths[fi]);
            if (!File.Exists(fullJsonl))
            {
                throw new MemoryException($"JSONL file not found: {fullJsonl}.", 1);
            }

            foreach (var line in ParseJsonlFile(fullJsonl, fi))
            {
                if (seenIds.Add(line.Id)) lines.Add(line);
            }
        }

        // Order: a single file keeps its own order; a merge orders by timestamp (ties: file, then position).
        var ordered = mergeByTimestamp
            ? lines.OrderBy(static l => l.Record.TimestampUtc, StringComparer.Ordinal).ThenBy(static l => l.File).ThenBy(static l => l.Position).ToList()
            : lines;

        // A record must come after the record it replaces: pull a target forward when timestamps (clock skew) disagree.
        var byId = new Dictionary<string, JsonlLine>(lines.Count, StringComparer.Ordinal);
        foreach (var l in lines) byId[l.Id] = l;
        var emitted = new List<JsonlLine>(lines.Count);
        var state = new Dictionary<JsonlLine, byte>(); // 1 = visiting, 2 = done
        foreach (var l in ordered) Emit(l);

        void Emit(JsonlLine start)
        {
            // iterative walk up the supersedes chain to avoid deep recursion on long chains
            var stack = new Stack<JsonlLine>();
            var cur = start;
            while (true)
            {
                if (state.TryGetValue(cur, out var st) && st != 0)
                {
                    break;
                }

                state[cur] = 1;
                stack.Push(cur);
                if (cur.SupersedesId is { } sid && byId.TryGetValue(sid, out var target) && !state.ContainsKey(target))
                {
                    cur = target;
                    continue;
                }

                break;
            }

            while (stack.Count > 0)
            {
                var done = stack.Pop();
                state[done] = 2;
                done.NewSeq = emitted.Count;
                emitted.Add(done);
            }
        }

        var records = new List<MemoryRecord>(emitted.Count);
        foreach (var l in emitted)
        {
            var r = l.Record;
            r.Seq = l.NewSeq;
            // an unresolved reference, a self reference or a cycle is dropped instead of pointing at a wrong record
            r.Supersedes = l.SupersedesId is { } sid && byId.TryGetValue(sid, out var t) && t.NewSeq >= 0 && t.NewSeq < l.NewSeq ? t.NewSeq : -1;
            // keep the id in the WAL only when it differs from the content-derived one
            r.StableId = string.Equals(l.Id, StableRecordIds.Derive(r), StringComparison.Ordinal) ? "" : l.Id;
            records.Add(r);
        }

        MemoryWalStore.InstallAtomically(fullDir, records, overwriteExistingWal);
        return records.Count;
    }

    private static List<JsonlLine> ParseJsonlFile(string fullJsonl, int fileIndex)
    {
        var parsed = new List<MemoryRecord>();
        var explicitIds = new List<string?>();
        var supIds = new List<string?>();
        var oldSeqs = new List<int>();
        var oldSupersedes = new List<int>();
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

            explicitIds.Add(root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null);
            supIds.Add(root.TryGetProperty("supersedesId", out var sidEl) && sidEl.ValueKind == JsonValueKind.String ? sidEl.GetString() : null);
            oldSeqs.Add(root.TryGetProperty("seq", out var seqEl) && seqEl.ValueKind == JsonValueKind.Number ? seqEl.GetInt32() : parsed.Count);
            oldSupersedes.Add(root.TryGetProperty("supersedes", out var supEl) && supEl.ValueKind == JsonValueKind.Number ? supEl.GetInt32() : -1);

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

        // Stable ids: the stored "id" when the line has one (new format), else the content-derived id (old
        // format). Old files reference by local number, so map each line's old number to its id first.
        var ids = StableRecordIds.AssignUnique(parsed, explicitIds);
        var idByOldSeq = new Dictionary<int, string>(parsed.Count);
        for (var i = 0; i < parsed.Count; i++) idByOldSeq.TryAdd(oldSeqs[i], ids[i]);

        var result = new List<JsonlLine>(parsed.Count);
        for (var i = 0; i < parsed.Count; i++)
        {
            var supId = supIds[i];
            if (supId is null && oldSupersedes[i] >= 0 && idByOldSeq.TryGetValue(oldSupersedes[i], out var viaSeq)) supId = viaSeq;
            result.Add(new JsonlLine { Record = parsed[i], Id = ids[i], SupersedesId = supId, File = fileIndex, Position = i });
        }

        return result;
    }

    /// <summary>
    /// Lower-cased, whitespace runs collapsed to one space, no leading or trailing whitespace: the same string as
    /// <c>string.Join(' ', s.ToLowerInvariant().Split(null, RemoveEmptyEntries))</c>. Text that is already in that
    /// shape (single spaces between words, the common case) is returned without splitting and joining it.
    /// </summary>
    internal static string NormText(string s)
    {
        var lower = s.ToLowerInvariant();
        var prevSpace = true; // a leading space is not in the canonical form
        foreach (var c in lower)
        {
            if (char.IsWhiteSpace(c))
            {
                if (c != ' ' || prevSpace)
                {
                    return string.Join(' ', lower.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                }

                prevSpace = true;
            }
            else
            {
                prevSpace = false;
            }
        }

        return prevSpace && lower.Length > 0
            ? string.Join(' ', lower.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            : lower;
    }

    private static HashSet<string> TrapTerms(string text) =>
        TextAnalyzer.Words(text)
            .SelectMany(TextAnalyzer.Parts)
            .Select(static p => p.ToLowerInvariant())
            .Where(static p => !TextAnalyzer.IsStopWord(p))
            .Select(TextAnalyzer.Stem)
            .ToHashSet(StringComparer.Ordinal);
}

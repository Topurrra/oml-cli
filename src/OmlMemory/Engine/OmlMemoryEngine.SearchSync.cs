using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using OmlMemory.Compression;
using OmlMemory.Contradiction;
using OmlMemory.Models;
using OmlMemory.Storage;
using OmlSearch.Index;
using OmlSearch.Models;
using OmlSearch.Text;
namespace OmlMemory.Engine;

public sealed partial class OmlMemoryEngine
{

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

            try
            {
                return OpenAndSyncSearchLocked();
            }
            catch (InvalidDataException)
            {
                // A segment found damaged while the folder was brought up to date (not only on open): rebuild it all.
                _forceSearchRebuild = true;
                return OpenAndSyncSearchLocked();
            }
        }
    }

    /// <summary>Opens the search folder and brings it up to date with the records. Callers hold <see
    /// cref="_searchInitLock"/>.</summary>
    private IncrementalSearchStore OpenAndSyncSearchLocked()
    {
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
        try
        {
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
                    var docs = _liveBySeq.Values.Select(static r => ToSearchDocument(r)).ToList();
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
                    if (_liveBySeq.ContainsKey(r.Seq)) batch.Add(ToSearchDocument(r));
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
        catch
        {
            // Not published: a store left half-synced is closed, so its files can be deleted for the rebuild.
            if (!ReferenceEquals(Volatile.Read(ref _search), search)) search.Dispose();
            throw;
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
                         string.Equals(
                             boundaryRec.Hash,
                             Convert.ToHexString(gs.LastHash).ToLowerInvariant(),
                             StringComparison.Ordinal))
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

    /// <summary>
    /// How this engine's search index analyzes text; memory's own matching (overlap, coverage, contradiction) follows
    /// it.
    /// </summary>
    private AnalyzerMode Mode => _options.SearchOptions.Analyzer;

    private static SearchOptions BuildSearchOptions(MemoryOptions options) =>
        options.SearchOptions with { Reranker = null };

    // The sync stamp names what changes what the persistent index holds (the embedder), so a store indexed under
    // another model is re-indexed once.
    private string CurrentModelId() => _options.SearchOptions.Embedder?.ModelId ?? "";

    private (int Seq, string ModelId) ReadSyncMeta()
    {
        if (!File.Exists(_syncMetaPath)) return (-1, "");
        try
        {
            var lines = File.ReadAllLines(_syncMetaPath);
            var seq = lines.Length > 0
                && int.TryParse(lines[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)
                ? s
                : -1;
            var model = lines.Length > 1 ? lines[1].Trim() : "";
            return (seq, model);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable stamp means "unknown": the index is re-synced.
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

        foreach (var e in entities)
        {
            if (!NameFormRegex().IsMatch(e.Replace("/", "")))
            {
                throw new MemoryException("Entities contain invalid characters.", 2);
            }
        }

        foreach (var t in tags)
        {
            if (!NameFormRegex().IsMatch(t))
            {
                throw new MemoryException("Tags contain invalid characters.", 2);
            }
        }

        // The same fields in the same order as the old tuple-array loop; the joined tag/entity strings are built
        // when their turn comes instead of up front (same scans, same first failure, fewer allocations).
        CheckSecretFree("text", text);
        CheckSecretFree("--why", why);
        CheckSecretFree("--tags", string.Join(',', tags));
        CheckSecretFree("--entities", string.Join(',', entities));
        CheckSecretFree("--scope", scope ?? "");
        CheckSecretFree("--src", source);
    }

    private void CheckSecretFree(string field, string value)
    {
        if (_options.Redactor.FindFirst(value) is { } secret)
        {
            throw new MemoryException(
                $"The {field} holds what looks like a secret ({secret}). Memory refuses storing secrets cleanly.",
                2,
                "Write the environment variable name instead (e.g. 'API token is read from SERVICE_API_TOKEN').");
        }
    }

    /// <summary>The record seq of an index document id: "12" (or an old "12:3"). False otherwise.</summary>
    internal static bool ParentSeq(string docId, out int seq)
    {
        if (int.TryParse(docId, NumberStyles.None, CultureInfo.InvariantCulture, out seq)) return true;
        var colon = docId.IndexOf(':');
        return colon > 0
            && int.TryParse(docId.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out seq);
    }

    internal static SearchDocument ToSearchDocument(MemoryRecord r) => new()
    {
        Id = r.Id,
        Kind = r.Kind,
        Title = r.Text,
        Open = "",
        TitleIsName = false,
        Keys = string.Join(
            ' ',
            new[] { r.Scope }
                .Concat(r.Entities)
                .Append(r.Kind)
                .Concat(r.Tags)
                .Where(static s => s.Length > 0)),
        Body = r.Why,
        Shown = r.Text,
        Names = new[] { r.Scope }.Concat(r.Entities).Where(static s => s.Length > 0).ToArray(),
        Tags = r.Tags,
        TimestampUtc = DateTimeOffset.TryParse(
            r.TimestampUtc,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var dto)
            ? dto
            : null,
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
        a.Scope.Length == 0
        || b.Scope.Length == 0
        || string.Equals(a.Scope, b.Scope, StringComparison.OrdinalIgnoreCase);
}

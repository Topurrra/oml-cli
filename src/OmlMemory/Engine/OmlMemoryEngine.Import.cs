using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlMemory.Compression;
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
            throw new MemoryException(
                $"WAL store already exists at '{walPath}'.",
                1,
                "Pass overwriteExistingWal: true to replace it.");
        }

        var (records, rawProblems, total, tailBytes, skippedBytes) = legacy.Scan();
        var probs = rawProblems.Select(static p => new LegacyImportProblem(p.Id, p.What)).ToList();

        // Every place 0..total-1 gets a frame (unreadable ones become tombstones that carry the reason),
        // so a new record can never reuse the number of a lost one, trailing places included.
        var toWrite = MemoryWalStore.LegacyToWalRecords(records, rawProblems, total);

        // Temp file + fsync + atomic move under the WAL lock: no memory.wal, or a complete one.
        MemoryWalStore.InstallAtomically(full, toWrite, overwriteExistingWal);

        return new LegacyImportResult(records.Count, total, probs, tailBytes, skippedBytes);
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
                        if (r.Supersedes >= 0 && idBySeq.TryGetValue(r.Supersedes, out var supId))
                            w.WriteString("supersedesId", supId);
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
                        if (r.ValidFrom is { } vf)
                            w.WriteString(
                                "validFrom",
                                vf.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                        if (r.ValidUntil is { } vu)
                            w.WriteString(
                                "validUntil",
                                vu.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                        w.WriteString("text", r.Text);
                        w.WriteString("why", r.Why);
                        // Consolidation evidence travels as stable ids; the as-of seq is store-local and is
                        // rebuilt on import (see ImportJsonlCore).
                        if (r.Evidence.Length > 0)
                        {
                            w.WriteStartArray("evidenceIds");
                            foreach (var ev in r.Evidence)
                            {
                                if (idBySeq.TryGetValue(ev, out var evId)) w.WriteStringValue(evId);
                            }

                            w.WriteEndArray();
                        }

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
            // Cleanup of our own temp file; the real error is already in flight.
            BestEffort.DeleteFile(temp);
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
    public static int MergeJsonl(
        IReadOnlyList<string> jsonlPaths,
        string targetDirectory,
        bool overwriteExistingWal = false)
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
        public string[] EvidenceIds { get; init; } = [];
        public int File { get; init; }
        public int Position { get; init; }
        public int NewSeq { get; set; } = -1;
    }

    private static int ImportJsonlCore(
        IReadOnlyList<string> jsonlPaths,
        string targetDirectory,
        bool overwriteExistingWal,
        bool mergeByTimestamp)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetDirectory);

        var fullDir = Path.GetFullPath(targetDirectory);
        var walPath = MemoryWalStore.WalPathOf(fullDir);
        if (File.Exists(walPath) && !overwriteExistingWal)
        {
            throw new MemoryException(
                $"WAL store already exists at '{walPath}'.",
                1,
                "Pass overwriteExistingWal: true to replace it.");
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
            ? lines.OrderBy(static l => l.Record.TimestampUtc, StringComparer.Ordinal)
                .ThenBy(static l => l.File)
                .ThenBy(static l => l.Position)
                .ToList()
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
            r.Supersedes = l.SupersedesId is { } sid && byId.TryGetValue(sid, out var t) && t.NewSeq >= 0
                && t.NewSeq < l.NewSeq ? t.NewSeq : -1;
            // Evidence ids remap like supersedes; the store-local as-of seq restarts at the record's own new number,
            // so staleness is measured against what the imported store writes from now on.
            if (l.EvidenceIds.Length > 0)
            {
                var ev = new List<int>(l.EvidenceIds.Length);
                foreach (var eid in l.EvidenceIds)
                {
                    if (byId.TryGetValue(eid, out var et) && et.NewSeq >= 0 && et.NewSeq < l.NewSeq) ev.Add(et.NewSeq);
                }

                r.Evidence = ev.ToArray();
                r.AsOfSeq = r.Evidence.Length > 0 ? l.NewSeq : -1;
            }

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
        var evidenceIds = new List<string[]>();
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
                ? entEl.EnumerateArray()
                    .Select(static x => x.GetString() ?? "")
                    .Where(static s => s.Length > 0)
                    .ToArray()
                : [];
            var tags = root.TryGetProperty("tags", out var tagEl) && tagEl.ValueKind == JsonValueKind.Array
                ? tagEl.EnumerateArray()
                    .Select(static x => x.GetString() ?? "")
                    .Where(static s => s.Length > 0)
                    .ToArray()
                : [];
            evidenceIds.Add(root.TryGetProperty("evidenceIds", out var evIdsEl)
                && evIdsEl.ValueKind == JsonValueKind.Array
                ? evIdsEl.EnumerateArray().Select(static x => x.GetString() ?? "").Where(static s => s.Length > 0)
                    .ToArray()
                : []);

            DateTime? vf = root.TryGetProperty("validFrom", out var vfEl) && vfEl.ValueKind == JsonValueKind.String
                ? DateTime.Parse(vfEl.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal)
                : null;
            DateTime? vu = root.TryGetProperty("validUntil", out var vuEl) && vuEl.ValueKind == JsonValueKind.String
                ? DateTime.Parse(vuEl.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal)
                : null;

            explicitIds.Add(
                root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                    ? idEl.GetString()
                    : null);
            supIds.Add(
                root.TryGetProperty("supersedesId", out var sidEl) && sidEl.ValueKind == JsonValueKind.String
                    ? sidEl.GetString()
                    : null);
            oldSeqs.Add(
                root.TryGetProperty("seq", out var seqEl) && seqEl.ValueKind == JsonValueKind.Number
                    ? seqEl.GetInt32()
                    : parsed.Count);
            oldSupersedes.Add(
                root.TryGetProperty("supersedes", out var supEl) && supEl.ValueKind == JsonValueKind.Number
                    ? supEl.GetInt32()
                    : -1);

            parsed.Add(new MemoryRecord
            {
                Seq = root.TryGetProperty("seq", out var sqEl) ? sqEl.GetInt32() : parsed.Count,
                TimestampUtc = root.TryGetProperty("timestampUtc", out var tsEl)
                    ? tsEl.GetString() ?? LegacyLogFormat.NowIso()
                    : LegacyLogFormat.NowIso(),
                Kind = root.TryGetProperty("kind", out var kEl)
                    ? kEl.GetString() ?? MemoryKinds.Fact
                    : MemoryKinds.Fact,
                Confidence = root.TryGetProperty("confidence", out var cEl) ? cEl.GetInt32() : 80,
                Supersedes = root.TryGetProperty("supersedes", out var suEl) ? suEl.GetInt32() : -1,
                Source = root.TryGetProperty("source", out var srEl) ? srEl.GetString() ?? "agent" : "agent",
                Method = root.TryGetProperty("method", out var mEl) ? mEl.GetString() ?? "add" : "add",
                Scope = root.TryGetProperty("scope", out var scEl) ? scEl.GetString() ?? "" : "",
                ScopeTier = root.TryGetProperty("scopeTier", out var stEl)
                    ? (MemoryScopeTier)stEl.GetInt32()
                    : MemoryScopeTier.Project,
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
            if (supId is null && oldSupersedes[i] >= 0
                && idByOldSeq.TryGetValue(oldSupersedes[i], out var viaSeq)) supId = viaSeq;
            result.Add(new JsonlLine
            {
                Record = parsed[i],
                Id = ids[i],
                SupersedesId = supId,
                EvidenceIds = evidenceIds[i],
                File = fileIndex,
                Position = i
            });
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

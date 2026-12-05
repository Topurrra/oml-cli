using System.Globalization;
using OmlMemory.Adapters.OutSystems;
using OmlMemory.Contradiction;
using OmlMemory.Engine;
using OmlMemory.Models;
using OmlMemory.Security;
using OmlMemory.Storage;

namespace OmlCli;

// A command error with its exit code and an optional next command for the reader.
sealed class MemoryException(string message, int exitCode = 2, string? hint = null) : Exception(message)
{
    public int ExitCode { get; } = exitCode;
    public string? Hint { get; } = hint;
}

// What a pass over memory.wal found. Live = records not replaced or retracted (their windows are checked at use).
sealed class MemState
{
    public List<MemRecord> Candidates = [];                       // not superseded, not a retraction, hash intact
    public Dictionary<int, (int By, string ByKind)> Replaced = []; // record number -> the record that replaced or retracted it
    public List<int> Lost = [];                                    // places of memory.log that failed their check at the import (tombstones)
    public int Total, Peak, Bad, FirstBad = -1;                          // records on disk, records that failed their check, the first of them
    public string IndexStatus = "off";                             // hit | rebuilt | off

    public List<MemRecord> LiveNow() { var now = DateTime.UtcNow; return Candidates.Where(r => (r.From is null || r.From <= now) && (r.Until is null || now < r.Until)).ToList(); }
}

// oml's secret rules (MemorySecrets: its patterns, the LifeTime token and server password of the environment, the 2 second
// fail-closed regex timeout) as the engine's redaction provider: the engine masks every record it returns and refuses a
// record that holds a secret, by oml's rules and not by its own.
sealed class OmlRedactionProvider : IRedactionProvider
{
    public static readonly OmlRedactionProvider Instance = new();
    public string? FindFirst(string text) => MemorySecrets.Find(text);
    public string Mask(string text) => MemorySecrets.Mask(text);
    public IReadOnlyList<RedactionFinding> Scan(string text) => MemorySecrets.Find(text) is { } kind ? [new RedactionFinding(kind, 0, text.Length)] : [];
}

// oml's contradiction classifier (MemoryContradiction: negations, its antonym pairs, the two-shared-word rule) as the engine's.
sealed class OmlContradictionDetector : IContradictionDetector
{
    public static readonly OmlContradictionDetector Instance = new();
    public ContradictionRelation Classify(string newerText, string olderText) => MemoryContradiction.Classify(newerText, olderText) switch
    {
        MemoryContradiction.Relation.Contradiction => ContradictionRelation.Contradiction,
        MemoryContradiction.Relation.Entailment => ContradictionRelation.Entailment,
        _ => ContradictionRelation.Neutral,
    };
    public bool WindowsOverlap(DateTime? aFrom, DateTime? aUntil, DateTime? bFrom, DateTime? bUntil) => MemoryContradiction.WindowsOverlap(aFrom, aUntil, bFrom, bUntil);
}

// <project folder>\.oml\memory\memory.wal: one append-only file per project (the user's OmlMemory: OMLMEMW1 frames, a SHA-256
// chain), the engine's search index in .oml\memory\search (persistent OML2 segments, kept in step with the file), and
// .wal.lock (the writers' lock). A 2.2.2 store (memory.log, 850 bytes a record) is imported once, on the first open, and the
// log is kept as it was. Only `oml memory init` creates the folder (and `oml create`).
sealed class MemStore : IDisposable
{
    public readonly string Folder, Dir, WalPath, LogPath, LockPath, IndexPath;

    MemStore(string folder)
    {
        Folder = folder;
        Dir = Path.Combine(folder, ".oml", "memory");
        (WalPath, LogPath, LockPath, IndexPath) = (Path.Combine(Dir, "memory.wal"), Path.Combine(Dir, "memory.log"), Path.Combine(Dir, ".lock"), Path.Combine(Dir, "search"));
    }

    // Stores opened by this thread's command, closed when it ends (the engine flushes its index on close). Per thread: oml mcp
    // runs commands side by side, and one command's end must not close another's store.
    [ThreadStatic] static List<MemStore>? opened;
    public static void CloseAll() { if (opened is null) return; foreach (var s in opened) s.Dispose(); opened.Clear(); }

    public static string LogPathOf(string folder) => Path.Combine(folder, ".oml", "memory", "memory.log");
    public static string WalPathOf(string folder) => Path.Combine(folder, ".oml", "memory", "memory.wal");

    // True when `oml memory init` ran in the folder (or an older oml did: memory.log alone).
    public static bool Exists(string folder) => File.Exists(WalPathOf(folder)) || File.Exists(LogPathOf(folder));

    // The store of a folder, or null when `oml memory init` never ran there.
    public static MemStore? Open(string folder) => Exists(folder) ? Track(new MemStore(folder)) : null;

    public static MemStore Create(string folder)
    {
        var store = Track(new MemStore(folder));
        Directory.CreateDirectory(store.Dir);
        _ = store.Wal;   // creates memory.wal (and imports a memory.log left in the folder)
        return store;
    }

    static MemStore Track(MemStore s) { (opened ??= []).Add(s); return s; }

    // ---- the file and the engine ---------------------------------------------------------------------------------

    MemoryWalStore? wal;
    OmlMemoryEngine? engine;
    public int Imported { get; private set; }
    // Records of memory.log that failed their check: not imported, and replaced by a placeholder so the others keep their numbers.
    public int Skipped { get; private set; }

    // memory.wal, made (and filled from memory.log, once) under the lock, so two commands that start together import once.
    MemoryWalStore Wal => wal ??= EnsureWal();

    MemoryWalStore EnsureWal()
    {
        // With a memory.log next to it the file is only trusted under the lock: a command that finds memory.wal half written by an
        // importing one would read it while it is written.
        if (!File.Exists(LogPath) && MemoryWalStore.Open(Folder) is { } existing) return existing;
        Directory.CreateDirectory(Dir);
        return HoldLock(() =>
        {
            if (MemoryWalStore.Open(Folder) is { } made) return made;
            if (!File.Exists(LogPath)) { sealable = true; return MemoryWalStore.Create(Folder); }
            // The import is made in a folder of its own and moved into place whole: a command that dies half way leaves no memory.wal
            // that holds some of the records, and memory.log is only read.
            var temp = Path.Combine(Dir, ".import-" + Guid.NewGuid().ToString("N"));
            var tempMemory = Path.Combine(temp, ".oml", "memory");
            try
            {
                Directory.CreateDirectory(tempMemory);
                File.Copy(LogPath, Path.Combine(tempMemory, "memory.log"));
                // The engine's public import keeps every place of memory.log: a record that failed its check is not imported and a
                // tombstone (a retraction with the method legacy-corrupt) takes its place, so the records after it keep their numbers.
                var result = OmlMemoryEngine.ImportLegacy(temp);
                var imported = MemoryWalStore.Open(temp)!;
                File.Move(imported.WalPath, WalPath);
                Imported = result.ImportedCount;
                Skipped = result.TotalLegacyRecords - result.ImportedCount;
                sealable = true;   // the file was made by the engine just now
            }
            finally { try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            return MemoryWalStore.Open(Folder)!;
        });
    }

    // The engine over the file: the persistent search index, the entity graph, the checks of add. Opening it reads the file
    // once and brings the index up to date with what other processes wrote.
    public OmlMemoryEngine Engine => engine ??= OpenEngine();

    OmlMemoryEngine OpenEngine()
    {
        _ = Wal;
        // One process at a time has the engine open on a folder: the engine keeps its search index in files of its own, and it
        // brings them up to date when it opens and when it closes. Other commands (and hooks) wait for the lock, as writers did for
        // memory.log's; it is released when this command ends.
        engineLock ??= TakeLock(EngineLockPath);
        return Guard(() => OmlMemoryEngine.Open(Folder, Options));
    }

    FileStream? engineLock;
    string EngineLockPath => LockPath;

    static FileStream TakeLock(string path)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException e) when (e is not DirectoryNotFoundException && DateTime.UtcNow < until) { Thread.Sleep(10); } // held by another process
            catch (UnauthorizedAccessException) when (DateTime.UtcNow < until) { Thread.Sleep(10); }                         // Windows: a lock file being closed
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && e is not DirectoryNotFoundException)
            { throw new MemoryException("Another oml memory command holds the lock and did not finish in 30 seconds.", 1, "Run the command again."); }
        }
    }

    // The engine's options: oml's secret rules and contradiction classifier, the OutSystems domain pack for ranking (the
    // same synonyms and concept links as `oml doc --search`). No embedder: no model, no network.
    internal static MemoryOptions Options => OutSystemsMemoryOptions.Create() with
    {
        Redactor = OmlRedactionProvider.Instance,
        ContradictionDetector = OmlContradictionDetector.Instance,
        SearchOptions = OutSystemsMemoryOptions.Create().SearchOptions with { ParseOperators = false },
    };

    // Runs `body` on the engine. The engine's search index is only a cache of memory.wal: when it cannot be read (a file cut, overwritten
    // or from another build) it is deleted and built again from the file, once, and the body runs again. Anything else is an error.
    public T Use<T>(Func<OmlMemoryEngine, T> body)
    {
        try { return Guard(() => body(Engine)); }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or FormatException or ArgumentException or IndexOutOfRangeException or OverflowException or System.Text.Json.JsonException or KeyNotFoundException or NullReferenceException or IOException or OutOfMemoryException && e is not DirectoryNotFoundException)
        {
            RebuildIndex();
            return Guard(() => body(Engine));
        }
    }

    void RebuildIndex()
    {
        try { engine?.Dispose(); } catch (Exception) { /* the cache is being thrown away */ }
        engine = null;
        DropEngineCaches();
    }

    // The engine's two caches of memory.wal: the snapshot of its records and the search index. Both are rebuilt from the file.
    void DropEngineCaches()
    {
        if (File.Exists(SnapshotPath)) File.Delete(SnapshotPath);
        if (Directory.Exists(IndexPath)) Directory.Delete(IndexPath, recursive: true);
    }

    string SnapshotPath => Path.Combine(Dir, "memory.snap");

    // An engine error is an oml error: the same message, exit code and hint.
    public static T Guard<T>(Func<T> body)
    {
        try { return body(); }
        catch (OmlMemory.Models.MemoryException e) { throw new MemoryException(e.Message, e.ExitCode, e.Hint); }
    }

    public void Dispose()
    {
        engine?.Dispose(); engine = null;
        // After the engine closed (its files are written) and before the lock goes: the file is stamped as oml left it.
        if (sealable && engineLock is not null) WriteSeal();
        engineLock?.Dispose(); engineLock = null;
    }

    // ---- the seal: what oml last saw of memory.wal ------------------------------------------------------------------------
    // The engine checks its snapshot against the end of the chain, and when the file only grew since the snapshot it trusts the
    // part before that (measured: an in-place edit of an earlier record is then not seen, and the record is still returned).
    // So oml keeps a mark of its own, memory.seal: the length and write time of memory.wal after the last command of oml that
    // left it checked (a write on a file that was sealed or scanned clean, the import, the creation). Open with the mark
    // matching: only oml has written since, every write checked by the engine, and recall needs no scan of the file. A file that
    // changed some other way, or has no mark yet, is scanned whole by the command (see Trusted) and sealed again when clean.

    string SealPath => Path.Combine(Dir, "memory.seal");
    bool sealable;       // this command may stamp the file: it was sealed or scanned clean before this command wrote, or made it
    bool? trusted;

    (long Length, long Ticks) Stat() { var f = new FileInfo(WalPath); return f.Exists ? (f.Length, f.LastWriteTimeUtc.Ticks) : (-1, 0); }

    bool SealMatches()
    {
        try
        {
            var parts = File.ReadAllText(SealPath).Split(' ');
            return parts.Length == 2 && long.TryParse(parts[0], out var len) && long.TryParse(parts[1], out var ticks) && Stat() == (len, ticks) && len >= 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    // True when the file is as oml's last command left it. Takes the lock first, so no other oml is mid-write.
    public bool Trusted
    {
        get
        {
            if (trusted is { } t) return t;
            _ = Wal;
            engineLock ??= TakeLock(EngineLockPath);
            var matches = SealMatches();
            trusted = matches;
            if (matches) sealable = true;
            return matches;
        }
    }

    void WriteSeal()
    {
        try
        {
            var (len, ticks) = Stat();
            if (len < 0 || SealMatches()) return;
            File.WriteAllText(SealPath, $"{len} {ticks}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the next command scans and seals */ }
    }

    // Runs `body` while holding the writers' lock (an exclusive open of .lock, released by the system if the process dies).
    T HoldLock<T>(Func<T> body)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        FileStream? held = null;
        while (held is null)
        {
            try { held = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException e) when (e is not DirectoryNotFoundException && DateTime.UtcNow < until) { Thread.Sleep(15); } // a lock held by another process
            catch (IOException e) when (e is not DirectoryNotFoundException) { throw new MemoryException("Another oml memory command holds the lock and did not finish in 30 seconds.", 1, "Run the command again."); }
        }
        using (held) return body();
    }

    // ---- the whole file, checked -----------------------------------------------------------------------------------

    public sealed record Problem(int Id, string What);

    (List<MemRecord> Records, List<Problem> Problems, int Total, long TailBytes)? scanned;

    // Every record, checked (by the engine's reader): the frame parses, the number matches its place, `sup` points back, and
    // the hash matches the chain. A record that fails a check is listed in `problems` and is not in `records`. Read once per command.
    public (List<MemRecord> Records, List<Problem> Problems, int Total, long TailBytes) Scan() => scanned ??= ScanNow();

    (List<MemRecord> Records, List<Problem> Problems, int Total, long TailBytes) ScanNow()
    {
        var (records, problems, total, tail, _) = Wal.Scan();
        if (problems.Count == 0 && tail == 0) sealable = true;   // clean now: a command that writes may stamp the file
        return (records.Select(Of).ToList(), problems.Select(p => new Problem(p.Seq, p.Reason)).ToList(), total, tail);
    }

    Dictionary<int, MemRecord>? bySeq;

    // The record with this number, or null: a record that fails its check is not there (Scan lists it).
    public MemRecord? ReadAt(int seq) => (bySeq ??= Scan().Records.ToDictionary(r => r.Seq)).GetValueOrDefault(seq);

    // True when the record's hash matches the chain.
    public bool IsIntact(int seq) => ReadAt(seq) is not null;

    // Records in the file (the engine's count once it is open, so what this command wrote is in it).
    public int Count => engine?.RecordCount ?? Scan().Total;
    public long Length => new FileInfo(WalPath).Length;
    public string[] TornFiles() => Wal.TornFiles();

    // The engine's checked writes. What they wrote is not in an earlier Scan: the next one reads the file again.
    // A file whose first 12 bytes are not a memory.wal header was edited outside oml: nothing is appended to it (a frame written after
    // bytes that are not a header would be unreadable too). A cut-short last frame is another case: the engine keeps it in a .torn file.
    public void RequireReadableHeader()
    {
        byte[] head = new byte[12];
        try
        {
            using var f = new FileStream(WalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (f.Read(head, 0, 12) == 12 && System.Text.Encoding.ASCII.GetString(head, 0, 8) == "OMLMEMW1" && BitConverter.ToUInt32(head, 8) == 1) return;
        }
        catch (FileNotFoundException) { return; }
        throw new MemoryException("memory.wal does not start as a memory file does, so it was edited outside oml. Nothing was written.", 1,
            "Run 'oml memory doctor'. Restore memory.wal from a copy, or move it away and run 'oml memory init' again (a memory.log, if there is one, is read into the new file).");
    }

    public MemoryAddResult Add(string text, string? kind, string? module, string[] elements, string[] tags, string why, int supersedes, int conf, string src, DateTime? validFrom, DateTime? validUntil)
    {
        _ = Wal;
        RequireReadableHeader();
        if (!Trusted) _ = Scan();   // a file oml did not leave (or has no mark yet) is checked once before it is written, so it can be sealed
        var result = Use(e => e.Add(text, kind, module, elements, tags, why, supersedes, conf, src, validFrom, validUntil));
        Invalidate();
        return result;
    }

    // The torn file a write moved a cut-short last frame into, as oml reports it: (bytes, file), or null when nothing was cut.
    public MemoryRecord Retract(int id, string why, string src, out (long Bytes, string SavedTo)? repaired)
    {
        RequireReadableHeader();
        var (tail, before) = (Scan().TailBytes, TornFiles());
        var record = Use(e => e.Retract(id, why, src));
        repaired = tail > 0 && TornFiles().Except(before).FirstOrDefault() is { } torn ? (tail, Path.Combine(Dir, torn)) : null;
        Invalidate();
        return record;
    }

    void Invalidate() { scanned = null; bySeq = null; }

    // The live set, as the log resolves it: the records that nothing replaced or retracted.
    public MemState Load(bool useIndex)
    {
        var (records, problems, total, _) = Scan();
        var state = new MemState { Total = total, Peak = total, Bad = problems.Count, FirstBad = problems.Count > 0 ? problems[0].Id : -1, IndexStatus = Directory.Exists(IndexPath) ? "hit" : "off" };
        foreach (var r in records)
            if (r.Sup >= 0) state.Replaced[r.Sup] = (r.Seq, r.Kind);
        state.Lost = records.Where(r => r.Method == LegacyCorrupt).Select(r => r.Seq).ToList();
        state.Candidates = records.Where(r => r.Kind != MemoryFormat.Retract && !state.Replaced.ContainsKey(r.Seq)).ToList();
        return state;
    }

    // ---- records ---------------------------------------------------------------------------------------------------

    // The engine's record as oml's: module = scope, elements = entities. A retraction keeps its reason as its text (the engine
    // writes "retracted <id>" there and the reason in why; 2.2.2 stored the reason as the text).
    // The tombstone the engine's legacy import puts where memory.log lost a record.
    internal const string LegacyCorrupt = "legacy-corrupt";
    public static MemRecord Of(MemoryRecord r) => r.Method == LegacyCorrupt ? new()
    {
        Seq = r.Seq, Ts = r.TimestampUtc, Kind = r.Kind, Conf = r.Confidence, Sup = r.Supersedes, Src = r.Source, Method = r.Method, Module = "", Tags = [], Elements = [], Hash = r.Hash,
        Text = $"memory.log record {r.Seq} failed its check. It was not imported; it is still in memory.log.", Why = "",
    } : new()
    {
        Seq = r.Seq, Ts = r.TimestampUtc, Kind = r.Kind, Conf = r.Confidence, Sup = r.Supersedes, Src = r.Source, Method = r.Method, Module = r.Scope,
        Tags = r.Tags, Elements = r.Entities, From = r.ValidFrom, Until = r.ValidUntil, Hash = r.Hash,
        Text = r.Kind == MemoryFormat.Retract && r.Why.Length > 0 ? r.Why : r.Text,
        Why = r.Kind == MemoryFormat.Retract && r.Why.Length > 0 ? "" : r.Why,
    };

    public static string Date(string ts) => ts.Length >= 10 ? ts[..10] : ts;

    // ---- the search index ----------------------------------------------------------------------------------------

    // "ok" when the engine's index is there, else what the next command does about it.
    public string IndexState() => !Directory.Exists(IndexPath) || !File.Exists(Path.Combine(IndexPath, "sync.meta")) ? "missing: the next recall builds it" : "ok";
}

static class MemStoreExtensions
{
    public static T Also<T>(this T value, Action<T> action) { action(value); return value; }
}

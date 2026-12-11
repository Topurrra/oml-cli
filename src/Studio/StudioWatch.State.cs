using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Shared.Terminal;

namespace OmlCli.Studio;

static partial class StudioBridge
{
    // A run that stops between making its report folder and writing the report leaves no empty folder behind (the
    // dashboard and a reader take the newest folder as a run). Returns false, so the exception filter that calls it
    // lets the exception go on.
    static bool RemoveIfEmpty(string? folder)
    {
        try
        {
            if (folder is not null && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // best-effort cleanup
        return false;
    }

    // The exclusive lock of one run (released when the run ends, or the process dies).
    static FileStream TakeWatchLock(string path)
    {
        try
        {
            return new FileStream(
                path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            throw new BridgeError(
                $"Another oml watch is running for this project and environment ({path} is held). Wait for it to finish, then run again.");
        }
        catch (UnauthorizedAccessException e)
        {
            throw new BridgeError(
                $"oml watch cannot open its lock file {path}: {e.Message} Check that the user can create and delete files in that folder; on Windows this also happens for a moment while another oml watch is closing.");
        }
    }

    // The modules a run downloaded and did not finish reviewing (pending.json), or none.
    static List<JsonObject> ReadPending(string path)
    {
        try
        {
            return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonArray a
                ? a.OfType<JsonObject>().Where(o => Text(o, "module").Length > 0).ToList() : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    // The time of the last run, or null when there is no state (the baseline run) or it cannot be read (said, then the
    // baseline).
    static (DateTime? LastRun, string? Warning) ReadWatchState(string path)
    {
        if (!File.Exists(path)) return (null, null);
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject o && Text(o, "lastRun") is { Length: > 0 } text
                && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at))
                return (at.ToUniversalTime(), null);
            return (null, $"{path} has no last run time, so this run is a baseline again.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        { return (null, $"{path} could not be read ({e.Message}), so this run is a baseline again."); }
    }

    static void WriteState(string path, string host, DateTime runAt, string reportFile, string? previousFolder) =>
        WriteAtomic(
            path,
            new JsonObject
            {
                ["schema"] = 1,
                ["environment"] = host,
                ["lastRun"] = runAt.ToString("o"),
                ["report"] = reportFile,
                ["previous"] = previousFolder
            }
            .ToJsonString(JsonOutput.EscapedIndented));

    static JsonObject? ReadStateObject(string path)
    {
        try { return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    static bool SameFullPath(string a, string b)
    {
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // Whether previous.next/ holds the copies the last report was made against: state.json names it as "previous" (the
    // run could not move it), or previous/ is missing while state.json names previous/ (the move failed after previous/
    // was deleted, and state.json could not be rewritten) or does not say (an older oml's state.json).
    static bool LastCopiesIn(string statePath, string staging, string previous)
    {
        if (ReadStateObject(statePath) is not { } state) return false;
        if (state.ContainsKey("previous") && Text(state, "previous") is var named
            && !(named.Length > 0 && SameFullPath(named, previous)))
            return named.Length > 0 && SameFullPath(named, staging);
        return !Directory.Exists(previous);
    }

    // The copy a pending module is compared with, or null when there is none. A run that stopped after moving
    // previous.next/ to previous/ (before it deleted pending.json) left paths under previous.next/ that are under
    // previous/ now; an older oml kept its copies in previous/. A copy under previous/ is copied into previous.next/
    // first, since previous/ is replaced by previous.next/ at the end of this run.
    static string? KeptCopy(string path, string staging, string previous)
    {
        if (path.Length == 0) return null;
        var full = path;
        if (!File.Exists(full) && UnderFolder(full, staging))
            full = Path.Combine(previous, Path.GetRelativePath(staging, full));
        if (!File.Exists(full)) return null;
        if (!UnderFolder(full, previous)) return full;
        var copy = Path.Combine(staging, Path.GetRelativePath(previous, full));
        try
        {
            CreateFolder(Path.GetDirectoryName(copy)!);
            File.Copy(full, copy, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new BridgeError(
                $"The last run's copy {full} could not be copied to {copy} ({e.Message}). Close the program that holds a file there, then run oml watch again. Nothing was downloaded.");
        }
        return copy;
    }

    static bool UnderFolder(string path, string folder)
    {
        try
        {
            var rel = Path.GetRelativePath(Path.GetFullPath(folder), Path.GetFullPath(path));
            return rel != "." && !rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // Finishes the move the last run could not make: previous.next/ becomes previous/, state.json and the last report's
    // review files name previous/. A move that fails stops the run before anything is downloaded, the copies kept.
    static List<string> FinishMove(string statePath, string staging, string previous)
    {
        try
        {
            if (Directory.Exists(previous)) Directory.Delete(previous, true);
            Directory.Move(staging, previous);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new BridgeError(
                $"The copies the last report was made against are in {staging}, and moving them to {previous} failed ({e.Message}). "
                + $"Close the program that holds a file there (or move the folder to {previous} yourself), then run oml watch again. Nothing was downloaded.");
        }
        var notes = new List<string>
        {
            $"The last run could not move its copies to {previous}; this run moved them there from {staging} before downloading."
        };
        if (ReadStateObject(statePath) is { } state)
        {
            state["previous"] = previous;
            WriteAtomic(statePath, state.ToJsonString(JsonOutput.EscapedIndented));
            if (Text(state, "report") is { Length: > 0 } report)
                notes.AddRange(RepointReviews(Path.GetDirectoryName(report), staging, previous));
        }
        return notes;
    }

    // Each review file in a run's folder names the copy it was made against: oml review wrote previous.next/, the
    // copies are in previous/ once moved. Rewritten so every path points at where the file is. What could not be
    // rewritten is said.
    static List<string> RepointReviews(string? folder, string from, string to)
    {
        var problems = new List<string>();
        if (folder is null || !Directory.Exists(folder)) return problems;
        foreach (var file in Directory.EnumerateFiles(folder, "*.review.json"))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(file)) is not { } doc || !Repoint(doc, from, to)) continue;
                WriteAtomic(file, doc.ToJsonString(JsonOutput.EscapedIndented));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or BridgeError)
            {
                problems.Add(
                    $"{file} still names copies under {from}, which are in {to} now: it could not be rewritten ({e.Message}). Read {from} as {to} in it.");
            }
        }
        return problems;
    }

    // Every string of a JSON tree that names a path under `from` names the same path under `to`; whether anything
    // changed.
    static bool Repoint(JsonNode node, string from, string to)
    {
        string? Moved(string s)
        {
            if (s.Equals(from, StringComparison.OrdinalIgnoreCase)) return to;
            var r =
                s.Replace(from + '\\', to + '\\', StringComparison.OrdinalIgnoreCase)
                    .Replace(
                        from.Replace('\\', '/') + '/', to.Replace('\\', '/') + '/', StringComparison.OrdinalIgnoreCase);
            return r == s ? null : r;
        }
        var changed = false;
        if (node is JsonObject o)
        {
            foreach (var key in o.Select(p => p.Key).ToList())
                if (o[key] is JsonValue v && v.TryGetValue<string>(out var s))
                {
                    if (Moved(s) is { } t)
                    {
                        o[key] = t;
                        changed = true;
                    }
                }
                else if (o[key] is { } child) changed |= Repoint(child, from, to);
        }
        else if (node is JsonArray a)
        {
            for (var i = 0; i < a.Count; i++)
                if (a[i] is JsonValue v && v.TryGetValue<string>(out var s))
                {
                    if (Moved(s) is { } t)
                    {
                        a[i] = t;
                        changed = true;
                    }
                }
                else if (a[i] is { } child) changed |= Repoint(child, from, to);
        }
        return changed;
    }

    // What pull did, whole: what could not be downloaded or put in place, and what the environment no longer lists.
    static JsonObject PullSummary(JsonObject pull, string folder)
    {
        var o =
            Row(
                ("folder", folder),
                ("modules", Int(Prop(pull, "modules"))),
                ("downloaded", Int(Prop(pull, "downloaded"))),
                ("unchanged", Int(Prop(pull, "unchanged"))));
        foreach (var key in new[] { "moved", "skipped", "failed", "notListed", "warnings" })
            if (Prop(pull, key) is JsonArray { Count: > 0 } list) o[key] = list.DeepClone();
        return o;
    }

    // oml and its Core in this process, stdout and stderr apart: the answer of review, check and inspect.
    static (int Code, string Out, string Err) CaptureCore(string[] args)
    {
        var (previousOut, previousError, previousRun) = (Console.Out, Console.Error, TerminalOutput.InRun);
        var (output, error) = (new StringWriter(), new StringWriter());
        Console.SetOut(output);
        Console.SetError(error);
        TerminalOutput.InRun = true;   // captured output is machine JSON, never the human view
        // Inside the launcher's guard: a module that makes Core throw is that module's error (exit 2 or 4, one JSON
        // error), never the end of the run (it would leave the run folder empty and pending.json behind). The
        // guard notes a crash for the usage log; this one is the module's error, so the run that finished is not logged
        // as a crash.
        var crashBefore = UsageLog.CrashType;
        try { return (Program.Guard(() => CoreRunner(args)), output.ToString(), error.ToString()); }
        finally
        {
            UsageLog.CrashType = crashBefore;
            TerminalOutput.InRun = previousRun;
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    static JsonNode? ParseJson(string text)
    {
        try { return text.Trim().Length == 0 ? null : JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }
}

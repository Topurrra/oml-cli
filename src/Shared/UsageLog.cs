using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Shared.Terminal;

namespace OmlCli.Shared;

// Local usage log, on by default (oml learn and memory recall learn from it): it writes
// %LOCALAPPDATA%\oml-cli\usage.jsonl (Locations.UsageLog); usage.log off in the project configuration turns it off. At
// 20 MB the file moves to usage.jsonl.1 (one older file is kept), so it never grows without end. One JSON line per
// command, and per step inside `oml batch`:
// UTC time, command name, exit code, duration, output size, the module file NAME (no folder) and, for a failure,
// the first problem message cut to 200 characters with folders and secrets removed. For `oml learn` and memory
// usefulness it also keeps: a hashed session id (the agent's session variable), the option NAMES
// (--module, never their values), the record ids a memory recall returned, the spec key of a failed spec, the id of
// `oml doc warning <id>`, and the words of a doc or spec search that found nothing good (cut to 100 characters, secrets
// masked). It never logs other arguments, spec contents, tokens, environment values or paths, and it sends nothing
// anywhere. The launcher logs whole commands, Core logs run steps.
static class UsageLog
{
    const int MaxMessage = 200, MaxQuery = 100;
    internal const int KeepText = 64 * 1024;
    static readonly string[] ModuleExtensions = [".oml", ".oap", ".osp", ".xif"];
    // Commands whose second word is a verb worth telling apart in the summary (`app list` vs `app pack`).
    static readonly Dictionary<string, string[]> Verbs = new()
    {
        ["app"] = ["list", "extract", "pack"],
        ["extension"] = ["inspect", "new"],
        ["font"] = ["woff2", "batch"],
        ["image"] = ["batch"],
        ["spec"] = ["check", "schema"],
        ["translations"] = ["export"],
        ["test"] = ["bdd", "data"],
        ["studio"] = ["open", "start", "setup", "pull"],
        ["outsystems-docs"] = ["fetch", "update"],
        ["memory"] =
            ["init", "add", "recall", "list", "show", "history", "retract", "doctor", "handoff", "traps", "dream",
                "pack", "graph", "revise", "link", "why", "inspect", "consolidate", "usage", "confirm",
                "retention", "archive", "restore"],
        ["learn"] = ["report", "propose", "show", "accept", "reject", "history", "undo"],
        ["skills"] = ["list", "add", "remove", "sync"],
        ["config"] = ["show", "init", "set"],
    };
    // The agent's own session variables, read in this order; the value is hashed before it is written.
    internal static readonly string[] SessionVariables =
        ["CLAUDE_SESSION_ID", "CLAUDE_CODE_SESSION_ID", "CODEX_SESSION_ID"];
    static readonly Regex OptionName = new(@"^--[a-z][a-z0-9-]{0,30}$", RegexOptions.CultureInvariant);

    public static string DefaultPath => Locations.UsageLog;

    // oml's own children: a command oml starts for its own work (oml migrate's reads) gets this hidden option, so the
    // parent command is logged once and the child not at all. Never documented, and for this one run only.
    internal const string SuppressOption = "--no-usage-log";
    internal static bool Suppressed;

    internal static string[] TakeSuppress(string[] args)
    {
        if (!args.Contains(SuppressOption)) return args;
        Suppressed = true;
        return args.Where(a => a != SuppressOption).ToArray();
    }

    // The log file, or null when usage.log is off (set by ProjectConfig.ApplyEnvironment).
    public static string? FilePath => ProjectSettings.Current.UsageLogOff ? null : DefaultPath;

    // Set by the launcher's last guard when a command crashed with an exception it turned into a JSON error; only the
    // type name is logged.
    internal static string? CrashType;

    // Optional savings attached by the command in progress (auto-spill, --select, --out, oml code).
    static long pendingRawBytes;
    static long pendingSavedMs;
    static string? pendingVia;

    internal static void SetPendingSavings(long rawBytes, long savedMs, string? via)
    {
        if (rawBytes <= 0 && savedMs <= 0) return;
        pendingRawBytes = Math.Max(pendingRawBytes, rawBytes);
        pendingSavedMs = Math.Max(pendingSavedMs, savedMs);
        pendingVia = via ?? pendingVia;
    }

    // Conservative estimate of LLM prefill + multi-turn re-read time avoided (~2,000 tokens/sec effective).
    internal static long EstimateTimeSavedMs(long savedBytes) =>
        savedBytes <= 0 ? 0 : Math.Max(1, (long)Math.Round((savedBytes / 4.0) * 0.5));

    // Set by `oml memory recall` to the project folder it ran in: the recall line then holds a hash of it ("proj"), so
    // memory counts usefulness per project. The folder itself is never written (8 bytes of SHA-256, local file only).
    internal static string? ProjectFolder;
    internal static string ProjectKey(string folder)
    {
        var path = Path.GetFullPath(folder).TrimEnd('\\', '/');
        if (OperatingSystem.IsWindows()) path = path.ToLowerInvariant();
        return Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(path)).AsSpan(0, 8)).ToLowerInvariant();
    }

    // What a child process printed through oml's own streams (oml code, whose runtime prints itself): the launcher
    // relays it and leaves the start here, so a failed `oml code` logs its error and not "(no message)".
    internal static string ChildOut = "", ChildErr = "";
    static long ChildBytes;
    internal static void AddChildBytes(long count) => Interlocked.Add(ref ChildBytes, count);

    public static bool Enabled => FilePath is not null;

    // Runs one whole command with stdout and stderr copied (not held back), then logs it.
    public static int Measure(IReadOnlyList<string> args, Func<int> run)
    {
        var (originalOut, originalError) = (Console.Out, Console.Error);
        var (copyOut, copyError) = (new Copy(originalOut), new Copy(originalError));
        Console.SetOut(copyOut);
        Console.SetError(copyError);
        var watch = Stopwatch.StartNew();
        var code = 1;
        string? crash = null;
        CrashType = null;
        ProjectFolder = null;
        pendingRawBytes = 0;
        pendingSavedMs = 0;
        pendingVia = null;
        try { code = run(); return code; }
        catch (Exception e) { crash = e.Message; CrashType = e.GetType().Name; throw; }
        finally
        {
            watch.Stop();
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            var raw = pendingRawBytes;
            var sMs = pendingSavedMs;
            var via = pendingVia;
            pendingRawBytes = 0;
            pendingSavedMs = 0;
            pendingVia = null;
            Record(
                args,
                code,
                watch.ElapsedMilliseconds,
                copyOut.Bytes + ChildBytes,
                copyOut.Text.Length > 0 ? copyOut.Text : ChildOut,
                crash ?? (copyError.Text.Length > 0 ? copyError.Text : ChildErr),
                crashType: CrashType,
                rawBytes: raw,
                savedMs: sMs,
                via: via);
        }
    }

    public static void Record(
        IReadOnlyList<string> args,
        int exitCode,
        long ms,
        long bytes,
        string stdout,
        string stderr,
        bool inRun = false,
        string? crashType = null,
        bool? logEnabled = null,
        long rawBytes = 0,
        long savedMs = 0,
        string? via = null)
    {
        // A parallel MCP call can finish while another command owns ProjectSettings.Current.
        if (Suppressed || !(logEnabled ?? !ProjectSettings.Current.UsageLogOff) || args.Count == 0) return;
        var path = DefaultPath;
        args = CliUsage.Normalize(args.ToArray()); // the log holds the new command name even when an old one was typed
        try
        {
            var line = new JsonObject
            {
                ["ts"] =
                    DateTime.UtcNow.ToString(
                        "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
                ["cmd"] = CommandName(args),
                ["exit"] = exitCode,
                ["ms"] = ms,
                ["bytes"] = bytes,
                ["v"] = OmlVersion, // memory doctor ignores a failure of an older oml that a newer one passed since
            };
            if (rawBytes > 0)
            {
                var savedBytes = Math.Max(0, rawBytes - bytes);
                line["rawBytes"] = rawBytes;
                line["savedBytes"] = savedBytes;
                var effectiveSavedMs = savedMs > 0 ? savedMs : EstimateTimeSavedMs(savedBytes);
                if (effectiveSavedMs > 0) line["savedMs"] = effectiveSavedMs;
                if (!string.IsNullOrEmpty(via)) line["via"] = via;
            }
            else if (savedMs > 0)
            {
                line["savedMs"] = savedMs;
                if (!string.IsNullOrEmpty(via)) line["via"] = via;
            }
            if (ModuleName(args) is { } module) line["module"] = module;
            if (exitCode != 0) line["error"] = Clean(Problem(stdout, stderr) ?? "(no message)");
            if (crashType is not null) line["crash"] = crashType;
            if (inRun) line["run"] = true;
            if (Session() is { } session) line["session"] = session;
            var options = args.Skip(1).Where(a => a == "-h" || OptionName.IsMatch(a))
                .Distinct(StringComparer.Ordinal).ToArray();
            if (options.Length > 0)
                line["opts"] = new JsonArray(options.Select(o => (JsonNode)JsonValue.Create(o)!).ToArray());
            foreach (var (name, value) in Extras(args, exitCode, stdout)) line[name] = value;
            var bytesOut = Encoding.UTF8.GetBytes(line.ToJsonString() + "\n");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // The lock must survive a rename and stay held until the append stream has flushed and closed.
            using var writer = FileLock.Acquire(path + ".lock", TimeSpan.FromSeconds(1), e => e, pollMs: 5);
            Rotate(path);
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            stream.Write(bytesOut);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        { } // a log that cannot be written is skipped silently, so logging never breaks a command
    }

    // Keep one previous file for Evidence to read alongside the active log.
    internal const long MaxBytes = 20L * 1024 * 1024;

    static void Rotate(string path)
    {
        try
        {
            if (new FileInfo(path) is { Exists: true, Length: >= MaxBytes })
                File.Move(path, path + ".1", overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Append to the current file.
    }

    // The session: the first agent session variable that is set, hashed (8 bytes of SHA-256), so the log can group the
    // commands of one session without holding the agent's id. Null without one: `oml learn` then splits by time gaps.
    static string? Session()
    {
        foreach (var name in SessionVariables)
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                return Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 8))
                        .ToLowerInvariant();
        return null;
    }

    // The learning fields, read from oml's own output (never from the arguments, except the id of `oml doc warning`).
    static IEnumerable<(string Name, JsonNode Value)> Extras(IReadOnlyList<string> args, int exitCode, string stdout)
    {
        if (args is ["doc", "warning", var topic, ..] && Regex.IsMatch(topic, "^[A-Za-z][A-Za-z0-9_]{1,60}$"))
            yield return ("topic", topic);
        var memoryRecall = args[0] == "memory" && args.Count > 1 && args[1] == "recall";
        var search = args[0] is "doc" or "spec" && args.Contains("--search");
        if (!memoryRecall && !search && exitCode == 0) yield break;
        var json = JsonText.TryParse(stdout);
        if (json is not JsonObject o) yield break;
        if (memoryRecall && exitCode == 0)
        {
            var ids = ((o["hits"] as JsonArray) ?? []).Concat((o["traps"] as JsonArray) ?? []).OfType<JsonObject>()
                .Select(h => h["id"] is JsonValue v && v.TryGetValue<int>(out var id) ? id : -1).Where(id => id >= 0)
                    .Distinct().ToArray();
            if (ids.Length > 0)
                yield return ("recalled", new JsonArray(ids.Select(id => (JsonNode)JsonValue.Create(id)).ToArray()));
            if (ids.Length > 0 && ProjectFolder is { } folder) yield return ("proj", ProjectKey(folder));
        }
        if (search && exitCode == 0 && o["query"] is JsonValue q && q.TryGetValue<string>(out var query)
            && (o["hits"] is not JsonArray hits || hits.Count == 0 || o["weak"] is JsonValue w
                && w.TryGetValue<bool>(out var weak) && weak))
        {
            var text = Clean(query);
            yield return ("query", text.Length <= MaxQuery ? text : text[..MaxQuery]);
            yield return ("found", false);
        }
        if (exitCode != 0 && SpecKey(o) is { } key) yield return ("specKey", key);
    }

    // The spec key of the first problem with a path (entities[0].attributes[1].type -> entities.attributes.type), at
    // most three parts of letters, so no value or element name reaches the log.
    static string? SpecKey(JsonObject o)
    {
        var path =
            (o["problems"] as JsonArray)?.OfType<JsonObject>()
                .Select(p => p["path"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null)
                .FirstOrDefault(s => s is not null);
        if (path is null) return null;
        var parts =
            Regex.Replace(path, @"\[[^\]]*\]", "").Split('.', StringSplitOptions.RemoveEmptyEntries)
                .Where(p => Regex.IsMatch(p, "^[A-Za-z]{1,40}$")).Take(3).ToArray();
        return parts.Length == 0 ? null : string.Join('.', parts);
    }

    // `test data create` and the other forms that change data on a server keep their verb, so a reader of the log (oml
    // afk) can tell them from `test data module`.
    static string CommandName(IReadOnlyList<string> args)
    {
        if (args.Count > 2 && args[0] == "doc" && args[1] == "warning") return "doc warning";
        if (args.Count > 1 && args[0] == "exec") return $"exec {System.IO.Path.GetFileNameWithoutExtension(args[1])}";
        var name =
            Verbs.TryGetValue(args[0], out var verbs) && args.Count > 1 && verbs.Contains(args[1])
            ? $"{args[0]} {args[1]}" : args[0];
        return name == "test data" && args.Count > 2 && args[2] is "allow" or "create" or "update" or "cleanup"
            ? $"{name} {args[2]}" : name;
    }

    // The file NAME of the first .oml/.oap/.osp/.xif argument; never its folder.
    static string? ModuleName(IReadOnlyList<string> args)
    {
        foreach (var a in args.Skip(1))
            if (!a.StartsWith("--", StringComparison.Ordinal)
                && ModuleExtensions.Contains(System.IO.Path.GetExtension(a), StringComparer.OrdinalIgnoreCase))
                return System.IO.Path.GetFileName(a);
        return null;
    }

    // The first problem in a failed command's output: a JSON "error", the first of "problems" / error groups,
    // or the first line of stderr (or of text output) when stdout holds no JSON. Valid JSON without a message
    // gives nothing, so a result never leaks its arguments into the log.
    static string? Problem(string stdout, string stderr)
    {
        if (stdout.Trim().Length > 0)
        {
            try
            {
                return Find(
                    JsonNode.Parse(
                        stdout, null, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip }));
            }
            catch (JsonException) { } // text output: fall through to the stderr/usage check
        }
        var text = stderr.Length > 0 ? stderr : stdout;
        // The usage text is what a wrong command or wrong arguments print; one line says so.
        if (text.StartsWith("oml version", StringComparison.Ordinal))
            return "Usage shown: unknown command or wrong arguments";
        return text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
    }

    static string? Find(JsonNode? node)
    {
        switch (node)
        {
            case JsonValue v: return v.TryGetValue<string>(out var s) ? s : null;
            case JsonArray a: return a.Select(Find).FirstOrDefault(x => x is not null);
            case JsonObject o:
                // `oml batch`: the problem of the first step that failed.
                if (o["results"] is JsonArray steps)
                    return steps.OfType<JsonObject>().Where(r => r["exitCode"]?.GetValue<int>() is > 0)
                        .Select(r => Find(r["output"])).FirstOrDefault(x => x is not null);
                foreach (var key in new[]
                {
                    "error",
                    "problems",
                    "newErrors",
                    "reopenNewErrors",
                    "errors",
                    "message",
                    "samples"
                })
                    if (o.TryGetPropertyValue(key, out var child) && Find(child) is { } found) return found;
                // An apply that stops only for the user's yes (a delete, a change that can lose data) has no error
                // field.
                if (o["needsApproval"] is JsonArray { Count: > 0 } pending && pending[0] is JsonObject first
                    && Find(first["what"]) is { } what)
                    return $"needs the user's yes: {what}"
                        + (pending.Count > 1 ? $" (and {pending.Count - 1} more)" : "");
                return null;
            default: return null;
        }
    }

    // One short line without folders or secrets.
    internal static string Clean(string message)
    {
        // A drive or UNC path, however many folders (spaces allowed), shrinks to its last part.
        message = Regex.Replace(message, @"(?:[A-Za-z]:|\\\\[^\\/\s]+)[\\/](?:[^\\/:*?""<>|\r\n]*[\\/])*", "");
        message = Regex.Replace(message, @"\s+", " ").Trim();
        message = MemorySecrets.Mask(message);
        return message.Length <= MaxMessage ? message : message[..MaxMessage];
    }

    // Reading the log: log summary, memory usefulness, oml learn.

    internal sealed record Row(
        int Line,
        DateTime Ts,
        string Cmd,
        int Exit,
        long Ms,
        string? Module,
        string? Error,
        bool InRun,
        string? Session, string[] Opts, int[] Recalled, string? Query, string? SpecKey, string? Topic)
    {
        // The session for grouping: the logged one, else filled in by Sessions() from time gaps.
        public string Group { get; set; } = "";
        // The project a memory recall ran in (hashed, see ProjectKey); null on older lines and on other commands.
        public string? Proj { get; init; }
        // The oml version that wrote the line ("2.6.0"); null on older lines, which count as older than any version.
        public string? Version { get; init; }
        public long Bytes { get; init; }
        public long RawBytes { get; init; }
        public long SavedBytes { get; init; }
        public long SavedMs { get; init; }
        public string? Via { get; init; }
    }

    // The version a line records: the numbers of the assembly version, the same on every build of one release.
    internal static string OmlVersion => typeof(UsageLog).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    // True when version a is older than b; a missing or unreadable version is the oldest.
    internal static bool OlderThan(string? a, string? b) =>
        (System.Version.TryParse(a, out var x) ? x : new System.Version(0, 0))
            .CompareTo(System.Version.TryParse(b, out var y) ? y : new System.Version(0, 0)) < 0;

    // The lines of a usage log; a damaged line is skipped. Only the last maxBytes of a large file are read.
    internal static List<Row> Read(string file, long maxBytes = long.MaxValue)
    {
        var rows = new List<Row>();
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var skipFirst = false;
        if (stream.Length > maxBytes) { stream.Seek(-maxBytes, SeekOrigin.End); skipFirst = true; }
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var n = 0;
        while (reader.ReadLine() is { } text)
        {
            n++;
            if (skipFirst) { skipFirst = false; continue; } // the first line may be cut
            if (ParseLine(text, n) is { } row) rows.Add(row);
        }
        return rows;
    }

    // One line of the log as a row; null for a damaged line.
    internal static Row? ParseLine(string text, int n)
    {
        try
        {
            if (JsonNode.Parse(text) is not JsonObject o || o["cmd"]?.GetValue<string>() is not { } cmd) return null;
            DateTime.TryParse(o["ts"]?.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal
                    | System.Globalization.DateTimeStyles.AssumeUniversal, out var ts);
            string? S(string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            return new Row(
                n,
                ts,
                cmd,
                o["exit"]?.GetValue<int>() ?? 0,
                o["ms"]?.GetValue<long>() ?? 0,
                S("module"),
                S("error"),
                o["run"]?.GetValue<bool>() ?? false,
                S("session"), (o["opts"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "")
                    .Where(x => x.Length > 0).ToArray() ?? [],
                (o["recalled"] as JsonArray)?.Select(x => x?.GetValue<int>() ?? -1).Where(x => x >= 0).ToArray()
                    ?? [], S("query"), S("specKey"), S("topic"))
            {
                Proj = S("proj"),
                Version = S("v"),
                Bytes = o["bytes"]?.GetValue<long>() ?? 0,
                RawBytes = o["rawBytes"]?.GetValue<long>() ?? 0,
                SavedBytes = o["savedBytes"]?.GetValue<long>() ?? 0,
                SavedMs = o["savedMs"]?.GetValue<long>() ?? 0,
                Via = S("via"),
            };
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return null; } // a damaged line is skipped
    }

    // A gap this long without a command starts a new session, for lines without a logged session.
    internal static readonly TimeSpan SessionGap = TimeSpan.FromMinutes(30);

    // Sets Group on every row: the logged session, else "t<n>" for runs of lines with no gap of 30 minutes. Rows in
    // order.
    internal static List<Row> Sessions(List<Row> rows)
    {
        var n = 0;
        DateTime? last = null;
        foreach (var r in rows.Where(r => r.Session is null))
        {
            if (last is null || r.Ts - last > SessionGap) n++;
            last = r.Ts;
            r.Group = "t" + n;
        }
        foreach (var r in rows.Where(r => r.Session is not null)) r.Group = "s" + r.Session;
        return rows;
    }

    // --hours filters by command completion and reports elapsed time per session.
    // The command breakdown also includes individual steps of a run.
    public static int Summary(string[] args, string command = "learn usage")
    {
        var SummaryUsage = $"Usage: oml {command} [--hours N] [--file <usage.jsonl>]";
        string? file = null;
        double? hours = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--file" && i + 1 < args.Length) file = args[++i];
            else if (args[i] == "--hours" && i + 1 < args.Length
                && double.TryParse(
                    args[++i],
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var h) && h > 0) hours = h;
            else
                return Fail(
                    args[i].StartsWith('-') && args[i] is not ("--file" or "--hours")
                        ? $"Unknown option {args[i]}. {SummaryUsage}" : SummaryUsage);
        }
        file = Path.GetFullPath(file ?? FilePath ?? DefaultPath);
        if (!File.Exists(file))
            return Fail(
                $"No usage log at {file}. oml writes one line per command unless usage.log is off; use oml for a while.");

        var all = Read(file);
        var since = hours is { } span ? DateTime.UtcNow.AddHours(-span) : DateTime.MinValue;
        // Steps inside oml run are logged too, and their time is already in the run's own line.
        var rows = all.Where(r => r.Ts >= since).ToList();
        var whole = rows.Where(r => !r.InRun).ToList();
        var commands =
            rows.GroupBy(r => r.Cmd).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g =>
        {
            var times = g.Select(r => r.Ms).Order().ToArray();
            var median =
                times.Length % 2 == 1 ? times[times.Length / 2]
                : (times[times.Length / 2 - 1] + times[times.Length / 2]) / 2;
            var failed = g.Where(r => r.Exit != 0).ToList();
            return new
            {
                command = g.Key,
                count = g.Count(),
                failures = failed.Count,
                medianMs = median,
                totalSeconds = hours is null ? (double?)null
                    : Math.Round(g.Where(r => !r.InRun).Sum(r => r.Ms) / 1000.0, 1),
                topFailures = failed.GroupBy(r => r.Error ?? "(no message)").OrderByDescending(f => f.Count())
                    .ThenBy(f => f.Key, StringComparer.Ordinal)
                    .Select(f => new { message = f.Key, count = f.Count() }).ToArray(),
            };
        }).ToArray();
        object? sessions = null;
        if (hours is not null)
            sessions = Stretches(whole).OrderBy(s => s.Start).Select(s => new
            {
                start = s.Start.ToLocalTime()
                    .ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                end = s.End.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                commands = s.Rows.Count,
                omlSeconds = Math.Round(s.Rows.Sum(r => r.Ms) / 1000.0),
                wallSeconds = Math.Round((s.End - s.Start).TotalSeconds),
                betweenCommandsSeconds = Math.Round(s.Idle.TotalSeconds),
                slowest = s.Rows.GroupBy(r => r.Cmd).OrderByDescending(c => c.Sum(r => r.Ms))
                    .Select(c => $"{c.Key} {c.Count()}x {c.Sum(r => r.Ms) / 1000.0:0}s").ToArray(),
            }).ToArray();
        TerminalOutput.PrintObject(new
        {
            file,
            hours,
            lines = rows.Count,
            sessions,
            note = hours is null ? null
                : "omlSeconds sums command durations and can exceed wallSeconds when commands overlap. "
                + "wallSeconds spans the first start to the last finish. betweenCommandsSeconds counts idle gaps. "
                + "A gap over 30 minutes starts a new session.",
            commands = hours is null ? commands : commands.OrderByDescending(c => c.totalSeconds).ToArray(),
        });
        return 0;
    }

    // The log records completion times. Order by start and keep the furthest finish so a nested
    // command cannot create an idle gap while an earlier command is still running.
    static IEnumerable<(DateTime Start, DateTime End, TimeSpan Idle, List<Row> Rows)> Stretches(List<Row> rows)
    {
        static DateTime StartOf(Row row)
        {
            // A hand-edited log may have a duration outside the range of the timestamp.
            var ms = Math.Clamp(row.Ms, 0, row.Ts.Ticks / TimeSpan.TicksPerMillisecond);
            return row.Ts.AddTicks(-ms * TimeSpan.TicksPerMillisecond);
        }

        foreach (var session in rows.GroupBy(r => r.Session ?? ""))
        {
            var part = new List<Row>();
            var first = DateTime.MinValue;
            var last = DateTime.MinValue;
            var idle = TimeSpan.Zero;
            foreach (var (row, start) in session.Select(r => (Row: r, Start: StartOf(r))).OrderBy(x => x.Start))
            {
                var gap = start - last;
                if (part.Count > 0 && gap > SessionGap)
                {
                    yield return (first, last, idle, part);
                    part = [];
                    idle = TimeSpan.Zero;
                }
                if (part.Count == 0) first = start;
                else if (gap > TimeSpan.Zero) idle += gap;
                if (row.Ts > last) last = row.Ts;
                part.Add(row);
            }
            if (part.Count > 0) yield return (first, last, idle, part);
        }
    }

    static int Fail(string message)
    {
        TerminalOutput.PrintObject(new { error = message });
        return 2;
    }

    // Passes everything through at once; keeps the first 64 KB of text for the problem message and counts every byte.
    sealed class Copy(TextWriter inner) : TextWriter
    {
        readonly StringBuilder text = new();
        public long Bytes { get; private set; }
        public string Text => text.ToString();
        public override Encoding Encoding => inner.Encoding;

        void Note(string value)
        {
            Bytes += Encoding.UTF8.GetByteCount(value);
            if (text.Length < KeepText) text.Append(value, 0, Math.Min(value.Length, KeepText - text.Length));
        }
        public override void Write(char value) { inner.Write(value); Note(value.ToString()); }
        public override void Write(string? value) { if (value is null) return; inner.Write(value); Note(value); }
        public override void Write(char[] buffer, int index, int count)
        {
            inner.Write(buffer, index, count);
            Note(new string(buffer, index, count));
        }
        public override void Flush() => inner.Flush();
    }
}

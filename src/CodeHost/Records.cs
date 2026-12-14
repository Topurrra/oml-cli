using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Shared;

namespace OmlCli.CodeHost;

// The execution record agents, people and the dashboard read: <home>/executions/<id>.jsonl in the Python runtime's
// format (codemode_runtime/records.py), written by the C# host as the Python host writes it. OmlCodeMode keeps its own
// hash-chained log beside it (<home>/host/executions/<id>.jsonl); that one decides replay and approval, this one is
// what `oml code get`, `show`, `executions`, the dashboard and `--select` read, so they see the same fields on both
// hosts.
internal sealed class Record
{
    public string Id { get; }
    public string Path { get; }
    public List<JsonObject> Entries { get; } = [];
    public JsonObject Start { get; private set; } = new();
    public SortedDictionary<int, JsonObject> Calls { get; } = new();
    public HashSet<int> Approved { get; } = [];
    public List<JsonObject> Standing { get; } = [];
    public int Passes { get; private set; }
    public JsonObject? End { get; private set; }
    public JsonObject? Verify { get; private set; }
    public bool PolicyChanged { get; private set; }
    public string? PausedAt { get; private set; }
    public List<string> LiveLogs { get; } = [];
    public string Status { get; private set; } = "running";
    string? lastPass;

    Record(string id, string path) { Id = id; Path = path; }

    public static string Folder(string home) => System.IO.Path.Combine(home, "executions");

    public static Record Open(string home, string id)
    {
        var record = new Record(id, System.IO.Path.Combine(Folder(home), id + ".jsonl"));
        if (File.Exists(record.Path))
        {
            using var stream =
                new FileStream(record.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                if (line.Trim().Length == 0) continue;
                JsonObject? entry;
                try { entry = PyJson.Parse(line) as JsonObject; }
                catch (JsonException) { continue; } // a line half written by a process that was killed
                if (entry is not null) record.Apply(entry);
            }
        }
        return record;
    }

    public void Apply(JsonObject entry)
    {
        Entries.Add(entry);
        switch (PyJson.Str(entry["type"]))
        {
            case "start": Start = entry; break;
            case "log": LiveLogs.Add(PyJson.Str(entry["text"]) ?? ""); break;
            case "call" when PyJson.IsInteger(entry["seq"], out var seq): Calls[(int)seq] = entry; break;
            case "approval":
                foreach (var s in entry["seqs"] as JsonArray ?? []) if (PyJson.IsInteger(s, out var n))
                    Approved.Add((int)n);
                if (entry["policy_changed"] is JsonValue pc && pc.TryGetValue<bool>(out var changed) && changed)
                    PolicyChanged = true;
                if (entry["standing"] is JsonArray { Count: > 0 } tools)
                    Standing.Add(
                        new JsonObject
                        {
                            ["tools"] = tools.DeepClone(),
                            ["by"] = entry["by"]?.DeepClone(),
                            ["ts"] = entry["ts"]?.DeepClone(),
                            ["seqs"] = new JsonArray()
                        });
                else if (PyJson.Str(entry["via"]) == "standing")
                    for (var i = Standing.Count - 1; i >= 0; i--)
                        if (PyJson.Str(Standing[i]["ts"]) == PyJson.Str(entry["granted"]))
                        {
                            var seqs = (JsonArray)Standing[i]["seqs"]!;
                            foreach (var s in entry["seqs"] as JsonArray ?? [])
                                if (!seqs.Any(x => x?.ToJsonString() == s?.ToJsonString())) seqs.Add(s?.DeepClone());
                            break;
                        }
                break;
            case "pass_start": Passes++; LiveLogs.Clear(); lastPass = null; break;
            case "pass_end":
                lastPass = PyJson.Str(entry["status"]);
                if (lastPass == "paused") PausedAt = PyJson.Str(entry["ts"]);
                break;
            case "end": End = entry; break;
            case "verify": Verify = entry; break;
        }
        Status = End is not null ? PyJson.Str(End["status"]) ?? "error" : lastPass == "paused" ? "paused" : "running";
    }

    public JsonObject Append(JsonObject entry)
    {
        entry["ts"] = PyJson.Timestamp();
        var line = PyJson.Dumps(entry, compact: true) + "\n";
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream =
                    new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                var bytes = Encoding.ASCII.GetBytes(line);
                stream.Write(bytes);
                break;
            }
            catch (IOException) when (attempt < 20) { Thread.Sleep(10 * attempt); }
        }
        Apply(entry);
        return entry;
    }

    // How this execution was checked: none, replay-ok or replay-failed (the last `oml code verify`).
    public string Verification =>
        Verify is null ? "none" : Verify["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var yes) && yes ? "replay-ok"
        : "replay-failed";

    // records.py summary(): one row of `oml code executions`.
    public JsonObject Summary() => new()
    {
        ["executionId"] = Id,
        ["status"] = Status,
        ["session"] = Start["session"]?.DeepClone(),
        ["agent"] = Start["agent"]?.DeepClone(),
        ["startedAt"] = Start["ts"]?.DeepClone(),
        ["passes"] = Passes,
        ["toolCalls"] = Calls.Values.Count(c => PyJson.Str(c["kind"]) == "tool" && PyJson.Str(c["state"]) == "applied"),
        ["verification"] = Verification,
    };

    public List<JsonObject> Pending =>
        Calls.Where(c => PyJson.Str(c.Value["state"]) == "pending" && !Approved.Contains(c.Key)).Select(c => c.Value)
            .ToList();

    public JsonObject? StandingFor(string path, double ttlS)
    {
        for (var i = Standing.Count - 1; i >= 0; i--)
        {
            var grant = Standing[i];
            var tools = (grant["tools"] as JsonArray ?? []).Select(PyJson.Str).ToList();
            if (!tools.Contains(path) && !tools.Contains("*")) continue;
            var given = PyJson.ParseTimestamp(PyJson.Str(grant["ts"]));
            if (ttlS > 0 && (given is null || (DateTime.UtcNow - given.Value).TotalSeconds > ttlS)) continue;
            return grant;
        }
        return null;
    }

    public double PausedFor() =>
        PyJson.ParseTimestamp(PausedAt) is { } at ? Math.Max(0, (DateTime.UtcNow - at).TotalSeconds) : 0;
}

// Session state and snippets, in the files the Python runtime uses (sessions.py): <home>/sessions/<name>.json and
// <home>/snippets/<name>.json, so a session's state carries over between the two hosts.
internal static class Stores
{
    static readonly System.Text.RegularExpressions.Regex SessionName = new(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$");
    static readonly System.Text.RegularExpressions.Regex SnippetName = new(@"^[a-z][a-z0-9_]{0,63}$");

    public static string CheckSession(string name) => SessionName.IsMatch(name) ? name
        : throw new HostError(
            "UsageError",
            $"session name '{name}' is not valid",
            "Use letters, digits, dot, dash or underscore, at most 64 characters.",
            2);

    public static JsonObject LoadSession(string home, string name)
    {
        var path = Path.Combine(home, "sessions", CheckSession(name) + ".json");
        return File.Exists(path) && PyJson.Parse(File.ReadAllText(path, Encoding.ASCII)) is JsonObject o ? o
            : new JsonObject();
    }

    public static void ApplyDelta(string home, string name, JsonObject set, IReadOnlyList<string> delete)
    {
        if (set.Count == 0 && delete.Count == 0) return;
        var path = Path.Combine(home, "sessions", CheckSession(name) + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var _ = FileLock(path + ".lock", TimeSpan.FromSeconds(15),
            () =>
                new HostError(
                    "Busy",
                    $"the state of session '{name}' is being written by another process",
                    "Run the program again. Agents that work in parallel are better off with a session each (--session NAME).",
                    1));
        var state = LoadSession(home, name);
        foreach (var key in delete) state.Remove(key);
        foreach (var (k, v) in set) state[k] = v?.DeepClone();
        WriteJson(path, state);
    }

    public static JsonObject GetSnippet(string home, string name)
    {
        if (!SnippetName.IsMatch(name))
            throw new HostError(
                "UsageError",
                $"snippet name '{name}' is not valid",
                "Use lowercase letters, digits and underscores, starting with a letter.",
                2);
        var path = Path.Combine(home, "snippets", name + ".json");
        if (!File.Exists(path))
            throw new HostError(
                "NotFound", $"no snippet '{name}'", "List them with: " + Host.Cmd("snippet", "list"), 5);
        return PyJson.Parse(File.ReadAllText(path, Encoding.ASCII)) as JsonObject ?? new JsonObject();
    }

    // json.dumps(value, ensure_ascii=True, indent=1), replaced atomically.
    public static void WriteJson(string path, JsonNode value)
    {
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(temp, Indented(value, 1, 0), Encoding.ASCII);
        for (var attempt = 1; ; attempt++)
        {
            try { File.Move(temp, path, overwrite: true); return; }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < 20)
            {
                Thread.Sleep(10 * attempt);
            }
        }
    }

    static string Indented(JsonNode? node, int indent, int level)
    {
        var pad = new string(' ', indent * (level + 1));
        var close = new string(' ', indent * level);
        switch (node)
        {
            case JsonObject o when o.Count > 0:
                return "{\n" + string.Join(
                    ",\n",
                    o.Select(p => pad + PyJson.Quote(p.Key) + ": " + Indented(p.Value, indent, level + 1))) + "\n"
                        + close + "}";
            case JsonArray a when a.Count > 0:
                return "[\n" + string.Join(
                    ",\n", a.Select(v => pad + Indented(v, indent, level + 1))) + "\n" + close + "]";
            default:
                return PyJson.Dumps(node);
        }
    }

    // records.file_lock: create the file exclusively; one that is older than a minute is taken over.
    public static IDisposable FileLock(string path, TimeSpan wait, Func<Exception> busy)
    {
        var until = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                var stream =
                    new FileStream(
                        path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                try
                {
                    var pid = Encoding.ASCII.GetBytes(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                    stream.Write(pid);
                    stream.Flush();
                    return stream;
                }
                catch
                {
                    stream.Dispose(); // DeleteOnClose removes the file, so the next attempt can create it
                    throw;
                }
            }
            catch (IOException)
            {
                if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromMinutes(1))
                    BestEffort.DeleteFile(path); // another process may take the stale lock first
                if (DateTime.UtcNow > until) throw busy();
                Thread.Sleep(20);
            }
        }
    }
}

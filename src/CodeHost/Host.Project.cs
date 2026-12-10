using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.CodeHost;

// prune and snippet (see Host.Ported.cs); init is in Host.Project.Init.cs and doctor in Host.Project.Doctor.cs. Each
// returns null for an option or a shape it does not take, and the Python host then answers as before (argparse says
// what is wrong; a state this host cannot match to the character is the Python host's too).
internal sealed partial class Host
{
    // -- prune ----------------------------------------------------------------------------------------------------

    // cli.cmd_prune: runtime.prune over <home>/executions, the records both hosts write. The C# host's own runtime log
    // (<home>/host/executions/<id>.jsonl) goes with its record; freedBytes leaves it out, as the Python host's does.
    int? CmdPrune(List<string> rest, bool json)
    {
        var a = ProjectArgs.Parse(rest, ["--older-than", "--max-executions"], ["--dry-run"], numeric: ["--older-than", "--max-executions"]);
        if (a is null || a.Positional.Count != 0) return null;
        double? olderThan = null;
        long? maxExecutions = null;
        if (a.Values.TryGetValue("--older-than", out var o))
        {
            if (!double.TryParse(o.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || !double.IsFinite(d)) return null;
            olderThan = d;
        }
        if (a.Values.TryGetValue("--max-executions", out var m))
        {
            if (!Regex.IsMatch(m, @"^[+-]?[0-9]+$") || !long.TryParse(m, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)) return null;
            maxExecutions = n;
        }
        var retention = Config["retention"];
        double age = 30, count = 2000;
        if (retention is not null)
        {
            if (retention is not JsonObject r) return null;
            foreach (var (k, v) in r)
            {
                if (k is not ("max_age_days" or "max_executions") || Number(v) is not { } x || x < 0) return null;
                if (k == "max_age_days") age = x; else count = x;
            }
        }
        var dryRun = a.Flags.Contains("--dry-run");
        var ageDays = olderThan ?? age;
        var keepCount = maxExecutions ?? count;
        if (ageDays < 0 || keepCount < 0) throw new HostError("UsageError", "the limits of prune cannot be negative", "Use 0 to turn a limit off.", 2);
        var report = PruneRecords(ageDays * 86400.0, (long)keepCount, dryRun);
        if (json) Out(PyJson.Dumps(report));
        else
            Out(string.Format(CultureInfo.InvariantCulture, "{0} {1} execution(s), {2} MB; {3} kept", dryRun ? "would remove" : "removed",
                PyJson.Str(report["removed"]) ?? report["removed"]!.ToJsonString(), ProjectArgs.Fixed1(Number(report["freedBytes"])!.Value / 1e6), report["kept"]!.ToJsonString()));
        return 0;
    }

    // records.py prune(): finished executions older than maxAgeS go, and the oldest beyond maxExecutions (0: no limit);
    // a running one only when nobody holds it and it is an hour idle; a paused one only for its age.
    JsonObject PruneRecords(double maxAgeS, long maxExecutions, bool dryRun)
    {
        var folder = Record.Folder(Home);
        var engine = Path.Combine(EngineHome, "executions");
        var ids = Directory.Exists(folder)
            ? Directory.GetFiles(folder, "ex_*.jsonl").Select(Path.GetFileNameWithoutExtension).OfType<string>().OrderBy(Started).ThenBy(x => x, StringComparer.Ordinal).ToList()
            : [];
        var now = DateTime.UtcNow;
        var surplus = maxExecutions > 0 ? ids.Take((int)Math.Max(0, Math.Min(ids.Count, ids.Count - maxExecutions))).ToHashSet() : [];
        var doomed = new List<string>();
        foreach (var id in ids)
        {
            var path = Path.Combine(folder, id + ".jsonl");
            double idle;
            try { idle = (now - File.GetLastWriteTimeUtc(path)).TotalSeconds; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            var tooOld = maxAgeS > 0 && idle > maxAgeS;
            if (!tooOld && !surplus.Contains(id)) continue;
            var status = Record.Open(Home, id).Status;
            if (status == "running" && (HeldBy(Path.Combine(folder, id + ".lock")) || idle < 3600)) continue;
            if (status == "paused" && !tooOld) continue;
            doomed.Add(id);
        }
        long freed = 0;
        foreach (var id in doomed)
            foreach (var path in FilesOf(folder, engine, id))
            {
                try
                {
                    if (!path.StartsWith(engine, StringComparison.OrdinalIgnoreCase)) freed += new FileInfo(path).Length; // as the Python host counts
                    if (!dryRun) File.Delete(path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        if (!dryRun)
        {
            PruneHelpers(folder, ids.Except(doomed).ToList());
            try // a runtime log whose record is gone (as Host.AutoPrune settles them)
            {
                if (Directory.Exists(engine))
                    foreach (var file in Directory.GetFiles(engine, "ex_*.jsonl"))
                        if (!File.Exists(Path.Combine(folder, Path.GetFileName(file)))) File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return new JsonObject { ["removed"] = doomed.Count, ["kept"] = ids.Count - doomed.Count, ["freedBytes"] = freed, ["dryRun"] = dryRun };
    }

    // The files of one execution: its record, worker log, cancel and lock files, its blobs and outputs, its runtime log.
    IEnumerable<string> FilesOf(string folder, string engine, string id)
    {
        var files = new List<string>
        {
            Path.Combine(folder, id + ".jsonl"), Path.Combine(folder, id + ".worker.log"), Path.Combine(folder, id + ".cancel"),
            Path.Combine(folder, id + ".lock"), Path.Combine(engine, id + ".jsonl"),
        };
        foreach (var (dir, pattern) in new[] { (Path.Combine(Home, "blobs"), id + "-*.json"), (Path.Combine(Home, "outputs"), id + "-*.txt") })
            if (Directory.Exists(dir)) files.AddRange(Directory.GetFiles(dir, pattern));
        return files.Where(File.Exists);
    }

    // The helper snapshots that no remaining execution started with.
    void PruneHelpers(string folder, List<string> remaining)
    {
        var dir = Path.Combine(Home, "helpers");
        if (!Directory.Exists(dir)) return;
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in remaining)
        {
            string line;
            try { using var reader = new StreamReader(Path.Combine(folder, id + ".jsonl"), Encoding.UTF8); line = reader.ReadLine() ?? ""; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { line = ""; }
            JsonNode? sha = null;
            try { if (PyJson.Parse(line) is JsonObject first) sha = first["helpers_sha256"]; }
            catch (JsonException) { }
            wanted.Add(Py(sha));
        }
        foreach (var file in Directory.GetFiles(dir, "*.json"))
            if (!wanted.Contains(Path.GetFileNameWithoutExtension(file)))
            {
                try { File.Delete(file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
    }

    // records.py holder(): the lock file names a process that is still running.
    static bool HeldBy(string lockFile)
    {
        try
        {
            if (!int.TryParse(File.ReadAllText(lockFile, Encoding.ASCII).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) || pid <= 0) return false;
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; } // access denied: it exists, it is just not ours
    }

    // -- snippet --------------------------------------------------------------------------------------------------

    static readonly Regex SnippetNameRule = new(@"^[a-z][a-z0-9_]{0,63}$");

    int? CmdSnippet(List<string> rest, bool json)
    {
        var a = ProjectArgs.Parse(rest, ["--from", "--description"], []);
        if (a is null || a.Positional.Count is < 1 or > 2 || a.Positional[0] is not ("save" or "list" or "delete")) return null;
        var action = a.Positional[0];
        var name = a.Positional.Count > 1 ? a.Positional[1] : null;
        a.Values.TryGetValue("--from", out var source);
        a.Values.TryGetValue("--description", out var description);
        var dir = Path.Combine(Home, "snippets");
        if (action == "save")
        {
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(source))
                throw new HostError("UsageError", "snippet save needs a name and --from", Cmd("snippet", "save", "NAME", "--from", "EXECUTION_ID"), 2);
            var id = ResolveRef(source, Agent);
            var record = Record.Open(Home, id);
            if (record.Status != "completed")
                throw new HostError("StateError", $"execution {id} is {record.Status}; only a completed execution can become a snippet", null, 2);
            if (PyJson.Str(record.Start["code"]) is not { } code) return null;
            var path = SnippetPath(dir, name);
            if (path is null) return null;
            var saved = new JsonObject
            {
                ["name"] = name,
                ["description"] = description ?? "",
                ["code"] = code,
                ["sourceExecution"] = id,
                ["savedAt"] = PyJson.Timestamp(),
            };
            Directory.CreateDirectory(dir);
            Stores.WriteJson(path, saved);
            Out(json ? PyJson.Dumps(saved) : $"saved snippet {name} from {id}");
            return 0;
        }
        if (action == "delete")
        {
            if (string.IsNullOrEmpty(name)) throw new HostError("UsageError", "snippet delete needs a name", null, 2);
            var path = SnippetPath(dir, name);
            if (path is null) return null;
            if (!File.Exists(path))
            {
                if (ProjectArgs.PyRepr(name) is not { } shown) return null;
                throw new HostError("NotFound", $"no snippet {shown}", null, 5);
            }
            File.Delete(path);
            Out(json ? PyJson.Dumps(new JsonObject { ["deleted"] = name }) : $"deleted snippet {name}");
            return 0;
        }
        var rows = new JsonArray();
        if (Directory.Exists(dir))
            foreach (var file in Directory.GetFiles(dir, "*.json").Where(f => f.EndsWith(".json", StringComparison.Ordinal)).Order(StringComparer.OrdinalIgnoreCase))
            {
                try { if (PyJson.Parse(File.ReadAllText(file, Encoding.ASCII)) is JsonObject row && row["name"] is not null) rows.Add(row); else return null; }
                catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
            }
        if (json) Out(PyJson.Dumps(rows));
        else
        {
            foreach (var row in rows.OfType<JsonObject>())
                Out($"{Py(row["name"])}    {(row.ContainsKey("description") ? Py(row["description"]) : "")}  (from {Py(row["sourceExecution"])})");
            if (rows.Count == 0) Out("no snippets yet");
        }
        return 0;
    }

    // The snippet's file, after sessions.py's name check (a UsageError), or null for a name whose message needs Python's repr.
    string? SnippetPath(string dir, string name)
    {
        if (!SnippetNameRule.IsMatch(name))
        {
            if (ProjectArgs.PyRepr(name) is not { } shown) return null;
            throw new HostError("UsageError", $"snippet name {shown} is not valid", "Use lowercase letters, digits and underscores, starting with a letter.", 2);
        }
        return Path.Combine(dir, name + ".json");
    }

    // records.py resolve_id: an id, a unique prefix, "last" (the last of this agent when it has a name), or a log file's name.
    string ResolveRef(string reference, string agent)
    {
        var text = reference.Trim();
        var leaf = text.Replace('\\', '/');
        leaf = leaf[(leaf.LastIndexOf('/') + 1)..];
        var name = leaf.StartsWith("ex_", StringComparison.Ordinal) && leaf.EndsWith(".jsonl", StringComparison.Ordinal) ? leaf[..^".jsonl".Length] : text;
        var folder = Record.Folder(Home);
        var ids = Directory.Exists(folder)
            ? Directory.GetFiles(folder, "ex_*.jsonl").Select(Path.GetFileNameWithoutExtension).OfType<string>().OrderBy(Started).ThenBy(x => x, StringComparer.Ordinal).ToList()
            : [];
        if (name == "last")
        {
            if (ids.Count == 0) throw new HostError("NotFound", "there are no executions yet", null, 5);
            if (agent.Length > 0 && agent != "anonymous")
            {
                foreach (var candidate in Enumerable.Reverse(ids.Skip(Math.Max(0, ids.Count - 500))))
                    if (StartedBy(folder, candidate) == agent) return candidate;
                throw new HostError("NotFound", $"agent {ProjectArgs.PyRepr(agent) ?? "'" + agent + "'"} has no executions here yet",
                    "'last' means the last execution of the agent that asks. Use an execution id, or see all of them with: " + Cmd("executions"), 5);
            }
            return ids[^1];
        }
        if (ids.Contains(name)) return name;
        var matches = ids.Where(i => i.StartsWith(name, StringComparison.Ordinal)).ToList();
        if (matches.Count == 1) return matches[0];
        if (matches.Count > 0)
            throw new HostError("NotFound", $"{ProjectArgs.PyRepr(name) ?? "'" + name + "'"} matches {matches.Count} executions: {string.Join(", ", matches.Take(5))}", null, 5);
        throw new HostError("NotFound", $"no execution {ProjectArgs.PyRepr(name) ?? "'" + name + "'"}", "List them with: " + Cmd("executions"), 5);
    }

    static string? StartedBy(string folder, string id)
    {
        try
        {
            using var reader = new StreamReader(Path.Combine(folder, id + ".jsonl"), Encoding.UTF8);
            return PyJson.Parse(reader.ReadLine() ?? "") is JsonObject first ? PyJson.Str(first["agent"]) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}

// The part of argparse these commands use: --name value, --name=value, flags and positionals, exact option names only.
// Anything else (an abbreviation, -h, --, an option without its value, a value that starts with a dash) is null, and the
// Python host's argparse says what is wrong.
internal sealed class ProjectArgs
{
    public List<string> Positional { get; } = [];
    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Flags { get; } = new(StringComparer.Ordinal);

    public static ProjectArgs? Parse(List<string> rest, string[] valued, string[] flags, string[]? numeric = null)
    {
        var a = new ProjectArgs();
        for (var i = 0; i < rest.Count; i++)
        {
            var token = rest[i];
            if (token == "-" || !token.StartsWith('-')) { a.Positional.Add(token); continue; }
            if (!token.StartsWith("--", StringComparison.Ordinal) || token == "--") return null;
            string? inline = null;
            var name = token;
            if (token.IndexOf('=') is > 2 and var eq) { inline = token[(eq + 1)..]; name = token[..eq]; }
            if (flags.Contains(name))
            {
                if (inline is not null) return null;
                a.Flags.Add(name);
            }
            else if (valued.Contains(name))
            {
                if (inline is null)
                {
                    if (i + 1 >= rest.Count) return null;
                    inline = rest[++i];
                    // A value that starts with a dash is another option to argparse, except a negative number where the option is a number.
                    if (inline.StartsWith('-') && inline.Length > 1 && !(numeric?.Contains(name) == true && Regex.IsMatch(inline, @"^-[0-9]+$|^-[0-9]*\.[0-9]+$"))) return null;
                }
                a.Values[name] = inline;
            }
            else return null;
        }
        return a;
    }

    // repr() of a str, for the printable ASCII this host is sure of; null for anything else.
    public static string? PyRepr(string text)
    {
        foreach (var c in text) if (c < ' ' || c > '~') return null;
        var quote = text.Contains('\'') && !text.Contains('"') ? '"' : '\'';
        var sb = new StringBuilder().Append(quote);
        foreach (var c in text)
        {
            if (c == '\\' || c == quote) sb.Append('\\');
            sb.Append(c);
        }
        return sb.Append(quote).ToString();
    }

    // "%.1f": correctly rounded, a tie to the even digit (.NET rounds a tie away from zero).
    public static string Fixed1(double x)
    {
        var quarters = x * 4;
        if (quarters == Math.Floor(quarters) && ((long)quarters & 1) == 1) return (Math.Round(x * 10, MidpointRounding.ToEven) / 10).ToString("F1", CultureInfo.InvariantCulture);
        return x.ToString("F1", CultureInfo.InvariantCulture);
    }
}

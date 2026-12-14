using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Project;
using OmlCli.Qa.Engines;
using OmlCli.Shared.Terminal;

namespace OmlCli.Qa.Cache;

static partial class QaCache
{
    // `oml browser cache`

    public static int Command(string[] args)
    {
        if (args.Length == 0) throw new QaUsage(Usage);
        var (positional, options) = Split(args[1..], ["--dir", "--script", "--step"], ["--all"]);
        switch (args[0])
        {
            case "list": TerminalOutput.PrintNode(List(options)); return 0;
            case "show" when positional.Count == 1:
                TerminalOutput.PrintNode(Find(options, positional[0]).Recording);
                return 0;
            case "clear": TerminalOutput.PrintNode(Clear(options, positional)); return 0;
            case "save" when positional.Count == 1: TerminalOutput.PrintNode(Save(options, positional[0])); return 0;
            default: throw new QaUsage(Usage);
        }
    }

    const string Usage =
        "oml browser cache list [--dir <project> | --script <file>] | show <id> | clear <id>... | clear --script <file> | clear --all | save --script <file> --step <n> <recording.json>";

    static (List<string>, Dictionary<string, string?>) Split(string[] args, string[] valued, string[] flags)
    {
        var positional = new List<string>();
        var options = new Dictionary<string, string?>();
        for (var i = 0; i < args.Length; i++)
            if (valued.Contains(args[i]) && i + 1 < args.Length) options[args[i]] = args[++i];
            else if (flags.Contains(args[i])) options[args[i]] = null;
            else if (args[i].StartsWith("--", StringComparison.Ordinal))
                throw new QaUsage($"Unknown or incomplete option {args[i]}. {Usage}");
            else positional.Add(args[i]);
        return (positional, options);
    }

    static string FolderFor(Dictionary<string, string?> o) => FolderOf(
        o.GetValueOrDefault("--dir") is { } dir ? Path.GetFullPath(dir)
        : o.GetValueOrDefault("--script") is { } script ? RootFor(script)
        : ProjectConfig.RootOf(Environment.CurrentDirectory) ?? Environment.CurrentDirectory);

    static IEnumerable<(string File, string State)> Files(string folder)
    {
        if (!Directory.Exists(folder)) yield break;
        foreach (var f in Directory.EnumerateFiles(folder, "*.json").Order(StringComparer.Ordinal))
            yield return (f, f.EndsWith(".stale.json", StringComparison.OrdinalIgnoreCase) ? "stale" : "saved");
        var pending = Path.Combine(folder, "pending");
        if (Directory.Exists(pending))
            foreach (var f in Directory.EnumerateFiles(pending, "*.json").Order(StringComparer.Ordinal))
                yield return (f, "pending");
    }

    static JsonObject List(Dictionary<string, string?> o)
    {
        var folder = FolderFor(o);
        var only = o.GetValueOrDefault("--script") is { } s ? new Context(s, null, false).Rel : null;
        var list = new JsonArray();
        foreach (var (file, state) in Files(folder))
        {
            var r = Read(file);
            if (r is null) { list.Add(new JsonObject { ["file"] = file, ["state"] = "unreadable" }); continue; }
            if (only is not null && r["script"]?.GetValue<string>() != only) continue;
            list.Add(new JsonObject
            {
                ["id"] = Path.GetFileName(file).Split('.')[0],
                ["state"] = Truncated(r) ? "truncated" : state == "pending" && Actions(r).Count == 0 ? "waiting"
                    : state,
                ["script"] = r["script"]?.DeepClone(),
                ["step"] = r["step"]?.DeepClone(),
                ["cache"] = r["cache"]?.DeepClone(),
                ["instruction"] = r["instruction"]?.DeepClone(),
                ["actions"] = Actions(r).Count,
                ["source"] = r["source"]?.DeepClone(),
                ["recorded"] = r["recorded"]?.DeepClone(),
                ["file"] = file,
            });
        }
        return QaCommand.Prune(new JsonObject { ["folder"] = folder, ["recordings"] = list, ["count"] = list.Count });
    }

    static (string File, JsonObject Recording) Find(Dictionary<string, string?> o, string id)
    {
        var folder = FolderFor(o);
        foreach (var (file, _) in Files(folder))
            if (Path.GetFileName(file).StartsWith(id, StringComparison.OrdinalIgnoreCase) && id.Length >= 6
                && Read(file) is { } r) return (file, r);
        throw new QaUsage($"No recording {id} in {folder}. oml browser cache list shows them.");
    }

    // Deletes recordings, only files inside the cache folder.
    static JsonObject Clear(Dictionary<string, string?> o, List<string> ids)
    {
        var folder = Path.GetFullPath(FolderFor(o));
        var only = o.GetValueOrDefault("--script") is { } s ? new Context(s, null, false).Rel : null;
        if (ids.Count == 0 && only is null && !o.ContainsKey("--all"))
            throw new QaUsage(
                "browser cache clear: name what to clear: one or more ids (oml browser cache list), --script <file>, or --all.");
        var removed = new JsonArray();
        foreach (var (file, _) in Files(folder).ToList())
        {
            var full = Path.GetFullPath(file);
            if (!full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            var name = Path.GetFileName(full);
            var pick = o.ContainsKey("--all")
                || ids.Any(i => i.Length >= 6 && name.StartsWith(i, StringComparison.OrdinalIgnoreCase))
                || only is not null && Read(full)?["script"]?.GetValue<string>() == only;
            if (!pick) continue;
            File.Delete(full);
            removed.Add(full);
        }
        return new JsonObject { ["folder"] = folder, ["cleared"] = removed.Count, ["files"] = removed };
    }

    // browser cache save --script <file> --step <n> <recording.json>: the recorder snippet's recording (from the
    // agent's own browser) becomes the pending recording of that agent step; the next run replays it and keeps it when
    // the next check passes.
    static JsonObject Save(Dictionary<string, string?> o, string recordingFile)
    {
        var script = o.GetValueOrDefault("--script")
            ?? throw new QaUsage("browser cache save: give --script <file> and --step <n>.");
        if (!int.TryParse(o.GetValueOrDefault("--step"), System.Globalization.CultureInfo.InvariantCulture, out var n)
            || n < 1) throw new QaUsage("browser cache save: --step is the agent step's number (1 is the first step).");
        var root = QaCommand.ReadQaFile(script);
        if (!root.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array
            || steps.GetArrayLength() < n)
            throw new QaUsage($"{script} has no step {n}.");
        var step = steps[n - 1];
        if (step.ValueKind != JsonValueKind.Object || !step.TryGetProperty("act", out var act)
            || act.GetString() is not { Length: > 0 } instruction)
            throw new QaUsage($"step {n} of {script} is not an agent step ({{\"act\": \"...\"}}).");
        var name = step.TryGetProperty("cache", out var c) ? c.GetString() : null;
        Uri? baseUrl = root.TryGetProperty("baseUrl", out var b) && b.GetString() is { } bt
            && Uri.TryCreate(bt.EndsWith('/') ? bt : bt + "/", UriKind.Absolute, out var bu) ? bu : null;
        var context = new Context(script, baseUrl, false);
        var (given, list) = ReadRecording(recordingFile);
        var notes = new List<string>();
        var truncated = given?["truncated"]?.GetValue<bool>() == true;
        if (truncated)
            notes.Add(
                $"the recorder stopped at {MaxActions} actions: the recording is truncated and never replays. Split the step.");
        if (list.Count == 0)
            throw new QaUsage(
                $"{recordingFile} has no actions. Run the snippet in the page, do the step there, then take the recording.");
        // The waiting file the run wrote when it stopped at this step says where the step starts.
        var waiting = Files(context.Folder).Where(f => f.State == "pending").Select(f => (f.File, R: Read(f.File)))
            .Where(x => x.R is not null && x.R["script"]?.GetValue<string>() == context.Rel
                && (x.R["step"]?.GetValue<int>() == n || name is not null && x.R["cache"]?.GetValue<string>() == name)
                && Normalize(x.R["instruction"]?.GetValue<string>() ?? "") == Normalize(instruction))
            .OrderByDescending(x => File.GetLastWriteTimeUtc(x.File)).FirstOrDefault();
        JsonObject pending;
        if (waiting.R is { } w) pending = w;
        else
        {
            var start = given?["start"]?.GetValue<string>()
                ?? throw new QaUsage(
                    $"oml has no waiting file for step {n} and {recordingFile} has no start URL. Run oml browser run {script} first: it stops at the step and writes one.");
            var route = Route(start, baseUrl);
            pending = Stub(context, context.Key(n, instruction, name, route, "cdp"), n, instruction, name, route,
                "cdp");
        }
        var actions = StoreActions(list, pending, recordingFile, notes, ref truncated);
        pending["actions"] = actions;
        pending["truncated"] = truncated;
        pending["source"] = "recorder";
        pending["recorded"] = DateTime.Now.ToString("s", System.Globalization.CultureInfo.InvariantCulture);
        var file = context.PendingFile(pending["key"]!.GetValue<string>());
        Write(file, pending);
        return QaCommand.Prune(new JsonObject
        {
            ["saved"] = "pending",
            ["file"] = file,
            ["step"] = n,
            ["actions"] = actions.Count,
            ["truncated"] = truncated ? true : null,
            ["notes"] = new JsonArray([.. notes.Select(x => (JsonNode)x)]),
            ["next"] = truncated
                ? "This recording never replays. Split the agent step into smaller ones and record each."
                : $"oml browser run {script}: oml replays the actions in its own browser and saves the recording when the next check passes.",
        });
    }

    static (JsonNode? Given, JsonArray List) ReadRecording(string recordingFile)
    {
        if (!File.Exists(recordingFile)) throw new QaUsage($"No recording file at {recordingFile}.");
        JsonNode? given;
        try { given = JsonNode.Parse(File.ReadAllText(recordingFile)); }
        catch (JsonException e) { throw new QaUsage($"{recordingFile} is not valid JSON: {e.Message}"); }
        var list = given as JsonArray ?? given?["actions"] as JsonArray
            ?? throw new QaUsage(
                $"{recordingFile}: give the recorder's JSON ({{\"start\": ..., \"actions\": [...]}}, from window.__omlRecording.take()).");
        return (given, list);
    }

    // The recorder's actions as the cache stores them, with a note and a truncated recording for what cannot replay.
    static JsonArray StoreActions(JsonArray list, JsonObject pending, string recordingFile, List<string> notes,
        ref bool truncated)
    {
        var actions = new JsonArray();
        foreach (var item in list)
        {
            if (item is not JsonObject a)
                throw new QaUsage(
                    $"{recordingFile}: each action is an object such as {{\"do\": \"click\", \"target\": {{...}}}}.");
            if (actions.Count >= MaxActions)
            {
                truncated = true;
                notes.Add($"over {MaxActions} actions: the recording is truncated and never replays.");
                break;
            }
            var kind = a["do"]?.GetValue<string>() ?? "";
            if (kind == "frame")
            {
                // The snippet saw the keyboard go into an iframe and nothing of what was done there.
                truncated = true;
                notes.Add(
                    $"something was done inside the iframe {a["frame"]?.GetValue<string>() ?? "of the page"}, which the snippet does not see (it records the page it runs in): the recording is truncated and never replays. Do this step in a session with oml browser do (it acts inside iframes of any origin).");
                continue;
            }
            if (a["tooLong"] is not null)
            {
                truncated = true;
                notes.Add($"a typed text is over {MaxTyped} characters: the recording is truncated and never replays.");
            }
            var uniques = pending["uniques"] as JsonObject;
            actions.Add(
                Stored(kind, QaUnique.Map(a["target"], s => QaUnique.Template(s, uniques)) as JsonObject,
                    a["value"]?.GetValue<string>() is { } v ? QaUnique.Template(v, uniques) : null,
                    a["key"]?.GetValue<string>(), a["secret"]?.GetValue<bool>() == true, notes, ref truncated));
            if (a["tooLong"] is not null) actions[^1]!["value"] = null;
        }
        return actions;
    }

    // `oml browser recorder`

    public static int Recorder(string[] args)
    {
        var (positional, o) = Split(args, ["--out", "--testid-attr"], ["--full"]);
        if (positional.Count > 0)
            throw new QaUsage("oml browser recorder [--full] [--testid-attr <attribute>] [--out <file.js>]");
        var snippet = QaE2e.Resource("recorder.js")
            .Replace("__TESTID__", JsonSerializer.Serialize(o.GetValueOrDefault("--testid-attr") ?? "data-testid"));
        if (o.ContainsKey("--full"))
            snippet = snippet.Replace("/*READER*/null", "(" + QaE2e.Resource("read-semantics.js").Trim().TrimEnd(';')
                + ")");
        if (o.GetValueOrDefault("--out") is { } outFile)
        {
            File.WriteAllText(outFile, snippet);
            TerminalOutput.PrintObject(new
            {
                written = Path.GetFullPath(outFile),
                chars = snippet.Length,
                full = o.ContainsKey("--full"),
                next =
                    "Run the file's text with your browser's JavaScript tool in the app's page, again after every page load; do the step; then evaluate JSON.stringify(window.__omlRecording.take()), write it to a file, and run oml browser cache save --script <script> --step <n> <file>."
            });
            return 0;
        }
        Console.Out.Write(snippet);
        return 0;
    }
}

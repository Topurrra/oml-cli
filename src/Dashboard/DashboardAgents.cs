using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Cli;
using OmlCli.Memory;
using OmlCli.Project;
using Result = OmlCli.Cli.InProcessCommand.Result;

namespace OmlCli;

// The agent pages' reads and the one write a person makes there:
// - the four ready prompts, read from prompts/ next to the skill (the repository, or the release zip);
// - the project memory, read straight from .oml/memory/memory.wal (records, never the index);
// - an edit of one memory record: `oml memory add <text> --supersedes <id>` (memory is append-only, the old record
// stays
//   in the history), and `oml memory retract <id> --why`. Both are refused when the project's memory.write is off, and
//   a text that looks like a secret is refused here before oml memory checks it again;
// - the Impact page's map: `oml map build` for the folder of the picked module (a new map, or the incremental rebuild
// of
//   the map that already reads that folder), so a person never types a map command.
static partial class Dashboard
{
    // The file names without .md: the prompts check reads every source file for the old root paths of these files.
    static readonly (string id, string name)[] PromptFiles =
        [("first", "FirstPrompt"), ("update", "PromptAfterUpdate"), ("continue", "ContinuePrompt"), ("compact", "CompactPrompt")];

    static Reply Prompts()
    {
        var folder =
            CreateCommand.SkillFolder() is { } skill ? Path.Combine(Path.GetDirectoryName(skill)!, "prompts") : null;
        var list = new JsonArray();
        foreach (var (id, name) in PromptFiles)
        {
            var file = name + ".md";
            var path = folder is null ? null : Path.Combine(folder, file);
            if (path is null || !File.Exists(path))
            {
                list.Add(new JsonObject
                {
                    ["id"] = id,
                    ["file"] = file,
                    ["missing"] = true,
                    ["fix"] =
                        $"prompts/{file} is not next to this oml. Unpack the whole release zip again, or run oml update."
                });
                continue;
            }
            var text = File.ReadAllText(path).Replace("\r\n", "\n");
            var cut = text.IndexOf("\n---\n", StringComparison.Ordinal);
            var head = cut < 0 ? "" : text[..cut];
            var title = Regex.Match(head, @"(?m)^# (.+)$").Groups[1].Value.Trim();
            var intro =
                string.Join(
                    " ", head.Split('\n').Where(l => l.Trim().Length > 0 && !l.StartsWith('#')).Select(l => l.Trim()));
            list.Add(new JsonObject
            {
                ["id"] = id,
                ["file"] = file,
                ["path"] = path,
                ["title"] = title.Length > 0 ? title : Path.GetFileNameWithoutExtension(file),
                ["intro"] = intro,
                ["text"] = (cut < 0 ? text : text[(cut + 5)..]).Trim() + "\n",
            });
        }
        return new Reply(200, new JsonObject { ["prompts"] = list, ["folder"] = folder });
    }

    static string MemoryFolder(string? typed) =>
        ProjectDir(typed) ?? CodeMode.ProjectRoot(Environment.CurrentDirectory);

    // memory.write of the project (and every profile that governs it): off means nobody edits memory from here.
    static string? MemoryWriteOff(string dir) =>
        ProjectConfig.ConcernOf([], dir).AllOn("memory.write") ? null
            : "Editing is off: memory.write is off in this project's settings.";

    static Reply MemoryRecords(string? typed, bool all)
    {
        var dir = MemoryFolder(typed);
        var body = new JsonObject
        {
            ["dir"] = dir,
            ["file"] = File.Exists(MemStore.WalPathOf(dir)) ? MemStore.WalPathOf(dir) : MemStore.LogPathOf(dir),
            ["readOnly"] = MemoryWriteOff(dir)
        };
        var store = MemStore.Open(dir);
        if (store is null)
        {
            body["exists"] = false;
            body["records"] = new JsonArray();
            body["next"] = $"oml memory init --dir \"{dir}\"";
            return new Reply(200, body);
        }
        body["exists"] = true;
        MemState state;
        List<MemRecord> records;
        try
        {
            if (all)
            {
                var (scanned, problems, total, _) = store.Scan();
                state = new MemState { Total = total, Bad = problems.Count };
                foreach (var r in scanned) if (r.Sup >= 0) state.Replaced[r.Sup] = (r.Seq, r.Kind);
                records = scanned.Where(r => r.Kind != MemoryFormat.Retract).ToList();
            }
            else
            {
                state = store.Load(useIndex: false); // a read: no index is written
                records = state.LiveNow();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CommandException or FormatException
            or ArgumentException)
        {
            throw new BadInput(
                $"The memory of {dir} cannot be read ({e.Message}). Run: oml memory doctor --dir \"{dir}\"");
        }
        var list = new JsonArray();
        foreach (var r in records.OrderByDescending(r => r.Seq))
        {
            var replaced =
                state.Replaced.TryGetValue(r.Seq, out var by)
                ? (by.ByKind == MemoryFormat.Retract ? "retracted" : "superseded") : null;
            list.Add(new JsonObject
            {
                ["id"] = r.Seq,
                ["kind"] = r.Kind,
                ["text"] = MemorySecrets.Mask(r.Text),
                ["why"] = r.Why.Length == 0 ? null : MemorySecrets.Mask(r.Why),
                ["date"] = MemStore.Date(r.Ts),
                ["scope"] = r.Module.Length == 0 ? null : MemorySecrets.Mask(r.Module),
                ["elements"] = r.Elements.Length == 0 ? null : string.Join(", ", r.Elements.Select(MemorySecrets.Mask)),
                ["tags"] = r.Tags.Length == 0 ? null : string.Join(", ", r.Tags),
                ["src"] = r.Src.Length == 0 ? null : r.Src,
                ["status"] = replaced,
                ["replacedBy"] = replaced is null ? null : by.By,
            });
        }
        body["records"] = list;
        body["total"] = state.Total;
        body["damaged"] = state.Bad;
        body["kinds"] = new JsonArray(MemoryFormat.Kinds.Select(k => (JsonNode?)k).ToArray());
        return new Reply(200, body);
    }

    // A memory value from the page: plain text, never an option, never a secret (checked here and again by oml memory).
    static string MemoryText(JsonObject body, string name, string what, bool required)
    {
        var text = Str(body, name);
        if (text is null) return required ? throw new BadInput($"Write {what}.") : "";
        if (text.StartsWith('-'))
            throw new BadInput($"{char.ToUpperInvariant(what[0])}{what[1..]} cannot start with '-'.");
        if (text.Any(c => char.IsControl(c) && c != '\n'))
            throw new BadInput($"{char.ToUpperInvariant(what[0])}{what[1..]} has a control character.");
        if (MemorySecrets.Find(text) is { } secret)
            throw new BadInput(
                $"{char.ToUpperInvariant(what[0])}{what[1..]} holds what looks like a secret ({secret}). Nothing was written. Write what it is for instead, such as \"the token is in an environment variable\".");
        return text.Replace('\n', ' ');
    }

    static (string dir, MemStore store, MemRecord record) MemoryTarget(JsonObject body)
    {
        var dir = MemoryFolder(Str(body, "dir"));
        if (MemoryWriteOff(dir) is { } off) throw new BadInput(off + " Turn it on in Settings to edit memory here.");
        var store =
            MemStore.Open(dir)
            ?? throw new BadInput($"{dir} has no project memory yet. Start one with: oml memory init --dir \"{dir}\"");
        var id =
            body["id"] is JsonValue v && v.TryGetValue<int>(out var n) && n >= 0 ? n
            : throw new BadInput("Choose a record.");
        var record = store.ReadAt(id) ?? throw new BadInput($"There is no record {id} in this memory.");
        return (dir, store, record);
    }

    // Edit = a new record that supersedes the old one, with its scope, elements and tags kept unless the page changed
    // them.
    static async Task<Reply> MemoryEdit(JsonObject body)
    {
        var (dir, _, old) = MemoryTarget(body);
        var text = MemoryText(body, "text", "the record", true);
        var why = MemoryText(body, "why", "the reason", false);
        var kind = Str(body, "kind") ?? old.Kind;
        if (!MemoryFormat.Kinds.Contains(kind))
            throw new BadInput($"The kind must be one of: {string.Join(", ", MemoryFormat.Kinds)}.");
        var scope = body.ContainsKey("scope") ? MemoryText(body, "scope", "the scope", false) : old.Module;
        var args = new List<string>
        {
            "memory",
            "add",
            text,
            "--supersedes",
            old.Id,
            "--kind",
            kind,
            "--src",
            "dashboard",
            "--dir",
            dir
        };
        if (why.Length > 0) args.AddRange(["--why", why]);
        if (scope.Length > 0) args.AddRange(["--module", scope]);
        if (old.Elements.Length > 0) args.AddRange(["--elements", string.Join(",", old.Elements)]);
        if (old.Tags.Length > 0) args.AddRange(["--tags", string.Join(",", old.Tags)]);
        return Wrap(await Oml([.. args]));
    }

    static async Task<Reply> MemoryRetract(JsonObject body)
    {
        var (dir, _, old) = MemoryTarget(body);
        var why = MemoryText(body, "why", "the reason", true);
        return Wrap(await Oml("memory", "retract", old.Id, "--why", why, "--src", "dashboard", "--dir", dir));
    }

    // The map that already reads the module's folder (or the module, or a folder above it), else a new one named after
    // the folder. Either way `oml map build` runs: a known map reads only the files that changed since it was built.
    static async Task<Reply> ImpactMap(JsonObject body)
    {
        var module = ModuleFile(body);
        var folder = Path.GetDirectoryName(module)!;
        var listed = await Oml("map", "list");
        var maps = ((listed.Output as JsonObject)?["maps"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        bool Covers(string input)
        {
            string full;
            try
            {
                full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
            return full.Equals(module, StringComparison.OrdinalIgnoreCase)
                || full.Equals(folder, StringComparison.OrdinalIgnoreCase)
                || folder.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        var known =
            maps.FirstOrDefault(
                m =>
                    (m["inputs"] as JsonArray ?? []).Any(
                        i => i is JsonValue v && v.TryGetValue<string>(out var s) && Covers(s)));
        string project;
        Result r;
        if (known?["project"]?.GetValue<string>() is { } name)
        {
            project = name;
            r = await MapBuild([project]);
        }
        else
        {
            var names = maps.Select(m => m["project"]?.ToString() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
            var stem = MapSlug(folder);
            project = stem;
            for (var i = 2; names.Contains(project); i++) project = $"{stem[..Math.Min(stem.Length, 36)]}-{i}";
            r = await MapBuild([project, "--in", folder]);
        }
        return Wrap(r, new JsonObject { ["project"] = project, ["fresh"] = known is null, ["folder"] = folder });
    }

    // `oml map build` loads modules, which the dashboard's own runner does not offer: it runs as a child oml, hidden,
    // in a new work folder, so the .oml/map.json it writes in its current folder lands there and never in the person's
    // project or module folder. Its JSON answer and exit code come back as from any other command.
    static async Task<Result> MapBuild(string[] rest)
    {
        string[] args = ["map", "build", .. rest];
        var exe =
            Environment.ProcessPath
            ?? throw new BadInput(
                "oml cannot find its own program file to build the map. Run oml map build in a terminal.");
        var start = new System.Diagnostics.ProcessStartInfo(exe)
        {
            WorkingDirectory = NewWorkFolder("map"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var process =
            System.Diagnostics.Process.Start(start)
            ?? throw new BadInput("The map build did not start. Run oml map build in a terminal.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }   // the build ended on its own meanwhile
            return new Result(
                2,
                new JsonObject
                {
                    ["error"] =
                        "The map build took more than 30 minutes and was stopped. Run it in a terminal: " + CliText(
                            args)
                },
                "",
                CliText(args));
        }
        var text = (await output).Trim();
        JsonNode? parsed;
        try { parsed = text.Length == 0 ? null : JsonNode.Parse(text); }
        catch (JsonException) { parsed = JsonValue.Create(text); }
        return new Result(process.ExitCode, parsed, (await error).Trim(), CliText(args));
    }

    // A map name from a folder: lower-case letters, digits and hyphens, at most 40 (oml map build's rule).
    static string MapSlug(string folder)
    {
        var name = Path.GetFileName(folder);
        var parent = Path.GetFileName(Path.GetDirectoryName(folder) ?? "");
        // Generic folder names say little: the folder above joins them (oml-cli-modules, not modules).
        if (Regex.IsMatch(
            name,
            "^(modules?|src|oml|apps?|export|exports|pulled.*|uploaded.*|extracted.*)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) && parent.Length > 0) name = parent + "-" + name;
        var slug = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0) slug = "dashboard";
        if (slug.Length > 40) slug = slug[..40].TrimEnd('-');
        return slug;
    }

    // The impact page's data, from the report file it wrote (<script id="oml-impact">): the page shows it in plain
    // words.
    static JsonNode? ImpactData(string html)
    {
        if (!File.Exists(html)) return null;
        var m =
            Regex.Match(
                File.ReadAllText(html),
                "<script type=\"application/json\" id=\"oml-impact\">(.*?)</script>",
                RegexOptions.Singleline);
        if (!m.Success) return null;
        try { return JsonNode.Parse(m.Groups[1].Value); }
        catch (JsonException) { return null; }
    }
}

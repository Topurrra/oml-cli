using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Cli;
using OmlCli.Evolve;
using OmlCli.Shared.Terminal;

namespace OmlCli.Afk;

// `oml afk`: the end of a session. The person runs `oml afk plan` when they stop; it gathers the evidence of what the
// session touched and of the project (oml check, validate, the map's notices, browser results saved in the run folder,
// memory traps, team rules, the usage log) and ranks it. The afk skill (skill/frontend/afk) writes ideas from that and
// builds the best as staged copies; `idea` keeps them, `verify` runs review, check --diff and test scenarios on each,
// `report` writes one HTML file, `show` and `list` read it all (the dashboard page does the same).
//
// Nothing here installs, publishes, pulls or reaches a server or Service Studio: the commands it runs for evidence are
// oml's read commands in a child process, `verify` only reads the staged copies, and a staged file is accepted only
// inside the run folder .afk/<date>/. Every run is checked against the usage log: a gated command in the window of the
// run is named in the report. Runs in the launcher, without Service Studio itself (the children load it).
static class AfkCommand
{
    public static readonly string[] ReadSubcommands = ["show", "list"];

    static readonly string[] ValueOptions =
    [
        "--dir", "--module", "--date", "--hours", "--since", "--out", "--top", "--title", "--status", "--kind",
        "--person", "--sees", "--evidence", "--size", "--risk",
        "--staged", "--review", "--preview", "--scenarios", "--reason", "--visual", "--decision", "--from", "--browser",
        "--section",
    ];
    static readonly string[] SwitchOptions = ["--no-check", "--open", "--remove", "--force"];

    public static int Run(string[] args)
    {
        args = Evidence.TakeNow(args);
        return CommandRunner.Run(() =>
        {
            if (args.Length == 0 || args[0] is "--help" or "-h" or "help" || args.Contains("--help")
                || args.Contains("-h"))
            {
                (args.Length == 0 ? Console.Error : Console.Out).WriteLine(CliUsage.For("afk"));
                return args.Length == 0 ? 2 : 0;
            }
            var o = OptionReader.Read(args[1..], ValueOptions, SwitchOptions, "Run 'oml afk --help'.");
            return args[0] switch
            {
                "plan" => Plan(o),
                "idea" => Idea(o),
                "note" => Note(o),
                "verify" => Verify(o),
                "report" => Report(o),
                "show" => Show(o),
                "list" => List(o),
                _ => throw new CommandException($"Unknown afk command '{args[0]}'.", 2, "Run 'oml afk --help'."),
            };
        }, CommandFailure.Files("Cannot read or write the afk files: "));
    }

    internal static readonly Regex DatePattern = new(@"^\d{4}-\d{2}-\d{2}(-[A-Za-z0-9]{1,16})?$");

    static string Today() => (Evidence.Fixed ?? DateTime.Now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // The project folder: --dir, else the nearest folder upwards that has .afk or .oml, else where the command runs.
    internal static string Root(ParsedOptions o)
    {
        var start = Path.GetFullPath(o.Get("--dir") ?? ".");
        if (!Directory.Exists(start))
            throw new CommandException($"Folder not found: {start}", 2, "Give the project folder with --dir.");
        if (o.Get("--dir") is not null) return start;
        for (var d = new DirectoryInfo(start); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, ".afk"))
                || Directory.Exists(Path.Combine(d.FullName, ".oml"))) return d.FullName;
        return start;
    }

    static string? Latest(string afk) => !Directory.Exists(afk) ? null
        : Directory.GetDirectories(afk).Select(d => Path.GetFileName(d)!).Where(n => DatePattern.IsMatch(n))
            .OrderBy(n => n, StringComparer.Ordinal).LastOrDefault();

    // The run folder .afk/<date>: --date, else today for a new run and the latest run for everything else.
    internal static string RunFolder(string root, ParsedOptions o, bool create)
    {
        var afk = Path.Combine(root, ".afk");
        var date = o.Get("--date");
        if (date is not null && !DatePattern.IsMatch(date))
            throw new CommandException(
                $"--date {date} is not a run name: use a date such as 2026-12-02, with a short word after it for a second run that day (2026-12-02-b).");
        date ??= create ? Today() : Latest(afk)
            ?? throw new CommandException("No afk run in this project yet.", 1, "Run: oml afk plan");
        var folder = Path.Combine(afk, date);
        if (!create && !Directory.Exists(folder))
            throw new CommandException($"No afk run {date} in {root}.", 1, Latest(afk) is { } latest
                ? $"The latest run is {latest}. Run: oml afk list" : "Run: oml afk plan");
        return folder;
    }

    internal static string Rel(string root, string path)
    {
        var full = Path.GetFullPath(path);
        var prefix = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full[prefix.Length..].Replace('\\', '/')
            : full.Replace('\\', '/');
    }

    internal static string Abs(string root, string rel) =>
        Path.GetFullPath(Path.IsPathRooted(rel) ? rel : Path.Combine(root, rel));

    internal static bool Inside(string folder, string path) =>
        Path.GetFullPath(path)
            .StartsWith(Path.GetFullPath(folder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);

    internal static void Save(string path, JsonNode node)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Written beside the file and moved into place, so a reader never sees half a file.
        var temp = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(temp, node.ToJsonString(JsonOutput.RelaxedIndented) + "\n",
            new System.Text.UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    // Held while ideas.json is read, changed and saved, so two oml afk commands (an agent and its subagents) do not
    // lose each other's write.
    internal static FileStream LockIdeas(string folder)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, ".ideas.lock");
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1,
                    FileOptions.DeleteOnClose);
            }
            catch (IOException) when (DateTime.UtcNow < until) { Thread.Sleep(50); }
            catch (IOException e)
            {
                throw new CommandException("Another oml afk command holds ideas.json for more than 30 seconds: "
                    + e.Message, 1);
            }
        }
    }

    internal static JsonObject? Load(string path)
    {
        if (!File.Exists(path)) return null;
        try { return JsonNode.Parse(File.ReadAllText(path)) as JsonObject; }
        catch (JsonException)
        {
            throw new CommandException($"{path} is not valid JSON. Move it away and run the command again.", 1);
        }
    }

    // .afk/ is the person's working set, not the project's: keep it out of git (the same note the skill gives).
    static void ExcludeFromGit(string root)
    {
        try
        {
            var git = Path.Combine(root, ".git");
            if (!Directory.Exists(git)) return;
            var exclude = Path.Combine(git, "info", "exclude");
            var text = File.Exists(exclude) ? File.ReadAllText(exclude) : "";
            if (text.Split('\n').Any(l => l.Trim() is ".afk/" or ".afk")) return;
            Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
            File.AppendAllText(exclude, (text.Length > 0 && !text.EndsWith('\n') ? "\n" : "") + ".afk/\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            /* best effort: .afk/ then shows in git status, nothing breaks */
        }
    }

    static int Plan(ParsedOptions o)
    {
        var root = Root(o);
        var folder = RunFolder(root, o, create: true);
        var date = Path.GetFileName(folder);
        Directory.CreateDirectory(Path.Combine(folder, "browser"));
        ExcludeFromGit(root);
        var doc = AfkEvidence.Gather(root, folder, date, o);
        Save(Path.Combine(folder, "evidence.json"), doc);
        var notes = Path.Combine(folder, "notes.md");
        if (!File.Exists(notes))
            File.WriteAllText(notes, AfkEvidence.NotesStart(doc), new System.Text.UTF8Encoding(false));
        // --top limits what is printed, and the output says so; evidence.json always holds every candidate.
        var shown = (JsonObject)doc.DeepClone();
        if (o.Get("--top") is { } topText)
        {
            if (!int.TryParse(topText, CultureInfo.InvariantCulture, out var top) || top < 1)
                throw new CommandException("--top must be a whole number from 1.");
            var all = (JsonArray)shown["candidates"]!;
            if (all.Count > top)
            {
                shown["candidatesShown"] = top;
                shown["candidatesNote"] =
                    $"--top {top}: {all.Count - top} lower-ranked candidates are left out of this output; evidence.json has all {all.Count}.";
                while (all.Count > top) all.RemoveAt(all.Count - 1);
            }
        }
        shown["file"] = Rel(root, Path.Combine(folder, "evidence.json"));
        shown["notes"] = Rel(root, notes);
        TerminalOutput.PrintNode(shown);
        return 0;
    }

    internal static readonly string[] Statuses = ["candidate", "built", "shrunk", "dropped", "not-built"];
    internal static readonly string[] Kinds =
        ["fix", "polish", "a11y", "perf", "copy", "layout", "error", "empty-state", "feature", "combined"];
    internal static readonly string[] Sizes = ["small", "medium", "large"];
    static readonly Regex IdPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,39}$");

    internal static JsonObject IdeasOf(string folder) =>
        Load(Path.Combine(folder, "ideas.json"))
            ?? new JsonObject { ["ideas"] = new JsonArray(), ["notes"] = new JsonArray() };

    static JsonArray Array(JsonObject o, string name) => o[name] as JsonArray ?? (JsonArray)(o[name] = new JsonArray());

    // Fields of one idea an option fills, in the order the report reads them.
    static readonly (string Option, string Field)[] IdeaFields =
    [
        ("--title", "title"), ("--person", "person"), ("--sees", "sees"), ("--evidence", "evidence"),
        ("--risk", "risk"), ("--reason", "reason"),
        ("--decision", "decision"), ("--visual", "visual"),
    ];

    static int Idea(ParsedOptions o)
    {
        var root = Root(o);
        var folder = RunFolder(root, o, create: false);
        var id = o.Words.FirstOrDefault()
            ?? throw new CommandException("Name the idea: oml afk idea <id> --title \"...\" [options].", 2,
                "Run 'oml afk --help'.");
        if (o.Words.Count > 1)
            throw new CommandException($"Unexpected '{o.Words[1]}'. Quote a title that has spaces.", 2,
                "Usage: oml afk idea <id> --title \"...\" [options]");
        if (!IdPattern.IsMatch(id))
            throw new CommandException(
                $"'{id}' is not an idea id: use letters, digits, '.', '_' and '-' (40 at most), such as i3 or slow-orders.");
        using var ideasLock = LockIdeas(folder);
        var data = IdeasOf(folder);
        var ideas = Array(data, "ideas");
        var existing = ideas.OfType<JsonObject>().FirstOrDefault(i => i["id"]?.GetValue<string>() == id);

        if (o.Has("--remove"))
        {
            if (existing is null) throw new CommandException($"No idea '{id}' in run {Path.GetFileName(folder)}.", 1);
            ideas.Remove(existing);
            Save(Path.Combine(folder, "ideas.json"), data);
            TerminalOutput.PrintNode(
                new JsonObject
                {
                    ["removed"] = id,
                    ["note"] = "Only the entry is gone; staged files and review files stay where they are.",
                    ["summary"] = Counts(ideas)
                });
            return 0;
        }

        var evidence = Load(Path.Combine(folder, "evidence.json"));
        var idea = existing ?? new JsonObject { ["id"] = id };
        if (o.Get("--from") is { } from) TakeFromCandidate(idea, o, evidence, folder, from);
        ApplyIdeaOptions(root, idea, o);
        var staged = ApplyIdeaFiles(root, folder, idea, o);
        if (staged is not null && idea["module"] is { } m
            && string.Equals(Abs(root, m.GetValue<string>()), staged, StringComparison.OrdinalIgnoreCase))
            throw new CommandException("--staged is the source module itself. An idea is always a new staged file.");

        if (existing is null)
        {
            if (idea["title"] is null)
                throw new CommandException($"A new idea needs --title (or --from <candidate>).", 2,
                    $"oml afk idea {id} --title \"...\" --person \"...\" --kind fix --size small");
            idea["status"] ??= id == "combined" ? "built" : "candidate";
            idea["kind"] ??= id == "combined" ? "combined" : "fix";
            ideas.Add(idea);
        }
        var statusNow = idea["status"]!.GetValue<string>();
        if (statusNow is "built" or "shrunk")
        {
            if (idea["staged"] is null)
                throw new CommandException(
                    $"An idea that is {statusNow} needs its staged file: --staged .afk/{Path.GetFileName(folder)}/<Module>.<n>-<idea>.oml",
                    2, "Make it first: oml apply <Module>.oml <idea>.json <staged.oml>");
            if (idea["module"] is null)
                throw new CommandException(
                    $"An idea that is {statusNow} needs --module <Module>.oml, the source its staged file came from (the install command names it).");
        }
        if (statusNow is "dropped" or "not-built" or "shrunk" && idea["reason"] is null)
            throw new CommandException($"An idea that is {statusNow} needs --reason: the evidence that decided it.", 2,
                $"oml afk idea {id} --status {statusNow} --reason \"...\"");
        idea["updated"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        Save(Path.Combine(folder, "ideas.json"), data);

        var next = new JsonArray();
        if (statusNow is "built" or "shrunk")
        {
            if (idea["verify"] is null)
                next.Add($"oml afk verify {id}   (review, check --diff and test scenarios of the staged file)");
            if (idea["preview"] is null
                && idea["kind"]?.GetValue<string>() is "polish" or "a11y" or "layout" or "copy" or "empty-state"
                or "feature")
                next.Add(
                    $"oml browser try <url> --css <file.css> --screenshot .afk/{Path.GetFileName(folder)}/{id}.png, then --preview with it");
        }
        else if (statusNow == "candidate")
            next.Add(
                $"build it: oml apply <Module>.oml <{id}>.json .afk/{Path.GetFileName(folder)}/<Module>.<n>-{id}.oml, then oml afk idea {id} --status built --module <Module>.oml --staged <that file>");
        TerminalOutput.PrintNode(
            new JsonObject { ["idea"] = idea.DeepClone(), ["summary"] = Counts(ideas), ["next"] = next });
        return 0;
    }

    static void TakeFromCandidate(JsonObject idea, ParsedOptions o, JsonObject? evidence, string folder, string from)
    {
        var candidate = (evidence?["candidates"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(c => c["id"]?.GetValue<string>() == from)
            ?? throw new CommandException($"No candidate '{from}' in evidence.json of run {Path.GetFileName(folder)}.",
                1, "oml afk show lists the candidates.");
        idea["from"] = from;
        if (idea["title"] is null && o.Get("--title") is null) idea["title"] = candidate["title"]!.DeepClone();
        if (idea["evidence"] is null && o.Get("--evidence") is null)
            idea["evidence"] = AfkEvidence.CandidateText(candidate);
        if (idea["module"] is null && o.Get("--module") is null
            && candidate["module"]?.GetValue<string>() is { Length: > 0 } cm) idea["module"] = cm;
        if (idea["kind"] is null && o.Get("--kind") is null && candidate["kind"] is { } ck)
            idea["kind"] = ck.DeepClone();
    }

    static void ApplyIdeaOptions(string root, JsonObject idea, ParsedOptions o)
    {
        foreach (var (option, field) in IdeaFields)
            if (o.Get(option) is { } value) idea[field] = Flat(value, option);
        if (o.Get("--status") is { } status)
            idea["status"] = Statuses.Contains(status) ? status
                : throw new CommandException($"--status {status}: one of {string.Join(", ", Statuses)}.");
        if (o.Get("--kind") is { } kind)
            idea["kind"] = Kinds.Contains(kind) ? kind
                : throw new CommandException($"--kind {kind}: one of {string.Join(", ", Kinds)}.");
        if (o.Get("--size") is { } size)
            idea["size"] = Sizes.Contains(size) ? size
                : throw new CommandException($"--size {size}: one of {string.Join(", ", Sizes)}.");
        if (o.Get("--module") is { } module)
        {
            var full = Abs(root, module);
            if (!full.EndsWith(".oml", StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                throw new CommandException($"--module {module}: an existing .oml source module is needed.");
            if (Inside(Path.Combine(root, ".afk"), full))
                throw new CommandException(
                    $"--module {module} is inside .afk: the source of an idea is the module itself, never a staged copy.");
            idea["module"] = Rel(root, full);
        }
    }

    // Staged and review files: only inside the run folder, so nothing outside it is ever offered to the person as an
    // install. Returns the full path of the staged file, if one was given.
    static string? ApplyIdeaFiles(string root, string folder, JsonObject idea, ParsedOptions o)
    {
        string? Take(string option, string field, string[]? extensions)
        {
            if (o.Get(option) is not { } value) return null;
            var full = Abs(root, value);
            if (!Inside(folder, full))
                throw new CommandException(
                    $"{option} {value} is outside the run folder {Rel(root, folder)}. Staged files, reviews and previews live there.");
            if (extensions is not null && !extensions.Contains(Path.GetExtension(full).ToLowerInvariant()))
                throw new CommandException($"{option} {value}: expected {string.Join(" or ", extensions)}.");
            if (!File.Exists(full) && !Directory.Exists(full))
                throw new CommandException($"{option} {value}: not found.", 1, option == "--staged"
                    ? "Make it first: oml apply <Module>.oml <idea>.json .afk/<date>/<Module>.<n>-<idea>.oml" : null);
            idea[field] = Rel(root, full);
            return full;
        }
        var staged = Take("--staged", "staged", [".oml"]);
        Take("--review", "review", [".md", ".html"]);
        Take("--preview", "preview", [".png", ".jpg", ".jpeg"]);
        Take("--scenarios", "scenarios", null);
        return staged;
    }

    static string Flat(string value, string option)
    {
        if (value.Any(c => char.IsControl(c) && c is not '\n' and not '\t'))
            throw new CommandException($"{option} has a control character.");
        return value.Trim();
    }

    internal static JsonObject Counts(JsonArray ideas)
    {
        var all = ideas.OfType<JsonObject>().Where(i => i["id"]?.GetValue<string>() != "combined").ToList();
        int N(string s) => all.Count(i => i["status"]?.GetValue<string>() == s);
        return new JsonObject
        {
            ["total"] = all.Count,
            ["built"] = N("built"),
            ["shrunk"] = N("shrunk"),
            ["dropped"] = N("dropped"),
            ["notBuilt"] = N("not-built"),
            ["candidate"] = N("candidate")
        };
    }

    static readonly string[] Sections = ["not-looked", "decision", "verified"];

    static int Note(ParsedOptions o)
    {
        var root = Root(o);
        var folder = RunFolder(root, o, create: false);
        if (o.Words.Count != 1)
            throw new CommandException("Usage: oml afk note \"<one line>\" [--section not-looked|decision|verified]",
                2);
        var section = o.Get("--section") ?? "not-looked";
        if (!Sections.Contains(section))
            throw new CommandException($"--section {section}: one of {string.Join(", ", Sections)}.");
        using var ideasLock = LockIdeas(folder);
        var data = IdeasOf(folder);
        Array(data, "notes")
            .Add(new JsonObject
            {
                ["section"] = section,
                ["text"] = Flat(o.Words[0], "the note"),
                ["at"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
            });
        Save(Path.Combine(folder, "ideas.json"), data);
        TerminalOutput.PrintNode(new JsonObject { ["noted"] = section, ["notes"] = Array(data, "notes").Count });
        return 0;
    }

    static int Verify(ParsedOptions o)
    {
        var root = Root(o);
        var folder = RunFolder(root, o, create: false);
        var data = IdeasOf(folder);
        var ideas = Array(data, "ideas").OfType<JsonObject>().ToList();
        var chosen = o.Words.Count > 0
            ? o.Words.Select(w => ideas.FirstOrDefault(i => i["id"]?.GetValue<string>() == w)
                ?? throw new CommandException($"No idea '{w}' in run {Path.GetFileName(folder)}.", 1)).ToList()
            : ideas.Where(i => i["staged"] is not null && i["status"]?.GetValue<string>() is "built" or "shrunk")
                .ToList();
        if (chosen.Count == 0)
            throw new CommandException("No built idea has a staged file yet.", 1,
                "oml afk idea <id> --status built --module <Module>.oml --staged <staged.oml>");
        var results = new JsonArray();
        var rows = new System.Collections.Concurrent.ConcurrentDictionary<string, JsonObject>();
        Parallel.ForEach(chosen, new ParallelOptions { MaxDegreeOfParallelism = 3 }, idea =>
            rows[idea["id"]!.GetValue<string>()] = AfkEvidence.VerifyOne(root, idea));
        // The children ran for a while: read ideas.json again and put in only what verify found, so an idea or a note
        // saved meanwhile stays.
        using (LockIdeas(folder))
        {
            var current = IdeasOf(folder);
            var currentIdeas = Array(current, "ideas").OfType<JsonObject>().ToList();
            foreach (var idea in chosen)
            {
                var id = idea["id"]!.GetValue<string>();
                var row = rows[id];
                if (currentIdeas.FirstOrDefault(i => i["id"]?.GetValue<string>() == id) is { } target)
                {
                    target["verify"] = row.DeepClone();
                    if (row["reviewFile"] is { } rf) target["review"] = rf.DeepClone();
                    if (row["scenariosFolder"] is { } sf) target["scenarios"] = sf.DeepClone();
                }
                results.Add(new JsonObject { ["id"] = id, ["verify"] = row.DeepClone() });
            }
            Save(Path.Combine(folder, "ideas.json"), current);
        }
        TerminalOutput.PrintNode(
            new JsonObject
            {
                ["verified"] = results,
                ["next"] = new JsonArray("oml afk report   (the HTML report from the ideas and what verify found)")
            });
        return results.OfType<JsonObject>().All(r => r["verify"]!["ok"]!.GetValue<bool>()) ? 0 : 1;
    }

    static int Report(ParsedOptions o)
    {
        var root = Root(o);
        var folder = RunFolder(root, o, create: false);
        var model = AfkReport.Model(root, folder);
        var html = o.Get("--out") is { } outFile ? Path.GetFullPath(outFile) : Path.Combine(folder, "report.html");
        if (File.Exists(html) && o.Get("--out") is not null && !o.Has("--force"))
            throw new CommandException($"{html} exists. Add --force to replace it.", 1);
        Directory.CreateDirectory(Path.GetDirectoryName(html)!);
        File.WriteAllText(html, AfkReport.Html(model, root, folder), new System.Text.UTF8Encoding(false));
        Save(Path.Combine(folder, "report.json"), model);
        if (o.Has("--open"))
        {
            var fullHtml = Path.GetFullPath(html);
            if (fullHtml.EndsWith(".html", StringComparison.OrdinalIgnoreCase) && File.Exists(fullHtml))
            {
                try
                {
                    System.Diagnostics.Process.Start(
                        new System.Diagnostics.ProcessStartInfo(fullHtml) { UseShellExecute = true });
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    /* no program for html: the report is written, its path is printed */
                }
            }
        }
        TerminalOutput.PrintNode(new JsonObject
        {
            ["report"] = html,
            ["json"] = Path.Combine(folder, "report.json"),
            ["summary"] = model["summary"]!.DeepClone(),
            ["safety"] = model["safety"]!.DeepClone(),
            ["problems"] = model["problems"]!.DeepClone(),
            ["next"] = new JsonArray("Read the report; the install commands in it run only after the person's yes."),
        });
        return 0;
    }

    static int Show(ParsedOptions o)
    {
        var root = Root(o);
        var folder = RunFolder(root, o, create: false);
        var model = AfkReport.Model(root, folder);
        var report = Path.Combine(folder, "report.html");
        model["reportFile"] = File.Exists(report) ? report : null;
        model["reportStale"] = File.Exists(report)
            && File.GetLastWriteTimeUtc(Path.Combine(folder, "ideas.json")) > File.GetLastWriteTimeUtc(report);
        TerminalOutput.PrintNode(model);
        return 0;
    }

    static int List(ParsedOptions o)
    {
        var root = Root(o);
        var afk = Path.Combine(root, ".afk");
        var runs = new JsonArray();
        if (Directory.Exists(afk))
            foreach (var name in Directory.GetDirectories(afk).Select(d => Path.GetFileName(d)!)
                .Where(n => DatePattern.IsMatch(n)).OrderByDescending(n => n, StringComparer.Ordinal))
            {
                var dir = Path.Combine(afk, name);
                var evidence = Load(Path.Combine(dir, "evidence.json"));
                var ideas = Load(Path.Combine(dir, "ideas.json"));
                runs.Add(new JsonObject
                {
                    ["date"] = name,
                    ["startedAt"] = evidence?["startedAt"]?.DeepClone(),
                    ["candidates"] = (evidence?["candidates"] as JsonArray)?.Count ?? 0,
                    ["ideas"] = ideas?["ideas"] is JsonArray a ? Counts(a) : null,
                    ["report"] = File.Exists(Path.Combine(dir, "report.html")),
                });
            }
        var output = new JsonObject { ["project"] = root, ["runs"] = runs };
        if (runs.Count == 0) output["hint"] = "No afk run yet. At the end of a session: oml afk plan";
        TerminalOutput.PrintNode(output);
        return 0;
    }
}

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace OmlCli;

// `oml upskill collect`: the mechanical half of the upskill skill (skill/frontend/upskill). It reads what the person typed
// to coding agents on this project and what the agents ran (every harness on this machine, UpskillSources), plus oml's own
// usage log (the data of oml learn), redacts secrets (UpskillRedact), and returns counts per costly pattern with a few small
// examples (UpskillPatterns). The judgment stays with the skill: which pattern is worth a fix and on which rung.
// Local only: nothing is sent anywhere. It runs only when asked: no hook, no agent file and no schedule starts it, and
// oml mcp has no tool for it. commands.upskill off in the project profile refuses it (ProjectConfig.Gate). With --write
// it also puts the redacted prompts, oldest first and whole, in .upskill/ at the project root (added to .git/info/exclude).
static class UpskillCommand
{
    const string Usage = "Usage: oml upskill collect [--dir <project folder>] [--match <name>,...] [--since <date>] [--file <usage.jsonl>]... [--home <folder>] [--examples N] [--top N|all] [--example-chars N|all] [--long-output <chars>] [--write | --out <folder>]";
    const int PromptFileChars = 90_000;

    static readonly string[] Valued = ["--dir", "--match", "--since", "--file", "--home", "--examples", "--top", "--example-chars", "--long-output", "--out"];

    sealed class Opts
    {
        public List<string> Words = [], Files = [];
        public Dictionary<string, string> Values = new(StringComparer.Ordinal);
        public bool Write;
        public string? Get(string name) => Values.GetValueOrDefault(name);
    }

    sealed class UpskillException(string message, int exitCode, string? hint = null) : Exception(message)
    {
        public int ExitCode { get; } = exitCode;
        public string? Hint { get; } = hint;
    }

    public static int Run(string[] args)
    {
        // The gate reads the profile of every folder the line could collect from (each --dir value, whatever option it follows,
        // past a literal --) and of the folder it runs from: any with commands.upskill off refuses (ProjectConfig.GateFolders).
        if (ProjectConfig.Refuse(["upskill", .. args]) is { } refused) return refused;
        try
        {
            if (args.Length == 0 || args[0] is "--help" or "-h" or "help" || args.Contains("--help") || args.Contains("-h"))
            {
                TerminalOutput.PrintHelp(CliUsage.For("upskill") + Environment.NewLine + "Guide: oml doc upskill/sources, oml doc commands#upskill", "upskill");
                return args.Length == 0 ? 2 : 0;
            }
            if (args[0] != "collect") throw new UpskillException($"Unknown upskill command '{args[0]}'.", 2, "Run 'oml upskill --help'.");
            return Collect(Parse(args[1..]));
        }
        catch (UpskillException e)
        {
            TerminalOutput.PrintNode(new JsonObject { ["error"] = e.Message, ["hint"] = e.Hint });
            return e.ExitCode;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TerminalOutput.PrintNode(new JsonObject { ["error"] = "Cannot read or write the files upskill needs: " + e.Message });
            return 1;
        }
    }

    static Opts Parse(string[] args)
    {
        var o = new Opts();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--write") { o.Write = true; continue; }
            if (Valued.Contains(a))
            {
                if (i + 1 >= args.Length) throw new UpskillException($"{a} needs a value.", 2, Usage);
                var v = args[++i];
                if (a == "--file") o.Files.Add(Path.GetFullPath(v)); else o.Values[a] = v;
                continue;
            }
            if (a.StartsWith("--", StringComparison.Ordinal)) throw new UpskillException(CliUsage.UnknownOption("upskill", a), 2, Usage);
            o.Words.Add(a);
        }
        if (o.Words.Count > 0) throw new UpskillException($"Unexpected '{o.Words[0]}'.", 2, Usage);
        return o;
    }

    static int Number(Opts o, string name, int fallback, bool zeroIsAll = false)
    {
        if (o.Get(name) is not { } text) return fallback;
        if (text == "all") return int.MaxValue;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) throw new UpskillException($"{name} takes a whole number{(zeroIsAll ? " or all" : "")}.", 2, Usage);
        return zeroIsAll && n == 0 ? int.MaxValue : n;
    }

    static DateTime? Since(Opts o) => o.Get("--since") is not { } s ? null
        : DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d
        : throw new UpskillException("--since takes a date such as 2026-10-01.", 2);

    static string Day(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    static int Collect(Opts o)
    {
        var root = Path.GetFullPath(o.Get("--dir") ?? CodeMode.ProjectRoot(Environment.CurrentDirectory));
        if (!Directory.Exists(root)) throw new UpskillException($"Folder not found: {root}", 2, "Give the project folder with --dir <folder>.");
        var name = Path.GetFileName(root.TrimEnd('\\', '/'));
        if (name.Length == 0) throw new UpskillException($"{root} has no folder name to look for. Give the project folder with --dir <folder>.", 2);
        var names = new[] { name }.Concat((o.Get("--match") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var home = Path.GetFullPath(o.Get("--home") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var appData = o.Get("--home") is not null ? Path.Combine(home, "AppData", "Roaming")
            : Environment.GetEnvironmentVariable("APPDATA") is { Length: > 0 } a ? a : Path.Combine(home, ".config");
        var since = Since(o);
        var options = new UOptions(Number(o, "--examples", 3), Number(o, "--top", 10, zeroIsAll: true), o.Get("--example-chars") is "all" or "0" ? 0 : Number(o, "--example-chars", 240),
            Number(o, "--long-output", 20_000));

        var history = UpskillSources.Collect(new UpskillSources.Target(root, names, home, appData), since);
        var counts = UpskillPatterns.Build(history, options);
        var oml = OmlRecord(o, since, options);

        var report = new JsonObject
        {
            ["project"] = new JsonObject { ["name"] = name, ["matchedNames"] = new JsonArray(names.Select(n => (JsonNode)n).ToArray()), ["folders"] = new JsonArray(history.MatchedFolders.Select(f => (JsonNode)f).ToArray()) },
            ["sources"] = new JsonArray(history.Sources.Select(s => (JsonNode)new JsonObject
            {
                ["harness"] = s.Harness,
                ["path"] = s.Path,
                ["files"] = s.Files,
                ["sessions"] = s.Sessions,
                ["prompts"] = s.Prompts,
                ["calls"] = s.Calls,
                ["from"] = s.From is { } f ? Day(f) : null,
                ["to"] = s.To is { } t ? Day(t) : null,
                ["note"] = s.Note,
            }).ToArray()),
            ["missing"] = new JsonArray(history.Missing.Select(m => (JsonNode)new JsonObject { ["harness"] = m.Harness, ["looked"] = new JsonArray(m.Looked.Select(l => (JsonNode)l).ToArray()), ["why"] = m.Why }).ToArray()),
            ["prompts"] = counts.Prompts,
            ["patterns"] = counts.Patterns,
            ["oml"] = oml,
            ["limits"] = new JsonObject
            {
                ["examples"] = options.Examples,
                ["top"] = options.Top == int.MaxValue ? JsonValue.Create("all") : JsonValue.Create(options.Top),
                ["exampleChars"] = options.ExampleChars == 0 ? JsonValue.Create("whole") : JsonValue.Create(options.ExampleChars),
                ["longOutputChars"] = options.LongChars,
                ["note"] = "Counts are whole. Only the example lists (--examples) and the top lists (--top) are limited, and each says how many exist. Examples are redacted for secrets, never for meaning: describe a prompt that carries a customer's words, never quote it.",
            },
        };
        if (history.Notes.Count > 0) report["notes"] = new JsonArray(history.Notes.Select(n => (JsonNode)UpskillRedact.Text(n)).ToArray());
        report["local"] = "Everything stays on this machine: nothing was sent anywhere, and no hook runs this command.";

        if (history.Prompts.Count == 0 && history.Calls.Count == 0 && (oml["runs"]?.GetValue<int>() ?? 0) == 0)
        {
            report["error"] = $"No agent history of '{name}' and no oml usage log found.";
            report["hint"] = "Names are matched as a whole folder name: give other names the project was logged under with --match <name>,<name>, or another machine's folder with --home <folder>.";
            TerminalOutput.PrintNode(report);
            return 1;
        }
        if (history.Prompts.Count == 0 && history.Calls.Count == 0)
            report["note"] = "No agent session history was found; the counts rest on oml's usage log only. The 'missing' list says where each harness was looked for.";

        if (o.Write || o.Get("--out") is not null)
            report["written"] = WriteFiles(root, o.Get("--out") is { } outDir ? Path.GetFullPath(outDir) : Path.Combine(root, ".upskill"), history, report);

        report["next"] = new JsonArray(
            "Read the examples and the counts, then count what you quote yourself (the skill's step 5). Counts here are signals: an agent failing and a person changing their mind look alike.",
            "oml learn report --md .upskill/learn.md   (the oml side in detail: repeated failures, retries, failing spec keys, searches with no hit)",
            "oml memory traps   (traps agents still hit); oml skills list   (rules the team already has)",
            o.Write || o.Get("--out") is not null ? "The redacted prompts are in the files named under 'written', oldest first: give each file to a reader (skill/frontend/upskill/sources.md)." : "oml upskill collect --write   (also write every redacted prompt, whole, to .upskill/ for the readers)");
        TerminalOutput.PrintNode(report);
        return 0;
    }

    // ---- oml's own record: the usage log, the data of oml learn ----

    static JsonObject OmlRecord(Opts o, DateTime? since, UOptions options)
    {
        var files = new List<string>();
        if (o.Files.Count > 0)
        {
            foreach (var f in o.Files) if (!File.Exists(f)) throw new UpskillException($"No usage log at {f}.", 2);
            files.AddRange(o.Files);
        }
        else if (Evidence.DefaultFile() is { } file)
        {
            if (File.Exists(file + ".1")) files.Add(file + ".1");
            files.Add(file);
        }
        if (files.Count == 0) return new JsonObject { ["runs"] = 0, ["note"] = "No usage log yet. oml writes one line per command unless usage.log is off." };
        var rows = Evidence.Load(files, since).Where(r => !r.Cmd.StartsWith("upskill", StringComparison.Ordinal)).ToList();
        var failures = rows.Count(r => r.Exit != 0);
        var repeated = Evidence.Repeated(rows).Select(f => new JsonObject
        {
            ["command"] = f.Cmd,
            ["message"] = UpskillRedact.Text(f.Message),
            ["count"] = f.Rows.Count,
            ["sessions"] = f.Sessions,
        });
        var retries = Evidence.Retries(rows);
        var misses = rows.Where(r => r.Query is { Length: > 0 }).GroupBy(r => r.Query!).Where(g => g.Count() >= 2).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new JsonObject { ["query"] = UpskillRedact.Text(g.Key), ["count"] = g.Count() });
        var perCommand = rows.GroupBy(r => r.Cmd).Where(g => g.Any(r => r.Exit != 0)).OrderByDescending(g => g.Count(r => r.Exit != 0)).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new JsonObject { ["command"] = g.Key, ["runs"] = g.Count(), ["failures"] = g.Count(r => r.Exit != 0) });
        return new JsonObject
        {
            ["runs"] = rows.Count,
            ["from"] = rows.Count > 0 ? Day(rows[0].Ts) : null,
            ["to"] = rows.Count > 0 ? Day(rows[^1].Ts) : null,
            ["sessions"] = rows.Select(r => r.Group).Distinct().Count(),
            ["failures"] = failures,
            ["failureRate"] = rows.Count == 0 ? 0 : Math.Round(failures / (double)rows.Count, 3),
            ["failingCommands"] = Top(perCommand, options),
            ["repeatedFailures"] = Top(repeated, options),
            ["retries"] = new JsonObject
            {
                ["count"] = retries.Count,
                ["top"] = Top(retries.GroupBy(r => r.First.Cmd).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => new JsonObject
                {
                    ["command"] = g.Key,
                    ["count"] = g.Count(),
                    ["extraRuns"] = g.Sum(r => r.Attempts - 1),
                    ["fix"] = string.Join("; ", g.Select(r => string.Join(' ', r.Added.Select(a => "+" + a).Concat(r.Removed.Select(x => "-" + x)))).Where(s => s.Length > 0).GroupBy(s => s).OrderByDescending(x => x.Count()).Select(x => x.Key)),
                }), options),
            },
            ["searchesWithNoHit"] = Top(misses, options),
            ["file"] = files.Count == 1 ? "the usage log" : "the usage log and the file it moved to",
        };
    }

    static JsonObject Top(IEnumerable<JsonObject> all, UOptions o)
    {
        var list = all.ToList();
        return new JsonObject { ["of"] = list.Count, ["shown"] = Math.Min(list.Count, o.Top), ["items"] = new JsonArray(list.Take(o.Top).Select(i => (JsonNode)i).ToArray()) };
    }

    // ---- the working files ----

    // .upskill/prompts-001.txt ...: every prompt, redacted, oldest first, with date and session, in files of at most
    // 90,000 characters (a prompt is never split; one longer than that has a file of its own). collect.json is this report.
    static JsonObject WriteFiles(string root, string dir, UHistory history, JsonObject report)
    {
        Directory.CreateDirectory(dir);
        foreach (var old in Directory.EnumerateFiles(dir, "prompts-*.txt")) File.Delete(old);
        var files = new JsonArray();
        var text = new StringBuilder();
        var (number, prompts, total) = (0, 0, 0);
        void Flush()
        {
            if (prompts == 0) return;
            number++;
            var path = Path.Combine(dir, $"prompts-{number:000}.txt");
            File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
            files.Add(new JsonObject { ["file"] = path, ["prompts"] = prompts, ["chars"] = text.Length });
            total += prompts;
            text.Clear();
            prompts = 0;
        }
        foreach (var p in history.Prompts.Where(x => x.Text.Length > 0))
        {
            var entry = $"=== {(p.Ts == default ? "undated" : p.Ts.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))} {p.Harness} {(p.Session.Length > 8 ? p.Session[..8] : p.Session)}"
                + (p.Images > 0 ? $" images={p.Images}" : "") + (p.Pastes > 0 ? $" pastes={p.Pastes}" : "") + "\n" + UpskillRedact.Text(p.Text) + "\n\n";
            if (text.Length > 0 && text.Length + entry.Length > PromptFileChars) Flush();
            text.Append(entry);
            prompts++;
        }
        Flush();
        var reportPath = Path.Combine(dir, "collect.json");
        File.WriteAllText(reportPath, report.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n", new UTF8Encoding(false));
        return new JsonObject
        {
            ["dir"] = dir,
            ["promptFiles"] = files,
            ["prompts"] = total,
            ["report"] = reportPath,
            ["gitExclude"] = ExcludeFromGit(root, dir),
            ["note"] = "Private: these files hold what you typed to agents, with secrets masked. Keep them out of commits and delete them when the run is done.",
        };
    }

    // Adds the folder to .git/info/exclude when it is inside a git working tree (a worktree's .git file points to the real one).
    static string ExcludeFromGit(string root, string dir)
    {
        try
        {
            var relative = Path.GetRelativePath(root, dir).Replace('\\', '/');
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)) return "the folder is outside the project: not added to git";
            var git = Path.Combine(root, ".git");
            string? gitDir = null;
            if (Directory.Exists(git)) gitDir = git;
            else if (File.Exists(git) && File.ReadAllText(git).Trim() is { } pointer && pointer.StartsWith("gitdir:", StringComparison.Ordinal))
            {
                var worktree = Path.GetFullPath(Path.Combine(root, pointer["gitdir:".Length..].Trim()));
                var common = Path.Combine(worktree, "commondir");
                gitDir = File.Exists(common) ? Path.GetFullPath(Path.Combine(worktree, File.ReadAllText(common).Trim())) : worktree;
            }
            if (gitDir is null) return "not a git repository";
            var exclude = Path.Combine(gitDir, "info", "exclude");
            Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
            var line = "/" + relative.TrimEnd('/') + "/";
            var existing = File.Exists(exclude) ? File.ReadAllLines(exclude) : [];
            if (existing.Any(l => l.Trim() == line || l.Trim() == line.TrimEnd('/') || l.Trim() == relative.TrimEnd('/') + "/")) return "already in .git/info/exclude";
            File.AppendAllText(exclude, (existing.Length > 0 && !File.ReadAllText(exclude).EndsWith('\n') ? "\n" : "") + line + "\n");
            return "added to .git/info/exclude";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "could not update .git/info/exclude: " + e.Message; }
    }
}

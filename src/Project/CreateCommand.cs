using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Cli;
using OmlCli.Docs;
using OmlCli.Memory;
using OmlCli.Shared.Terminal;
using OmlCli.Skills;
using static OmlCli.Project.CreateWizard;

namespace OmlCli.Project;

// `oml create <project | path> [--dir <parent>] [--in <folder|file.oap|file.oml>]... [--author "<name>"]
// [--hooks claude|copilot|codex|gemini|all] [--no-skill] [--no-library] [--no-doctor]`; `oml create --ask` asks a
// person for each of these (Ask). A path (C:\work\orders) is the parent folder and the name; missing
// folders are created. a project that is ready to work in, from one command. The output's `ready` list has one row per
// step (done, skipped or failed, with the command that repeats it): folders, memory (as oml memory init), the project
// profile (.oml/oml-config.json, see ProjectConfig), the skill, the OutSystems docs for oml doc --search
// --library (downloaded once per machine; skipped when they are there), the modules and the map, and a setup check
// (oml doctor). The starting point of a project. A new folder with a place for every kind of work (modules, staged
// copies, change files, browser scripts, mocks, scenarios), the project memory, the agent's instructions (the skill,
// AGENTS.md, CLAUDE.md), a .gitignore and a PROJECT.md with the next steps. With --in it copies the project's modules
// in and builds the application map under the project's name, so `oml map ...` works there at once. Nothing outside the
// new folder changes, except the map store (%LOCALAPPDATA%\oml-cli\maps\<project>).
static class CreateCommand
{
    static readonly Regex ProjectName = new("^[a-z0-9][a-z0-9-]{0,39}$", RegexOptions.CultureInvariant);
    static readonly string[] Folders = ["modules", "staged", "changes", "browser", "mocks", "scenarios"];

    static int Fail(string message, string? hint = null, int code = 2)
    {
        TerminalOutput.PrintObject(new { error = message, hint });
        return code;
    }

    public static int Run(string[] args)
    {
        // No name: a person is asked for one and for the rest; options typed after oml create still apply.
        if ((args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal)
            && args[0] is not ("--help" or "-h")) && Person())
        {
            if (Ask() is not { } asked) return Fail("Nothing was created.");
            args = [.. asked, .. args];
        }
        if (args.Length == 0 || args[0] is "--help" or "-h")
        {
            Console.WriteLine(CliUsage.For("create"));
            if (args.Length == 0)
                Console.WriteLine(
                    "The project name comes first: oml create <name> [options], or oml create --ask to be asked for each value.");
            return args.Length == 0 ? 2 : 0;
        }
        // Options but no name (oml create --in X): the name is missing, not "--in".
        if (args[0].StartsWith("--", StringComparison.Ordinal))
        {
            Console.WriteLine(CliUsage.For("create"));
            Console.WriteLine(
                "The project name comes first: oml create <name> [options], or oml create --ask to be asked for each value.");
            return 2;
        }
        if (ParseOptions(args, out var o) is { } invalid) return invalid;
        var p = new Progress();

        CreateFolders(o, p);
        WriteProfile(o, p);
        CopySkill(o, p);
        FetchLibrary(o, p);
        WriteGitignore(o, p);
        var map = AddModulesAndMap(o, p);
        InstallHooks(o, p);
        if (o.Skill) ProjectMaintenance.Check(o.Root, preview: false);
        SetupSpecKit(o, p);
        RunDoctor(o, p);

        File.WriteAllText(Path.Combine(o.Root, "PROJECT.md"), ProjectReadme(o.Name, o.Inputs.Count > 0));
        p.Created.Add("PROJECT.md");
        PrintResult(o, p, map);
        return 0;
    }

    sealed class Options
    {
        public string Name = "";
        public string? Parent, Author, Hooks, SelectedAgent, Speckit;
        public List<string> Inputs = [];
        public bool Skill = true, Library = true, Doctor = true;
        public string Root = "";
    }

    // What the steps did: the files created, the notes for the person and one `ready` row per step.
    sealed class Progress
    {
        public readonly List<string> Created = [];
        public readonly List<string> Notes = [];
        public readonly List<object> Ready = [];
        public void Step(string step, string status, string? detail = null, string? fix = null) =>
            Ready.Add(new { step, status, detail, fix });
    }

    // The name, the options and the new folder; an exit code when something is wrong.
    static int? ParseOptions(string[] args, out Options o)
    {
        o = new Options { Name = args[0] };
        // A path: its last part is the name, the rest is the parent folder.
        if (o.Name.IndexOfAny(['/', '\\', ':']) >= 0)
        {
            var full = Path.GetFullPath(o.Name).TrimEnd('/', '\\');
            o.Parent = Path.GetDirectoryName(full);
            o.Name = Path.GetFileName(full);
        }
        var name = o.Name;
        if (!ProjectName.IsMatch(name))
            return Fail($"Project name '{name}': use 1-40 lower-case letters, digits and hyphens, such as falcon.",
                ProjectName.IsMatch(name.ToLowerInvariant()) ? $"Use {name.ToLowerInvariant()}." : null);
        // "--no-hooks" is accepted and does nothing: hooks are opt-in now (oml hooks install).
        var usage = "Usage: " + CliUsage.For("create").Trim();
        static string Unknown(string a) => $"Unknown or incomplete option {a}.{CliUsage.DidYouMean("create", a)}";
        ParsedOptions read;
        try
        {
            read = OptionReader.Read(
                args[1..], ["--dir", "--in", "--author", "--hooks", "--agent", "--speckit"],
                ["--no-skill", "--no-hooks", "--no-library", "--no-doctor"], usage, Unknown, incompleteIsUnknown: true);
        }
        catch (CommandException e) { return Fail(e.Message, e.Hint); }
        // After the name every argument is an option; a stray word is refused like an unknown option.
        if (read.Words.Count > 0) return Fail(Unknown(read.Words[0]), usage);
        o.Parent = read.Get("--dir") ?? o.Parent;
        foreach (var input in read.All("--in")) o.Inputs.Add(Path.GetFullPath(input));
        o.Author = read.Get("--author") ?? o.Author;
        o.Hooks = read.Get("--hooks")?.ToLowerInvariant() ?? o.Hooks;
        o.SelectedAgent = read.Get("--agent")?.ToLowerInvariant() ?? o.Hooks;
        if (o.SelectedAgent is { } agent && agent is not ("none" or "all") && !Instructions.Any(i => i.Agent == agent))
            return Fail($"Unknown agent: {agent}.");
        if (o.SelectedAgent != "all" && o.Hooks is not (null or "none") && o.SelectedAgent != o.Hooks)
            return Fail("Choose hooks for the selected agent only.");
        o.Speckit = read.Get("--speckit")?.ToLowerInvariant() ?? o.Speckit;
        if (read.Has("--no-skill")) o.Skill = false;
        if (read.Has("--no-library")) o.Library = false;
        if (read.Has("--no-doctor")) o.Doctor = false;
        // The name oml writes as creator and last modifier in this project (`author` in .oml/oml-config.json).
        if (o.Author is not null)
        {
            if (ProjectConfig.Normalize(ProjectConfig.Find("author")!, o.Author, out var normalized) is { } badAuthor)
                return Fail($"--author: {badAuthor}");
            o.Author = normalized;
        }
        if (o.Hooks is not null && o.Hooks is not ("claude" or "copilot" or "codex" or "gemini" or "all" or "none"))
            return Fail($"--hooks {o.Hooks}: use claude, copilot, codex, gemini, all or none.");
        if (o.SelectedAgent is not (null or "all") && o.Speckit is not (null or "none") && o.Speckit != o.SelectedAgent)
            return Fail("Choose Spec Kit for the selected agent only.");
        if (o.Speckit is not null
            && o.Speckit is not ("claude" or "copilot" or "codex" or "gemini" or "qwen" or "cursor" or "none"))
            return Fail($"--speckit {o.Speckit}: use claude, copilot, codex, gemini, qwen, cursor or none.");
        foreach (var input in o.Inputs)
            if (!Directory.Exists(input)
                && !(File.Exists(input) && Path.GetExtension(input).ToLowerInvariant() is ".oap" or ".oml"))
                return Fail($"--in {input}: not a folder, .oap or .oml file.");
        o.Root = Path.GetFullPath(Path.Combine(o.Parent ?? Environment.CurrentDirectory, name));
        if (File.Exists(o.Root) || Directory.Exists(o.Root) && Directory.EnumerateFileSystemEntries(o.Root).Any())
            return Fail(
                $"{o.Root} exists and is not empty.",
                "Choose another name or --dir; oml create never writes into a folder that has files.");
        return null;
    }

    static void CreateFolders(Options o, Progress p)
    {
        var root = o.Root;
        Directory.CreateDirectory(root);
        foreach (var f in Folders) { Directory.CreateDirectory(Path.Combine(root, f)); p.Created.Add(f + "/"); }

        // Memory: the store of this project (the folder holds no module yet, so the wrong-folder check of init does not
        // apply).
        MemStore.Create(root);
        p.Created.Add(".oml/memory/memory.wal");
        Directory.CreateDirectory(Path.Combine(root, ".oml"));
        File.WriteAllText(
            Path.Combine(root, ".oml", "map.json"), new JsonObject { ["project"] = o.Name }.ToJsonString() + "\n");
        p.Created.Add(".oml/map.json");
        p.Step("folders", "done");
        p.Step("memory", "done", "oml memory recall and add work here");
    }

    static void WriteProfile(Options o, Progress p)
    {
        var root = o.Root;
        // The project profile with every default, for the person to edit (oml config set, or the file).
        // Every setting with its value and a comment. Values of the old per-user config (oml 2.4 to 2.7) that are not
        // defaults are copied once; the author is --author, else what the old file had, else the detected name.
        var profile = new ProjectConfig.Values();
        var oldGlobal = ProjectConfig.CopyOldGlobal(profile);
        if (o.Author is { Length: > 0 }) profile.Put("author", o.Author);
        else ProjectConfig.FillAuthor(profile);
        o.Author = profile.Get("author");
        ProjectConfig.Save(root, profile);
        p.Created.Add(".oml/oml-config.json");
        if (ProjectConfig.OldGlobalCopiedNote(oldGlobal) is { } copiedNote) p.Notes.Add(copiedNote);
        RecentProjects.Add(root); // the dashboard's Settings page offers it in its project picker
        // The app's test accounts per role, for the person to fill in; agents never read it, and it stays out of git.
        File.WriteAllText(Path.Combine(root, ".oml", Qa.TestAccounts.FileName), Qa.TestAccounts.Template());
        p.Created.Add(".oml/" + Qa.TestAccounts.FileName);
        p.Step(
            "config",
            "done",
            (o.Author is { Length: > 0 } ? $"author {o.Author}, the rest " : "")
                + "defaults; oml config show explains every setting");
    }

    // The agent's instructions: a copy of the skill that came with this oml, AGENTS.md for any agent, CLAUDE.md for
    // Claude Code.
    static void CopySkill(Options o, Progress p)
    {
        var root = o.Root;
        if (!o.Skill) { p.Step("skill", "skipped", "--no-skill"); return; }
        if (SkillFolder() is { } source)
        {
            Copy(source, Path.Combine(root, "skill"));
            File.WriteAllText(Path.Combine(root, "skill", VersionFile), OmlVersion + "\n");
            p.Created.Add("skill/");
            foreach (var (agent, file) in Instructions)
            {
                // Preserve the original layout for scripts that specify neither agent nor hooks.
                if (o.SelectedAgent is null ? agent is not ("codex" or "claude")
                    : o.SelectedAgent != "all" && o.SelectedAgent != agent) continue;
                var path = Path.Combine(root, file);
                if (File.Exists(path)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                switch (agent)
                {
                    case "codex":
                        File.Copy(Path.Combine(source, "AGENTS.md"), path);
                        break;
                    case "claude":
                        File.WriteAllText(path, o.SelectedAgent is null or "all" ? "@AGENTS.md\n" : "@skill/AGENTS.md\n");
                        break;
                    case "copilot":
                        File.WriteAllText(path, """
                            Follow skill/AGENTS.md and skill/SKILL.md. Keep the latest task, module versions,
                            verified results, permissions and next steps across compaction.
                            If oml or Service Studio is unavailable in this environment, use only available
                            evidence. Never edit module binaries directly or claim live verification.
                            """);
                        break;
                    default:
                        var header = agent == "cursor" ? "---\nalwaysApply: true\n---\n" : "";
                        File.WriteAllText(path, header + "Follow skill/AGENTS.md and skill/SKILL.md.\n");
                        break;
                }
                p.Created.Add(file);
            }
            p.Step("skill", "done");
        }
        else
        {
            p.Notes.Add(
                "The skill folder was not found next to oml, so no skill/, AGENTS.md or CLAUDE.md was written. Copy skill/ from the oml release.");
            p.Step(
                "skill",
                "failed",
                "skill/ was not found next to oml",
                "copy skill/ from the oml release, then: oml project refresh --dir " + root);
        }
    }

    // The OutSystems docs for oml doc --search --library: one copy per machine, so a second project downloads nothing.
    static void FetchLibrary(Options o, Progress p)
    {
        if (!o.Library) p.Step("library", "skipped", "--no-library", "oml doc library fetch");
        else if (Library.Folders().Count == Library.Sources.Length)
            p.Step("library", "done", "already on this machine: " + Library.Root);
        else
        {
            var (code, output) = Captured(() => Library.Run(["fetch"]));
            if (code == 0) p.Step("library", "done", "downloaded to " + Library.Root);
            else
            {
                p.Step(
                    "library",
                    "failed",
                    output?["error"]?.ToString() ?? "the download did not finish (no network, or a proxy)",
                    "oml doc library fetch");
                p.Notes.Add(
                    "The OutSystems docs were not downloaded; platform questions (oml doc --search ... --library) need them. Run: oml doc library fetch");
            }
        }
    }

    static void WriteGitignore(Options o, Progress p)
    {
        File.WriteAllText(Path.Combine(o.Root, ".gitignore"), string.Join("\n",
            "# oml: staged copies and outputs are rebuilt, never committed",
            "staged/", "*.staged.oml", "browser/out/", "*.blank.oml",
            "# oml: caches and local state (memory.wal itself is kept)",
            ".oml/memory/search/",
                ".oml/memory/.lock",
                ".oml/memory/.wal.lock",
                ".oml/memory/memory.wal.torn-*",
                ".oml/memory/memory.idx",
                ".oml/memory/memory.log.torn-*",
                ".oml/testdata/",
                ".oml/evolve/*/",
                ".oml/codemode/",
                ".oml/code/",
                ".oml/test-accounts.local.json",
            ".oml/work/",
                ".oml/out/",
                ".claude/settings.local.json",
                ".github/hooks/oml.json",
                ".codex/hooks.json",
                ".gemini/settings.json",
                ""));
        p.Created.Add(".gitignore");
    }

    // Modules and the application map.
    static object? AddModulesAndMap(Options o, Progress p)
    {
        var (root, name, inputs, created, notes) = (o.Root, o.Name, o.Inputs, p.Created, p.Notes);
        void Step(string step, string status, string? detail = null, string? fix = null) =>
            p.Step(step, status, detail, fix);
        object? map = null;
        if (inputs.Count > 0)
        {
            var modules = Path.Combine(root, "modules");
            var copied = 0;
            foreach (var input in inputs)
                foreach (var file in Directory.Exists(input)
                    ? Directory.EnumerateFiles(input, "*", SearchOption.AllDirectories)
                        .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".oap" or ".oml") : [input])
                {
                    var target = Path.Combine(modules, Path.GetFileName(file));
                    if (File.Exists(target))
                    {
                        notes.Add($"Two inputs are named {Path.GetFileName(file)}; kept the first.");
                        continue;
                    }
                    File.Copy(file, target);
                    copied++;
                }
            created.Add($"modules/ ({copied} file(s))");
            // An .oap holds several modules and no module command reads it: its modules go next to it as .oml files
            // (modules/<package>/), so the agent finds them at once. The map counts each module once.
            foreach (var package in Directory.EnumerateFiles(modules, "*.oap").Order(StringComparer.OrdinalIgnoreCase)
                .ToList())
            {
                var folder = Path.Combine(modules, Path.GetFileNameWithoutExtension(package));
                var relative = "modules/" + Path.GetFileName(folder) + "/";
                if (Directory.Exists(folder))
                {
                    notes.Add($"{relative} exists already; {Path.GetFileName(package)} was not extracted.");
                    continue;
                }
                var (code, text) = Program.RunCoreCaptured(["app", "extract", package, folder]);
                var count = code == 0 && JsonNode.Parse(text)?["extracted"] is JsonArray list ? list.Count : 0;
                if (code == 0) created.Add($"{relative} ({count} module(s) from {Path.GetFileName(package)})");
                Step(
                    "extract",
                    code == 0 ? "done" : "failed",
                    $"{Path.GetFileName(package)}: {count} module(s) in {relative}",
                    code == 0 ? null : $"oml app extract modules/{Path.GetFileName(package)} {relative.TrimEnd('/')}");
            }
            var previous = Environment.CurrentDirectory;
            // map build remembers the project in the current folder's .oml/map.json
            Environment.CurrentDirectory = root;
            try
            {
                var (code, text) = Program.RunCoreCaptured(["map", "build", name, "--in", modules]);
                JsonNode? output = null;
                // not JSON: the text becomes the error below
                try { output = JsonNode.Parse(text); } catch (JsonException) { }
                map =
                    output
                    ?? (object)new { error = text.Trim().Length > 0 ? text.Trim() : "map build printed nothing" };
                if (code != 0)
                    notes.Add(
                        $"The map was not built (exit {code}); run in the project folder: oml map build {name} --in modules");
                Step(
                    "map",
                    code == 0 ? "done" : "failed",
                    $"{copied} file(s) in modules/",
                    code == 0 ? null : $"cd {root}; oml map build {name} --in modules");
            }
            finally { Environment.CurrentDirectory = previous; }
        }
        else
            Step(
                "map",
                "skipped",
                "no --in: modules/ is empty",
                $"put .oap or .oml files in modules/, then: oml map build {name} --in modules");
        return map;
    }

    // Agent hooks, only for the agent the person named.
    static void InstallHooks(Options o, Progress p)
    {
        if (o.Hooks is null or "none") return;
        var (code, output) = Captured(() => AgentHooks.Run(["install", "--dir", o.Root, "--agent", o.Hooks]));
        var files =
            (output?["agents"] as JsonArray)?.Select(
                a => Path.GetRelativePath(o.Root, a?["file"]?.ToString() ?? "").Replace('\\', '/')).ToList() ?? [];
        p.Created.AddRange(files);
        p.Step(
            "hooks",
            code == 0 ? "done" : "failed",
            code == 0 ? string.Join(", ", files) : output?["error"]?.ToString(),
            code == 0 ? null : $"oml hooks install --dir {o.Root} --agent {o.Hooks}");
    }

    // GitHub Spec Kit integration, only when requested via --speckit (or --ask). Skipped cleanly if specify isn't on
    // PATH so project creation never fails on machines without Spec Kit.
    static void SetupSpecKit(Options o, Progress p)
    {
        if (o.Speckit is null or "none") return;
        var specify = FindOnPath("specify");
        if (specify is null)
        {
            p.Step(
                "speckit",
                "skipped",
                "specify CLI not found on PATH",
                "uv tool install specify-cli --from git+https://github.com/github/spec-kit.git");
            return;
        }
        var speckitDir = SpeckitFolder();
        if (speckitDir is null)
        {
            p.Step("speckit", "skipped", "speckit/ extension folder not found next to oml.exe");
            return;
        }
        if (!Directory.Exists(Path.Combine(o.Root, ".git")) && FindOnPath("git") is { } git)
            RunExternal(git, o.Root, "init");

        var (initCode, initErr) = RunExternal(
            specify, o.Root, "init", "--here", "--integration", o.Speckit, "--script", "ps", "--force",
            "--non-interactive");
        if (initCode != 0)
        {
            p.Step(
                "speckit",
                "failed",
                initErr ?? $"specify init exited {initCode}",
                $"specify init --here --integration {o.Speckit} && specify extension add --dev \"{speckitDir}\"");
            return;
        }
        var (extCode, extErr) = RunExternal(specify, o.Root, "extension", "add", "--dev", speckitDir);
        if (extCode != 0)
        {
            p.Step(
                "speckit",
                "failed",
                extErr ?? $"specify extension add exited {extCode}",
                $"specify extension add --dev \"{speckitDir}\"");
            return;
        }
        p.Created.Add(".specify/");
        p.Step("speckit", "done", $"{o.Speckit} + oml extension");
    }

    static string? SpeckitFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "speckit");
            if (File.Exists(Path.Combine(candidate, "extension.yml"))) return candidate;
        }
        return null;
    }

    static string? FindOnPath(string command)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVar)) return null;
        string[] exts = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = dir.Trim().Trim('"');
            if (trimmed.Length == 0) continue;
            foreach (var ext in exts)
            {
                var full = Path.Combine(trimmed, command + ext);
                if (File.Exists(full)) return full;
            }
        }
        return null;
    }

    static (int Code, string? Error) RunExternal(string exe, string workDir, params string[] args)
    {
        ChildResult result;
        try
        {
            result = ChildProcess.Run(
                exe, args, null, TimeSpan.FromSeconds(60), info => info.WorkingDirectory = workDir);
        }
        catch (InvalidOperationException) { return (1, $"Could not start {exe}."); }
        if (result.TimedOut) return (1, $"{Path.GetFileName(exe)} timed out.");
        var err = result.Stderr.Trim();
        return (result.ExitCode, err.Length > 0 ? err.Split('\n')[0].Trim() : null);
    }

    // The setup check: what on this machine still stops the work (Service Studio, its MCP server).
    static void RunDoctor(Options o, Progress p)
    {
        if (!o.Doctor) { p.Step("doctor", "skipped", "--no-doctor", "oml doctor"); return; }
        var (_, report) = Captured(() => Doctor.Run([]));
        var open = (report?["checks"] as JsonArray)?.Where(c => c?["status"]?.ToString() is "fail" or "warn")
            .Select(c => $"{c!["name"]}: {c["detail"]}" + (c["fix"] is { } fix ? " Fix: " + fix : "")).ToList();
        if (report is null) p.Step("doctor", "failed", "oml doctor printed no report", "oml doctor");
        else if (open is { Count: > 0 })
        {
            p.Step("doctor", "attention", $"{open.Count} item(s), see notes", "oml doctor");
            p.Notes.AddRange(open);
        }
        else p.Step("doctor", "done", "the setup is complete");
    }

    static void PrintResult(Options o, Progress p, object? map)
    {
        var (name, root, inputs, notes, author, hooks) = (o.Name, o.Root, o.Inputs, p.Notes, o.Author, o.Hooks);
        TerminalOutput.PrintObject(new
        {
            project = name,
            folder = root,
            ready = p.Ready,
            created = p.Created,
            map,
            notes = notes.Count == 0 ? null : notes,
            optional = new[]
            {
                author is { Length: > 0 } ? null
                    : "oml config set author \"<name>\"   (the name Service Studio shows as creator and last modifier of what oml creates)",
                "oml config set ui.targets desktop   (and the other settings: what agents do, skip and ask; oml config show)",
                "oml skills add <file.md>   (your team's own rules)",
                "oml agents install --agent claude|copilot|codex|gemini|qwen|cursor   (optional review agent oml-review; the agent that does the work loads the skills oml-data, oml-logic and oml-ui with oml doc <name>)",
                hooks is null or "none"
                    ? "oml hooks install --agent claude|copilot|codex|gemini   (optional agent hooks: guards, a memory reminder, the profile at session start)" : null,
                "fill .oml/test-accounts.local.json   (a test account of your app per role: browser scripts log in with {\"login\": \"<role>\"})",
                "oml browser start --headed   (log in to the app once; later browser runs keep the login)",
                "oml menu explorer   (right-click entries in Windows Explorer, once per machine)",
            }.OfType<string>().ToArray(),
            next = inputs.Count > 0
                ? new[] { $"cd {root}", "oml map overview", "Start your agent in this folder and give it a task." }
                : new[]
                {
                    $"cd {root}",
                    "Put the project's .oap or .oml files in modules/ (saved with oml pull or oml studio pull).",
                    $"oml map build {name} --in modules",
                    "Start your agent in this folder and give it a task."
                },
        });
    }

    // The person asked for questions (--ask, also with redirected input: the tests answer through a pipe).
    static bool Person() => Prompt.Person();

    // `oml create` alone, for a person: one question per setting, with the value Enter keeps in brackets. Returns the
    // command line it stands for (printed, so the person learns it), or null when the person stopped.
    static string[]? Ask()
    {
        string C(string text, string color) => TerminalColors.Paint(text, color);
        Start("A new project folder for your modules and your agent");
        string? name;
        while (true)
        {
            name = Line("Project name (lower-case letters, digits and hyphens, such as orders)", "");
            if (name is null) return null;
            if (ProjectName.IsMatch(name)) break;
            if (ProjectName.IsMatch(name.ToLowerInvariant())) { name = name.ToLowerInvariant(); break; }
            Console.WriteLine(C("  Use 1-40 lower-case letters, digits and hyphens.", TerminalColors.Yellow));
        }
        var parent = Line("Folder to create it in (made if missing)", Environment.CurrentDirectory);
        if (parent is null) return null;
        string? input;
        while (true)
        {
            input = Line("Modules to copy in: a folder, .oap or .oml (Enter: none yet)", "");
            if (input is null) return null;
            if (input.Length == 0 || Directory.Exists(input) || File.Exists(input)
                && Path.GetExtension(input).ToLowerInvariant() is ".oap" or ".oml") break;
            Console.WriteLine(C("  Not a folder, .oap or .oml file.", TerminalColors.Yellow));
        }
        // The default is found without asking: the Windows user name (AuthorDetect).
        var detected = AuthorDetect.Detect() ?? "";
        var author =
            Line(
                "Your name, shown in Service Studio as creator of what oml makes (Enter keeps it"
                    + (detected.Length > 0 ? "" : ": later") + ")",
                detected);
        if (author is null) return null;
        var agent = Agent();
        if (agent is null) return null;
        var hooks = "none";
        if (agent is "claude" or "copilot" or "codex" or "gemini" or "all")
        {
            var install = Confirm("Install safety hooks for your selection?", "y");
            if (install is null) return null;
            if (install.Value) hooks = agent;
        }
        var args = new List<string> { name!, "--dir", parent, "--agent", agent };
        if (input.Length > 0) args.AddRange(["--in", input]);
        if (author.Length > 0) args.AddRange(["--author", author]);
        if (hooks != "none") args.AddRange(["--hooks", hooks]);
        if (agent != "none" && FindOnPath("specify") is not null && SpeckitFolder() is not null)
        {
            if (agent != "all")
            {
                var setup = Confirm($"Set up GitHub Spec Kit for {agent}?", "n");
                if (setup is null) return null;
                if (setup.Value) args.AddRange(["--speckit", agent]);
            }
            else while (true)
            {
                var sk = Line(
                    "Set up GitHub Spec Kit? (claude, copilot, qwen, gemini, codex, cursor; Enter: skip)",
                    "");
                if (sk is null) return null;
                var lower = sk.ToLowerInvariant();
                if (lower.Length == 0) break;
                if (lower is "claude" or "copilot" or "qwen" or "gemini" or "codex" or "cursor")
                {
                    args.AddRange(["--speckit", lower]);
                    break;
                }
                Console.WriteLine(
                    C("  Use claude, copilot, qwen, gemini, codex, cursor, or Enter to skip.", TerminalColors.Yellow));
            }
        }
        string Quote(string a) => a.Any(char.IsWhiteSpace) ? $"\"{a}\"" : a;
        Console.WriteLine(
            C("  The same as: ", TerminalColors.Dim) + "oml create " + string.Join(" ", args.Select(Quote)));
        return Confirm($"Create {Path.Combine(Path.GetFullPath(parent), name!)}?", "y") == true ? args.ToArray() : null;
    }

    // The oml version a project's skill/ copy came from; doctor compares it with the running oml.
    internal const string VersionFile = ".oml-version";
    internal static string OmlVersion => typeof(CreateCommand).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    // A project's skill/ copy is older than this oml: (folder, its version or null when unknown). Null when the folder
    // has no skill/ copy, or it is current.
    internal static (string folder, string? version)? StaleSkill(string folder)
    {
        var skill = Path.Combine(folder, "skill");
        if (!File.Exists(Path.Combine(skill, "SKILL.md")) || SkillFolder() is not { } source
            || string.Equals(Path.GetFullPath(skill), Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
            return null;
        var stamp = Path.Combine(skill, VersionFile);
        var version = File.Exists(stamp) ? File.ReadAllText(stamp).Trim() : null;
        return version is not null && Version.TryParse(version, out var v) && Version.TryParse(OmlVersion, out var now)
            && v >= now ? null : (skill, version);
    }

    // The skill next to this oml: <release>/skill beside bin/, or the repository's skill/ for a build from source.
    internal static string? SkillFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "skill");
            if (File.Exists(Path.Combine(candidate, "SKILL.md")) && File.Exists(Path.Combine(candidate, "AGENTS.md")))
                return candidate;
        }
        return null;
    }

    static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    static (int Code, JsonNode? Output) Captured(Func<int> run)
    {
        var (previous, previousRun) = (Console.Out, TerminalOutput.InRun);
        var sw = new StringWriter();
        Console.SetOut(sw);
        TerminalOutput.InRun = true;
        int code;
        try { code = run(); }
        finally { Console.SetOut(previous); TerminalOutput.InRun = previousRun; }
        JsonNode? json = null;
        // the command printed text, not JSON: json stays null
        try { json = JsonNode.Parse(sw.ToString()); } catch (JsonException) { }
        return (code, json);
    }

    static string ProjectReadme(string name, bool mapped) => $"""
        # {name}

        An OutSystems 11 project worked on with oml and AI agents. Start the agent in this folder and ask it to read
        skill/SKILL.md. See docs/INSTRUCTION.md in the oml repository for the whole picture.

        | Folder | For |
        |---|---|
        | `modules/` | The project's `.oap` and `.oml` files, as saved (`oml pull`, `oml studio pull`). Never edited. An `.oap` holds several modules and no module command reads it: `oml create` puts its modules next to it as `.oml` files (`modules/<package>/`); for a later download, `oml app extract modules/<App>.oap modules/<App>`. |
        | `staged/` | The agent's staged copies (`oml apply` writes here), installed only after your yes. With `autoApprove.install` on, agents change the module itself instead, after a backup next to it (`<file>.<time>.bak`). |
        | `changes/` | oml change files (JSON, for `oml apply`) and change walkthroughs (`oml dashboard --change`). `specs/` is left to GitHub Spec Kit. |
        | `browser/` | Browser scripts and saved replays (`oml browser run <file> --save <replay>`). |
        | `mocks/` | Mock responses for your mock server (`oml map mock --all --out mocks`). |
        | `scenarios/` | What to test after a change (`oml test scenarios <source> <staged> --out scenarios/<task>`). |
        | `.oml/` | Project memory (`oml memory`), the project configuration (`oml-config.json`), the map's project name, test-data runs. |

        ## Project profile

        `.oml/oml-config.json` says what agents do, skip and ask in this project: screen sizes, themes, browser checks,
        questions, which steps need your yes (`autoApprove.*`), which oml commands may run (`commands.*`), apply's
        flow layout, migrate's choices, the browser. `oml config show` explains every setting, and `oml config set <key> <value>`
        changes one, for example `oml config set ui.targets desktop` or `oml config set autoApprove.install on`.
        Agents read it when they run oml. With the optional hooks (`oml hooks install`) they also get it at the start of a session.

        ## Next steps

        {(mapped ? $"The application map is built: try `oml map overview`. After new downloads, run `oml map build {name}` again." : $"1. Put the project's modules in `modules/`.\n2. `oml map build {name} --in modules`")}
        - Ask the agent for a task in plain words. It asks before install, publish or deploy.
        - `oml memory list` shows what agents remembered; `oml learn report` shows where they lose time.
        """.Replace("\r\n", "\n") + "\n";
}

using OmlCli.Shared.Terminal;
using OmlCli.Skills;
namespace OmlCli.Project;

// `oml project refresh [--dir <project>] [--dry-run]`: brings one project up to date with the installed oml, in one
// command:
//   - skill/ and AGENTS.md: files of this oml's skill replace their copies; files only the project has stay;
//   - .oml/oml-config.json: written whole again, with the current descriptions and every value kept (oml never changes
//   a
//     value; a default that changed since the file was written is listed with the `oml config set` command that adopts
//     it);
//   - the specialist agent files and the hooks that were installed before (an agent without them gets none).
// CLAUDE.md and the memory are not touched. --dry-run lists what would change and writes nothing.
// `oml skill ...` (the earlier name of the skill step) is a pointer line that exits 2.
static class ProjectCommand
{
    const string Usage =
        "Usage: oml project refresh [--dir <project>] [--dry-run]   (skill/, AGENTS.md, .oml/oml-config.json, installed agent files and hooks, to this oml)";

    static int Fail(string message, string? hint = null)
    {
        TerminalOutput.PrintObject(new { error = message, hint });
        return 2;
    }

    // `oml skill ...`: the old name. One line, exit 2.
    public static int Skill(string[] args)
    {
        TerminalOutput.PrintObject(
            new
            {
                error = "oml skill is the old name of oml project refresh [--dir <project>] [--dry-run].",
                hint = "To read oml's own agent skill, open skill/SKILL.md in a project made by oml create (oml project refresh brings it up to date).",
            });
        return 2;
    }

    public static int Run(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h")
        {
            Console.WriteLine(CliUsage.For("project"));
            return args.Length > 0 ? 0 : 2;
        }
        if (args[0] != "refresh") return Fail($"Unknown project command '{args[0]}'. {Usage}");
        string? dirArg = null;
        var dryRun = false;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--dir" && i + 1 < args.Length) dirArg = args[++i];
            else if (args[i] == "--dry-run") dryRun = true;
            else
                return Fail(
                    $"Unknown or incomplete option {args[i]}.{CliUsage.DidYouMean("project refresh", args[i])} {Usage}");
        }
        var start = Path.GetFullPath(dirArg ?? Environment.CurrentDirectory);
        if (!Directory.Exists(start))
            return Fail($"Folder not found: {start}", "Pass --dir <project>, or run it inside the project.");
        // --dir is the project folder itself. Without it: the current folder when it holds skill/ or its own config,
        // else the nearest folder above with a config.
        var own = File.Exists(Path.Combine(start, "skill", "SKILL.md")) || File.Exists(ProjectConfig.ReadPathIn(start));
        var dir = own || dirArg is not null ? start : ProjectConfig.RootOf(start) ?? start;
        var skillTarget = Path.Combine(dir, "skill");
        var hasSkill = File.Exists(Path.Combine(skillTarget, "SKILL.md"));
        var hasConfig = File.Exists(ProjectConfig.ReadPathIn(dir));
        if (!hasSkill && !hasConfig)
            return Fail(
                $"{dir} is not an oml project (no .oml/oml-config.json, no skill/).",
                "Run it in a project made by oml create, or pass --dir <project>. To make one: oml create <name>.");

        // A project with no config file of its own gets the defaults (never the values of a folder above).
        var profile = hasConfig ? ProjectConfig.Load(dir) : new ProjectConfig.Values();
        if (profile.Error is not null)
            return Fail(
                profile.Error.Replace("; the defaults apply.", "."),
                "Fix or remove .oml/oml-config.json first (oml config show names the problem). Nothing was changed.");

        // What the notice and the new file need are read before the file is written: the write stamps this oml's
        // version.
        var defaultsNote = ProjectConfig.DefaultsChangedNote(profile);
        var adopt = Adopt(ProjectConfig.ChangedDefaults(profile));
        var configFile = ProjectConfig.PathIn(dir);
        if (!hasConfig) ProjectConfig.FillAuthor(profile);
        var newText = ProjectConfig.Render(profile);
        var configState =
            !hasConfig ? "created"
            : File.ReadAllText(profile.File!).Replace("\r\n", "\n") == newText.Replace("\r\n", "\n")
            && profile.File == configFile ? "unchanged" : "rewritten";

        if (RefreshSkill(dir, skillTarget, hasSkill, dryRun, out var skill, out var agentsMd) is { } failure)
            return failure;

        // The config is written after the skill and before the agent files, which read the profile.
        if (!dryRun && configState != "unchanged") ProjectConfig.Save(dir, profile);
        var agentFiles = AgentFiles.Refresh(dir, dryRun);
        var hooks = AgentHooks.Refresh(dir, dryRun);

        TerminalOutput.PrintObject(new
        {
            folder = dir,
            dryRun,
            skill,
            agentsMd,
            config = new
            {
                file = configFile,
                result = dryRun && configState != "unchanged"
                ? "would " + (configState == "created" ? "create" : "rewrite") : configState,
                valuesKept = true
            },
            defaultsChanged = defaultsNote,
            adopt = adopt.Count == 0 ? null : adopt,
            agents = agentFiles,
            hooks,
            note = dryRun ? "Dry run: nothing was written. oml project refresh does it."
                : "Files only this project has in skill/ were kept, and so was every value in the config. Start a new agent session so it reads the new rules.",
        });
        return 0;
    }

    // Copies oml's skill files and AGENTS.md over the project's; files only the project has are kept. Returns the exit
    // code to stop with.
    static int? RefreshSkill(
        string dir, string skillTarget, bool hasSkill, bool dryRun, out object skill, out string agentsMd)
    {
        agentsMd = "unchanged";
        if (!hasSkill)
        {
            skill =
                new
                {
                    folder = skillTarget,
                    skipped = "no skill/ copy (skill/SKILL.md): this project was made without one",
                    hint = "oml create --help shows how a project gets one"
                };
            return null;
        }
        skill = new { };
        if (CreateCommand.SkillFolder() is not { } source)
            return Fail(
                "The skill folder was not found next to oml.", "Use an oml release, which has skill/ beside bin/.");
        if (string.Equals(Path.GetFullPath(skillTarget), Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
            return Fail("That skill/ is oml's own copy, not a project's.");
        var stamp = Path.Combine(skillTarget, CreateCommand.VersionFile);
        var before = File.Exists(stamp) ? File.ReadAllText(stamp).Trim() : null;
        int updated = 0, added = 0;
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(skillTarget, Path.GetRelativePath(source, file));
            var exists = File.Exists(copy);
            if (exists && File.ReadAllBytes(copy).AsSpan().SequenceEqual(File.ReadAllBytes(file))) continue;
            if (!dryRun)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy, overwrite: true);
            }
            if (exists) updated++; else added++;
        }
        var agents = Path.Combine(dir, "AGENTS.md");
        var sourceAgents = Path.Combine(source, "AGENTS.md");
        if (File.Exists(sourceAgents)
            && (!File.Exists(agents) || File.ReadAllText(agents) != File.ReadAllText(sourceAgents)))
        {
            agentsMd = dryRun ? "would update" : "updated";
            if (!dryRun) File.Copy(sourceAgents, agents, overwrite: true);
        }
        if (!dryRun) File.WriteAllText(stamp, CreateCommand.OmlVersion + "\n");
        skill = new { folder = skillTarget, from = before ?? "unknown", to = CreateCommand.OmlVersion, updated, added };
        return null;
    }

    // The command that takes the new default, for each changed default the file sets to something else (a key the file
    // does not set already follows the new default). oml runs none of them.
    internal static List<string> Adopt(
        List<(string Key, string OldDefault, string NewDefault, string? Yours)> changed) =>
        changed.Where(c => c.Yours is not null && c.Yours != c.NewDefault)
            .Select(c => $"oml config set {c.Key} {Show(ProjectConfig.Find(c.Key)!, c.NewDefault)}").ToList();

    static string Show(ProjectConfig.Setting s, string value) =>
        s.Kind == "bool" ? (value == "true" ? "on" : "off") : value.Length == 0 ? "\"\"" : value.Any(char.IsWhiteSpace)
            ? $"\"{value}\"" : value;
}

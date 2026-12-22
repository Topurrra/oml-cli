using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OmlCli.Project;
using OmlCli.Specs;

namespace OmlCli;

static class Workspace
{
    internal static string Root => ProjectConfig.RootOf(null) ?? throw new ArgumentException("Run oml create first.");
    internal static int Create(string[] args)
    {
        var ask = args.Contains("--ask");
        var words = args.Where(a => a != "--ask").ToArray();
        if (words.Length > 1 || words.FirstOrDefault()?.StartsWith('-') == true)
            throw new ArgumentException("oml create [folder] [--ask]");
        if (ask) CreateWizard.Start("A read-only workspace for analysis, stories and tests");
        var folder = words.FirstOrDefault() ?? (ask ? CreateWizard.Line("Workspace folder", ".") : ".");
        if (folder is null) throw new ArgumentException("Nothing was created.");
        var root = Path.GetFullPath(folder.Length == 0 ? "." : folder);
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new ArgumentException("Choose a new or empty folder to preserve existing agent instructions.");
        var prefix = "";
        var agent = "none";
        var hooks = "none";
        if (ask)
        {
            prefix = CreateWizard.Line("Application prefix for Service Studio (optional)", "")
                ?? throw new ArgumentException("Nothing was created.");
            agent = CreateWizard.Agent() ?? throw new ArgumentException("Nothing was created.");
            if (agent is "claude" or "codex" or "copilot" or "all")
            {
                var targets = agent == "all" ? "Claude Code, Copilot and Codex" : agent;
                if (CreateWizard.Confirm($"Install compaction hooks for {targets}?", "n")
                    ?? throw new ArgumentException("Nothing was created.")) hooks = agent;
            }
            Console.WriteLine($"  Analyst (read-only)   Agent: {agent}   Hooks: {hooks}   Prefix: {(prefix == "" ? "none" : prefix)}");
            if (CreateWizard.Confirm($"Create {root}?", "y") != true)
                throw new ArgumentException("Nothing was created.");
        }
        foreach (var dir in new[] { "modules", "docs", "scenarios", "stories", "test-cases", "architecture", "reports", ".oml", "skill" })
            Directory.CreateDirectory(Path.Combine(root, dir));
        void Write(string path, string contents)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, path))!);
            using var stream = new FileStream(Path.Combine(root, path), FileMode.CreateNew);
            using var writer = new StreamWriter(stream);
            writer.WriteLine(contents);
        }
        Write(".oml/oml-config.json", JsonSerializer.Serialize(new
        {
            project = new { prefix, autoRefresh = "auto" }, library = new { autoUpdate = "off" }, docs = new { folders = "docs" }
        }));
        Write(".gitignore", ".oml/memory/\nmodules/\n.claude/settings.local.json\n.codex/hooks.json\n.github/hooks/oml.json");
        Templates(agent, hooks, Write);
        using var memory = Memory.MemStore.Create(root);
        ProjectMaintenance.Check(root, preview: false);
        Console.WriteLine(JsonSerializer.Serialize(new { root, edition = "analyst", next = "Open FirstPrompt.md in your agent." }));
        return 0;
    }

    internal const string FirstPrompt = """
        Read skill/SKILL.md and check my preferences. Before mapping, run oml studio status.
        If signed in and project.prefix is configured, run oml studio pull --all --out modules from the workspace root.
        When signed in without a prefix, ask me for it and wait. For each prefix use oml studio apps --filter "<prefix>" and pull only
        matching applications with oml studio pull --app "<name>" --out modules. Suggest saving the prefix in the dashboard.
        If the bridge is unavailable, explain why automatic pull is unavailable. Ask a developer to start the bridge
        with oml studio start and sign in, or use manually downloaded modules in modules/. Preserve local changes.
        If there are no matching applications, check the prefix with me. Never bypass prefix filtering.
        Inventory available evidence, report skipped files and build the project map only from available modules.
        """;

    internal static void Templates(string agent, string hooks, Action<string, string> Write)
    {
        var skill = SpecDocs.Resource("OmlCli.analyst.md");
        if (hooks is "copilot" or "claude" or "codex" or "all")
        {
            var exe = Environment.ProcessPath!;
            var host = Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? "dotnet " : "";
            if (host.Length != 0) exe = typeof(Workspace).Assembly.Location;
            if (exe.IndexOfAny(['"', '$', '`', '%', '\n', '\r']) >= 0)
                throw new ArgumentException("Install oml in a path without shell metacharacters for hooks.");
            object[] Entry(string verb) => [new { matcher = "", hooks = new[] {
                new { type = "command", command = host + $"\"{exe.Replace('\\', '/')}\" hooks {verb}", timeout = 10 } } }];
            if (hooks is "copilot" or "all")
            {
                object[] Flat(string verb)
                {
                    var command = host + $"\"{exe.Replace('\\', '/')}\" hooks {verb}";
                    var entry = new System.Text.Json.Nodes.JsonObject
                    {
                        ["type"] = "command", ["command"] = command, ["timeoutSec"] = 10
                    };
                    if (OperatingSystem.IsWindows()) entry["powershell"] = (host == "" ? "& " : "") + command;
                    return [entry];
                }
                Write(".github/hooks/oml.json", JsonSerializer.Serialize(new { version = 1, hooks = new {
                    sessionStart = Flat("session"), preCompact = Flat("copilot-compact"), postToolUse = Flat("copilot-resume") } }));
            }
            if (hooks is "claude" or "all")
            {
                Write(".claude/settings.local.json", JsonSerializer.Serialize(new { hooks = new {
                    PreCompact = Entry("compact"), SessionStart = Entry("session") } }));
            }
            if (hooks is "codex" or "all")
            {
                Write(".codex/hooks.json", JsonSerializer.Serialize(new { hooks = new {
                    PostCompact = Entry("compacted"), PreToolUse = Entry("check") } }));
            }
        }
        Write("skill/SKILL.md", skill);
        foreach (var (target, file) in CreateWizard.Instructions)
        {
            if (agent != "all" && target != agent) continue;
            if (target == "cursor")
                Write(file, "---\nalwaysApply: true\n---\nFollow skill/SKILL.md. OutSystems analysis only.");
            else if (target == "copilot")
                Write(file, """
                    Read skill/SKILL.md. Keep OutSystems implementation read-only.
                    Preserve current constraints, verified evidence and next steps across compaction.
                    If oml or Service Studio is unavailable, work only from provided documents.
                    Do not ask for private profiles, claim module inspection or infer publishing rights.
                    """);
            else Write(file, "Read skill/SKILL.md before working. This is a read-only OutSystems analysis workspace.");
        }
        Write("FirstPrompt.md", FirstPrompt);
    }

    internal static int Profile(string[] args)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Root)));
        var folder = Path.Combine(Locations.OmlFolder, "analyst-profiles");
        var file = Path.Combine(folder, key + ".txt");
        switch (args)
        {
            case []:
                Console.WriteLine(File.Exists(file) ? File.ReadAllText(file) : "");
                break;
            case ["save"]:
                var value = Console.In.ReadToEnd().Trim();
                if (value.Length is 0 or > 1200) throw new ArgumentException("Pass 1 to 1200 characters on stdin.");
                Directory.CreateDirectory(folder);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.WriteAllText(file, value);
                break;
            case ["forget"]:
                if (File.Exists(file)) File.Delete(file);
                break;
            default: throw new ArgumentException("oml memory profile [save|forget]");
        }
        return 0;
    }
}

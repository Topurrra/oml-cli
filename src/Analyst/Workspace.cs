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
        string Ask(string label)
        {
            if (!ask) return "";
            Console.Error.Write(label + " ");
            return Console.ReadLine()?.Trim() ?? "";
        }
        var folder = words.FirstOrDefault() ?? Ask("Workspace folder [current directory]");
        var root = Path.GetFullPath(folder.Length == 0 ? "." : folder);
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new ArgumentException("Choose a new or empty folder to preserve existing agent instructions.");
        var prefix = Ask("Application prefix [optional]");
        var hooks = Ask("Install optional compaction hooks [claude/codex/copilot/all/none]").ToLowerInvariant();
        if (hooks is not ("" or "none" or "copilot" or "claude" or "codex" or "both" or "all"))
            throw new ArgumentException("Choose claude, codex, copilot, all or none.");
        var skill = SpecDocs.Resource("OmlCli.analyst.md");
        foreach (var dir in new[] { "modules", "docs", "scenarios", "stories", "test-cases", "architecture", "reports", ".oml", "skill", ".github", ".cursor/rules" })
            Directory.CreateDirectory(Path.Combine(root, dir));
        void Write(string path, string contents)
        {
            using var stream = new FileStream(Path.Combine(root, path), FileMode.CreateNew);
            using var writer = new StreamWriter(stream);
            writer.WriteLine(contents);
        }
        Write(".oml/oml-config.json", JsonSerializer.Serialize(new
        {
            project = new { prefix }, library = new { autoUpdate = "off" }, docs = new { folders = "docs" }
        }));
        Write(".gitignore", ".oml/memory/\nmodules/\n.claude/settings.local.json\n.codex/hooks.json\n.github/hooks/oml.json");
        if (hooks is "copilot" or "claude" or "codex" or "both" or "all")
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
                Directory.CreateDirectory(Path.Combine(root, ".github/hooks"));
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
            if (hooks is "claude" or "both" or "all")
            {
                Directory.CreateDirectory(Path.Combine(root, ".claude"));
                Write(".claude/settings.local.json", JsonSerializer.Serialize(new { hooks = new {
                    PreCompact = Entry("compact"), SessionStart = Entry("session") } }));
            }
            if (hooks is "codex" or "both" or "all")
            {
                Directory.CreateDirectory(Path.Combine(root, ".codex"));
                Write(".codex/hooks.json", JsonSerializer.Serialize(new { hooks = new {
                    PostCompact = Entry("compacted"), PreToolUse = Entry("check") } }));
            }
        }
        using var memory = Memory.MemStore.Create(root);
        Write("skill/SKILL.md", skill);
        foreach (var file in new[] { "AGENTS.md", "CLAUDE.md", "GEMINI.md", "QWEN.md" })
            Write(file, "Read skill/SKILL.md before working. This is a read-only OutSystems analysis workspace.");
        Write(".cursor/rules/oml.mdc", "---\nalwaysApply: true\n---\nFollow skill/SKILL.md. OutSystems analysis only.");
        Write(".github/copilot-instructions.md", """
            Read skill/SKILL.md. Keep OutSystems implementation read-only.
            Preserve current constraints, verified evidence and next steps across compaction.
            If oml or Service Studio is unavailable, work only from provided documents.
            Do not ask for private profiles, claim module inspection or infer publishing rights.
            """);
        Write("FirstPrompt.md", "Read skill/SKILL.md, introduce the analyst workflow, check my preferences and inventory the available project evidence.");
        Console.WriteLine(JsonSerializer.Serialize(new { root, edition = "analyst", next = "Open FirstPrompt.md in your agent." }));
        return 0;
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

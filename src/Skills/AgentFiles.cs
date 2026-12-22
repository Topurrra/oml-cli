using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OmlCli.Project;
using OmlCli.Shared.Terminal;

namespace OmlCli.Skills;

// `oml agents`: the review agent (oml-review) as a file in each harness's own format. One source per role,
// skill/agents/<role>.md (frontmatter: name, description, tier, effort, tools). One agent does the work and loads the
// skills oml-data, oml-logic and oml-ui (skill/domain, `oml doc <name>`); those three were lane agents in earlier
// versions and are retired: a marked file of theirs in a project is reported (status, install, doctor) with the command
// that removes it (`oml agents remove --retired`), never deleted by anything else.
//   install writes the files for the harnesses named (--agent), or for every harness whose folder exists in the project
//            (claude and copilot when none does). A file with oml's marker is rewritten when it is older or differs;
//            one the person edited is kept unless --force; a file without the marker is the person's own and never
//            touched.
//   remove deletes only marked files whose content still matches the marker; edited and unmarked files stay and are
//   listed. status per harness and role: installed, version, current / stale / edited / unmarked, and whether oml hooks
//   are there.
// The marker is one line (an HTML comment in Markdown, a # comment in TOML): oml version, role and the sha-256 of the
// file without that line. The files hold no machine path, so they can be committed.
// Models: a model id is written only where it is verified (Claude Code: the alias haiku, which is the newest Haiku, not
// a pinned 5.5). Every other harness, Copilot included, inherits the session's model (Copilot's display names are
// TO-VERIFY: skill/reference/harnesses.md), or the id comes from the profile key agents.models.<harness>.<tier> (only
// the person edits it; oml config set refuses it from an agent route) or --model <tier>=<id>. Tool lists are not a
// boundary: oml hooks are (the result says so when they are missing).
// commands.agents (on by default) is the gate: off, install, remove, status, the render step of `oml project refresh`
// and any other route are refused (ProjectConfig.Gate).
static class AgentFiles
{
    const string Usage =
        "Usage: oml agents [status|install|remove] [--dir <project>] [--agent claude|copilot|codex|gemini|qwen|cursor|all] [--model <tier>=<id>] [--force] [--retired]   (tiers: cheap, mid)";

    // The lane agents of earlier versions. Their files are never written; a marked one is reported and `remove` takes
    // it out.
    static readonly string[] RetiredRoles = ["oml-data", "oml-logic", "oml-ui"];

    sealed record Harness(
        string Id, string Folder, string Dir, string Ext, string For, string? HooksAgent, bool InAll = true);
    static readonly Harness[] Harnesses =
    [
        new("claude", ".claude", ".claude/agents", ".md", "Claude Code", "claude"),
        new("copilot", ".github", ".github/agents", ".agent.md", "GitHub Copilot (VS Code, app, CLI)", "copilot"),
        new("codex", ".codex", ".codex/agents", ".toml", "Codex", "codex"),
        new("gemini", ".gemini", ".gemini/agents", ".md", "Gemini CLI", "gemini"),
        new("qwen", ".qwen", ".qwen/agents", ".md", "Qwen Code", null),
        // Cursor also reads .claude/agents, so its own folder is written only when asked for.
        new("cursor", ".cursor", ".cursor/agents", ".md", "Cursor", "claude", InAll: false),
    ];
    internal static readonly string[] HarnessIds = Harnesses.Select(h => h.Id).ToArray();
    internal static readonly string[] Tiers = ["cheap", "mid"];

    internal sealed record Role(
        string Name, string Description, string Tier, string Effort, string[] Tools, string Body)
    {
        public bool Writes => Tools.Contains("write");
    }
    sealed record Source(List<Role> Roles, string Folder);

    // The only verified default: Claude Code's alias haiku. Copilot's display names stay unwritten until a Copilot run
    // verifies them (harnesses.md): a Copilot file without model runs on the session's model, which costs no surprise
    // credits.
    internal static string? DefaultModel(string harness) => harness == "claude" ? "haiku" : null;

    // What an empty agents.models.<harness>.<tier> means, for the config text (ProjectConfig.AgentModelSettings).
    internal static string EmptyModelMeans(string harness) => DefaultModel(harness) is { } id
        ? $"{id}, oml's verified default" : "the harness's session model";

    static readonly Regex MarkerLine =
        new(
            @"^(?:<!-- |# )oml-agent (?<v>\d+\.\d+\.\d+) role=(?<r>[\w-]+) sha256=(?<s>[0-9a-f]{64})[^\r\n]*$",
            RegexOptions.Multiline | RegexOptions.CultureInvariant);
    static readonly Regex ModelId = new(@"^[A-Za-z0-9][A-Za-z0-9._:/ ()+-]{0,79}$", RegexOptions.CultureInvariant);

    public static int Run(string[] args)
    {
        if (args is ["--help" or "-h"]) { Console.WriteLine(CliUsage.For("agents")); return 0; }
        var verb = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[0] : "status";
        var rest = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[1..] : args;
        string? dir = null, agent = null;
        var force = false;
        var retiredOnly = false;
        var models = new Dictionary<string, string>();
        for (var i = 0; i < rest.Length; i++)
        {
            if (rest[i] == "--dir" && i + 1 < rest.Length) dir = rest[++i];
            else if (rest[i] == "--agent" && i + 1 < rest.Length) agent = rest[++i].ToLowerInvariant();
            else if (rest[i] == "--force") force = true;
            else if (rest[i] == "--retired") retiredOnly = true;
            else if (rest[i] == "--no-profile") { }   // never passes the commands.agents gate
            else if (rest[i] == "--model" && i + 1 < rest.Length)
            {
                var pair = rest[++i];
                var eq = pair.IndexOf('=');
                if (eq < 1 || !Tiers.Contains(pair[..eq]))
                    return Fail($"--model {pair}: use <tier>=<id> with the tier cheap or mid. {Usage}");
                if (!ModelId.IsMatch(pair[(eq + 1)..]))
                    return Fail(
                        $"--model {pair}: the id may hold letters, digits and . _ : / ( ) + - and spaces only, 80 characters at most.");
                models[pair[..eq]] = pair[(eq + 1)..];
            }
            else
                return Fail($"Unknown or incomplete option {rest[i]}.{CliUsage.DidYouMean("agents", rest[i])} {Usage}");
        }
        if (verb is not ("status" or "install" or "remove")) return Fail($"Unknown agents command '{verb}'. {Usage}");
        dir = Path.GetFullPath(dir ?? Directory.GetCurrentDirectory());
        if (!Directory.Exists(dir)) return Fail($"Folder not found: {dir}");
        if (ProjectConfig.Refuse(["agents", verb], dir) is { } refused) return refused;
        if (agent is not null && agent != "all" && !HarnessIds.Contains(agent))
            return Fail($"Unknown agent '{agent}'. {Usage}");
        if (models.Count > 0 && verb != "install") return Fail("--model belongs to install.");
        if (force && verb != "install") return Fail("--force belongs to install.");
        if (retiredOnly && verb != "remove") return Fail("--retired belongs to remove.");
        if (LoadSource() is not { } source)
            return Fail(
                "The skill/agents folder was not found next to oml (nor in the project's skill/). Use an oml release, which has skill/ beside bin/.");

        Harness[] targets = agent switch
        {
            "all" => Harnesses.Where(h => h.InAll).ToArray(),
            null when verb == "install" => Detect(dir),
            null => Harnesses,
            _ => Harnesses.Where(h => h.Id == agent).ToArray(),
        };
        var profile = ProjectConfig.Load(dir);
        if (verb == "install") PrintInstall(dir, targets, source, profile, models, force);
        else if (verb == "remove") PrintRemove(dir, targets, source, retiredOnly);
        else PrintStatus(dir, targets, source, profile);
        return 0;
    }

    static void PrintInstall(
        string dir,
        Harness[] targets,
        Source source,
        ProjectConfig.Values profile,
        Dictionary<string, string> models,
        bool force)
    {
        var results = new List<object>();
        foreach (var h in targets) results.AddRange(Install(dir, h, source, profile, models, force));
        var warnings = HookWarnings(dir, targets);
        var retired = targets.SelectMany(h => Retired(dir, h)).ToList();
        TerminalOutput.PrintObject(new
        {
            folder = dir,
            written = results.Count(r => Field(r, "result") is "written" or "replaced-edited"),
            files = results,
            retired = retired.Count == 0 ? null : retired,
            warnings = warnings.Count == 0 ? null : warnings,
            notes = new[]
            {
                "These files hold no machine path; commit them. A file you edit stays yours: oml agents install keeps it (--force replaces it), and a file without oml's marker is never touched.",
                targets.Any(h => h.Id == "codex")
                    ? "Codex has no tool list in an agent file: the read-only review rests on oml hooks." : null,
                "A model id is written only where it is verified (Claude Code: haiku); every other file, Copilot's included, runs on the session's model. Set one with oml config set agents.models.<harness>.<cheap|mid> \"<id>\" or --model <tier>=<id>.",
            }.OfType<string>().ToArray(),
            next = retired.Count > 0 ? RetiredNext
                : "Start the harness in this folder. One agent does the work and loads oml-data, oml-logic or oml-ui as skills (oml doc <name>); oml-review reviews a merged result. oml agents status shows what is installed, oml agents remove takes the files out.",
        });
    }

    static void PrintRemove(string dir, Harness[] targets, Source source, bool retiredOnly)
    {
        var results = new List<object>();
        foreach (var h in targets) results.AddRange(Remove(dir, h, source, retiredOnly));
        TerminalOutput.PrintObject(new
        {
            folder = dir,
            removed = results.Count(r => Field(r, "result") == "removed"),
            files = results,
            next = results.Any(r => Field(r, "result") is "kept-edited" or "kept-unmarked")
                ? "Edited and unmarked files were kept: they are yours. Delete them by hand if you do not want them."
                : null
        });
    }

    static void PrintStatus(string dir, Harness[] targets, Source source, ProjectConfig.Values profile)
    {
        var perHarness = targets.Select(h => new
        {
            agent = h.Id,
            @for = h.For,
            hooks = h.HooksAgent is null ? (bool?)null : AgentHooks.HooksInstalled(dir, h.HooksAgent),
            roles = source.Roles.Select(r => State(dir, h, r, source, profile, models: null)).ToList(),
            retired = Retired(dir, h),
        }).ToList();
        var states = perHarness.SelectMany(p => p.roles).Select(r => Field(r, "state")).ToList();
        var anyRetired = perHarness.Any(p => p.retired.Count > 0);
        TerminalOutput.PrintObject(new
        {
            folder = dir,
            version = CreateCommand.OmlVersion,
            agents = perHarness,
            stale = states.Count(s => s == "stale"),
            edited = states.Count(s => s == "edited"),
            next = anyRetired ? RetiredNext
                : states.Any(s => s == "stale") ? "Stale agent files: run oml project refresh (it re-renders them)."
                : states.Any(s => s == "edited")
                    ? "Edited agent files are yours: oml agents install --force replaces them with oml's."
                : states.All(s => s == "missing")
                    ? "No agent files yet: oml agents install --agent claude|copilot|codex|gemini|qwen|cursor." : null,
        });
    }

    static int Fail(string message)
    {
        TerminalOutput.PrintObject(new { error = message });
        return 2;
    }

    static string? Field(object o, string name) => o.GetType().GetProperty(name)?.GetValue(o)?.ToString();

    // The harnesses whose folder exists in the project; claude and copilot when none does. Cursor only by name.
    static Harness[] Detect(string dir)
    {
        var found = Harnesses.Where(h => h.InAll && Directory.Exists(Path.Combine(dir, h.Folder))).ToArray();
        return found.Length > 0 ? found : Harnesses.Where(h => h.Id is "claude" or "copilot").ToArray();
    }

    // oml's own skill/agents (the release's skill/ beside bin/, or the repository's), else the project's copy.
    static Source? LoadSource(string? dir = null)
    {
        foreach (var folder in new[]
        {
            CreateCommand.SkillFolder() is { } own ? Path.Combine(own, "agents") : null,
            dir is null ? null : Path.Combine(dir, "skill", "agents")
        })
        {
            if (folder is null || !Directory.Exists(folder)) continue;
            var roles = new List<Role>();
            foreach (var file in Directory.EnumerateFiles(folder, "oml-*.md").Order(StringComparer.Ordinal))
                if (ParseRole(File.ReadAllText(file).Replace("\r\n", "\n")) is { } role
                    && !RetiredRoles.Contains(role.Name)) roles.Add(role);
            if (roles.Count == 0) continue;
            return new Source(roles, folder);
        }
        return null;
    }

    // Used by the checks: the roles of the source next to this oml.
    internal static IReadOnlyList<Role> Roles() => LoadSource()?.Roles ?? [];

    static Role? ParseRole(string text)
    {
        if (!text.StartsWith("---\n", StringComparison.Ordinal)) return null;
        var end = text.IndexOf("\n---\n", 3, StringComparison.Ordinal);
        if (end < 0) return null;
        var keys = new Dictionary<string, string>();
        foreach (var line in text[4..end].Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) keys[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        if (!keys.TryGetValue("name", out var name) || !keys.TryGetValue("description", out var description)
            || !keys.TryGetValue("tier", out var tier) || !keys.TryGetValue("effort", out var effort)
                || !keys.TryGetValue("tools", out var tools)) return null;
        return new Role(
            name,
            description,
            tier,
            effort,
            tools.Trim('[', ']').Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            text[(end + 5)..].Trim());
    }

    static string Quote(string s) => JsonSerializer.Serialize(s, JsonOutput.Relaxed);

    // The model for a harness and tier: --model, then the profile key, then the verified default (DefaultModel); null:
    // inherit.
    static string[]? ModelsFor(Harness h, string tier, ProjectConfig.Values profile, Dictionary<string, string>? cli)
    {
        if (cli is not null && cli.TryGetValue(tier, out var given)) return [given];
        var key = $"agents.models.{h.Id}.{tier}";
        if (profile.Get(key) is { Length: > 0 } set && ModelId.IsMatch(set)) return [set];
        return DefaultModel(h.Id) is { } id ? [id] : null;
    }

    static string Render(
        Harness h,
        Role role,
        Source source,
        ProjectConfig.Values profile,
        Dictionary<string, string>? cli,
        string version)
    {
        var body = role.Body;
        var models = ModelsFor(h, role.Tier, profile, cli);
        var f = new StringBuilder();
        string text;
        if (h.Ext == ".toml")
        {
            if (body.Contains("'''"))
                throw new InvalidOperationException(
                    $"{role.Name}: the body contains ''' and cannot be written as a TOML literal string.");
            f.Append(
                CultureInfo.InvariantCulture,
                $"name = {Quote(role.Name)}\ndescription = {Quote(role.Description)}\nmodel_reasoning_effort = {Quote(role.Effort)}\n");
            if (models is { Length: > 0 }) f.Append(CultureInfo.InvariantCulture, $"model = {Quote(models[0])}\n");
            f.Append(CultureInfo.InvariantCulture, $"developer_instructions = '''\n{body}\n'''\n");
            text = f.ToString();
            return Mark(text, version, role.Name, "# ", "", atTop: true);
        }
        f.Append(CultureInfo.InvariantCulture, $"---\nname: {role.Name}\ndescription: {Quote(role.Description)}\n");
        var geminiTools =
            string.Join(
                ", ",
                new[]
                {
                    "read_file",
                    role.Writes ? "write_file" : null,
                    role.Writes ? "replace" : null,
                    "run_shell_command",
                    "glob",
                    "grep_search"
                }.OfType<string>());
        var qwenTools =
            string.Join(
                ", ",
                new[]
                {
                    "read_file",
                    role.Writes ? "write_file" : null,
                    role.Writes ? "edit" : null,
                    "run_shell_command",
                    "glob",
                    "grep_search"
                }.OfType<string>());
        switch (h.Id)
        {
            case "claude":
                if (models is { Length: > 0 }) f.Append(CultureInfo.InvariantCulture, $"model: {models[0]}\n");
                f.Append(CultureInfo.InvariantCulture, $"effort: {role.Effort}\n");
                f.Append(
                    role.Writes ? "tools: Read, Write, Edit, Bash, Grep, Glob\n"
                        : "tools: Read, Bash, Grep, Glob\ndisallowedTools: Write, Edit\n");
                break;
            case "copilot":
                f.Append(
                    CultureInfo.InvariantCulture,
                    $"tools: [{string.Join(", ", new[] { "'read'", role.Writes ? "'edit'" : null, "'search'", "'execute'" }.OfType<string>())}]\n");
                if (models is { Length: > 0 })
                    f.Append("model: [" + string.Join(", ", models.Select(m => "'" + m + "'")) + "]\n");
                // No effort key: Copilot's frontmatter has no documented one. Effort comes from the model picker
                // (harnesses.md).
                break;
            case "gemini":
                f.Append(CultureInfo.InvariantCulture, $"tools: [{geminiTools}]\n");
                if (models is { Length: > 0 }) f.Append(CultureInfo.InvariantCulture, $"model: {models[0]}\n");
                f.Append("max_turns: 30\n");
                break;
            case "qwen":
                f.Append(CultureInfo.InvariantCulture, $"tools: [{qwenTools}]\n");
                if (models is { Length: > 0 }) f.Append(CultureInfo.InvariantCulture, $"model: {models[0]}\n");
                break;
            case "cursor":
                f.Append(
                    CultureInfo.InvariantCulture, $"model: {(models is { Length: > 0 } ? models[0] : "inherit")}\n");
                if (!role.Writes) f.Append("readonly: true\n");
                break;
        }
        f.Append("---\n");
        return Mark(f.ToString() + body + "\n", version, role.Name, "<!-- ", " -->", atTop: false);
    }

    // Puts the marker line in: after the frontmatter (Markdown) or at the top (TOML). The sha is of the text without
    // it.
    static string Mark(string text, string version, string role, string open, string close, bool atTop)
    {
        var sha = Sha(text);
        var marker =
            $"{open}oml-agent {version} role={role} sha256={sha}; oml agents install rewrites this file{close}\n";
        if (atTop) return marker + text;
        var at = text.IndexOf("\n---\n", 3, StringComparison.Ordinal) + 5;
        return text[..at] + marker + text[at..];
    }

    static string Sha(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n")))).ToLowerInvariant();

    // The marker of a file's text: (version, role, sha written, sha of the rest), or null for a file without one.
    internal static (string Version, string Role, bool Intact)? ReadMarker(string text)
    {
        text = text.Replace("\r\n", "\n");
        var m = MarkerLine.Match(text);
        if (!m.Success) return null;
        var without = text.Remove(m.Index, m.Length + (m.Index + m.Length < text.Length ? 1 : 0));
        return (m.Groups["v"].Value, m.Groups["r"].Value, Sha(without) == m.Groups["s"].Value);
    }

    static string FileOf(string dir, Harness h, Role r) => FileOfName(dir, h, r.Name);
    static string FileOfName(string dir, Harness h, string name) =>
        Path.Combine(dir, h.Dir.Replace('/', Path.DirectorySeparatorChar), name + h.Ext);

    const string RetiredNext =
        "Retired agent files are still here: oml-data, oml-logic and oml-ui are skills now (oml doc oml-data). Run: oml agents remove --retired   (it removes the unedited ones; an edited one stays for you to delete by hand).";

    // The files of retired lane agents that oml wrote (they carry oml's marker): intact ones and edited ones. A file
    // without the marker is the person's own and is not listed.
    static List<object> Retired(string dir, Harness h)
    {
        var list = new List<object>();
        foreach (var name in RetiredRoles)
        {
            var file = FileOfName(dir, h, name);
            if (!File.Exists(file) || ReadMarker(File.ReadAllText(file)) is not { } marker) continue;
            list.Add(new
            {
                agent = h.Id,
                role = name,
                file = Shown(dir, file),
                state = marker.Intact ? "retired" : "retired-edited",
                hint = marker.Intact ? "retired: oml agents remove --retired takes it out"
                    : "retired and edited: delete it by hand"
            });
        }
        return list;
    }
    // The path as the results show it: relative to the project, forward slashes.
    static string Shown(string dir, string file) =>
        Path.GetRelativePath(dir, file).Replace(Path.DirectorySeparatorChar, '/');

    static List<object> Install(
        string dir,
        Harness h,
        Source source,
        ProjectConfig.Values profile,
        Dictionary<string, string> cli,
        bool force,
        bool dryRun = false,
        bool existingOnly = false)
    {
        var list = new List<object>();
        foreach (var role in source.Roles)
        {
            var file = FileOf(dir, h, role);
            if (existingOnly && (!File.Exists(file) || !ProjectMaintenance.Safe(dir, Path.GetRelativePath(dir, file)))) continue;
            var rendered = Render(h, role, source, profile, cli, CreateCommand.OmlVersion);
            string result;
            if (!File.Exists(file)) result = "written";
            else
            {
                var existing = File.ReadAllText(file);
                var marker = ReadMarker(existing);
                if (marker is null) result = "kept-unmarked";
                else if (!marker.Value.Intact) result = force ? "replaced-edited" : "kept-edited";
                else result = existing.Replace("\r\n", "\n") == rendered ? "unchanged" : "written";
            }
            if (result is "written" or "replaced-edited" && !dryRun)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, rendered, new UTF8Encoding(false));
            }
            list.Add(
                new
                {
                    agent = h.Id,
                    role = role.Name,
                    file = Shown(dir, file),
                    result,
                    hint = result == "kept-edited"
                    ? "you edited it; oml agents install --force replaces it" : result == "kept-unmarked"
                    ? "not oml's file (no marker): left alone" : null
                });
        }
        return list;
    }

    // retiredOnly: only the retired lane agents' files; else the current roles' too.
    static List<object> Remove(string dir, Harness h, Source source, bool retiredOnly)
    {
        var list = new List<object>();
        foreach (var name in (retiredOnly ? Enumerable.Empty<string>() : source.Roles.Select(r => r.Name))
            .Concat(RetiredRoles))
        {
            var file = FileOfName(dir, h, name);
            if (!File.Exists(file)) continue;
            var marker = ReadMarker(File.ReadAllText(file));
            var result = marker is null ? "kept-unmarked" : marker.Value.Intact ? "removed" : "kept-edited";
            if (result == "removed") File.Delete(file);
            list.Add(new { agent = h.Id, role = name, file = Shown(dir, file), result });
        }
        return list;
    }

    // missing | unmarked | edited | stale | current, with the marker's version.
    static object State(
        string dir,
        Harness h,
        Role role,
        Source source,
        ProjectConfig.Values profile,
        Dictionary<string, string>? models)
    {
        var file = FileOf(dir, h, role);
        if (!File.Exists(file))
            return new
            {
                role = role.Name,
                file = Shown(
                dir, file),
                installed = false,
                version = (string?)null,
                state = "missing"
            };
        var text = File.ReadAllText(file).Replace("\r\n", "\n");
        if (ReadMarker(text) is not { } marker)
            return new
            {
                role = role.Name,
                file = Shown(
                dir, file),
                installed = true,
                version = (string?)null,
                state = "unmarked"
            };
        string state;
        if (!marker.Intact) state = "edited";
        else
        {
            var older =
                Version.TryParse(marker.Version, out var v) && Version.TryParse(CreateCommand.OmlVersion, out var now)
                && v < now;
            state = older || text != Render(h, role, source, profile, models, marker.Version) ? "stale" : "current";
        }
        return new
        {
            role = role.Name,
            file = Shown(
            dir, file),
            installed = true,
            version = (string?)marker.Version,
            state
        };
    }

    // A harness has agent files of oml's: any role file with a marker.
    static bool HasAgents(string dir, Harness h, Source source) =>
        source.Roles.Any(
            r => ProjectMaintenance.Safe(dir, Path.GetRelativePath(dir, FileOf(dir, h, r))) && File.Exists(FileOf(dir, h, r)) && ReadMarker(File.ReadAllText(FileOf(dir, h, r))) is not null);

    static List<string> HookWarnings(string dir, IEnumerable<Harness> targets)
    {
        var warnings = new List<string>();
        foreach (var h in targets)
        {
            if (h.HooksAgent is null)
                warnings.Add(
                    $"{h.For}: oml has no hook for it, so the tool lists in its agent files are not a boundary: oml's gates (commands.*, the .oml write refusals) still hold, and the agents' instructions say never to run install, publish, references, pull or studio.");
            else if (AgentHooks.HooksInstalled(dir, h.HooksAgent) != true)
                warnings.Add($"{h.For}: tool lists are not a boundary; run oml hooks install --agent {h.HooksAgent}");
        }
        return warnings;
    }

    // `oml project refresh`: re-renders the stale files of the harnesses that already have agents, keeps the edited
    // ones (and lists them). A harness gets agents only if it already has them. Refused when commands.agents is off.
    // dryRun: writes nothing; a file that would be written says "written" too (the caller says it is a dry run).
    internal static object? Refresh(string dir, bool dryRun = false, Action<string, bool>? report = null)
    {
        if (ProjectConfig.Gate(["agents", "install"], dir) is { } gate)
            return new { refused = gate.Error, setting = gate.Setting, next = gate.Next };
        if (LoadSource(dir) is not { } source) return null;
        var profile = ProjectConfig.Load(dir);
        var files = new List<object>();
        foreach (var h in Harnesses.Where(h => HasAgents(dir, h, source)))
            foreach (var item in Install(dir, h, source, profile, [], force: false, dryRun, existingOnly: true))
            {
                var result = Field(item, "result");
                if (result == "unchanged") continue;
                if (Field(item, "file") is { } file) report?.Invoke(file, result == "written");
                files.Add(
                    result == "kept-edited"
                        ? new
                        {
                            agent = h.Id,
                            role = Field(item, "role"),
                            file = Field(
                            item, "file"),
                            result,
                            hint = "run oml agents install --force to replace"
                        } : item);
            }
        return files;
    }

    // For oml doctor: (detail, fix) of each problem with the agent files of this folder.
    internal static List<(string Detail, string Fix)> Problems(string dir)
    {
        var found = new List<(string, string)>();
        try
        {
            var retired = Harnesses.Where(h => Retired(dir, h).Count > 0).ToList();
            if (retired.Count > 0)
                found.Add(
                    (
                        $"{string.Join(", ", retired.Select(h => h.For))}: retired oml agent files (oml-data, oml-logic, oml-ui) are in {string.Join(", ", retired.Select(h => h.Dir))}. They are skills now (oml doc oml-data).",
                        "Run: oml agents remove --retired   (removes the unedited ones; an edited one stays for you to delete)"));
            if (LoadSource(dir) is not { } source) return found;
            var profile = ProjectConfig.Load(dir);
            foreach (var h in Harnesses.Where(h => HasAgents(dir, h, source)))
            {
                var states = source.Roles.Select(r => Field(State(dir, h, r, source, profile, null), "state")).ToList();
                if (states.Contains("stale"))
                    found.Add(
                        (
                            $"{h.For}: {states.Count(s => s == "stale")} oml agent file(s) in {h.Dir} are older than this oml or its settings.",
                            "Run: oml project refresh   (re-renders them; files you edited stay)"));
                if (states.Contains("edited"))
                    found.Add(
                        (
                            $"{h.For}: {states.Count(s => s == "edited")} oml agent file(s) in {h.Dir} were edited, so oml leaves them alone.",
                            "Run: oml agents install --force   (replaces them with oml's)"));
                if (h.HooksAgent is not null && AgentHooks.HooksInstalled(dir, h.HooksAgent) != true)
                    found.Add(
                        (
                            $"{h.For} has oml agents but no oml hooks: tool lists in agent files are not a boundary.",
                            $"Run: oml hooks install --agent {h.HooksAgent}"));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // a folder that cannot be listed has nothing to report
        return found;
    }
}

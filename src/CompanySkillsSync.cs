using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Project;
using OmlCli.Shared.Terminal;

namespace OmlCli;

// `oml skills sync [<git-url|folder>]...`: a team keeps its skills in shared repositories or folders and every
// developer pulls them with one command. Several sources work side by side. Each is remembered in the config
// (skills.sources, a list) and tracked on its own in sync.json next to the skills: what came from a source, by name and
// hash. A change in one source never marks another's skills stale. A local skill that did not come from a source is
// never replaced (without --force) and never deleted, and a skill that left its source is reported as stale and stays.
// What counts as a skill: a SKILL.md, or a Markdown file with name and description frontmatter. Agent definition files
// (an agents folder, *.agent.md, or frontmatter with tools, model and the like) are listed as agents and never
// installed as skills. tests, test, fixtures and golden folders are not walked. The hooks and MCP servers a source
// carries are listed, and written to an agent tool's config only on the person's choice (CompanySkillsTools.cs).
// A git URL is cloned shallowly with the git on this machine into oml's cache.
static partial class CompanySkills
{
    const string SyncFile = "sync.json";
    const int GitSeconds = 120;
    const string SkillFile = "SKILL.md";

    static string CacheRoot => Locations.TeamRulesCache;

    sealed class SyncContext
    {
        public Dictionary<string, Dictionary<string, string>> States = new(StringComparer.OrdinalIgnoreCase);   // source -> name -> hash
        public Dictionary<string, string> Owners = new(StringComparer.OrdinalIgnoreCase);                      // name -> source
        public Dictionary<string, string> Installed = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Pending = new(StringComparer.OrdinalIgnoreCase);   // names added in this run (a dry run writes none)
        public bool Force, DryRun;
    }

    static int Sync(string[] args)
    {
        bool force = false, dryRun = false, apply = false;
        string? agent = null, dirArg = null;
        var positional = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--force": force = true; break;
                case "--dry-run": dryRun = true; break;
                case "--apply": apply = true; break;
                case "--agent" when i + 1 < args.Length: agent = args[++i].ToLowerInvariant(); break;
                case "--dir" when i + 1 < args.Length: dirArg = args[++i]; break;
                case var o when o.StartsWith("--", StringComparison.Ordinal):
                    return Fail($"Unknown or incomplete option {o}.\n{Usage}");
                default: positional.Add(args[i]); break;
            }
        }
        if (agent is not null && !AgentTools.Contains(agent))
            return Fail($"Unknown agent '{agent}'. Use --agent claude, --agent copilot or --agent vscode.");
        var setting = ProjectConfig.Find("skills.sources")!;
        var configuredRaw = ProjectConfig.Load(null).Paths(setting.Key);
        var asked = positional.Count > 0 ? positional : configuredRaw.ToList();
        if (asked.Count == 0)
            return Fail(
                "No source yet. Give one once: oml skills sync <git-url|folder>   (it is remembered; add another the same way; later: oml skills sync)");
        foreach (var s in asked)
            if (Regex.IsMatch(s, @"://[^/@\s]+:[^/@\s]*@"))
                return Fail(
                    "The source holds a password or token. Use a URL without credentials (git uses your own credential manager).");

        var root = Root;
        var c = new SyncContext { Force = force, DryRun = dryRun, Installed = Installed() };
        ReadManifest(c);
        var configured = configuredRaw.Select(s => IsGit(s, out _) ? s : Path.GetFullPath(s)).ToList();

        var results = new List<JsonObject>();
        var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // source -> folder, for the sources that were read
        var exit = 0;
        var done = new List<string>();
        foreach (var raw in asked.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var isGit = IsGit(raw, out var kindProblem);
            var source = isGit || kindProblem is not null ? raw : Path.GetFullPath(raw);
            if (done.Contains(source, StringComparer.OrdinalIgnoreCase)) continue;
            done.Add(source);
            var item = new JsonObject
            {
                ["source"] = source,
                ["kind"] = kindProblem is not null ? "unknown" : isGit ? "git" : "folder"
            };
            results.Add(item);
            if (kindProblem is not null) { item["error"] = kindProblem; exit = Math.Max(exit, 1); continue; }
            string folder;
            if (isGit)
            {
                var (cloned, problem) = Fetch(source);
                if (problem is not null) { item["error"] = problem; exit = Math.Max(exit, 2); continue; }
                folder = cloned!;
            }
            else folder = source;
            folders[source] = folder;
            SyncOne(source, folder, c, item);
            if (item["conflicts"] is JsonArray { Count: > 0 } || item["refused"] is JsonArray { Count: > 0 })
                exit = Math.Max(exit, 1);
        }

        var output = new JsonObject
        {
            ["folder"] = root,
            ["dryRun"] = dryRun,
            ["sources"] = new JsonArray(results.ToArray())
        };
        if (!dryRun)
        {
            if (c.States.Values.Any(f => f.Count > 0) || File.Exists(Path.Combine(root, SyncFile)))
                WriteManifest(root, c.States);
            var good = results.Where(r => r["error"] is null).Select(r => r["source"]!.GetValue<string>()).ToList();
            output["remembered"] =
                Remember(setting, configured, positional.Count > 0 ? good : new List<string>(), output);
        }
        var toolsExit = Tools(output, results, folders, configured, c, apply, agent, dirArg, dryRun);
        exit = Math.Max(exit, toolsExit);
        TerminalOutput.PrintNode(output);
        return exit;
    }

    // One source: its skills, agents and skipped files.
    static void SyncOne(string source, string folder, SyncContext c, JsonObject item)
    {
        var root = Root;
        var files =
            c.States.TryGetValue(source, out var prev)
            ? new Dictionary<string, string>(prev, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var previous = new Dictionary<string, string>(files, StringComparer.OrdinalIgnoreCase);
        var added = new List<string>(); var updated = new List<string>(); var unchanged = new List<string>();
        var conflicts = new List<JsonNode>();
        var refused = new List<JsonNode>();
        var skipped = new List<string>();
        var agents = new List<string>();
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var (found, skippedFolders) = SourceFiles(folder);

        void Claim(string name)
        {
            if (c.Owners.TryGetValue(name, out var other) && !other.Equals(source, StringComparison.OrdinalIgnoreCase)
                && c.States.TryGetValue(other, out var theirs)) theirs.Remove(name);
            c.Owners[name] = source;
        }

        foreach (var file in found)
        {
            var rel = Path.GetRelativePath(folder, file).Replace('\\', '/');
            var text = File.ReadAllText(file);
            var kind = Classify(rel, text);
            if (kind == Found.Agent) { agents.Add(rel); continue; }
            if (kind == Found.Other) { skipped.Add(rel); continue; }
            var (header, _, problem) = Check(text);
            if (problem is null && seen.TryGetValue(header.Name, out var first))
                problem = $"The name '{header.Name}' is also used by {first}.";
            if (problem is not null) { refused.Add(new JsonObject { ["file"] = rel, ["reason"] = problem }); continue; }
            var name = header.Name;
            seen[name] = rel;
            var hash = Hash(text);
            var owner =
                c.Installed.ContainsKey(name) || c.Pending.Contains(name) ? c.Owners.GetValueOrDefault(name) : null;
            var mine = owner is not null && owner.Equals(source, StringComparison.OrdinalIgnoreCase);
            if (owner is not null && !mine && !c.Force)
            {
                conflicts.Add(
                    new JsonObject
                    {
                        ["name"] = name,
                        ["file"] = rel,
                        ["reason"] =
                            $"the skill of this name came from the source {owner}. Add --force to take this source's copy: oml skills sync --force"
                    });
                continue;
            }
            if (!c.Installed.TryGetValue(name, out var local))
            {
                added.Add(name);
                c.Pending.Add(name);
                if (!c.DryRun) { Write(root, name, text); c.Installed[name] = Path.Combine(root, name + ".md"); }
                files[name] = hash; Claim(name);
                continue;
            }
            if (Hash(File.ReadAllText(local)) == hash)
            {
                unchanged.Add(name);
                files[name] = hash;
                Claim(name);
                continue;
            }
            if (!mine && owner is null && !c.Force)
            {
                conflicts.Add(
                    new JsonObject
                    {
                        ["name"] = name,
                        ["file"] = rel,
                        ["reason"] =
                            "a local skill with this name did not come from a source. Add --force to replace it with the source's copy: oml skills sync --force"
                    });
                continue;
            }
            updated.Add(name);
            if (!c.DryRun) Write(root, name, text);
            files[name] = hash; Claim(name);
        }

        // Came from this source, no longer in it: report, keep. A name whose file the user removed leaves the record.
        var stale =
            previous.Keys.Where(n => !seen.ContainsKey(n) && files.ContainsKey(n)).Order(StringComparer.Ordinal)
                .ToList();
        foreach (var name in stale.ToList()) if (!c.Installed.ContainsKey(name))
        {
            files.Remove(name);
            stale.Remove(name);
        }
        c.States[source] = files;

        item["added"] = Strings(added); item["updated"] = Strings(updated); item["unchanged"] = unchanged.Count;
        item["stale"] = Strings(stale);
        item["conflicts"] = new JsonArray(conflicts.ToArray());
        item["refused"] = new JsonArray(refused.ToArray());
        item["skipped"] = Strings(skipped);
        item["agents"] = Strings(agents);
        if (agents.Count > 0) item["agentsNote"] = "These are agent definition files, not installed as skills.";
        if (skippedFolders.Count > 0) item["skippedFolders"] = Strings(skippedFolders);
        if (stale.Count > 0)
            item["staleNote"] =
                "These came from this source earlier and are not in it now. They stay installed; remove one with: oml skills remove <name>";
    }

    enum Found { Skill, Agent, Other }
    static readonly string[] AgentKeys =
        ["tools", "model", "color", "handoffs", "disallowedTools", "permissionMode", "mcp-servers"];

    static Found Classify(string rel, string text)
    {
        var name = Path.GetFileName(rel);
        if (name.Equals(SkillFile, StringComparison.OrdinalIgnoreCase)) return Found.Skill;
        var folders = rel.Split('/')[..^1];
        if (folders.Any(f => f.Equals("agents", StringComparison.OrdinalIgnoreCase))
            || name.EndsWith(".agent.md", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".chatmode.md", StringComparison.OrdinalIgnoreCase)) return Found.Agent;
        if (Header(text) is null) return Found.Other;
        var front = Regex.Match(text.Replace("\r\n", "\n"), @"\A---\n(.*?)\n---\n", RegexOptions.Singleline);
        var keys =
            Regex.Matches(front.Groups[1].Value, @"^([A-Za-z][\w-]*):", RegexOptions.Multiline)
                .Select(m => m.Groups[1].Value);
        return keys.Any(k => AgentKeys.Contains(k, StringComparer.OrdinalIgnoreCase)) ? Found.Agent : Found.Skill;
    }

    static JsonArray Strings(IEnumerable<string> items) =>
        new(items.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());

    static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n"))));

    static void Write(string root, string name, string text)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, name + ".md"), text);
    }

    // Folders that hold tests, fixtures and golden copies: never skills, so a source's own test data is not collected.
    static bool IsTestFolder(string name) =>
        name.ToLowerInvariant(
            ) is "tests" or "test" or "__tests__" or "fixtures" or "fixture" or "testdata" or "test-data" or "golden"
                || name.EndsWith("-golden", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("-fixtures", StringComparison.OrdinalIgnoreCase);

    static readonly string[] NeverWalked = [".git", ".oml", ".codemode", ".codemode-work", ".afk", "node_modules"];

    // The Markdown files that may be skills, in a stable order. Plain folders: every .md. Dot folders (.claude,
    // .github, .agents): only a SKILL.md or a file under an agents folder (to be listed as an agent). Test folders are
    // skipped and named.
    static (List<string> Files, List<string> SkippedFolders) SourceFiles(string folder)
    {
        var found = new List<string>(); var skippedFolders = new List<string>();
        void Walk(string dir, bool dot)
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*.md"))
            {
                if (dot)
                {
                    var parts = Path.GetRelativePath(folder, f).Split(Path.DirectorySeparatorChar, '/');
                    if (!Path.GetFileName(f).Equals(SkillFile, StringComparison.OrdinalIgnoreCase)
                        && !parts[..^1].Any(p => p.Equals("agents", StringComparison.OrdinalIgnoreCase))) continue;
                }
                found.Add(f);
            }
            foreach (var d in Directory.EnumerateDirectories(dir))
            {
                var n = Path.GetFileName(d);
                if (NeverWalked.Contains(n, StringComparer.OrdinalIgnoreCase)) continue;
                if (IsTestFolder(n))
                {
                    skippedFolders.Add(Path.GetRelativePath(folder, d).Replace('\\', '/'));
                    continue;
                }
                Walk(d, dot || n.StartsWith('.'));
            }
        }
        Walk(folder, false);
        return (found.Order(StringComparer.Ordinal).ToList(), skippedFolders.Order(StringComparer.Ordinal).ToList());
    }

    // sync.json: { sources: { <source>: { files: { name: hash } } } }. The older form, { source, files }, is one
    // source.
    static void ReadManifest(SyncContext c)
    {
        try
        {
            var file = Path.Combine(Root, SyncFile);
            if (!File.Exists(file) || JsonNode.Parse(File.ReadAllText(file)) is not JsonObject json) return;
            void Take(string source, JsonObject? files)
            {
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (files is not null) foreach (var (name, hash) in files)
                {
                    map[name] = hash?.GetValue<string>() ?? "";
                    c.Owners[name] = source;
                }
                c.States[source] = map;
            }
            if (json["sources"] is JsonObject sources)
                foreach (var (source, one) in sources) Take(source, one?["files"] as JsonObject);
            else if (json["source"]?.GetValue<string>() is { Length: > 0 } old) Take(old, json["files"] as JsonObject);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
            or InvalidOperationException) { } // no readable record: every file counts as new, and the next write replaces it
    }

    static void WriteManifest(string root, Dictionary<string, Dictionary<string, string>> states)
    {
        Directory.CreateDirectory(root);
        var sources = new JsonObject();
        foreach (var (source, files) in states.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            var list = new JsonObject();
            foreach (var (name, hash) in files.OrderBy(f => f.Key, StringComparer.Ordinal)) list[name] = hash;
            sources[source] = new JsonObject { ["files"] = list };
        }
        File.WriteAllText(
            Path.Combine(root, SyncFile),
            new JsonObject { ["sources"] = sources }.ToJsonString(JsonOutput.EscapedIndented) + "\n");
    }

    // Adds the sources named on this command line to skills.sources (the project's config, the global one outside a
    // project). The ones already there stay as they are. A failure only warns.
    static JsonObject Remember(
        ProjectConfig.Setting setting, List<string> configured, List<string> named, JsonObject output)
    {
        var root = ProjectConfig.RootOf(null);
        var current = ProjectConfig.Load(null);
        var fresh = named.Where(n => !configured.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
        if (fresh.Count == 0) return new JsonObject { ["saved"] = false, ["file"] = current.FileOf(setting.Key) };
        if (root is null)
        {
            output["warning"] =
                "The sources were not remembered: this folder is not an oml project (no .oml/oml-config.json here or above). Run oml create or oml config init first, then oml skills sync <source> again.";
            return new JsonObject { ["saved"] = false };
        }
        var value = string.Join("|", current.Paths(setting.Key).Concat(fresh));
        var (problem, hint, _, _) = ProjectConfig.Change(root, setting, value);
        if (problem is not null)
        {
            output["warning"] = $"The source was not remembered: {problem}" + (hint is null ? "" : " " + hint);
            return new JsonObject { ["saved"] = false };
        }
        return new JsonObject { ["saved"] = true, ["added"] = Strings(fresh), ["file"] = ProjectConfig.PathIn(root) };
    }

    // Hooks and MCP servers: list, ask, write. Returns the exit code this part adds.
    static int Tools(
        JsonObject output,
        List<JsonObject> results,
        Dictionary<string, string> folders,
        List<string> configured,
        SyncContext c,
        bool apply,
        string? agent,
        string? dirArg,
        bool dryRun)
    {
        var start = Path.GetFullPath(dirArg ?? Directory.GetCurrentDirectory());
        if (!Directory.Exists(start)) return ToolsFail(output, $"Folder not found: {start}");
        var dir = ProjectConfig.RootOf(start) ?? start;
        var record = LoadRecord(dir);
        var idsBySource = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var extras = new List<(string Source, ToolEntry Entry)>();
        var groups = ListTools(results, folders, record, apply, agent, idsBySource, extras);
        var shown = groups.Where(g => g.Pending.Count > 0 || g.Gone.Count > 0).ToList();
        if (shown.Count == 0 && extras.Count == 0) return 0;
        return AskAndWriteTools(
            output, shown, extras, idsBySource, record, dir, configured, apply, agent, dirArg, dryRun);
    }

    sealed record ToolGroup(string Source, bool First, List<(ToolEntry E, string Status)> Pending, List<string> Gone);

    // Adds each source's hooks and MCP servers to its result item and returns what is pending or gone per source.
    static List<ToolGroup> ListTools(
        List<JsonObject> results,
        Dictionary<string, string> folders,
        ToolRecord record,
        bool apply,
        string? agent,
        Dictionary<string, HashSet<string>> idsBySource, List<(string Source, ToolEntry Entry)> extras)
    {
        var groups = new List<ToolGroup>();
        foreach (var item in results)
        {
            var source = item["source"]!.GetValue<string>();
            if (!folders.TryGetValue(source, out var folder)) continue;
            var refused = new List<JsonNode>();
            var entries = DiscoverTools(folder, refused);
            var ids = entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            idsBySource[source] = ids;
            // --apply --agent X also writes what was applied for another tool earlier (a person who uses two tools).
            if (apply && agent is not null)
                extras.AddRange(
                    entries.Where(
                        e =>
                            ToolStatus(record, source, e) is null && record.Entry(source, e.Id) is { } r
                            && r["state"]?.ToString() == "applied"
                            && record.AgentEntry(source, e.Id, agent)?["hash"]?.ToString() != e.Hash)
                                .Select(e => (source, e)));
            var gone =
                (record.Source(source)?["entries"] as JsonObject ?? new JsonObject())
                    .Where(e => e.Value?["state"]?.ToString() == "applied" && !ids.Contains(e.Key))
                    .Select(e => (e.Value?["summary"]?.ToString() ?? e.Key) + " [" + e.Value?["file"] + "]").ToList();
            var pending =
                entries.Select(e => (E: e, Status: ToolStatus(record, source, e))).Where(x => x.Status is not null)
                    .Select(x => (E: x.E, Status: x.Status!)).ToList();
            if (entries.Count == 0 && gone.Count == 0 && refused.Count == 0) continue;
            item["hooksAndMcp"] = new JsonObject
            {
                ["firstSync"] = record.Source(source) is null,
                ["pending"] =
                    new JsonArray(
                        pending.Select(
                            p => (JsonNode)new JsonObject
                            {
                                ["kind"] = p.E.Kind,
                                ["runs"] = p.E.Summary,
                                ["status"] = p.Status,
                                ["from"] = p.E.From
                            }).ToArray()),
                ["unchanged"] = entries.Count - pending.Count,
                ["gone"] = Strings(gone),
                ["refused"] = new JsonArray(refused.ToArray()),
            };
            groups.Add(new(source, record.Source(source) is null, pending, gone));
        }
        return groups;
    }

    // Shows what is pending, asks which agent tool gets it (or takes --apply --agent), writes it, and records the
    // decision.
    static int AskAndWriteTools(
        JsonObject output,
        List<ToolGroup> shown,
        List<(string Source, ToolEntry Entry)> extras,
        Dictionary<string, HashSet<string>> idsBySource,
        ToolRecord record, string dir, List<string> configured, bool apply, string? agent, string? dirArg, bool dryRun)
    {
        var pendingGroups = shown.Where(g => g.Pending.Count > 0).ToList();
        var interactive = Prompt.Person() || ProjectConfig.PersonAtTerminal();
        var dirOption = dirArg is null ? "" : $" --dir \"{dirArg}\"";
        if (dryRun)
        {
            output["hooksAndMcpNote"] = "Dry run: nothing was written. Run without --dry-run to choose an agent tool.";
            return 0;
        }

        // A source named on this command line for the first time is not applied in the same call, unless a person is
        // here.
        var named =
            pendingGroups.Where(g => !configured.Contains(g.Source, StringComparer.OrdinalIgnoreCase))
                .Select(g => g.Source).ToList();
        var chosen = apply || interactive ? agent : null;   // --agent alone writes nothing: only --apply or a person's answer does
        var decline = false;
        if (pendingGroups.Count > 0 && (apply || interactive))
        {
            if (!apply)
            {
                ShowTools(shown);
                chosen ??= Prompt.Choose("Install them into which agent tool?",
                    [
                        ("claude", "Claude Code: .claude/settings.local.json and .mcp.json"),
                        ("copilot", "GitHub Copilot: .github/hooks/oml-skills.json and .vscode/mcp.json"),
                        ("vscode", "VS Code: .github/hooks/oml-skills.json and .vscode/mcp.json"),
                        ("skip", "install nothing; ask again only when the source changes these")]);
                if (chosen is null or "skip") { decline = chosen == "skip"; chosen = null; }
                if (chosen is not null) Prompt.Same($"oml skills sync --apply --agent {chosen}{dirOption}");
            }
            else
            {
                chosen ??= record.Agent;
                if (chosen is null && interactive)
                {
                    ShowTools(shown);
                    chosen =
                        Prompt.Choose("Install them into which agent tool?", AgentTools.Select(a => (a, "")).ToList());
                }
                if (chosen is null)
                    return ToolsFail(
                        output,
                        "--apply needs the agent tool: oml skills sync --apply --agent claude   (or copilot, or vscode)"
                            + dirOption);
            }
        }

        if (decline || chosen is not null)
        {
            if (chosen is not null && named.Count > 0 && !interactive)
            {
                output["hooksAndMcpNote"] =
                    $"Held: {string.Join(", ", named)} was named on this command line just now. It is remembered now; run: oml skills sync --apply --agent {chosen}{dirOption}";
                return 0;
            }
            var all = pendingGroups.SelectMany(g => g.Pending.Select(p => (g.Source, p.E))).Concat(extras).ToList();
            var applied = new JsonArray(); var problems = 0;
            if (decline)
            {
                foreach (var (source, e) in all) record.Decide(source, e, "declined", null, null, e.From);
            }
            else
            {
                var (written, problem) = WriteTools(dir, chosen!, all, record);
                if (problem is not null) return ToolsFail(output, problem);
                foreach (var w in written)
                {
                    if (w.Ok)
                    {
                        record.Decide(w.Source, w.Entry, "applied", chosen, w.Wrote, w.File);
                        applied.Add(
                            new JsonObject
                            {
                                ["source"] = w.Source,
                                ["kind"] = w.Entry.Kind,
                                ["runs"] = w.Entry.Summary,
                                ["file"] = w.File,
                                ["note"] = w.Why
                            });
                    }
                    else
                    {
                        problems++;
                        applied.Add(
                            new JsonObject
                            {
                                ["source"] = w.Source,
                                ["kind"] = w.Entry.Kind,
                                ["runs"] = w.Entry.Summary,
                                ["notInstalled"] = w.Why
                            });
                    }
                }
                output["agent"] = chosen;
            }
            DropGone(record, shown, idsBySource);
            record.Save();
            if (applied.Count > 0) output["applied"] = applied;
            if (decline)
                output["hooksAndMcpNote"] =
                    "Nothing installed. These are listed again only when a source changes them.";
            return problems > 0 ? 1 : 0;
        }

        if (pendingGroups.Count > 0)
        {
            output["next"] = Strings(AgentTools.Select(a => $"oml skills sync --apply --agent {a}{dirOption}"));
            output["hooksAndMcpNote"] =
                "Nothing was written. The entries above go into the config of the agent tool you choose, in " + dir
                + ": run one of the commands in next (claude: Claude Code, copilot: GitHub Copilot, vscode: VS Code).";
        }
        return 0;
    }

    // Reported once: the entries that left a source are dropped from the record now.
    static void DropGone(ToolRecord record, List<ToolGroup> shown, Dictionary<string, HashSet<string>> idsBySource)
    {
        foreach (var g in shown.Where(g => g.Gone.Count > 0))
            if (record.Source(g.Source)?["entries"] is JsonObject es)
                foreach (var key in es.Where(
                    e => e.Value?["state"]?.ToString() == "applied" && !idsBySource[g.Source].Contains(e.Key))
                        .Select(e => e.Key).ToList()) es.Remove(key);
    }

    static int ToolsFail(JsonObject output, string message)
    {
        output["hooksAndMcpError"] = message;
        return 2;
    }


    // A git source: a URL (scheme://, git@host:path, ending .git) or a folder that is a bare repository. A folder is a
    // folder.
    static bool IsGit(string source, out string? problem)
    {
        problem = null;
        if (Directory.Exists(source))
            return File.Exists(Path.Combine(source, "HEAD")) && Directory.Exists(Path.Combine(source, "objects"))
                && Directory.Exists(Path.Combine(source, "refs"));
        if (source.Contains("://") || Regex.IsMatch(source, @"^[\w.-]+@[\w.-]+:")
            || source.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) return true;
        problem =
            $"'{source}' is not a folder or a git URL. Give a folder that exists or a URL such as https://git.example.com/team/skills.git";
        return false;
    }

    // Clones (first time) or fetches (later) the source into the cache, one folder per source. Shallow: one commit.
    static (string? Folder, string? Problem) Fetch(string url)
    {
        var dir =
            Path.Combine(
                CacheRoot, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..12].ToLowerInvariant());
        try
        {
            if (Directory.Exists(Path.Combine(dir, ".git")))
            {
                if (Git(["-C", dir, "fetch", "--depth", "1", "-q", "origin", "HEAD"], out var err1) is { } p1)
                    return (null, GitProblem(p1, err1, url));
                if (Git(["-C", dir, "reset", "--hard", "-q", "FETCH_HEAD"], out var err2) is { } p2)
                    return (null, GitProblem(p2, err2, url));
                return (dir, null);
            }
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            Directory.CreateDirectory(CacheRoot);
            return Git(["clone", "--depth", "1", "-q", url, dir], out var err) is { } p
                ? (null, GitProblem(p, err, url)) : (dir, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (null, $"The cache folder {dir} cannot be written: {e.Message}");
        }
    }

    static string GitProblem(string kind, string error, string url) => kind == "missing"
        ? "git is not installed or not on PATH. Install Git for Windows (https://git-scm.com/download/win), or give a folder instead: oml skills sync <folder>"
        : kind == "timeout"
            ? $"git took over {GitSeconds} seconds on {url}. Check the address and your network, then run the command again."
        : $"git could not fetch {url}: {error.Trim()}\nCheck the address and that you have access (sign in with your git credential manager), then run the command again.";

    // Runs git without prompts and with a time limit. Null when it succeeded, else "missing", "timeout" or "failed".
    static string? Git(string[] args, out string error)
    {
        error = "";
        var info = new ProcessStartInfo("git")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add("protocol.ext.allow=never");
        foreach (var a in args) info.ArgumentList.Add(a);
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        try
        {
            using var process = Process.Start(info)!;
            var stderr = process.StandardError.ReadToEndAsync();
            process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(GitSeconds * 1000)) { try
            {
                process.Kill(true);
            } catch (InvalidOperationException) { } return "timeout"; } // process exited by itself
            process.WaitForExit();
            error = stderr.GetAwaiter().GetResult();
            return process.ExitCode == 0 ? null : "failed";
        }
        catch (System.ComponentModel.Win32Exception) { return "missing"; }
    }
}

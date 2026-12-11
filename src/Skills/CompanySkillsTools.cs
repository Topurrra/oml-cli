using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Skills;

// The hooks and MCP servers a skills source carries (`oml skills sync`). The source is the trust: the person set it.
// Nothing is written without the person's choice of agent tool. The first sync lists everything that would be
// installed, each hook and server with the command it runs; later syncs list only what changed since the person
// decided. What was decided is recorded per project in .oml/skills-sync.json. The entries go into the agent tool's own
// project config, never into oml's skills folder:
//   claude   hooks: .claude/settings.local.json (hooks)         MCP servers: .mcp.json (mcpServers)
//   copilot  hooks: .github/hooks/oml-skills.json (version 1)   MCP servers: .vscode/mcp.json (servers)
//   vscode   the same files as copilot (VS Code reads the Copilot hook files and its own .vscode/mcp.json)
// The JSON load and save are AgentHooks' (comments allowed on read, a broken file changes nothing).
static partial class CompanySkills
{
    internal static readonly string[] AgentTools = ["claude", "copilot", "vscode"];
    const string ToolRecordFile = "skills-sync.json";

    internal sealed record ToolEntry(
        string Kind,
        string Id,
        string Hash,
        string Summary,
        string From,
        string Event,
        string Matcher,
        string Command,
        string Name,
        JsonObject? Spec);

    sealed record Target(string HooksFile, string McpFile, string McpKey, bool Flat);

    static Target TargetOf(string agent) => agent == "claude"
        ? new(Path.Combine(".claude", "settings.local.json"), ".mcp.json", "mcpServers", false)
        : new(
            Path.Combine(".github", "hooks", "oml-skills.json"), Path.Combine(".vscode", "mcp.json"), "servers", true);

    static IEnumerable<string> ToolFiles(string folder)
    {
        foreach (var rel in new[]
        {
            ".mcp.json",
            "mcp.json",
            Path.Combine(".vscode", "mcp.json"),
            Path.Combine(".claude", "settings.json"),
            Path.Combine("hooks", "hooks.json")
        })
            if (File.Exists(Path.Combine(folder, rel))) yield return rel.Replace('\\', '/');
        var github = Path.Combine(folder, ".github", "hooks");
        if (Directory.Exists(github))
            foreach (var f in Directory.EnumerateFiles(github, "*.json").Order(StringComparer.Ordinal))
                yield return ".github/hooks/" + Path.GetFileName(f);
    }

    // Claude Code names events in Pascal case, Copilot in camel case (Stop is agentStop there).
    static string PascalEvent(string e) =>
        e == "agentStop" ? "Stop" : e.Length == 0 ? e : char.ToUpperInvariant(e[0]) + e[1..];
    static string CamelEvent(string e) =>
        e == "Stop" ? "agentStop" : e.Length == 0 ? e : char.ToLowerInvariant(e[0]) + e[1..];

    static string Describe(JsonObject spec) =>
        spec["command"]?.GetValue<string>() is { } c
            ? string.Join(" ", new[] { c }.Concat((spec["args"] as JsonArray ?? []).Select(a => a?.ToString() ?? "")))
        : spec["url"]?.ToString() ?? spec.ToJsonString();

    // The hooks and MCP servers of a source, in file order, the first one of an id wins. refused: an entry that holds a
    // secret.
    internal static List<ToolEntry> DiscoverTools(string folder, List<JsonNode> refused)
    {
        var found = new Dictionary<string, ToolEntry>(StringComparer.Ordinal);
        void Add(ToolEntry e, string text)
        {
            if (MemorySecrets.Find(text) is { } secret)
            {
                refused.Add(
                    new JsonObject
                    {
                        ["file"] = e.From,
                        ["entry"] = e.Summary,
                        ["reason"] = $"it holds a {secret}. Keep secrets out of a source: it is shared text."
                    });
                return;
            }
            found.TryAdd(e.Id, e);
        }
        foreach (var rel in ToolFiles(folder))
        {
            if (AgentHooks.Load(Path.Combine(folder, rel), out var problem) is not { } json)
            {
                refused.Add(new JsonObject { ["file"] = rel, ["reason"] = problem });
                continue;
            }
            foreach (var key in new[] { "mcpServers", "servers" })
                if (json[key] is JsonObject servers)
                    foreach (var (name, node) in servers)
                        if (node is JsonObject spec)
                        {
                            var text = spec.ToJsonString();
                            Add(
                                new(
                                    "mcp",
                                    "mcp:" + name,
                                    Hash(text),
                                    $"{name}: {Describe(spec)}",
                                    rel,
                                    "",
                                    "",
                                    Describe(spec),
                                    name,
                                    spec),
                                text);
                        }
            if (json["hooks"] is not JsonObject hooks) continue;
            foreach (var (rawEvent, list) in hooks)
            {
                if (list is not JsonArray items) continue;
                var eventName = PascalEvent(rawEvent);
                foreach (var item in items.OfType<JsonObject>())
                {
                    var matcher = item["matcher"]?.ToString() ?? "";
                    // Claude Code nests the commands in "hooks"; Copilot's entries are flat.
                    IEnumerable<string?> commands = item["hooks"] is JsonArray nested
                        ? nested.OfType<JsonObject>().Where(h => h["type"]?.ToString() is null or "command")
                            .Select(h => h["command"]?.ToString())
                        : new[]
                        {
                            item["command"]?.ToString() ?? item["bash"]?.ToString() ?? item["powershell"]?.ToString()
                        };
                    foreach (var command in commands.Where(c => !string.IsNullOrWhiteSpace(c)))
                        Add(
                            new(
                                "hook",
                                $"hook:{eventName}:{matcher}:{command}",
                                Hash(command!),
                                $"{eventName}{(matcher.Length > 0 ? $" ({matcher})" : "")}: {command}",
                                rel,
                                eventName,
                                matcher,
                                command!,
                                "",
                                null),
                            command!);
                }
            }
        }
        return [.. found.Values];
    }

    // What the project decided, in .oml/skills-sync.json { sources: { <source>: { entries: { <id>: { hash, wrote,
    // state, agent, file } } } } }

    sealed class ToolRecord(string file, JsonObject root)
    {
        public string File => file;
        public JsonObject Root => root;
        public JsonObject? Source(string source) => root["sources"]?[source] as JsonObject;
        public JsonObject? Entry(string source, string id) => Source(source)?["entries"]?[id] as JsonObject;
        public JsonObject? AgentEntry(string source, string id, string agent) =>
            Entry(source, id)?["agents"]?[agent] as JsonObject;
        // The person's decision on one entry: applied (for an agent tool: the hash of the source's entry and of what
        // was written) or declined.
        public void Decide(string source, ToolEntry e, string state, string? agent, string? wrote, string file)
        {
            var sources = root["sources"] as JsonObject ?? (JsonObject)(root["sources"] = new JsonObject());
            var one = sources[source] as JsonObject ?? (JsonObject)(sources[source] = new JsonObject());
            var entries = one["entries"] as JsonObject ?? (JsonObject)(one["entries"] = new JsonObject());
            var entry = entries[e.Id] as JsonObject ?? (JsonObject)(entries[e.Id] = new JsonObject());
            entry["hash"] = e.Hash; entry["state"] = state; entry["summary"] = e.Summary; entry["file"] = file;
            if (agent is null) return;
            var agents = entry["agents"] as JsonObject ?? (JsonObject)(entry["agents"] = new JsonObject());
            agents[agent] = new JsonObject { ["hash"] = e.Hash, ["wrote"] = wrote };
            entry["agent"] = agent;
        }
        // The agent every applied entry of the project went to, when it is one.
        public string? Agent
        {
            get
            {
                var agents = new HashSet<string>();
                if (root["sources"] is JsonObject s)
                    foreach (var one in s)
                        if (one.Value?["entries"] is JsonObject entries)
                            foreach (var e in entries)
                                if (e.Value?["agent"]?.ToString() is { Length: > 0 } a) agents.Add(a);
                return agents.Count == 1 ? agents.First() : null;
            }
        }
        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            System.IO.File.WriteAllText(file, root.ToJsonString(JsonOutput.EscapedIndented) + "\n");
        }
    }

    static ToolRecord LoadRecord(string dir)
    {
        var file = Path.Combine(dir, ".oml", ToolRecordFile);
        try { if (File.Exists(file) && JsonNode.Parse(File.ReadAllText(file)) is JsonObject o) return new(file, o); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { } // an unreadable record starts empty, so every entry is asked again
        return new(file, new JsonObject());
    }

    // new: nothing recorded for the id; changed: recorded with another hash; null: decided and unchanged.
    static string? ToolStatus(ToolRecord record, string source, ToolEntry e) =>
        record.Entry(source, e.Id) is not { } r ? "new" : r["hash"]?.ToString() != e.Hash ? "changed" : null;

    sealed record Written(ToolEntry Entry, string Source, bool Ok, string File, string? Why, string Wrote);

    // Writes the entries into the agent's project files (all files read first: a broken one changes nothing). A problem
    // is returned as text and nothing is written.
    static (List<Written> Results, string? Problem) WriteTools(
        string dir, string agent, List<(string Source, ToolEntry Entry)> entries, ToolRecord record)
    {
        var target = TargetOf(agent);
        var files = new Dictionary<string, JsonObject>();
        JsonObject? Open(string rel, out string? problem)
        {
            problem = null;
            var path = Path.Combine(dir, rel);
            if (files.TryGetValue(path, out var known)) return known;
            var root = AgentHooks.Load(path, out problem);
            if (root is not null) files[path] = root;
            return root;
        }
        var results = new List<Written>();
        var changed = new HashSet<string>();
        foreach (var (source, e) in entries)
        {
            var rel = (e.Kind == "hook" ? target.HooksFile : target.McpFile).Replace('\\', '/');
            if (Open(e.Kind == "hook" ? target.HooksFile : target.McpFile, out var problem) is not { } root)
                return ([], problem);
            var path = Path.Combine(dir, e.Kind == "hook" ? target.HooksFile : target.McpFile);
            if (e.Kind == "hook")
            {
                if (target.Flat) root["version"] ??= 1;
                var hooks = root["hooks"] as JsonObject ?? (JsonObject)(root["hooks"] = new JsonObject());
                var name = target.Flat ? CamelEvent(e.Event) : e.Event;
                var list = hooks[name] as JsonArray ?? (JsonArray)(hooks[name] = new JsonArray());
                var there = target.Flat
                    ? list.OfType<JsonObject>().Any(i => i["command"]?.ToString() == e.Command)
                    : list.OfType<JsonObject>()
                        .Any(
                            i =>
                                (i["matcher"]?.ToString() ?? "") == e.Matcher && i["hooks"] is JsonArray h
                                && h.OfType<JsonObject>().Any(x => x["command"]?.ToString() == e.Command));
                if (!there)
                {
                    list.Add(target.Flat
                        ? new JsonObject { ["type"] = "command", ["command"] = e.Command }
                        : new JsonObject
                        {
                            ["matcher"] = e.Matcher,
                            ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = e.Command })
                        });
                    changed.Add(path);
                }
                results.Add(new(e, source, true, rel, there ? "already there" : null, e.Hash));
                continue;
            }
            var servers = root[target.McpKey] as JsonObject ?? (JsonObject)(root[target.McpKey] = new JsonObject());
            var spec = (JsonObject)e.Spec!.DeepClone();
            if (target.McpKey == "servers" && spec["type"] is null)
                spec["type"] = spec["command"] is not null ? "stdio" : "http";
            var wrote = Hash(spec.ToJsonString());
            if (servers[e.Name] is JsonObject existing)
            {
                var existingHash = Hash(existing.ToJsonString());
                if (existingHash == wrote) { results.Add(new(e, source, true, rel, "already there", wrote)); continue; }
                var ours = record.AgentEntry(source, e.Id, agent)?["wrote"]?.ToString() == existingHash;
                if (!ours)
                {
                    results.Add(
                        new(
                            e,
                            source,
                            false,
                            rel,
                            $"{rel} already has a server named '{e.Name}' with other settings. Rename or remove it there, then run oml skills sync --apply again.",
                            wrote));
                    continue;
                }
            }
            servers[e.Name] = spec;
            changed.Add(path);
            results.Add(new(e, source, true, rel, null, wrote));
        }
        foreach (var path in changed) AgentHooks.Save(path, files[path]);
        return (results, null);
    }

    // The entries as the person reads them: what each one runs.
    static void ShowTools(List<ToolGroup> groups)
    {
        foreach (var (source, first, pending, gone) in groups)
        {
            Console.WriteLine(first
                ? $"First sync of {source}. These hooks and MCP servers would be installed (the source is yours; each line is the command it runs):"
                : $"Changed in {source} since you last decided:");
            foreach (var (e, status) in pending) Console.WriteLine(
                $"  {(first ? "" : status + " ")}{e.Kind,-5} {e.Summary}   [{e.From}]");
            foreach (var g in gone)
                Console.WriteLine($"  gone  {g}   (left in your tool config; remove it there if you want it out)");
        }
    }
}

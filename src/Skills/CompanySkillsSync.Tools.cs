using System.Text.Json.Nodes;
using OmlCli.Project;
using OmlCli.Shared.Terminal;

namespace OmlCli.Skills;

static partial class CompanySkills
{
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

        var (chosen, decline, fail) =
            ChooseAgentTool(output, shown, pendingGroups, record, apply, agent, dirOption, interactive);
        if (fail is int error) return error;

        if (decline || chosen is not null)
            return ApplyAgentTools(
                output, shown, pendingGroups, extras, idsBySource, record, dir, configured, chosen, decline, dirOption,
                interactive);

        if (pendingGroups.Count > 0)
        {
            output["next"] = Strings(AgentTools.Select(a => $"oml skills sync --apply --agent {a}{dirOption}"));
            output["hooksAndMcpNote"] =
                "Nothing was written. The entries above go into the config of the agent tool you choose, in " + dir
                + ": run one of the commands in next (claude: Claude Code, copilot: GitHub Copilot, vscode: VS Code).";
        }
        return 0;
    }

    static (string? Chosen, bool Decline, int? Fail) ChooseAgentTool(
        JsonObject output, List<ToolGroup> shown, List<ToolGroup> pendingGroups, ToolRecord record, bool apply,
        string? agent, string dirOption, bool interactive)
    {
        var chosen = apply || interactive ? agent : null;   // --agent alone writes nothing: only --apply or a person's answer does
        var decline = false;
        if (pendingGroups.Count == 0 || (!apply && !interactive)) return (chosen, decline, null);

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
            return (chosen, decline, null);
        }

        chosen ??= record.Agent;
        if (chosen is null && interactive)
        {
            ShowTools(shown);
            chosen = Prompt.Choose("Install them into which agent tool?", AgentTools.Select(a => (a, "")).ToList());
        }
        if (chosen is null)
            return (null, false, ToolsFail(
                output,
                "--apply needs the agent tool: oml skills sync --apply --agent claude   (or copilot, or vscode)"
                    + dirOption));
        return (chosen, decline, null);
    }

    static int ApplyAgentTools(
        JsonObject output, List<ToolGroup> shown, List<ToolGroup> pendingGroups,
        List<(string Source, ToolEntry Entry)> extras, Dictionary<string, HashSet<string>> idsBySource,
        ToolRecord record, string dir, List<string> configured, string? chosen, bool decline, string dirOption,
        bool interactive)
    {
        // A source named on this command line for the first time is not applied in the same call, unless a person is
        // here.
        var named =
            pendingGroups.Where(g => !configured.Contains(g.Source, StringComparer.OrdinalIgnoreCase))
                .Select(g => g.Source).ToList();
        if (chosen is not null && named.Count > 0 && !interactive)
        {
            output["hooksAndMcpNote"] =
                $"Held: {string.Join(", ", named)} was named on this command line just now. It is remembered now; run: oml skills sync --apply --agent {chosen}{dirOption}";
            return 0;
        }
        var all = pendingGroups.SelectMany(g => g.Pending.Select(p => (g.Source, p.E))).Concat(extras).ToList();
        var applied = new JsonArray();
        var problems = 0;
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
                    applied.Add(new JsonObject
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
                    applied.Add(new JsonObject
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
            output["hooksAndMcpNote"] = "Nothing installed. These are listed again only when a source changes them.";
        return problems > 0 ? 1 : 0;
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
}

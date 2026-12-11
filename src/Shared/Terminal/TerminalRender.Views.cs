using System.Text;
using System.Text.Json.Nodes;
using OmlCli.Shared.Checks;

namespace OmlCli.Shared.Terminal;

// The help view and the tailored views of the commands that have one (validate, check, review, ...).
internal static partial class TerminalRender
{
    // The usage lines under the areas of CliUsage.Text (its "Area:" headings are not repeated as notes).
    public static string Help(string usage, string? command)
    {
        var lines = usage.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var sb = new StringBuilder();
        var byArea = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var notes = new List<string>();

        foreach (var line in lines)
        {
            if (line.StartsWith("oml ", StringComparison.Ordinal))
            {
                var cmd =
                    line.Length > 4 ? line[4..].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? ""
                    : "";
                var area = CliUsage.AreaOf(cmd) ?? "Other";
                if (!byArea.TryGetValue(area, out var areaLines))
                {
                    areaLines = new List<string>();
                    byArea[area] = areaLines;
                }
                areaLines.Add(line);
            }
            else if (line.Trim().Length > 0 && !CliUsage.IsArea(line)) notes.Add(line);
        }

        foreach (var area in CliUsage.Areas.Select(a => a.Area).Append("Other"))
        {
            if (!byArea.TryGetValue(area, out var areaLines) || areaLines.Count == 0) continue;
            sb.AppendLine(
                TerminalColors.Paint(area, TerminalColors.Bold + (TerminalColors.Enabled ? TerminalColors.Blue : "")));
            foreach (var line in areaLines)
            {
                // "oml <cmd> <rest>": the command name stands out.
                var space = line.IndexOf(' ', 4);
                var head = space > 0 ? line[..space] : line;
                var rest = space > 0 ? line[space..] : "";
                Line(sb, Indent, Bold(head) + rest, Width - Indent, Indent + 4);
            }
            sb.AppendLine();
        }
        foreach (var note in notes) Line(sb, 0, note, Width, 0);
        return sb.ToString().TrimEnd();
    }

    static readonly string[] DiffColumns = ["rule", "fixed", "introduced"];
    static readonly string[] FindingColumns = ["severity", "status", "rule", "module", "element", "title"];
    static readonly string[] RiskColumns = ["rule", "element", "text"];
    static readonly string[] NewFindingColumns = ["severity", "rule", "element", "title"];
    static readonly string[] CheckColumns = ["name", "status", "detail", "fix"];
    static readonly string[] HeaderColumns = ["field", "left", "right"];
    static readonly string[] MatchColumns = ["module", "name", "qualified", "kind", "source", "file"];
    static readonly string[] HitColumns = ["kind", "title", "open", "score", "snippet"];
    static readonly string[] CensusColumns = ["type", "count"];
    static readonly string[] VersionColumns = ["key", "value"];
    static readonly string[] SourceColumns = ["source", "repo", "commit", "files", "kb", "seconds", "error"];
    static readonly string[] SkillColumns = ["name", "description", "tokens", "open"];

    static readonly Dictionary<string, Action<StringBuilder, JsonObject>> Tailored = new(StringComparer.Ordinal)
    {
        ["validate"] = ValidateView,
        ["apply"] = ApplyView,
        ["check"] = CheckView,
        ["review"] = ReviewView,
        ["doctor"] = DoctorView,
        ["header"] = MetaView,
        ["expression"] = ExprView,
        ["find"] = FindView,
        ["doc"] = DocView,
        ["stats"] = CensusView,
        ["version"] = VersionView,
        ["outsystems-docs"] = LibraryView,
        ["skills"] = SkillsView,
    };

    static string Text(JsonObject o, string key) => o.TryGetPropertyValue(key, out var v) ? Scalar(v) : "";

    // A shallow copy of an object without the keys a tailored view already rendered, so the generic pass shows the
    // rest.
    static JsonObject Without(JsonObject obj, params string[] keys)
    {
        var copy = new JsonObject();
        foreach (var (key, value) in obj)
            if (!keys.Contains(key)) copy[key] = value?.DeepClone();
        return copy;
    }

    static void ValidateView(StringBuilder sb, JsonObject root)
    {
        if (root["summary"] is JsonObject summary)
            sb.AppendLine(TerminalColors.Paint(
                $"Module {Words(Text(summary, "module"))}: {Text(summary, "errors")} errors, {Text(summary, "warnings")} warnings",
                TerminalColors.Bold));
        RenderObject(sb, Without(root, "summary"), 0, section: true);
    }

    static void ApplyView(StringBuilder sb, JsonObject root)
    {
        var saved = root["summary"] is JsonObject s && s["saved"]?.GetValue<bool>() == true;
        var staged = root["staged"]?.GetValue<string>();
        var installed = root["installed"]?.GetValue<string>();   // in place: the module itself, after a backup
        sb.AppendLine(
            TerminalColors.Paint(
                !saved ? "Not saved" : installed is not null ? "Changed " + installed : "Saved " + (staged ?? ""),
                TerminalColors.Bold));
        var handled = new List<string> { "summary", "staged", "installed" };
        if (root["summary"] is JsonObject summary)
        {
            var parts = new List<string>();
            foreach (var key in new[]
            {
                "newErrors",
                "reopenNewErrors",
                "newWarnings",
                "problems",
                "needsApproval",
                "breaking"
            })
            {
                var value = summary[key]?.GetValue<int>();
                if (value is > 0) parts.Add($"{Words(key)} {value}");
            }
            if (parts.Count > 0) sb.AppendLine(string.Join(", ", parts));
        }
        RenderObject(sb, Without(root, handled.ToArray()), 0, section: true);
    }

    static void CheckView(StringBuilder sb, JsonObject root)
    {
        // By rule (the default) or flat: the view is the same, with each finding's title in its row.
        root = CheckShape.Flat(root);
        // `check --diff`: fixed and introduced findings per rule.
        if (root["summary"] is JsonObject diff && diff["fixed"] is not null && root["rules"] is JsonArray changed)
        {
            sb.AppendLine(
                TerminalColors.Paint(
                    $"Fixed {Text(diff, "fixed")}, introduced {Text(diff, "introduced")}, unchanged {Text(diff, "unchanged")}",
                    TerminalColors.Bold));
            if (changed.Count > 0) BuildTable(sb, changed.OfType<JsonObject>().ToArray(), DiffColumns, 0);
            RenderObject(sb, Without(root, "summary", "rules"), 0, section: true);
            return;
        }
        var handled = new List<string> { "summary" };
        if (root["summary"] is JsonObject summary)
        {
            var head = $"Findings {Text(summary, "findings")}";
            foreach (var sev in new[] { "high", "medium", "low" })
                if (summary[sev] is { } n && n.GetValue<int>() > 0) head += $", {sev} {n}";
            if (summary["new"] is { } nw) head += $"; {nw} new, {Text(summary, "existing")} existing";
            if (summary["ignored"] is { } ig && ig.GetValue<int>() > 0) head += $"; {ig} ignored";
            sb.AppendLine(TerminalColors.Paint(head, TerminalColors.Bold));
        }
        if (root["findings"] is JsonArray findings)
        {
            var rows = findings.OfType<JsonObject>().ToArray();
            if (rows.Length > 0)
            {
                Title(sb, "Findings", 0);
                BuildTable(sb, rows, FindingColumns, Indent);
            }
            handled.Add("findings");
            foreach (var key in new[] { "warnings", "skipped" })
                if (root[key] is JsonArray { Count: > 0 } arr) { RenderArray(sb, key, arr, 0); handled.Add(key); }
        }
        RenderObject(sb, Without(root, handled.ToArray()), 0, section: true);
    }

    static void ReviewView(StringBuilder sb, JsonObject root)
    {
        var handled = new List<string> { "summary" };
        if (root["summary"] is JsonObject summary)
        {
            var head = $"Review of {Words(Text(root, "module"))}";
            foreach (var key in new[]
            {
                "added",
                "removed",
                "recreated",
                "renamed",
                "changed",
                "risks",
                "info",
                "newFindings",
                "resolvedFindings"
            })
                if (summary[key] is { } v && v.GetValue<int>() > 0) head += $", {key} {v}";
            sb.AppendLine(TerminalColors.Paint(head, TerminalColors.Bold));
        }
        if (root["risks"] is JsonArray risks && risks.Count > 0)
        {
            Title(sb, "Risks", 0);
            BuildTable(sb, risks.OfType<JsonObject>().ToArray(), RiskColumns, Indent);
            handled.Add("risks");
        }
        if (root["changes"] is JsonArray changes && changes.Count > 0)
        {
            Title(sb, "Changes", 0);
            foreach (var change in changes.OfType<JsonObject>())
            {
                var what = Text(change, "change");
                var kind = Text(change, "kind");
                var name = Text(change, "name");
                Line(sb, Indent, $"{what} {kind} {name}", Width - Indent, Indent + 4);
                if (change["details"] is JsonArray details)
                    foreach (var d in details)
                        Line(sb, Indent * 2, Bullet + " " + Scalar(d), Width - Indent * 2, Indent * 2 + 2);
            }
            handled.Add("changes");
        }
        if (root["newFindings"] is JsonArray fresh && fresh.Count > 0)
        {
            Title(sb, "New findings", 0);
            BuildTable(sb, fresh.OfType<JsonObject>().ToArray(), NewFindingColumns, Indent);
            handled.Add("newFindings");
        }
        RenderObject(sb, Without(root, handled.ToArray()), 0, section: true);
    }

    static void DoctorView(StringBuilder sb, JsonObject root)
    {
        if (root["checks"] is JsonArray checks)
        {
            var rows = checks.OfType<JsonObject>().ToArray();
            var fails = rows.Count(r => Text(r, "status") == "fail");
            sb.AppendLine(TerminalColors.Paint($"{rows.Length} checks, {fails} failed", TerminalColors.Bold));
            BuildTable(sb, rows, CheckColumns, 0);
            RenderObject(sb, Without(root, "checks"), 0, section: true);
            return;
        }
        RenderObject(sb, root, 0, section: true);
    }

    static void MetaView(StringBuilder sb, JsonObject root)
    {
        if (root["same"]?.GetValue<bool>() == true)
        {
            sb.AppendLine(TerminalColors.Paint("Same module: no header field differs", TerminalColors.Bold));
            return;
        }
        if (root["differing"] is JsonArray differing && differing.Count > 0)
        {
            sb.AppendLine(TerminalColors.Paint($"{differing.Count} header field(s) differ", TerminalColors.Bold));
            BuildTable(sb, differing.OfType<JsonObject>().ToArray(), HeaderColumns, 0);
            return;
        }
        RenderObject(sb, root, 0, section: true);
    }

    static void ExprView(StringBuilder sb, JsonObject root)
    {
        if (root["ok"]?.GetValue<bool>() == true)
            sb.AppendLine(TerminalColors.Paint("OK: " + Text(root, "canonical"), TerminalColors.Green));
        else
            sb.AppendLine(TerminalColors.Paint("error: " + Text(root, "error"), TerminalColors.Red));
    }

    static void FindView(StringBuilder sb, JsonObject root)
    {
        var handled = new List<string>();
        if (root["matches"] is JsonArray matches)
        {
            Title(sb, "Matches for " + Text(root, "name"), 0);
            BuildTable(sb, matches.OfType<JsonObject>().ToArray(), MatchColumns, Indent);
            handled.Add("matches");
        }
        if (root["problems"] is JsonArray { Count: > 0 } problems)
        {
            RenderArray(sb, "Problems", problems, 0);
            handled.Add("problems");
        }
        RenderObject(sb, Without(root, handled.ToArray()), 0, section: true);
    }

    static void DocView(StringBuilder sb, JsonObject root)
    {
        var handled = new List<string>();
        if (root["hits"] is JsonArray hits)
        {
            Title(sb, "Hits for " + Text(root, "query"), 0);
            BuildTable(sb, hits.OfType<JsonObject>().ToArray(), HitColumns, Indent);
            handled.Add("hits");
        }
        RenderObject(sb, Without(root, handled.ToArray()), 0, section: true);
    }

    static void CensusView(StringBuilder sb, JsonObject root)
    {
        if (root["byType"] is JsonObject byType)
        {
            var rows =
                byType.Select(p => new JsonObject { ["type"] = p.Key, ["count"] = p.Value?.DeepClone() })
                    .OfType<JsonObject>().ToArray();
            sb.AppendLine(TerminalColors.Paint($"Total: {Text(root, "total")} objects", TerminalColors.Bold));
            BuildTable(sb, rows, CensusColumns, 0);
            return;
        }
        RenderObject(sb, root, 0, section: true);
    }

    static void VersionView(StringBuilder sb, JsonObject root)
    {
        var rows =
            root.Select(p => new JsonObject { ["key"] = p.Key, ["value"] = p.Value?.DeepClone() }).OfType<JsonObject>()
                .ToArray();
        BuildTable(sb, rows, VersionColumns, 0);
    }

    static void LibraryView(StringBuilder sb, JsonObject root)
    {
        var handled = new List<string>();
        if (root["sources"] is JsonArray sources)
        {
            Title(sb, "Library sources", 0);
            BuildTable(sb, sources.OfType<JsonObject>().ToArray(), SourceColumns, Indent);
            handled.Add("sources");
        }
        RenderObject(sb, Without(root, handled.ToArray()), 0, section: true);
    }

    static void SkillsView(StringBuilder sb, JsonObject root)
    {
        var handled = new List<string>();
        if (root["skills"] is JsonArray skills)
        {
            Title(sb, "Skills", 0);
            BuildTable(sb, skills.OfType<JsonObject>().ToArray(), SkillColumns, Indent);
            handled.Add("skills");
        }
        RenderObject(sb, Without(root, handled.ToArray()), 0, section: true);
    }

    // A table built from a fixed column list (tailored views), reusing the shared width logic. When a cell does not fit
    // its column in full (or holds a nested value) each row is a block of key: value lines instead: nothing is cut.
    static void BuildTable(StringBuilder sb, JsonObject[] rows, string[] columns, int indent)
    {
        var present = columns.Where(c => rows.Any(r => r[c] is not null && !IsEmpty(r[c]!))).ToArray();
        if (present.Length == 0) return;
        var shown = rows.Select(r =>
        {
            var copy = new JsonObject();
            foreach (var c in present) if (r[c] is { } v) copy[c] = v.DeepClone();
            return copy;
        }).ToArray();
        RenderRows(sb, shown, indent);
    }
}

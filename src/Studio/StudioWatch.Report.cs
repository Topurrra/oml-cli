using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace OmlCli.Studio;

static partial class StudioBridge
{
    // The report as Markdown, for people and for an agent that reads a file: every part of report.json, whole, as
    // lists.
    internal static string WatchMarkdown(JsonObject report)
    {
        var sb = new StringBuilder();
        var newModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AppendRunHeader(sb, report);
        AppendChanged(sb, report, newModules);
        AppendNewFindings(sb, report);
        AppendBrokenReferences(sb, report, newModules);
        AppendFeed(sb, report);
        AppendPull(sb, report);
        AppendWarningsAndFiles(sb, report);
        if (Text(report, "next") is { Length: > 0 } next) sb.AppendLine("## Next").AppendLine().AppendLine(next);
        return sb.ToString();
    }

    static void AppendRunHeader(StringBuilder sb, JsonObject report)
    {
        var run = Prop(report, "run");
        sb.AppendLine(CultureInfo.InvariantCulture, $"# Environment watch: {Text(run, "environment")}").AppendLine();
        sb.AppendLine(
            $"Run at {Text(run, "at")}"
                + (Text(run, "previousRun") is { Length: > 0 } p ? $", since the run at {p}." : ".")).AppendLine();
        var about = new List<string>();
        if (Text(run, "user") is { Length: > 0 } user) about.Add($"signed in as {user}");
        if (Text(run, "feedFrom") is { Length: > 0 } feedFrom) about.Add($"change feed from {feedFrom}");
        if (Text(run, "omlVersion") is { Length: > 0 } omlVersion) about.Add($"oml {omlVersion}");
        if (Text(run, "seconds") is { Length: > 0 } seconds) about.Add($"{seconds} s");
        if (about.Count > 0) sb.AppendLine("Run: " + string.Join(", ", about) + ".").AppendLine();
        if (Text(report, "baseline") is { Length: > 0 } baseline) sb.AppendLine(baseline).AppendLine();
        sb.AppendLine("## Summary").AppendLine();
        foreach (var (key, value) in (Prop(report, "summary") as JsonObject)
            ?? []) sb.AppendLine(CultureInfo.InvariantCulture, $"- {key}: {value}");
        sb.AppendLine();
    }

    static void AppendChanged(StringBuilder sb, JsonObject report, HashSet<string> newModules)
    {
        var noCopy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // pulled before, but the copy from then is missing
        if (Prop(report, "changed") is JsonArray { Count: > 0 } changed)
        {
            sb.AppendLine("## What changed").AppendLine()
                .AppendLine("| Module | Application | Version | Change | By | At | New findings | Used by |")
                .AppendLine("|---|---|---|---|---|---|---|---|");
            foreach (var c in changed.OfType<JsonObject>())
                sb.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"| {Cell(Text(c, "module"))} | {Cell(Text(c, "application"))} | {Text(c, "version")} | {Text(c, "change")} | {Cell(Text(c, "by"))} | {Cell(Text(c, "at"))} | {(Text(c, "notRead").Length > 0 ? "not read" : Text(c, "newFindings"))} | {Cell(string.Join(", ", ((Prop(c, "usedBy") as JsonArray) ?? []).Select(u => Text(u, "name") + (Text(u, "application") is { Length: > 0 } a ? $" ({a})" : ""))))} |");
            sb.AppendLine();
            foreach (var c in changed.OfType<JsonObject>())
            {
                if (Text(c, "change") == "new")
                    (Text(c, "copyBefore") == "missing" ? noCopy : newModules).Add(Text(c, "module"));
                sb.AppendLine(CultureInfo.InvariantCulture, $"### {Text(c, "module")}").AppendLine();
                if (Text(c, "review") is { Length: > 0 } review)
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- Review against the copy it replaced: {review}");
                if (Text(c, "check") is { Length: > 0 } check)
                    sb.AppendLine(
                        noCopy.Contains(Text(c, "module"))
                            ? $"- Check (pulled before, but the copy from then is missing, so nothing to compare with): {check}" : $"- Check (a new module): {check}");
                if (Prop(c, "summary") is { } s)
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- Summary: {s.ToJsonString()}");
                if (Text(c, "error") is { Length: > 0 } error)
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- Not analysed: {error}");
                if (Text(c, "notRead") is { Length: > 0 } unreadModule)
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- Not read: {unreadModule}");
                foreach (var w in ((Prop(c, "warnings") as JsonArray) ?? []))
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- Not covered: {Fields(w)}");
                foreach (var u in ((Prop(c, "unreadable") as JsonArray) ?? []))
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- Part not read (not compared): {Fields(u)}");
                if (Text(c, "referencesNotRead") is { Length: > 0 } notRead)
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- References not checked: {notRead}");
                foreach (var r in ((Prop(c, "risks") as JsonArray) ?? []).OfType<JsonObject>())
                {
                    var rule = Text(r, "rule") is { Length: > 0 } ruleId ? $"[{ruleId}] " : "";
                    var title = Text(r, "title") is { Length: > 0 } t ? t : Text(r, "element");
                    var detail = Text(r, "text") is { Length: > 0 } text ? text : Text(r, "detail");
                    sb.AppendLine(
                        CultureInfo.InvariantCulture,
                        $"- {(Text(r, "info") == "true" ? "To look at" : "Risk")}: {rule}{title}{(Text(r, "title").Length > 0 && Text(r, "element").Length > 0 ? " (" + Text(r, "element") + ")" : "")}: {detail}");
                }
                sb.AppendLine();
            }
        }
    }

    static void AppendNewFindings(StringBuilder sb, JsonObject report)
    {
        if (Prop(report, "newFindings") is JsonArray { Count: > 0 } findings)
        {
            sb.AppendLine("## New findings").AppendLine();
            foreach (var f in findings.OfType<JsonObject>())
                sb.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"- [{Text(f, "severity")}] {Text(f, "module")}{(Text(f, "application").Length > 0 ? " (" + Text(f, "application") + ")" : "")}, {Text(f, "rule")}: {Text(f, "title")}{(Text(f, "element").Length > 0 ? " (" + Text(f, "element") + ")" : "")}.{(Text(f, "detail").Length > 0 ? " " + Text(f, "detail") : "")}{(Text(f, "fix").Length > 0 ? " Fix: " + Text(f, "fix") : "")}");
            sb.AppendLine();
        }
    }

    static void AppendBrokenReferences(StringBuilder sb, JsonObject report, HashSet<string> newModules)
    {
        if (Prop(report, "brokenReferences") is JsonArray { Count: > 0 } broken)
        {
            sb.AppendLine("## Broken references").AppendLine();
            foreach (var b in broken.OfType<JsonObject>())
            {
                // A module whose copy from before is missing: its note says whether it had the reference is not known.
                var since = newModules.Contains(Text(b, "module")) ? " (the module itself is new since the last run)"
                    : Text(b, "new") == "true" ? " (new since the copy it replaced)"
                    : Text(b, "note") == BrokenNote ? " (the copy it replaced had it too)" : "";
                sb.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"- {Text(b, "module")}{(Text(b, "application").Length > 0 ? " (" + Text(b, "application") + ")" : "")} references {Text(b, "missingProducer")}{since}. {Text(b, "note")}");
            }
            sb.AppendLine();
        }
    }

    static void AppendFeed(StringBuilder sb, JsonObject report)
    {
        if (Prop(report, "feed") is JsonObject feed)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"## Change feed since {Text(feed, "since")}").AppendLine();
            if (Text(feed, "source") is { Length: > 0 } source)
                sb.AppendLine(CultureInfo.InvariantCulture, $"Source: {source}.").AppendLine();
            if (Prop(feed, "problems") is JsonArray { Count: > 0 } problems)
            {
                sb.AppendLine("What the server did not answer (so the feed may be partial):").AppendLine();
                foreach (var x in problems) sb.AppendLine(CultureInfo.InvariantCulture, $"- {Fields(x)}");
                sb.AppendLine();
            }
            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"{Text(feed, "total")} entries{(Text(feed, "returned") is { Length: > 0 } returned && returned != Text(feed, "total") ? $", {returned} listed" : "")}.{(Text(feed, "note") is { Length: > 0 } note ? " " + note : "")}{(Text(feed, "applicationNote") is { Length: > 0 } placed ? " " + placed : "")}{(Text(feed, "applicationsNote") is { Length: > 0 } narrowed ? " " + narrowed : "")}").AppendLine();
            foreach (var x in ((Prop(feed, "changes") as JsonArray) ?? []).OfType<JsonObject>())
                sb.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"- {Text(x, "at")} {Text(x, "module")} v{Text(x, "version")} ({(Text(x, "application") is { Length: > 0 } feedApp ? feedApp : "application not known")}) by {Text(x, "by")}{(Text(x, "byName").Length > 0 ? " (" + Text(x, "byName") + ")" : "")}{(Text(x, "comment").Length > 0 ? ": " + Text(x, "comment") : "")}");
            sb.AppendLine();
            if (Prop(feed, "operations") is JsonArray { Count: > 0 } operations)
            {
                sb.AppendLine("Developer operations Service Studio reports since then:").AppendLine();
                foreach (var x in operations) sb.AppendLine(CultureInfo.InvariantCulture, $"- {Fields(x)}");
                sb.AppendLine();
            }
        }
    }

    static void AppendPull(StringBuilder sb, JsonObject report)
    {
        if (Prop(report, "pull") is JsonObject pull)
        {
            sb.AppendLine("## Download").AppendLine();
            foreach (var (key, value) in pull)
            {
                if (value is JsonArray list)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- {key}:");
                    foreach (var x in list) sb.AppendLine(CultureInfo.InvariantCulture, $"  - {Fields(x)}");
                }
                else sb.AppendLine(CultureInfo.InvariantCulture, $"- {key}: {Fields(value)}");
            }
            sb.AppendLine();
        }
    }

    static void AppendWarningsAndFiles(StringBuilder sb, JsonObject report)
    {
        if (Prop(report, "warnings") is JsonArray { Count: > 0 } warnings)
        {
            sb.AppendLine("## Warnings").AppendLine();
            foreach (var w in warnings) sb.AppendLine(CultureInfo.InvariantCulture, $"- {w}");
            sb.AppendLine();
        }
        if (Prop(report, "files") is JsonObject files)
        {
            sb.AppendLine("## Files").AppendLine();
            foreach (var (key, value) in files) sb.AppendLine(
                CultureInfo.InvariantCulture, $"- {key}: {Fields(value)}");
            sb.AppendLine();
        }
    }

    const string BrokenNote = "The environment has no module of this name.";

    // One row of a report list as text, every field of it: an object as "key: value; ...", a value as it is.
    static string Fields(JsonNode? node) => node switch
    {
        JsonObject o => string.Join(
            "; ",
            o.Select(
                p =>
                    $"{p.Key}: {(p.Value is JsonValue v && v.TryGetValue<string>(out var s) ? s : p.Value?.ToJsonString() ?? "null")}")),
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        null => "null",
        _ => node!.ToJsonString(),
    };

    static string Cell(string text) => text.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Cli;
using OmlCli.Evolve;
using OmlCli.Shared;
using OmlCli.Shared.Checks;

namespace OmlCli.Afk;

static partial class AfkEvidence
{
    static JsonObject SessionFacts(List<UsageLog.Row> rows)
    {
        var work = rows.Where(r => !r.Cmd.StartsWith("afk", StringComparison.Ordinal)).ToList();
        return new JsonObject
        {
            ["commands"] = work.Count,
            ["byCommand"] =
                new JsonArray(work.GroupBy(r => r.Cmd).OrderByDescending(g => g.Count())
                    .ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g =>
                    (JsonNode?)new JsonObject
                    {
                        ["command"] = g.Key,
                        ["count"] = g.Count(),
                        ["failed"] = g.Count(r => r.Exit != 0)
                    }).ToArray()),
            ["modules"] =
                new JsonArray(work.Select(r => r.Module).Where(m => !string.IsNullOrEmpty(m))
                    .Select(m => Path.GetFileName(m!)).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase).Select(m => (JsonNode?)m).ToArray()),
            ["failures"] =
                new JsonArray(work.Where(r => r.Exit != 0).GroupBy(r => (r.Cmd, Error: r.Error ?? ""))
                    .OrderByDescending(g => g.Count())
                .Select(g =>
                    (JsonNode?)new JsonObject
                    {
                        ["command"] = g.Key.Cmd,
                        ["error"] = g.Key.Error,
                        ["count"] = g.Count()
                    }).ToArray()),
            ["gated"] = new JsonArray(work.Where(Gated)
                .Select(r =>
                    (JsonNode?)new JsonObject
                    {
                        ["ts"] = r.Ts.ToString("o", CultureInfo.InvariantCulture),
                        ["command"] = r.Cmd
                    }).ToArray()),
        };
    }

    const int ScanLimit = 50_000;
    static readonly HashSet<string> SkipFolders =
        new(StringComparer.OrdinalIgnoreCase) { ".git", ".afk", ".oml", "node_modules", "bin", "obj", ".codemode-work",
            ".vs", "staged" };

    static List<string> ModuleFiles(string root, ParsedOptions o)
    {
        var given = o.All("--module");
        if (given.Count > 0)
            return given.Select(g =>
            {
                var full = AfkCommand.Abs(root, g);
                if (!full.EndsWith(".oml", StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                    throw new CommandException($"--module {g}: an existing .oml module is needed.");
                if (AfkCommand.Inside(Path.Combine(root, ".afk"), full))
                    throw new CommandException(
                        $"--module {g} is a staged copy inside .afk. Ideas start from the source module.");
                return full;
            }).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var found = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            try
            {
                found.AddRange(Directory.GetFiles(dir, "*.oml")
                    .Where(f => !f.EndsWith(".staged.oml", StringComparison.OrdinalIgnoreCase)));
                foreach (var sub in Directory.GetDirectories(dir)) if (!SkipFolders.Contains(Path.GetFileName(sub)))
                    stack.Push(sub);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                /* an unreadable folder has no modules to list */
            }
        }
        return found.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    static (JsonArray Touched, int Scanned, bool Stopped) Touched(string root, DateTime sinceUtc)
    {
        var list = new List<JsonObject>();
        var stack = new Stack<string>();
        stack.Push(root);
        var scanned = 0;
        while (stack.Count > 0 && scanned < ScanLimit)
        {
            var dir = stack.Pop();
            try
            {
                foreach (var file in Directory.GetFiles(dir))
                {
                    if (++scanned > ScanLimit) break;
                    var time = File.GetLastWriteTimeUtc(file);
                    if (time < sinceUtc) continue;
                    var ext = Path.GetExtension(file).ToLowerInvariant();
                    var rel = AfkCommand.Rel(root, file);
                    var kind = ext == ".oml"
                        ? (file.EndsWith(".staged.oml", StringComparison.OrdinalIgnoreCase) ? "staged" : "module")
                        : ext == ".json" && rel.Contains("spec", StringComparison.OrdinalIgnoreCase) ? "spec"
                            : ext == ".md" ? "notes" : "other";
                    list.Add(new JsonObject
                    {
                        ["path"] = rel,
                        ["kind"] = kind,
                        ["modified"] = time.ToString("o", CultureInfo.InvariantCulture)
                    });
                }
                foreach (var sub in Directory.GetDirectories(dir)) if (!SkipFolders.Contains(Path.GetFileName(sub)))
                    stack.Push(sub);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                /* an unreadable folder is left out of the tally */
            }
        }
        return (new JsonArray(list.OrderBy(t => S(t["path"]), StringComparer.OrdinalIgnoreCase).ToArray<JsonNode?>()),
            scanned, scanned >= ScanLimit);
    }

    static string ScreenOf(JsonObject page)
    {
        if (S(page["screen"]) is { Length: > 0 } s) return s;
        var url = S(page["url"]);
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return Uri.UnescapeDataString(uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? url);
        return url.Length > 0 ? url : "screen";
    }

    static List<Item> BrowserItems(string root, string file, ConcurrentBag<JsonObject> notices)
    {
        var list = new List<Item>();
        JsonNode? node;
        try { node = JsonNode.Parse(File.ReadAllText(file)); }
        catch (Exception e) when (e is System.Text.Json.JsonException or IOException) { return list; }
        var rel = AfkCommand.Rel(root, file);
        // A saved `oml browser page` or `try` result, or each element of an array of them.
        var pages = node is JsonArray arr ? arr.OfType<JsonObject>().ToList() : node is JsonObject one ? [one] : [];
        foreach (var page in pages)
        {
            var screen = ScreenOf(page);
            void Add(string group, string kind, Severity severity, string title, string detail, double weight) =>
                list.Add(new Item("browser", "", "screen:" + screen, screen + "|" + group, kind, severity, title,
                    detail, null, weight, rel, null));
            foreach (var e in page["errors"] as JsonArray ?? [])
                Add("errors", "error", "high", $"A JavaScript error on {screen}", S(e), 32);
            foreach (var e in page["console"] as JsonArray ?? [])
                Add("console", "error", "low", $"A console message on {screen}", S(e), 10);
            foreach (var e in page["slowCalls"] as JsonArray ?? [])
            {
                var ms = Regex.Match(S(e), @"took (\d+) ms") is { Success: true } m
                    ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
                Add("slowCalls", "perf", "medium", $"A slow server call on {screen}", S(e), 26
                    + Math.Min(ms / 1000.0, 4));
            }
            foreach (var e in page["a11y"] as JsonArray ?? [])
                Add("a11y", "a11y", "medium", $"An accessibility problem on {screen}", S(e), 22);
            foreach (var e in page["layout"] as JsonArray ?? [])
            {
                var text = S(e);
                Add("layout", "layout", text.StartsWith("overflow", StringComparison.Ordinal) ? "medium" : "low",
                    $"A layout problem on {screen}", text, text.StartsWith("overflow", StringComparison.Ordinal) ? 22
                    : 14);
            }
            foreach (var c in (page["calls"] as JsonArray ?? []).OfType<JsonObject>()
                .Where(c => c["exception"] is not null && S(c["exception"]).Length > 0))
                Add("exceptions", "error", "high", $"A server exception on {screen}",
                    $"{S(c["name"])}: {S(c["exception"])}", 31);
            // A sweep: rows per width, each with layout findings.
            foreach (var row in (page["rows"] as JsonArray ?? []).OfType<JsonObject>()
                .Where(r => r["width"] is not null))
                foreach (var e in row["layout"] as JsonArray ?? [])
                    Add("sweep", "layout", "medium", $"A layout problem on {screen} at {S(row["width"])} px", S(e), 18);
            if (page["rows"] is not null && page["widgetsByWidth"] is not null)
                notices.Add(
                    new JsonObject
                    {
                        ["module"] = "",
                        ["kind"] = "sweep",
                        ["text"] = $"{rel}: widgets shown or hidden per width are in the sweep file."
                    });
        }
        return list;
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Cli;
using OmlCli.Shared.Checks;
using OmlCli.Shared.Terminal;

namespace OmlCli.Map;

// `oml map impact` for people: the plain impact report. One element keeps the agents' JSON (Impact in MapCommand.cs);
// several elements, a change (--change: what `oml review` or `oml check --diff` printed, or a list of names), versions
// (--versions) or --html give the report: what changed, what could break (rings: direct, one step away, further), who
// and which applications are affected, what to test, who published what. --html writes it as one offline HTML file
// (Map/impact-template.html, the dashboard's look) that people without oml can open. Every list is whole.
static partial class MapCommand
{
    // One changed element: the module when known, the name the map calls it by, a path whose flows are part of it (a
    // screen), the text shown, how it changed (changed, added, removed, renamed, named) and what the source said about
    // it.
    sealed record Changed(string? Module, string Name, string? PartsOf, string Text, string Change, string? Kind,
        List<string> Details);

    const string ImpactUsage =
        "Usage: oml map impact <element>... | --change <review.json|diff.json|names.txt> [--versions <file.json>]... [--html <file.html> [--force]] [--project <name>]";

    sealed record ImpactArgs(List<string> Words, string? Project, string? Change, string? Html, List<string> Versions,
        bool Force);

    static ImpactArgs ParseImpactArgs(string[] args)
    {
        var words = new List<string>();
        string? project = null, change = null, html = null;
        var versions = new List<string>();
        var force = false;
        for (var i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i]
                : throw new CommandException($"{args[i]} needs a value.", 2, ImpactUsage);
            switch (args[i])
            {
                case "--project": project = Value().ToLowerInvariant(); break;
                case "--change":
                    change = change is null ? Value()
                    : throw new CommandException("Give --change once.", 2, ImpactUsage); break;
                case "--versions": versions.Add(Value()); break;
                case "--html":
                    html = html is null ? Value()
                    : throw new CommandException("Give --html once.", 2, ImpactUsage); break;
                case "--force": force = true; break;
                case "--module":
                    throw new CommandException("--module is for oml map brief only.", 2,
                        "Run 'oml map brief --module <Name>'.");
                default:
                    if (args[i].StartsWith("--", StringComparison.Ordinal))
                        throw new CommandException(CliUsage.UnknownOption("map impact", args[i]), 2,
                            "Run 'oml map --help'.");
                    words.Add(args[i]);
                    break;
            }
        }
        if (words.Count == 0 && change is null) throw new CommandException(ImpactUsage, 2);
        if (force && html is null)
            throw new CommandException("--force is for --html: it lets the report replace an existing file.", 2,
                ImpactUsage);
        return new ImpactArgs(words, project, change, html, versions, force);
    }

    static int ImpactCommand(string[] args)
    {
        var (words, project, change, html, versions, force) = ParseImpactArgs(args);
        // One element and nothing else: the agents' answer, as before.
        if (words.Count == 1 && change is null && versions.Count == 0 && html is null)
            return Impact(Load(project), words[0]);

        // Read every input file before the map: a wrong path is the person's first problem to fix.
        var changed = words.Select(w => { var (m, n) = Split(w); return Named(m, n, w, "named", null, []); }).ToList();
        string? source = null;
        if (change is not null)
        {
            var (fromFile, kind) = ReadChange(change);
            changed.AddRange(fromFile);
            source = ImpactText.T("source." + kind, Path.GetFileName(change));
        }
        var versionDocs = versions.Select(ReadVersions).ToList();
        if (changed.Count == 0)
            throw new CommandException($"{change} names no element: nothing to report.", 1,
                "A review JSON lists changes; a check --diff JSON lists findings; a names file has one Module.Element per line.");
        var target = html is null ? null : CheckImpactTarget(html, force);

        var map = Load(project);
        var report = Freshness(map);
        AddStaleNote(map, report);
        foreach (var (k, v) in BuildReport(map, changed, versionDocs, source
            ?? ImpactText.N("source.named", changed.Count), source is not null)) report[k] = v?.DeepClone();
        if (target is null)
        {
            report["next"] =
                new JsonArray(ReportNext(map, changed, versions, project).Select(n => (JsonNode)JsonValue.Create(n)!)
                    .ToArray());
            TerminalOutput.PrintNode(report);
            return 0;
        }
        return WriteImpactPage(map, report, target, changed, versions, project);
    }

    static string CheckImpactTarget(string html, bool force)
    {
        var target = Path.GetFullPath(html);
        if (!target.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
            && !target.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
            throw new CommandException($"--html takes an .html file: {target}", 2, ImpactUsage);
        if (File.Exists(target) && !force)
            throw new CommandException($"{target} exists. Choose a new file, or add --force to replace it.", 2);
        if (Path.GetDirectoryName(target) is { } dir && !Directory.Exists(dir))
            throw new CommandException($"Folder not found: {dir}", 2);
        return target;
    }

    // A map older than its inputs, said plainly for people: when it was built and how long ago, how many files changed
    // or are gone, how to rebuild.
    static void AddStaleNote(Map map, JsonObject report)
    {
        // A file read by an older oml (map schema) counts as changed: the rebuild reads it again.
        var changedFiles = map.Stale.Union(map.Old, StringComparer.OrdinalIgnoreCase).Count();
        if (changedFiles + map.Missing.Count == 0) return;
        var parts = new List<string>();
        if (changedFiles > 0) parts.Add(ImpactText.N("stale.changed", changedFiles));
        if (map.Missing.Count > 0) parts.Add(ImpactText.N("stale.gone", map.Missing.Count));
        var builtAt = S(map.Info["builtAt"]);
        var age = DateTimeOffset.TryParse(builtAt, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var built)
            ? (DateTime.Now.Date - built.ToLocalTime().Date).Days : -1;
        var ageText = age < 0 ? ImpactText.T("unknown") : age == 0 ? ImpactText.T("age.today")
            : ImpactText.N("age.days", age);
        report["stale"] = ImpactText.T("stale", ImpactText.Date(builtAt), ageText, ImpactText.List(parts), map.Project);
    }

    static int WriteImpactPage(Map map, JsonObject report, string target, List<Changed> changed, List<string> versions,
        string? project)
    {
        try { File.WriteAllText(target, RenderImpactPage(report)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new CommandException($"Could not write {target}: {e.Message}", 1);
        }
        var counts = report["counts"]!;
        TerminalOutput.PrintNode(new JsonObject
        {
            ["written"] = target,
            ["title"] = report["title"]?.DeepClone(),
            ["reach"] = report["reach"]?["level"]?.DeepClone(),
            ["changed"] = counts["changed"]?.DeepClone(),
            ["flows"] = counts["flows"]?.DeepClone(),
            ["applications"] = counts["applications"]?.DeepClone(),
            ["modules"] = counts["modules"]?.DeepClone(),
            ["tests"] = counts["tests"]?.DeepClone(),
            ["stale"] = report["stale"]?.DeepClone(),
            ["next"] = new JsonArray(
                new[] { $"Open {Here(target)} in a browser, or send the file: it needs nothing else" }
                .Concat(ReportNext(map, changed, versions, project).Where(n => !n.Contains("--html")))
                    .Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()),
        });
        return 0;
    }

    static Changed Named(string? module, string name, string text, string change, string? kind, List<string> details)
    {
        // A path (MainFlow/Orders): the flows inside it are part of it; calls name its last part.
        if (name.Contains('/')) return new(module, Leaf(name), name, text, change, kind, details);
        return new(module, name, null, text, change, kind, details);
    }

    // --change: the JSON `oml review` prints (module and changes), the JSON `oml check --diff` prints (rules with fixed
    // and introduced findings), a JSON array of names, or a text file with one Module.Element per line (# starts a
    // comment).
    static (List<Changed> changed, string kind) ReadChange(string file)
    {
        var path = Path.GetFullPath(file);
        if (!File.Exists(path)) throw new CommandException($"File not found: {path}", 2, ImpactUsage);
        var text = File.ReadAllText(path);
        JsonNode? doc = null;
        if (text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith('['))
            try { doc = JsonNode.Parse(text); }
            catch (JsonException e) { throw new CommandException($"{path} is not valid JSON: {e.Message}", 2); }
        var list = new List<Changed>();
        switch (doc)
        {
            case JsonObject review when review["changes"] is JsonArray changes:
            {
                var module = S(review["module"]) is { Length: > 0 } m ? m : null;
                foreach (var c in changes.OfType<JsonObject>())
                {
                    var label = S(c["name"]);
                    if (label.Length == 0) continue;
                    // An attribute or a member (Customer.Email): the element the map knows is the part before the dot.
                    var name = label.Contains('.') && !label.Contains('/') ? label[..label.IndexOf('.')] : label;
                    list.Add(Named(module, name, module is null ? label : $"{module}.{label}",
                        S(c["change"]) is { Length: > 0 } how ? how : "changed",
                        S(c["kind"]) is { Length: > 0 } k ? k : null, Strings(c["details"]).ToList()));
                }
                return (list, "review");
            }
            case JsonObject diff when diff["rules"] is JsonArray:
            {
                // By rule (the default) or flat (--flat): the flat copy gives every finding its title.
                var rules = (JsonArray)CheckShape.Flat(diff)["rules"]!;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var rule in rules.OfType<JsonObject>())
                    foreach (var (key, how) in new[] { ("introducedFindings", "finding introduced"),
                        ("fixedFindings", "finding fixed") })
                        foreach (var f in Each(rule[key]))
                        {
                            var (module, element) = (S(f["module"]), S(f["element"]));
                            if (element.Length == 0) continue;
                            var name = element.Contains('/') ? element : element.Contains('.')
                                ? element[..element.IndexOf('.')] : element;
                            var label = module.Length > 0 ? $"{module}.{element}" : element;
                            var detail = S(f["title"]) is { Length: > 0 } title
                                ? ImpactText.T("change.detail", ChangeText(how), title) : ChangeText(how);
                            if (!seen.Add(label + "\n" + detail)) continue;
                            list.Add(Named(module.Length > 0 ? module : null, name, label, how, null, [detail]));
                        }
                return (list, "diff");
            }
            case JsonArray names:
                foreach (var n in names.Select(S).Where(n => n.Length > 0))
                {
                    var (m, e) = Split(n);
                    list.Add(Named(m, e, n, "named", null, []));
                }
                return (list, "list");
            case null:
                foreach (var line in text.Split('\n').Select(l => l.Trim())
                    .Where(l => l.Length > 0 && !l.StartsWith('#')))
                { var (m, e) = Split(line); list.Add(Named(m, e, line, "named", null, [])); }
                return (list, "list");
            default:
                throw new CommandException($"{path} is not a change oml reads.", 2,
                    "Give the JSON of oml review (it has changes), of oml check --diff (it has rules), a JSON array of names, or a text file with one Module.Element per line.");
        }
    }

    // --versions: what `oml studio versions <Module>` printed, saved to a file (one
    // object, or an array of them).
    static List<JsonObject> ReadVersions(string file)
    {
        var path = Path.GetFullPath(file);
        if (!File.Exists(path)) throw new CommandException($"File not found: {path}", 2, ImpactUsage);
        JsonNode? doc;
        try { doc = JsonNode.Parse(File.ReadAllText(path)); }
        catch (JsonException e) { throw new CommandException($"{path} is not valid JSON: {e.Message}", 2); }
        var docs = doc switch
        {
            JsonObject o => new List<JsonObject> { o },
            JsonArray a => a.OfType<JsonObject>().ToList(),
            _ => new List<JsonObject>()
        };
        if (docs.Count == 0 || docs.Any(d => d["versions"] is not JsonArray || S(d["module"]).Length == 0))
            throw new CommandException($"{path} is not a versions list.", 2,
                "Save what oml studio versions <Module> prints: oml studio versions OrdersCore > orders-versions.json");
        return docs;
    }

    static IEnumerable<string> ReportNext(Map map, List<Changed> changed, List<string> versions, string? project)
    {
        var p = project is null ? "" : " --project " + project;
        var names = string.Join(" ", changed.Where(c => c.Change == "named").Select(c => Quote(c.Text)));
        if (names.Length > 0) yield return $"oml map impact {names} --html impact.html{p}";
        if (changed.FirstOrDefault() is { } first)
            yield return $"oml map uses {Quote(first.Module is null ? first.Name : first.Module + "." + first.Name)}{p}";
        if (versions.Count == 0)
            foreach (var m in changed.Select(c => c.Module
                ?? Definitions(map, null, c.Name).Select(d => S(d["module"])).FirstOrDefault()).OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(1))
                yield return $"oml studio versions {Quote(m)} > {m}-versions.json  (then add --versions {m}-versions.json for who published what)";
    }

    sealed class Hit
    {
        public required FlowRef Flow;
        public int Depth;
        public string Why = "";
        public SortedSet<string> From = new(StringComparer.OrdinalIgnoreCase);
    }

    static string Ring(int depth) => depth <= 1 ? "direct" : depth == 2 ? "near" : "further";

    // ServerAction -> server action; RestServiceMethod -> REST service method.
    static string Plain(string kind)
    {
        if (kind.Length == 0) return "flow";
        var words = System.Text.RegularExpressions.Regex.Replace(kind, "(?<=[a-z])(?=[A-Z])", " ").Split(' ');
        return string.Join(" ", words.Select(w => w is "Rest" or "REST" ? "REST" : w.ToLowerInvariant()));
    }

    // The kind as people read it: in plain words (server action).
    static string KindText(string kind) => kind;

    // How an element changed, in words: changed, added, a new finding. A word the table lacks stays as the source wrote
    // it.
    static string ChangeText(string change) => change switch
    {
        "finding introduced" => ImpactText.T("change.findingIntroduced"),
        "finding fixed" => ImpactText.T("change.findingFixed"),
        "changed" or "added" or "removed" or "renamed" => ImpactText.T("change." + change),
        _ => change,
    };

    static JsonArray Arr(IEnumerable<JsonNode> items) => new(items.ToArray());

    static JsonObject BuildReport(Map map, List<Changed> changed, List<List<JsonObject>> versionDocs, string source,
        bool fromFile) => new ImpactBuilder(map, changed, versionDocs, source, fromFile).Build();

    // Why a flow is affected, in words: it calls the changed element (or a flow that does), writes or reads it, or is
    // part of it.
    static string Why(FlowRef flow, string via, Changed c)
    {
        if (via.StartsWith("uses entity ", StringComparison.Ordinal))
        {
            var ops = Each(flow.Flow["calls"])
                .Where(x => S(x["type"]) == "entity" && Is(S(x["entity"]), c.Name) && S(x["op"]) != "get")
                .Select(x => S(x["op"])).Distinct().ToList();
            return ops.Count > 0
                ? ImpactText.T("why.writes", c.Name,
                    string.Join(", ", ops.Select(o => ImpactText.Has("op." + o) ? ImpactText.T("op." + o) : o)))
                : ImpactText.T("why.reads", c.Name);
        }
        if (via.StartsWith("part of ", StringComparison.Ordinal))
            return ImpactText.T("why.partOf", via["part of ".Length..]);
        return ImpactText.T("why.calls", via.Contains('/') ? Leaf(via) : via);
    }

    // The offline page: the template with the language, the title, the page's texts and the report as JSON in script
    // blocks, each escaped so no text can end its block. The places are filled in template order, so a value never
    // becomes a place to fill.
    static string RenderImpactPage(JsonObject report)
    {
        // Text stays readable in the file (no \uXXXX for letters); <, > and & are escaped by hand below.
        static string Safe(JsonNode node) => node.ToJsonString(JsonOutput.Relaxed).Replace("&", "\\u0026")
            .Replace("<", "\\u003c").Replace(">", "\\u003e")
            .Replace("\u2028", "\\u2028").Replace("\u2029", "\\u2029");
        using var stream = typeof(MapCommand).Assembly.GetManifestResourceStream("OmlCli.impact.template.html")
            ?? throw new InvalidOperationException("The impact page template is missing from oml.");
        using var reader = new StreamReader(stream);
        var template = reader.ReadToEnd();
        var page = new System.Text.StringBuilder();
        var at = 0;
        foreach (var (place, value) in new[]
        {
            ("__IMPACT_LANG__", "en"), ("__IMPACT_TITLE__", System.Net.WebUtility.HtmlEncode(S(report["title"]))),
            ("/*__IMPACT_TEXT__*/", Safe(ImpactText.All())), ("/*__IMPACT_JSON__*/", Safe(report)),
        })
        {
            var i = template.IndexOf(place, at, StringComparison.Ordinal);
            if (i < 0) throw new InvalidOperationException($"The impact page template has no {place}.");
            page.Append(template, at, i - at).Append(value);
            at = i + place.Length;
        }
        return page.Append(template, at, template.Length - at).ToString();
    }
}

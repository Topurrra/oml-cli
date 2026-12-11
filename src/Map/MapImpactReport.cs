using System.Text.Json;
using System.Text.Json.Nodes;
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
        bool fromFile)
    {
        string T(string key, params object?[] args) => ImpactText.T(key, args);
        string N(string key, int n, params object?[] rest) => ImpactText.N(key, n, rest);
        string List(IEnumerable<string> items) => ImpactText.List(items);

        var appOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in map.Facts) appOf[S(f["name"])] = S(f["application"]);
        foreach (var m in map.Modules) appOf.TryAdd(S(m["name"]), S(m["application"]));
        string App(string module) => appOf.TryGetValue(module, out var a) && a.Length > 0 ? a : "(no application)";
        var processNames =
            map.Facts.SelectMany(f => Each(f["processes"]).Select(p => S(f["name"]) + "/" + S(p["name"])))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var hits = new Dictionary<string, Hit>(StringComparer.OrdinalIgnoreCase);
        var changedRows = new List<JsonNode>();
        var launched = new List<JsonObject>();
        var timers = new List<JsonObject>();
        var references = new SortedDictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
        // module -> what of the change it references
        var notFound = new List<string>();
        var changedModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in changed)
        {
            var defs = Definitions(map, c.Module, c.Name);
            var module = c.Module ?? (defs.Count > 0 ? S(defs[0]["module"]) : null);
            var trace = TraceImpact(map, c.Module, c.Name, c.Text, c.PartsOf);
            var kind = c.Kind is { } given ? KindText(given)
                : defs.Count > 0 ? KindText(Plain(S(defs[0]["kind"])))
                : c.PartsOf is not null && trace.Affected.Count > 0 ? T("kind.part") : null;
            if (module is not null) changedModules.Add(module);
            var refs = map.Edges.Where(e => Each(e["elements"]).Any(x => Is(S(x["name"]), c.Name))
                && (c.Module is null || Is(S(e["to"]), c.Module)))
                .Select(e => S(e["from"])).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var r in refs)
            {
                if (!references.TryGetValue(r, out var what))
                    references[r] = what = new(StringComparer.OrdinalIgnoreCase);
                what.Add(c.Text);
            }
            var found = defs.Count > 0 || trace.Affected.Count > 0 || trace.Launched.Count > 0 || refs.Count > 0;
            if (!found && c.Change != "added") notFound.Add(c.Text);
            var row = new JsonObject
            {
                ["element"] = c.Text,
                ["kind"] = kind,
                ["module"] = module,
                ["application"] = module is null ? null : App(module),
                ["change"] = c.Change,
                ["changeText"] = c.Change == "named" ? null : ChangeText(c.Change),
                ["flows"] = trace.Affected.Count,
                ["inMap"] = found,
            };
            if (c.Details.Count > 0) row["details"] = Arr(c.Details.Select(d => (JsonNode)JsonValue.Create(d)!));
            changedRows.Add(row);
            foreach (var (id, (flow, depth, via)) in trace.Affected)
            {
                if (!hits.TryGetValue(id, out var hit)) hits[id] = hit = new Hit { Flow = flow, Depth = int.MaxValue };
                if (depth < hit.Depth) { hit.Depth = depth; hit.Why = Why(flow, via, c); }
                hit.From.Add(c.Text);
            }
            foreach (var l in trace.Launched)
                if (!launched.Any(x => Is(S(x["process"]), S(l["process"])) && Is(S(x["module"]), S(l["module"]))))
                    launched.Add(
                        new JsonObject
                        {
                            ["process"] = S(l["process"]),
                            ["module"] = S(l["module"]),
                            ["application"] = App(S(l["module"])),
                            ["entity"] = c.Name,
                            ["on"] = S(l["on"])
                        });
            foreach (var t in trace.Starters)
                if (!timers.Any(x => Is(S(x["timer"]), S(t["timer"])) && Is(S(x["module"]), S(t["module"]))))
                    timers.Add(new JsonObject
                    {
                        ["timer"] = S(t["timer"]),
                        ["module"] = S(t["module"]),
                        ["application"] = App(S(t["module"])),
                        ["runs"] = S(t["runs"])
                    });
        }

        var ordered = hits.Values.OrderBy(h => h.Depth)
            .ThenBy(h => App(h.Flow.Module), StringComparer.OrdinalIgnoreCase)
            .ThenBy(h => h.Flow.Id, StringComparer.OrdinalIgnoreCase).ToList();
        JsonNode Item(Hit h)
        {
            var o = new JsonObject
            {
                ["flow"] = h.Flow.Id,
                ["name"] = Leaf(h.Flow.Path),
                ["module"] = h.Flow.Module,
                ["application"] = App(h.Flow.Module),
                ["kind"] = KindText(Plain(S(h.Flow.Flow["kind"]))),
                ["why"] = h.Why,
                ["steps"] = h.Depth,
            };
            if (h.Flow.Flow["public"]?.GetValue<bool>() == true) o["public"] = true;
            if (changed.Count > 1) o["from"] = Arr(h.From.Select(f => (JsonNode)JsonValue.Create(f)!));
            return o;
        }
        var rings = new JsonObject
        {
            ["direct"] = Arr(ordered.Where(h => h.Depth <= 1).Select(Item)),
            ["near"] = Arr(ordered.Where(h => h.Depth == 2).Select(Item)),
            ["further"] = Arr(ordered.Where(h => h.Depth >= 3).Select(Item)),
        };

        // Applications: where the change is and where the flows that run it are, the closest ring first.
        var appNames = ordered.Select(h => App(h.Flow.Module)).Concat(changedModules.Select(App))
            .Concat(references.Keys.Select(App))
            .Concat(launched.Select(l => S(l["application"]))).Concat(timers.Select(t => S(t["application"])))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var changedApps = changedModules.Select(App).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var applications = appNames.Select(a =>
        {
            var mine = ordered.Where(h => Is(App(h.Flow.Module), a)).ToList();
            var modules = mine.Select(h => h.Flow.Module).Concat(changedModules.Where(m => Is(App(m), a)))
                .Concat(references.Keys.Where(m => Is(App(m), a)))
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
            var o = new JsonObject
            {
                ["application"] = a,
                ["changedHere"] = changedApps.Contains(a),
                ["closest"] = mine.Count == 0 ? null : Ring(mine.Min(h => h.Depth)),
                ["flows"] = mine.Count,
                ["direct"] = mine.Count(h => h.Depth <= 1),
                ["modules"] = Arr(modules.Select(m => (JsonNode)JsonValue.Create(m)!)),
            };
            return (closest: mine.Count == 0 ? int.MaxValue : mine.Min(h => h.Depth),
                changedHere: changedApps.Contains(a), node: o);
        }).OrderByDescending(x => x.changedHere).ThenBy(x => x.closest).ThenBy(x => S(x.node["application"]),
            StringComparer.OrdinalIgnoreCase).Select(x => (JsonNode)x.node).ToList();
        var allModules = ordered.Select(h => h.Flow.Module).Concat(changedModules).Concat(references.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();

        // What to test: the ways in to the affected code a person can use, the closest first.
        // Each test has an id (kind:module/name), so a tick is kept by line.
        var tests = new List<JsonObject>();
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // flows that have a line of their own
        void Test(string id, string what, string why, string kind, string ring, string module)
        {
            if (tests.Any(t => S(t["what"]) == what)) return;
            tests.Add(new JsonObject
            {
                ["id"] = id,
                ["what"] = what,
                ["why"] = why,
                ["kind"] = kind,
                ["ring"] = ring,
                ["module"] = module,
                ["application"] = App(module)
            });
        }
        var exposed =
            map.Facts.SelectMany(f => Each(f["restExposed"])
                .SelectMany(a => Each(a["methods"]).Select(m => (module: S(f["name"]), api: S(a["name"]), method: m))))
                .ToList();
        foreach (var h in ordered)
        {
            var parts = h.Flow.Path.Split('/');
            var ring = Ring(h.Depth);
            var rest = exposed.FirstOrDefault(x => Is(x.module, h.Flow.Module)
                && Is(x.api + "/" + S(x.method["name"]), h.Flow.Path));
            if (rest.api is not null)
                Test("api:" + h.Flow.Id,
                    T("test.api", $"{rest.api}.{S(rest.method["name"])}", S(rest.method["verb"]),
                        S(rest.method["url"])), T("test.api.why", h.Why), "api", ring, h.Flow.Module);
            else if (parts.Length >= 2 && processNames.Contains(h.Flow.Module + "/" + parts[0]))
                Test("process:" + h.Flow.Id, T("test.process", parts[0], parts[^1]),
                    T("test.process.why", parts[^1], h.Why), "process", ring, h.Flow.Module);
            else if (parts.Length >= 3 && !S(h.Flow.Flow["kind"]).StartsWith("RestService", StringComparison.Ordinal))
                Test("screen:" + h.Flow.Id, T("test.screen", string.Join("/", parts[..^1]), parts[^1]),
                    T("test.screen.why", parts[^1], h.Why), "screen", ring, h.Flow.Module);
            else continue;
            covered.Add(h.Flow.Id);
        }
        foreach (var t in timers)
        {
            var hit = ordered.FirstOrDefault(h => Is(h.Flow.Module, S(t["module"])) && Is(h.Flow.Path, S(t["runs"])));
            if (hit is not null) covered.Add(hit.Flow.Id);
            Test("timer:" + S(t["module"]) + "/" + S(t["timer"]), T("test.timer", S(t["timer"])),
                T("test.timer.why", S(t["runs"])), "timer", hit is null ? "direct" : Ring(hit.Depth), S(t["module"]));
        }
        foreach (var l in launched)
            Test("launch:" + S(l["module"]) + "/" + S(l["process"]), T("test.launch", S(l["entity"]), S(l["process"])),
                S(l["on"]) is { Length: > 0 } on ? T("test.launch.whyOn", S(l["entity"]), S(l["process"]), on)
                    : T("test.launch.why", S(l["entity"]), S(l["process"])),
                "process", "direct", S(l["module"]));
        if (tests.Count == 0)
            foreach (var h in ordered.Where(h => h.Depth <= 1))
            {
                Test("flow:" + h.Flow.Id, T("test.flow", h.Flow.Id), T("test.flow.why", h.Why), "flow", "direct",
                    h.Flow.Module);
                covered.Add(h.Flow.Id);
            }
        if (tests.Count == 0)
            foreach (var c in changed)
                Test("element:" + c.Text, T("test.element", c.Text), T("test.element.why"), "element", "direct",
                    c.Module ?? "");
        var order = new[] { "direct", "near", "further" };
        tests = tests.OrderBy(t => System.Array.IndexOf(order, S(t["ring"]))).ToList();
        // The flows closest to the change with no line of their own: said next to the checklist, not left for people to
        // find.
        var throughOthers = tests.Count == 0 ? new List<string>()
            : ordered.Where(h => h.Depth <= 1 && !covered.Contains(h.Flow.Id)).Select(h => h.Flow.Id).ToList();
        // What people need before they start: a test environment, and who can run the lines a tester cannot.
        var prepare = new List<string>();
        if (tests.Count > 0) prepare.Add(T("prep.env"));
        if (tests.Count(t => S(t["kind"]) == "api") is var apis and > 0) prepare.Add(N("prep.api", apis));
        if (tests.Any(t => S(t["kind"]) == "timer")) prepare.Add(T("prep.timer"));

        // Reach: one word (wide, medium, small, none) and the plain reasons for it; the first is the verdict's.
        var otherApps =
            applications.Count(a => a["changedHere"]?.GetValue<bool>() != true
                && (a["flows"]?.GetValue<int>() ?? 0) > 0);
        var apiTests = tests.Count(t => S(t["kind"]) == "api");
        string level;
        var reasons = new List<string>();
        if (otherApps > 0) reasons.Add(N("reason.otherApps", otherApps));
        if (timers.Count > 0) reasons.Add(N("reason.timers", timers.Count));
        if (launched.Count > 0) reasons.Add(N("reason.processes", launched.Count));
        if (apiTests > 0) reasons.Add(N("reason.api", apiTests));
        if (ordered.Count == 0 && launched.Count == 0) { level = references.Count > 0 ? "small" : "none"; }
        else if (reasons.Count > 0) level = "wide";
        else if (ordered.Count >= 5 || allModules > 1)
        {
            level = "medium";
            reasons.Add(N("reason.medium", ordered.Count, N("modules.in", allModules)));
        }
        else { level = "small"; reasons.Add(N("reason.small", ordered.Count)); }
        if (level == "none") reasons.Add(T("reason.none"));
        if (level == "small" && ordered.Count == 0 && launched.Count == 0)
            reasons.Add(N("reason.refsOnly", references.Count));
        var levelText = T("level." + level);

        // The story in plain sentences, each one whole.
        var story = new List<string>();
        var named = changedRows.Select(r => r!.AsObject()).ToList();
        string Describe(JsonObject r)
        {
            var (e, k, m) = (S(r["element"]), S(r["kind"]), S(r["module"]));
            return k.Length > 0 ? (m.Length > 0 ? T("describe.full", e, k, m) : T("describe.kind", e, k)) : m.Length > 0
                ? T("describe.module", e, m) : e;
        }
        // Where the changed elements are, by application: the page lists them one by one under What changed.
        // Only when every element's application is known: otherwise the names say it.
        var changedAppNames = named.All(r => S(r["application"]) is { Length: > 0 } a && a != "(no application)")
            ? named.Select(r => S(r["application"])).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : [];
        if (named.Count == 1) story.Add(T("story.about.single", Describe(named[0])));
        else if (changedAppNames.Count == 1) story.Add(T("story.about.oneApp", named.Count, changedAppNames[0]));
        else if (changedAppNames.Count > 1)
            story.Add(T("story.about.apps", named.Count, changedAppNames.Count, List(changedAppNames)));
        else story.Add(T("story.about.several", named.Count, List(named.Select(Describe)))); // every name, never "and N
        // more"
        var (dCount, nCount, fCount) =
            (ordered.Count(h => h.Depth <= 1), ordered.Count(h => h.Depth == 2), ordered.Count(h => h.Depth >= 3));
        var reachedApps = applications.Where(a => (a["flows"]?.GetValue<int>() ?? 0) > 0)
            .Select(a => S(a["application"])).ToList();
        if (reachedApps.Count > 0) story.Add(N("story.apps", reachedApps.Count, List(reachedApps)));
        if (timers.Count > 0) story.Add(N("story.timers", timers.Count, List(timers.Select(t => S(t["timer"])))));
        if (launched.Count > 0)
            story.Add(N("story.processes", launched.Count,
                List(launched.Select(l => T("process.item", S(l["process"]), S(l["entity"]))))));
        if (references.Count > 0) story.Add(N("story.refs", references.Count, List(references.Keys)));
        if (notFound.Count > 0) story.Add(N("story.notFound", notFound.Count, List(notFound)));
        if (ordered.Count == 0 && launched.Count == 0 && notFound.Count < named.Count) story.Add(T("story.noFlow"));
        story.Add(N("story.tests", tests.Count));

        // Who published what, when the versions were saved for the report.
        var timeline = new List<JsonObject>();
        foreach (var doc in versionDocs.SelectMany(x => x))
            foreach (var v in Each(doc["versions"]))
            {
                var date = v["uploadedDate"] is JsonValue dv && dv.TryGetValue<string>(out var ds) ? ds
                    : v["uploadedDate"]?.ToJsonString() ?? "";
                timeline.Add(new JsonObject
                {
                    ["module"] = S(doc["module"]),
                    ["application"] = App(S(doc["module"])),
                    ["version"] = v["version"]?.DeepClone(),
                    ["published"] = v["published"] is JsonValue pv && pv.TryGetValue<bool>(out var pb) && pb,
                    ["by"] = S(v["uploadedBy"]),
                    ["date"] = date,
                    ["dateText"] = date.Length > 0 ? ImpactText.Date(date) : null,
                    ["comment"] = S(v["comment"]) is { Length: > 0 } cm ? cm : null,
                    ["involved"] = changedModules.Contains(S(doc["module"]))
                        || ordered.Any(h => Is(h.Flow.Module, S(doc["module"]))),
                });
            }
        timeline = timeline.OrderByDescending(t => S(t["date"]), StringComparer.Ordinal)
            .ThenBy(t => S(t["module"]), StringComparer.OrdinalIgnoreCase).ToList();
        if (timeline.FirstOrDefault(t => t["published"]?.GetValue<bool>() == true) is { } last)
            story.Add(T("story.lastPublished", S(last["module"]), last["version"]?.ToString() ?? "",
                S(last["by"]) is { Length: > 0 } by ? by : T("unknown"), S(last["dateText"]) is { Length: > 0 } when
                ? when : T("unknown")));

        var notes = new List<string> { T("note.traced") };
        if (versionDocs.Count == 0) notes.Add(T("note.noVersions"));

        var title = named.Count == 1 ? T("title.single", S(named[0]["element"]))
            : changedAppNames.Count > 0 ? T("title.severalIn", named.Count, List(changedAppNames))
                : T("title.several", named.Count);
        var headline = level == "none" ? T(named.Count == 1 ? "headline.none.single" : "headline.none.several")
            : reachedApps.Count > 1 ? T("headline.apps", reachedApps.Count)
            : ordered.Count > 0 ? N("headline.flows", ordered.Count, reachedApps.FirstOrDefault() ?? T("unknown"))
            : T("headline.refsOnly");
        var now = DateTimeOffset.Now;
        var omlVersion = typeof(MapCommand).Assembly.GetName().Version?.ToString(3);
        return new JsonObject
        {
            ["title"] = title,
            ["headline"] = headline,
            ["verdict"] = T("verdict", levelText, reasons[0]),
            ["source"] = source,
            ["fromFile"] = fromFile,
            ["generatedAt"] = now.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            ["omlVersion"] = omlVersion,
            ["made"] = T("made", ImpactText.Date(now), omlVersion, map.Project,
                ImpactText.Date(S(map.Info["builtAt"]))),
            ["dates"] = T("dates", ImpactText.Date(now), ImpactText.Date(S(map.Info["builtAt"]))),
            ["reach"] = new JsonObject
            {
                ["level"] = level,
                ["label"] = levelText,
                ["reason"] = reasons[0],
                ["text"] = string.Join(" ", reasons),
                ["reasons"] = Arr(reasons.Select(r => (JsonNode)JsonValue.Create(r)!))
            },
            ["story"] = Arr(story.Select(s => (JsonNode)JsonValue.Create(s)!)),
            ["counts"] = new JsonObject
            {
                ["changed"] = named.Count,
                ["flows"] = ordered.Count,
                ["direct"] = dCount,
                ["near"] = nCount,
                ["further"] = fCount,
                ["applications"] = appNames.Count,
                ["modules"] = allModules,
                ["timers"] = timers.Count,
                ["processes"] = launched.Count,
                ["references"] = references.Count,
                ["tests"] = tests.Count,
                ["versions"] = timeline.Count,
            },
            ["changed"] = Arr(changedRows),
            ["rings"] = rings,
            ["applications"] = Arr(applications),
            ["references"] =
                Arr(references.Select(r =>
                    (JsonNode)new JsonObject
                    {
                        ["module"] = r.Key,
                        ["application"] = App(r.Key),
                        ["uses"] = Arr(r.Value.Select(v => (JsonNode)JsonValue.Create(v)!))
                    })),
            ["timers"] = Arr(timers),
            ["processes"] = Arr(launched),
            ["tests"] = Arr(tests),
            ["prepare"] = Arr(prepare.Select(x => (JsonNode)JsonValue.Create(x)!)),
            ["throughOthers"] = throughOthers.Count == 0 ? null
                : N("test.through", throughOthers.Count, List(throughOthers)),
            ["limits"] = T("note.limits"),
            ["timeline"] = Arr(timeline),
            ["notFound"] = Arr(notFound.Select(x => (JsonNode)JsonValue.Create(x)!)),
            ["notes"] = Arr(notes.Select(x => (JsonNode)JsonValue.Create(x)!)),
            ["versionsHow"] = versionDocs.Count == 0 ? T("note.versionsHow") : null,
        };
    }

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

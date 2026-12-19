using System.Text.Json.Nodes;

namespace OmlCli.Map;

static partial class MapCommand
{
    // The impact report as one JSON object, built in named steps: trace each changed element, then rings, applications,
    // tests, reach, the story and the timeline, then put them together.
    sealed class ImpactBuilder(Map map, List<Changed> changed, List<List<JsonObject>> versionDocs, string source,
        bool fromFile)
    {
        readonly Dictionary<string, string> appOf = new(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> processNames = map.Facts
            .SelectMany(f => Each(f["processes"]).Select(p => S(f["name"]) + "/" + S(p["name"])))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        readonly Dictionary<string, Hit> hits = new(StringComparer.OrdinalIgnoreCase);
        readonly List<JsonNode> changedRows = [];
        readonly List<JsonObject> launched = [];
        readonly List<JsonObject> timers = [];
        // module -> what of the change it references
        readonly SortedDictionary<string, SortedSet<string>> references = new(StringComparer.OrdinalIgnoreCase);
        readonly List<string> notFound = [];
        readonly HashSet<string> changedModules = new(StringComparer.OrdinalIgnoreCase);

        List<Hit> ordered = [];
        List<string> appNames = [];
        List<JsonNode> applications = [];
        int allModules;
        readonly List<JsonObject> tests = [];
        // flows that have a line of their own
        readonly HashSet<string> covered = new(StringComparer.OrdinalIgnoreCase);
        List<string> throughOthers = [];
        readonly List<string> prepare = [];
        string level = "";
        readonly List<string> reasons = [];
        readonly List<string> story = [];
        List<JsonObject> named = [];
        List<string> changedAppNames = [];
        List<string> reachedApps = [];
        List<JsonObject> timeline = [];

        static string T(string key, params object?[] args) => ImpactText.T(key, args);
        static string N(string key, int n, params object?[] rest) => ImpactText.N(key, n, rest);
        static string Listing(IEnumerable<string> items) => ImpactText.List(items);

        string App(string module) => appOf.TryGetValue(module, out var a) && a.Length > 0 ? a : "(no application)";

        public JsonObject Build()
        {
            foreach (var f in map.Facts) appOf[S(f["name"])] = S(f["application"]);
            foreach (var m in map.Modules) appOf.TryAdd(S(m["name"]), S(m["application"]));
            foreach (var c in changed) Trace(c);
            ordered = hits.Values.OrderBy(h => h.Depth)
                .ThenBy(h => App(h.Flow.Module), StringComparer.OrdinalIgnoreCase)
                .ThenBy(h => h.Flow.Id, StringComparer.OrdinalIgnoreCase).ToList();
            var rings = Rings();
            CollectApplications();
            PlanTests();
            var levelText = ReachOfChange();
            TellStory();
            ListVersions();
            return Assemble(rings, levelText);
        }

        // One changed element: its row, the flows it reaches, the processes it starts and the timers that run it.
        void Trace(Changed c)
        {
            var defs = Definitions(map, c.Module, c.Name);
            var module = c.Module ?? (defs.Count > 0 ? S(defs[0]["module"]) : null);
            // An API qualifier can match several consumers. Suggest a versions command only for a known owner.
            if (c.Module is not null && defs.Count > 0 && !defs.Any(d => Is(S(d["module"]), c.Module)))
            {
                var consumers = defs.Select(d => S(d["module"])).ToHashSet(StringComparer.OrdinalIgnoreCase);
                changedModules.UnionWith(consumers);
                module = consumers.Count == 1 ? consumers.Single() : null;
            }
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
            var found = defs.Count > 0 || trace.Affected.Count > 0 || trace.Launched.Count > 0
                || trace.Starters.Count > 0 || refs.Count > 0;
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
                {
                    t["application"] = App(S(t["module"]));
                    timers.Add(t);
                }
        }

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

        JsonObject Rings() => new()
        {
            ["direct"] = Arr(ordered.Where(h => h.Depth <= 1).Select(Item)),
            ["near"] = Arr(ordered.Where(h => h.Depth == 2).Select(Item)),
            ["further"] = Arr(ordered.Where(h => h.Depth >= 3).Select(Item)),
        };

        // Applications: where the change is and where the flows that run it are, the closest ring first.
        void CollectApplications()
        {
            var involved = ordered.Select(h => h.Flow.Module).Concat(changedModules).Concat(references.Keys)
                .Concat(launched.Select(l => S(l["module"]))).Concat(timers.Select(t => S(t["module"])))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            allModules = involved.Count;
            appNames = involved.Select(App).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var changedApps = changedModules.Select(App).ToHashSet(StringComparer.OrdinalIgnoreCase);
            applications = appNames.Select(a =>
            {
                var mine = ordered.Where(h => Is(App(h.Flow.Module), a)).ToList();
                var modules = involved.Where(m => Is(App(m), a)).Order(StringComparer.OrdinalIgnoreCase);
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
        }

        // Each test has an id (kind:module/name), so a tick is kept by line.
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

        // What to test: the ways in to the affected code a person can use, the closest first.
        void PlanTests()
        {
            TestsForFlows();
            foreach (var t in timers)
            {
                var scheduler = S(t["module"]);
                var producer = TimerActionModule(scheduler, t);
                var action = S(t["runs"]);
                hits.TryGetValue(producer + "/" + action, out var hit);
                if (hit is not null) covered.Add(hit.Flow.Id);
                var target = Is(producer, scheduler) ? action : producer + "." + action;
                var name = S(t["timer"]);
                var label = timers.Any(x => !Is(S(x["module"]), scheduler) && Is(S(x["timer"]), name))
                    ? scheduler + "." + name : name;
                // A report may name both the scheduled action and another action it calls.
                var ring = hit is null || changed.Any(c => TimerRuns(producer, action, c.Module, c.Name, c.PartsOf))
                    ? "direct" : Ring(hit.Depth);
                Test("timer:" + scheduler + "/" + name, T("test.timer", label), T("test.timer.why", target),
                    "timer", ring, scheduler);
            }
            foreach (var l in launched)
                Test("launch:" + S(l["module"]) + "/" + S(l["process"]),
                    T("test.launch", S(l["entity"]), S(l["process"])),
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
            var sorted = tests.OrderBy(t => System.Array.IndexOf(order, S(t["ring"]))).ToList();
            tests.Clear();
            tests.AddRange(sorted);
            // The flows closest to the change with no line of their own: said next to the checklist, not left for
            // people to find.
            throughOthers = tests.Count == 0 ? []
                : ordered.Where(h => h.Depth <= 1 && !covered.Contains(h.Flow.Id)).Select(h => h.Flow.Id).ToList();
            // What people need before they start: a test environment, and who can run the lines a tester cannot.
            if (tests.Count > 0) prepare.Add(T("prep.env"));
            if (tests.Count(t => S(t["kind"]) == "api") is var apis and > 0) prepare.Add(N("prep.api", apis));
            if (tests.Any(t => S(t["kind"]) == "timer")) prepare.Add(T("prep.timer"));
        }

        // An affected flow is a REST method, a process or a screen: each has its own kind of line.
        void TestsForFlows()
        {
            var exposed =
                map.Facts.SelectMany(f => Each(f["restExposed"])
                    .SelectMany(a => Each(a["methods"])
                        .Select(m => (module: S(f["name"]), api: S(a["name"]), method: m))))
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
                else if (parts.Length >= 3
                    && !S(h.Flow.Flow["kind"]).StartsWith("RestService", StringComparison.Ordinal))
                    Test("screen:" + h.Flow.Id, T("test.screen", string.Join("/", parts[..^1]), parts[^1]),
                        T("test.screen.why", parts[^1], h.Why), "screen", ring, h.Flow.Module);
                else continue;
                covered.Add(h.Flow.Id);
            }
        }

        // Reach: one word (wide, medium, small, none) and the plain reasons for it; the first is the verdict's.
        // Returns the word as people read it.
        string ReachOfChange()
        {
            var otherApps =
                applications.Count(a => a["changedHere"]?.GetValue<bool>() != true
                    && (a["flows"]?.GetValue<int>() ?? 0) > 0);
            var apiTests = tests.Count(t => S(t["kind"]) == "api");
            if (otherApps > 0) reasons.Add(N("reason.otherApps", otherApps));
            if (timers.Count > 0) reasons.Add(N("reason.timers", timers.Count));
            if (launched.Count > 0) reasons.Add(N("reason.processes", launched.Count));
            if (apiTests > 0) reasons.Add(N("reason.api", apiTests));
            if (ordered.Count == 0 && launched.Count == 0 && timers.Count == 0)
                level = references.Count > 0 ? "small" : "none";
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
            return T("level." + level);
        }

        string Describe(JsonObject r)
        {
            var (e, k, m) = (S(r["element"]), S(r["kind"]), S(r["module"]));
            return k.Length > 0 ? (m.Length > 0 ? T("describe.full", e, k, m) : T("describe.kind", e, k)) : m.Length > 0
                ? T("describe.module", e, m) : e;
        }

        // The story in plain sentences, each one whole.
        void TellStory()
        {
            named = changedRows.Select(r => r!.AsObject()).ToList();
            // Where the changed elements are, by application: the page lists them one by one under What changed.
            // Only when every element's application is known: otherwise the names say it.
            changedAppNames = named.All(r => S(r["application"]) is { Length: > 0 } a && a != "(no application)")
                ? named.Select(r => S(r["application"])).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : [];
            if (named.Count == 1) story.Add(T("story.about.single", Describe(named[0])));
            else if (changedAppNames.Count == 1) story.Add(T("story.about.oneApp", named.Count, changedAppNames[0]));
            else if (changedAppNames.Count > 1)
                story.Add(T("story.about.apps", named.Count, changedAppNames.Count, Listing(changedAppNames)));
            // Every name, never "and N more".
            else story.Add(T("story.about.several", named.Count, Listing(named.Select(Describe))));
            reachedApps = applications.Where(a => (a["flows"]?.GetValue<int>() ?? 0) > 0)
                .Select(a => S(a["application"])).ToList();
            if (reachedApps.Count > 0) story.Add(N("story.apps", reachedApps.Count, Listing(reachedApps)));
            if (timers.Count > 0)
                story.Add(N("story.timers", timers.Count, Listing(timers.Select(t => S(t["timer"])))));
            if (launched.Count > 0)
                story.Add(N("story.processes", launched.Count,
                    Listing(launched.Select(l => T("process.item", S(l["process"]), S(l["entity"]))))));
            if (references.Count > 0) story.Add(N("story.refs", references.Count, Listing(references.Keys)));
            if (notFound.Count > 0) story.Add(N("story.notFound", notFound.Count, Listing(notFound)));
            if (ordered.Count == 0 && launched.Count == 0 && timers.Count == 0 && notFound.Count < named.Count)
                story.Add(T("story.noFlow"));
            story.Add(N("story.tests", tests.Count));
        }

        // Who published what, when the versions were saved for the report.
        void ListVersions()
        {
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
        }

        JsonObject Assemble(JsonObject rings, string levelText)
        {
            var notes = new List<string> { T("note.traced") };
            if (versionDocs.Count == 0) notes.Add(T("note.noVersions"));
            var title = named.Count == 1 ? T("title.single", S(named[0]["element"]))
                : changedAppNames.Count > 0 ? T("title.severalIn", named.Count, Listing(changedAppNames))
                    : T("title.several", named.Count);
            var headline = level == "none" ? T(named.Count == 1 ? "headline.none.single" : "headline.none.several")
                : reachedApps.Count > 1 ? T("headline.apps", reachedApps.Count)
                : ordered.Count > 0 ? N("headline.flows", ordered.Count, reachedApps.FirstOrDefault() ?? T("unknown"))
                : timers.Count > 0 ? N("headline.timers", timers.Count) : T("headline.refsOnly");
            var (dCount, nCount, fCount) =
                (ordered.Count(h => h.Depth <= 1), ordered.Count(h => h.Depth == 2), ordered.Count(h => h.Depth >= 3));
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
                    : N("test.through", throughOthers.Count, Listing(throughOthers)),
                ["limits"] = T("note.limits"),
                ["timeline"] = Arr(timeline),
                ["notFound"] = Arr(notFound.Select(x => (JsonNode)JsonValue.Create(x)!)),
                ["notes"] = Arr(notes.Select(x => (JsonNode)JsonValue.Create(x)!)),
                ["versionsHow"] = versionDocs.Count == 0 ? T("note.versionsHow") : null,
            };
        }
    }
}

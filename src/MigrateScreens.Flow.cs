using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli;

static partial class ScreenTranslator
{
    internal sealed partial class Run
    {
        const string SetOutputs = "SetOutputs";

        string? DataAction(List<JsonObject> calls, List<JsonObject> comments, List<JsonObject> logic, JsonArray screenAggs)
        {
            if (DataShape(calls, logic) is { } shape) return shape;
            var graph = new PrepGraph(calls);
            if (calls.Any(n => Connectors.Select(k => S(n[k])).Concat(Objs(n["cases"]).Select(c => S(c["next"]))).Any(t => t is not null && t != "End" && !graph.Has(t))))
                return "a connector names a node that is not in the Preparation";

            if (DataMoves(calls, logic, out var moved, out var refetch, out var written) is { } unmoved) return unmoved;
            if (DataReads(graph, calls, logic, moved, out var outputs, out var reads) is { } unread) return unread;

            var renames = DataRenames(graph, written, outputs, out var taken);
            var hasOutputs = outputs.Count > 0;
            var mark = (todo: todo.Count, actions: entityActions.Count, server: new SortedDictionary<string, (string, string)>(serverValues, StringComparer.OrdinalIgnoreCase));
            var an = UniqueAction("Preparation");
            var flow = DataNodes(graph, calls, moved, renames, hasOutputs, taken, an);
            if (daProblem is { } problem)
            {
                todo.RemoveRange(mark.todo, todo.Count - mark.todo); entityActions.RemoveRange(mark.actions, entityActions.Count - mark.actions);
                serverValues.Clear(); foreach (var (k, v) in mark.server) serverValues[k] = v;
                actionNames.Remove(an);
                return problem;
            }
            DataPublish(flow, comments, outputs, reads, renames, an, hasOutputs);
            DataBackOnScreen(screenAggs, moved, refetch, renames, an);
            return null;
        }

        string? DataShape(List<JsonObject> calls, List<JsonObject> logic)
        {
            var bad = logic.Where(n => !DataKinds.Contains(NodeKind(n))).ToList();
            if (bad.Count > 0) return $"{Summary(bad)} cannot run in a data action, which runs on the server and cannot navigate or show a message";
            foreach (var x in logic.Where(n => NodeKind(n) == "execute"))
            {
                var act = S(x["action"]) ?? S(x["_ref"]) ?? "";
                if (IsNotify(x) || Leaf(act).Equals("Feedback_Message", StringComparison.OrdinalIgnoreCase)
                    || (UiLibraryMap.IsLibrary(act) || !act.Contains('.')) && UiLibraryMap.Action(act.Contains('.') ? act : "RichWidgets." + Leaf(act)) is { ReactiveKind: "clientAction" })
                    return $"it calls {act}, which runs in the browser";
            }
            var names = calls.Select(n => S(n["name"])).ToList();
            if (names.Any(Blank) || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count) return "its nodes have no unique names";
            return null;
        }

        static HashSet<string> RootsIn(IEnumerable<string> texts, HashSet<string> among) => texts.SelectMany(Chains).Select(Root).Where(among.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // What the logic assigns, which aggregates go into the data action, and which stay but refetch after it.
        string? DataMoves(List<JsonObject> calls, List<JsonObject> logic, out HashSet<string> moved, out List<string> refetch, out HashSet<string> written)
        {
            moved = []; refetch = []; written = [];
            var aggNames = calls.Where(n => NodeKind(n) == "aggregate").Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var logicNames = logic.Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Locals and inputs the logic assigns; Session.X cannot be written from a data action.
            var targets = logic.Where(n => NodeKind(n) == "assign").SelectMany(n => (n["assign"] as JsonObject ?? []).Select(kv => Chains(kv.Key).FirstOrDefault())).OfType<string>().Select(Root).ToList();
            if (targets.FirstOrDefault(t => t.StartsWith("Session.", StringComparison.OrdinalIgnoreCase)) is { } sw) return $"it sets {sw}, which a data action cannot";
            if (targets.FirstOrDefault(t => !varTypes.ContainsKey(t) && !t.Equals("Site", StringComparison.OrdinalIgnoreCase)) is { } unknown) return $"it assigns {unknown}, which is not an input or local of the screen";
            var wrote = targets.Where(varTypes.ContainsKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // The aggregates that go in: read by the logic, or reading a node's output. The others stay; one that reads an assigned local refetches after.
            var goes = RootsIn(logic.SelectMany(n => Texts(n)), aggNames);
            var refetches = new List<string>();
            foreach (var a in calls.Where(n => NodeKind(n) == "aggregate" && !goes.Contains(S(n["name"])!)))
            {
                var roots = AggregateExprs(a).SelectMany(Chains).Select(Root).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (roots.Any(logicNames.Contains)) goes.Add(S(a["name"])!);
                else if (roots.Any(wrote.Contains)) refetches.Add(S(a["name"])!);
            }
            (moved, refetch, written) = (goes, refetches, wrote);
            foreach (var m in goes)
            {
                if (paging.Values.Any(p => p.Agg.Equals(m, StringComparison.OrdinalIgnoreCase)) || sorting.Values.Any(s => s.Agg.Equals(m, StringComparison.OrdinalIgnoreCase)))
                    return $"the aggregate {m} pages or sorts a list and its logic reads it";
                if (afterFills.Any(f => f.agg.Equals(m, StringComparison.OrdinalIgnoreCase)) || forms.Values.Any(f => f.StartsWith(m + ".", StringComparison.OrdinalIgnoreCase)))
                    return $"a form shows a record of the aggregate {m}, which its logic reads";
            }
            return null;
        }

        // What the screen reads of the nodes that go in: every text outside the Preparation, and the aggregates that stay.
        string? DataReads(PrepGraph graph, List<JsonObject> calls, List<JsonObject> logic, HashSet<string> moved,
            out List<(string Name, string Type, string Value)> outputs, out Dictionary<string, (string Kind, string Record)> reads)
        {
            var logicNames = logic.Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var outside = Texts(el["widgets"]).Concat(Texts(el["actions"])).Concat(S(el["title"]) is { } tt ? [tt] : [])
                .Concat(calls.Where(n => NodeKind(n) == "aggregate" && !moved.Contains(S(n["name"])!)).SelectMany(n => AggregateExprs(n)));
            var inside = moved.Concat(logicNames).ToHashSet(StringComparer.OrdinalIgnoreCase);
            outputs = [];
            reads = new Dictionary<string, (string Kind, string Record)>(StringComparer.OrdinalIgnoreCase);
            foreach (var chain in outside.SelectMany(Chains).Where(c => inside.Contains(c.Split('.')[0])).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
            {
                var parts = chain.Split('.');
                var node = graph[parts[0]];
                var nn = S(node["name"])!;
                switch (NodeKind(node))
                {
                    case "aggregate" or "sql":
                        if (parts.Length < 2) continue;
                        var record = QueryRecord(node);
                        if (record is null) return $"the screen reads {nn}, whose records hold several entities or computed values, which a data action output cannot hold";
                        reads[nn] = ("query", record);
                        if (parts[1].Equals("List", StringComparison.OrdinalIgnoreCase) && !outputs.Any(o => o.Name.Equals(nn + "List", StringComparison.OrdinalIgnoreCase)))
                            outputs.Add((nn + "List", "List of " + record, nn + ".List"));
                        else if (parts[1].Equals("Count", StringComparison.OrdinalIgnoreCase) && NodeKind(node) == "aggregate" && !outputs.Any(o => o.Name.Equals(nn + "Count", StringComparison.OrdinalIgnoreCase)))
                            outputs.Add((nn + "Count", "Long Integer", nn + ".Count"));
                        else if (!parts[1].Equals("List", StringComparison.OrdinalIgnoreCase) && !parts[1].Equals("Count", StringComparison.OrdinalIgnoreCase))
                            return $"the screen reads {chain}, which a data action output does not give";
                        break;
                    case "execute":
                        if (parts.Length < 2) continue;
                        var act = S(node["action"]) ?? S(node["_ref"]) ?? "";
                        if (cx.ServerOutputs?.GetValueOrDefault(act)?.FirstOrDefault(kv => kv.Key.Equals(parts[1], StringComparison.OrdinalIgnoreCase)) is not { Key: { } ok, Value: { } type })
                            return $"the screen reads {chain}, an output of {act} whose type is not known here";
                        reads[nn] = ("call", "");
                        if (!outputs.Any(o => o.Name.Equals($"{nn}_{ok}", StringComparison.OrdinalIgnoreCase))) outputs.Add(($"{nn}_{ok}", type, $"{nn}.{ok}"));
                        break;
                    default: return $"the screen reads {chain}, a node of the Preparation";
                }
            }
            return null;
        }

        // What a local or input the logic assigns is called in the data action: <Name>Value, or a numbered variant when that is taken.
        // taken collects every name the data action's nodes and outputs use.
        Dictionary<string, string> DataRenames(PrepGraph graph, HashSet<string> written, List<(string Name, string Type, string Value)> outputs, out HashSet<string> taken)
        {
            taken = new HashSet<string>(varTypes.Keys.Concat(graph.Names).Concat(outputs.Select(o => o.Name)), StringComparer.OrdinalIgnoreCase);
            var renames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in written.Order(StringComparer.OrdinalIgnoreCase)) { var r = w + "Value"; for (var i = 2; !taken.Add(r); i++) r = w + "Value" + i; renames[w] = r; }
            return renames;
        }

        // The data action's nodes: the start values of what the logic writes, then the nodes (connectors made explicit, around the aggregates
        // that stay). The caller adds the outputs the screen reads, then End.
        JsonArray DataNodes(PrepGraph graph, List<JsonObject> calls, HashSet<string> moved, Dictionary<string, string> renames, bool hasOutputs, HashSet<string> taken, string an)
        {
            string Resolve(string t) { for (var g = 0; g < 200 && t != "End" && NodeKind(graph[t]) == "aggregate" && !moved.Contains(t); g++) t = S(graph[t]["next"]) ?? graph.Implicit(graph[t]); return t; }
            string To(string? t, JsonObject n) { t = Resolve(t ?? graph.Implicit(n)); return t == "End" && hasOutputs ? SetOutputs : t == "End" ? "End" : S(graph[t]["name"])!; }
            var entry = Resolve(graph.Start);
            var flow = new JsonArray();
            if (renames.Count > 0)
                flow.Add(new JsonObject
                {
                    ["kind"] = "assign",
                    ["name"] = UniqueIn(taken, "Start" + "Values"),
                    ["assign"] = new JsonObject(renames.Select(kv => KeyValuePair.Create(kv.Value, (JsonNode?)JsonValue.Create(kv.Key)))),
                    ["next"] = entry == "End" && hasOutputs ? SetOutputs : entry
                });
            daRenames = renames; serverSide = true; daProblem = null;
            try
            {
                foreach (var n in calls.Where(n => NodeKind(n) != "aggregate" || moved.Contains(S(n["name"])!)))
                {
                    var c = (JsonObject)n.DeepClone();
                    JsonObject o;
                    switch (NodeKind(c))
                    {
                        case "aggregate" or "sql":
                            o = QueryNode(c);
                            o["next"] = To(S(c["next"]), c);
                            break;
                        case "jsonserialize" or "jsondeserialize":
                            o = (JsonObject)RwTree(c, $"the node {S(c["name"])}", [.. NameKeys, "sql", "outputs", "_path", "dataType"])!;
                            o.Remove("_path");
                            o["next"] = To(S(c["next"]), c);
                            break;
                        default:
                            switch (NodeKind(c))
                            {
                                case "if": c["true"] = To(S(c["true"]), c); c["false"] = To(S(c["false"]), c); break;
                                case "switch": foreach (var cs in Objs(c["cases"])) cs["next"] = To(S(cs["next"]), c); c["otherwise"] = To(S(c["otherwise"]), c); break;
                                case "foreach": c["cycle"] = To(S(c["cycle"]), c); c["next"] = To(S(c["next"]), c); break;
                                case "raiseexception": break;
                                default: c["next"] = To(S(c["next"]), c); break;
                            }
                            o = Node(c, an);
                            break;
                    }
                    flow.Add(o);
                }
            }
            finally { daRenames = null; serverSide = false; }
            return flow;
        }

        // The data action itself: the outputs the screen reads at the end of the flow, the comments, and the action with its outputs.
        void DataPublish(JsonArray flow, List<JsonObject> comments, List<(string Name, string Type, string Value)> outputs,
            Dictionary<string, (string Kind, string Record)> reads, Dictionary<string, string> renames, string an, bool hasOutputs)
        {
            if (hasOutputs)
                flow.Add(new JsonObject { ["kind"] = "assign", ["name"] = SetOutputs, ["assign"] = new JsonObject(outputs.Select(o => KeyValuePair.Create(o.Name, (JsonNode?)JsonValue.Create(o.Value)))), ["next"] = "End" });
            foreach (var cm in comments) flow.Add(new JsonObject { ["kind"] = "comment", ["text"] = S(cm["text"]) ?? "" });
            var outs = renames.Select(kv => (Name: kv.Value, Type: varTypes[kv.Key])).Concat(outputs.Select(o => (o.Name, o.Type)));
            prepName = an;
            prepAction = new JsonObject
            {
                ["name"] = an,
                ["description"] = "The Preparation of the Traditional screen, on the server in one request (oml migrate).",
                ["outputs"] = new JsonArray(outs.Select(o => (JsonNode?)new JsonObject { ["name"] = o.Name, ["type"] = o.Type }).ToArray()),
                ["flow"] = flow,
            };
            foreach (var (k, v) in reads) prepReads[k] = v;
        }

        // Back on the screen: the moved aggregates go, the locals take the values, the aggregates that read them fetch again.
        void DataBackOnScreen(JsonArray screenAggs, HashSet<string> moved, List<string> refetch, Dictionary<string, string> renames, string an)
        {
            foreach (var a in screenAggs.OfType<JsonObject>().Where(a => moved.Contains(S(a["name"]) ?? "")).ToList()) screenAggs.Remove(a);
            foreach (var m in moved) { aggregates.Remove(m); aggDefs.Remove(m); }
            if (renames.Count > 0 || refetch.Count > 0)
            {
                var hflow = new JsonArray();
                var steps = new List<JsonObject>();
                if (renames.Count > 0) steps.Add(new JsonObject { ["kind"] = "assign", ["name"] = "TakeValues", ["assign"] = new JsonObject(renames.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create($"{an}.{kv.Value}")))) });
                foreach (var r in refetch)
                {
                    steps.Add(new JsonObject { ["kind"] = "refreshData", ["name"] = "Refresh" + r, ["dataSource"] = r });
                    if (screenAggs.OfType<JsonObject>().FirstOrDefault(a => string.Equals(S(a["name"]), r, StringComparison.OrdinalIgnoreCase)) is { } sa) sa["fetch"] = "onDemand";
                }
                for (var i = 0; i < steps.Count; i++) { steps[i]["next"] = i + 1 < steps.Count ? S(steps[i + 1]["name"]) : "End"; hflow.Add(steps[i]); }
                prepHandler = new JsonObject { ["name"] = UniqueAction(an + "OnAfterFetch"), ["flow"] = hflow };
                prepAction!["onAfterFetch"] = S(prepHandler["name"]);
            }
        }

        static string UniqueIn(HashSet<string> taken, string wanted) { var u = wanted; for (var i = 2; !taken.Add(u); i++) u = wanted + i; return u; }

        // Rule 2 and the lifecycle: a form record filled from an input or local at initialize, or from an aggregate after its fetch, becomes an assign
        // at the start of the handler (made if there is none); then the handlers are added to the actions and named by their keys.
        void Lifecycle(JsonArray aggs, JsonArray actions, JsonObject spec)
        {
            JsonObject Prepend(JsonObject? action, string baseName, List<(string form, string expr)> fills)
            {
                action ??= new JsonObject { ["name"] = UniqueAction(baseName), ["flow"] = new JsonArray() };
                var flow = (JsonArray)action["flow"]!;
                var used = flow.OfType<JsonObject>().Select(n => S(n["name"])).Where(x => x is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var made = new List<JsonObject>();
                foreach (var (form, expr) in fills)
                {
                    var nm = "Fill" + form; for (var i = 2; !used.Add(nm); i++) nm = "Fill" + form + i;
                    made.Add(new JsonObject { ["kind"] = "assign", ["name"] = nm, ["assign"] = new JsonObject { [form] = expr } });
                }
                for (var i = 0; i < made.Count; i++)
                {
                    var next = i + 1 < made.Count ? S(made[i + 1]["name"]) : flow.Count > 0 ? S(flow[0]!["name"]) : null;
                    if (next is not null) made[i]["next"] = next;
                }
                for (var i = made.Count - 1; i >= 0; i--) flow.Insert(0, made[i]);
                return action;
            }
            if (initFills.Count > 0) initAction = Prepend(initAction, "OnInitialize", initFills);
            foreach (var g in afterFills.GroupBy(f => f.agg, StringComparer.OrdinalIgnoreCase))
                afterFetch[g.Key] = Prepend(afterFetch.GetValueOrDefault(g.Key), g.Key + "OnAfterFetch", g.Select(f => (f.form, f.expr)).ToList());
            foreach (var a in aggs.OfType<JsonObject>())
                if (S(a["name"]) is { } an && afterFetch.TryGetValue(an, out var act)) { a["onAfterFetch"] = S(act["name"]); actions.Add(act); }
            if (initAction is not null) { actions.Add(initAction); spec["onInitialize"] = S(initAction["name"]); }
        }

        static string Summary(List<JsonObject> nodes)
        {
            var parts = nodes.Select(n =>
            {
                var kind = S(n["kind"]) ?? "node";
                var target = S(n["action"]) ?? S(n["screen"]) ?? S(n["_ref"]);
                var nm = S(n["name"]);
                return string.Join(' ', new[] { kind, nm, target is not null && target != nm ? $"({target})" : null }.Where(x => !Blank(x)));
            });
            return string.Join(", ", parts);
        }

        // A UI flow's OnException: the one action, translated as a screen action is (the Traditional abort-transaction flag goes: a client
        // action has no transaction, and a merged server action rolls back on its own). It must start with an exception handler; a stub
        // (what could not be translated) gives no spec, so the template's or the module's own handler is not replaced by an empty one.
        Result OnException()
        {
            var a = Objs(el["actions"]).First();
            var act = Action(a);
            var nodes = act["flow"] as JsonArray ?? [];
            var first = nodes.OfType<JsonObject>().FirstOrDefault(n => S(n["kind"]) != "comment");
            if (first is null || S(first["kind"]) != "exceptionHandler")
            {
                if (first is not null) Todo($"its OnException does not start with an exception handler after the translation; build it by hand");
                return new Result(null, kindWord, "worklist", todo, entityActions, session);
            }
            var spec = new JsonObject { ["name"] = S(act["name"]), ["flow"] = name };
            if (act["locals"] is JsonArray { Count: > 0 } locals) spec["locals"] = locals.DeepClone();
            spec["nodes"] = nodes.DeepClone();
            if (serverActions.Count > 0) spec["_serverActions"] = new JsonArray(serverActions.Select(x => (JsonNode?)x.DeepClone()).ToArray());
            if (usedFunctions.Count > 0) spec["_serverFunctions"] = new JsonArray(usedFunctions.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            return new Result(spec, kindWord, todo.Count == 0 ? "translated" : "partial", todo, entityActions, session);
        }

        // ---------- screen and block actions ----------

        static readonly HashSet<string> ActionKinds = ["assign", "if", "switch", "foreach", "execute", "destination", "raiseexception", "message", "comment", "javascript", "end", "ajaxrefresh", "exceptionhandler", "refreshdata", "download"];

        JsonObject Action(JsonObject a)
        {
            var an = S(a["name"]) ?? "Action";
            currentAction = an;
            var o = new JsonObject { ["name"] = an };
            if (Vars(a["inputs"], true) is { Count: > 0 } i) o["inputs"] = i;
            if (notifyHandlers.Contains(an) && (a["flow"]?.ToJsonString() ?? "").Contains("NotifyGetMessage", StringComparison.Ordinal))
            {
                var ins = o["inputs"] as JsonArray ?? new JsonArray();
                if (!ins.OfType<JsonObject>().Any(x => string.Equals(S(x["name"]), "Message", StringComparison.OrdinalIgnoreCase)))
                    ins.Add(new JsonObject { ["name"] = "Message", ["type"] = "Text", ["mandatory"] = false });
                o["inputs"] = ins;
            }
            if (Vars(a["outputs"], false) is { Count: > 0 } outs) o["outputs"] = outs;
            if (Vars(a["locals"], false) is { Count: > 0 } l) o["locals"] = l;
            var mark = (todo: todo.Count, actions: entityActions.Count, server: serverActions.Count, values: new SortedDictionary<string, (string, string)>(serverValues, StringComparer.OrdinalIgnoreCase));
            var (flow, why) = ActionFlow(an, a);
            currentAction = null;
            string? mergeWhy = null;
            if (flow is not null)
            {
                // The queries go into a server action with the server calls next to them (Merge); when one cannot, nothing of the flow is kept.
                o["flow"] = flow; StoreWrites(o);
                mergeWhy = Merge(o);
                if (mergeWhy is null && (o["flow"] as JsonArray)!.OfType<JsonObject>().Any(n => S(n["kind"]) is "aggregate" or "sql")) mergeWhy = "a query node has no name";
                if (mergeWhy is not null)
                {
                    todo.RemoveRange(mark.todo, todo.Count - mark.todo); entityActions.RemoveRange(mark.actions, entityActions.Count - mark.actions);
                    serverActions.RemoveRange(mark.server, serverActions.Count - mark.server);
                    serverValues.Clear(); foreach (var (k, v) in mark.values) serverValues[k] = v;
                    flow = null;
                }
            }
            if (flow is null)
            {
                o["flow"] = new JsonArray(new JsonObject { ["kind"] = "comment", ["text"] = $"TODO migrate: {why ?? $"its queries could not be moved into a server action ({mergeWhy})"}" });
                var nodes = Objs((a["flow"] as JsonObject)?["nodes"]).ToList();
                var did = nodes.Count > 0 ? $"; the original did: {Summary(nodes)}" : "";
                var notify = nodes.Any(IsNotify);
                var queries = nodes.Where(n => NodeKind(n) is "aggregate" or "sql").ToList();
                if (block && notify)
                    Todo($"the action {an} calls Notify, which Reactive does not have; create a block event (the spec's events key, for example OnNotify), fire it in this action with a triggerEvent node and handle it on every instance with events{did}");
                else if (queries.Count > 0 && mergeWhy is not null)
                {
                    // What the later nodes read from the queries: the paths that start with a query node's name, as typed.
                    var queryNames = queries.Select(n => S(n["name"])).Where(x => !Blank(x)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var reads = nodes.Where(n => NodeKind(n) is not ("aggregate" or "sql")).SelectMany(NodeExprs).SelectMany(Chains).Where(c => queryNames.Contains(c.Split('.')[0])).Distinct().ToList();
                    Todo($"the action {an} was created as a stub because it contains {Summary(queries)}, which need a server action, and they could not be moved into one ({mergeWhy}); create a server action that runs this query and returns what the later nodes read ({(reads.Count > 0 ? string.Join(", ", reads) : "nothing is read from it")}), call it here, and replace those reads{did}");
                }
                else Todo($"the action {an} was created as a stub because {why}{did}");
            }
            return o;
        }

        internal static bool IsNotify(JsonObject n) => NodeKind(n) == "execute" && Leaf(S(n["action"]) ?? S(n["_ref"]) ?? "") is var l && (l.Equals("Notify", StringComparison.OrdinalIgnoreCase) || l.Equals("Deprecated_Notify", StringComparison.OrdinalIgnoreCase));

        // The Ajax Refresh node is the one unsupported thing that is handled (DropRefreshes); its entry says so in `why` (Export.cs 445), so another
        // reason on a node of that kind (a repeated name) still makes a stub.
        bool Handled(JsonObject u) => AjaxEntry(u)
            || NodeKind(u) == "refreshdata" && Regex.Match(S(u["why"]) ?? "", @"^it refreshes (\w+), which is not an aggregate or data action of a screen or block \(a Preparation aggregate\)") is { Success: true } m && aggregates.Contains(m.Groups[1].Value);

        static bool AjaxEntry(JsonObject u) => NodeKind(u) == "ajaxrefresh" && (S(u["why"]) ?? "").Contains("Ajax Refresh node", StringComparison.Ordinal)
            || NodeKind(u) == "destination" && (S(u["why"]) ?? "").Contains("ExternalURL", StringComparison.Ordinal);   // it becomes RedirectToURL
        static bool External(JsonObject n) => NodeKind(n) == "destination" && S(n["_ref"]) == "ExternalURL";

        (JsonArray? flow, string? why) ActionFlow(string an, JsonObject a)
        {
            if (a["flow"] is not JsonObject f) return (null, "its flow could not be read from the export");
            var nodes = Objs(f["nodes"]).ToList();
            var unsupported = Objs(f["unsupported"]).ToList();
            if (unsupported.FirstOrDefault(u => !Handled(u)) is { } bad)
                return (null, $"it contains {S(bad["kind"])} ({S(bad["why"]) ?? "unsupported"}) at {S(bad["path"])}");
            if (!Complete(f) && unsupported.Count == 0) return (null, "the export marks its flow as incomplete");
            foreach (var n in nodes)
            {
                var kind = NodeKind(n);
                var nn = S(n["name"]) ?? S(n["kind"]);
                if (!ActionKinds.Contains(kind) && kind is not ("aggregate" or "sql"))   // a query goes into a server action (Merge)
                    return (null, $"it contains a {S(n["kind"])} node ({nn}) that has no client equivalent here");
                if (IsNotify(n) && !block) return (null, $"it calls Notify at {nn}");
                if (kind == "destination" && !External(n) && (S(n["screen"]) is not { Length: > 0 } scr || scr.Contains('.')))
                    return (null, $"its Destination {nn} does not name a screen of this module");
            }
            if (nodes.Any(n => NodeKind(n) == "ajaxrefresh")) nodes = DropRefreshes(nodes, an);
            var result = new JsonArray();
            foreach (var n in nodes) result.Add(NodeKind(n) is "aggregate" or "sql" ? QueryNode(n) : Node(n, an));
            return (result, null);
        }

        static readonly string[] AggregateKeys = ["sources", "joins", "filters", "sorts", "groupBy", "aggregates", "calculated", "groupFilters", "groupSorts", "groupCalculated", "maxRecords", "startIndex", "timeout"];

        // A query copied for a server action or a data action: its expressions rewritten as on the server (Site.X stays), its connector kept.
        JsonObject QueryNode(JsonObject c)
        {
            var keep = serverSide; serverSide = true;
            try
            {
                JsonObject o;
                if (NodeKind(c) == "aggregate")
                {
                    o = new JsonObject { ["kind"] = "aggregate", ["name"] = S(c["name"]) };
                    foreach (var key in AggregateKeys)
                        if (c[key] is { } v) o[key] = RwTree(v, $"the aggregate {S(c["name"])}", "name", "sources", "type", "function", "as", "left", "right");
                }
                else { o = (JsonObject)RwTree(c, $"the node {S(c["name"])}", [.. NameKeys, "sql", "outputs", "_path", "dataType"])!; o.Remove("_path"); o.Remove("next"); }
                if (S(c["next"]) is { } nx) o["next"] = nx;
                return o;
            }
            finally { serverSide = keep; }
        }

        // The record of a query's list when it is one entity or structure (List.Current.<Record>.X), else null (several entities, groups, computed values).
        static string? QueryRecord(JsonObject node) => NodeKind(node) == "sql"
            ? (node["outputs"] as JsonArray is { Count: 1 } so ? S(so[0]) : null)
            : (node["sources"] as JsonArray is { Count: 1 } src && !new[] { "groupBy", "aggregates", "calculated" }.Any(k => node[k] is JsonArray { Count: > 0 }) ? S(src[0])?.Split(' ')[0] : null);

        // The names a query's own expressions start with: its entities and aliases, joined entities, group and computed names.
        static HashSet<string> QueryNames(JsonObject n)
        {
            var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in (n["sources"] as JsonArray ?? []).Concat(n["outputs"] as JsonArray ?? []).Select(x => S(x)).OfType<string>())
                foreach (var w in s.Split(' ', StringSplitOptions.RemoveEmptyEntries)) if (!w.Equals("as", StringComparison.OrdinalIgnoreCase)) own.Add(Leaf(w));
            foreach (var j in Objs(n["joins"])) foreach (var k in new[] { "left", "right" }) if (S(j[k]) is { } e) own.Add(Leaf(e.Split(' ')[0]));
            foreach (var g in Objs(n["groupBy"])) if (S(g["as"]) is { } x) own.Add(x);
            foreach (var g in Objs(n["aggregates"]).Concat(Objs(n["calculated"])).Concat(Objs(n["groupCalculated"]))) if (S(g["name"]) is { } x) own.Add(x);
            if (S(n["dataType"]) is { } dt) own.Add(Leaf(dt));
            return own;
        }

        // Ajax Refresh nodes. The export cannot express them, but names in `_targets` (when the export has them) say which widgets they refresh. A table or
        // list fed by a screen aggregate, or a widget that holds such widgets or shows an aggregate's values, becomes a refreshData node for each of those
        // aggregates; a widget fed by nothing that needs refreshing (Reactive re-renders bound values by itself) removes the node silently; with no `_targets`,
        // or a name that is not found, the node is removed with a Todo. Every default "next" is made explicit first, so changing a node cannot change the path.
        List<JsonObject> DropRefreshes(List<JsonObject> source, string an)
        {
            var nodes = source.Select(n => (JsonObject)n.DeepClone()).ToList();
            static bool Defaults(JsonObject n) => NodeKind(n) is "assign" or "execute" or "message" or "foreach" or "javascript" or "ajaxrefresh";
            string? Following(int index) => nodes.Skip(index + 1).FirstOrDefault(x => NodeKind(x) != "comment") is { } nx ? S(nx["name"]) : null;
            for (var i = 0; i < nodes.Count; i++)
                if (Defaults(nodes[i]) && nodes[i]["next"] is null && Following(i) is { } follow) nodes[i]["next"] = follow;
            foreach (var r in nodes.Where(n => NodeKind(n) == "ajaxrefresh").ToList())
            {
                var rName = S(r["name"])!;
                var target = S(r["next"]) ?? "End";
                var (aggs, unknown, known) = RefreshTargets(r);
                aggs.RemoveAll(a => nodes.Any(x => NodeKind(x) == "refreshdata" && string.Equals(S(x["dataSource"]), a, StringComparison.OrdinalIgnoreCase)));
                if (!known)
                    Todo($"the action {an} had the Ajax Refresh node {rName}, which was removed because the export cannot read which widgets it refreshed (a Reactive aggregate refetches only when its inputs change); if a table or list no longer updates, add a refreshData node for the aggregate behind it");
                else if (unknown.Count > 0)
                    Todo($"the action {an} had the Ajax Refresh node {rName}, whose target {string.Join(", ", unknown)} could not be matched to a widget of this {kindWord.ToLowerInvariant()} that is safe to read; {(aggs.Count > 0 ? "the others became refreshData nodes, " : "the node was removed, ")}so if something no longer updates, add a refreshData node for the aggregate behind it");
                var at = nodes.IndexOf(r);
                var made = aggs.Select((agg, i) => new JsonObject { ["kind"] = "refreshData", ["name"] = aggs.Count == 1 ? rName : $"{rName}_{agg}", ["dataSource"] = agg }).ToList();
                for (var i = 0; i < made.Count; i++) made[i]["next"] = i + 1 < made.Count ? S(made[i + 1]["name"]) : target;
                var entry = made.Count > 0 ? S(made[0]["name"])! : target;
                foreach (var n in nodes)
                {
                    foreach (var key in new[] { "next", "true", "false", "cycle", "otherwise" }) if (S(n[key]) == rName) n[key] = entry;
                    if (n["cases"] is JsonArray cs) foreach (var cse in Objs(cs)) if (S(cse["next"]) == rName) cse["next"] = entry;
                }
                nodes.RemoveAt(at);
                nodes.InsertRange(at, made);
                if (at == 0 && made.Count == 0 && nodes.FindIndex(n => S(n["name"]) == target) is var t and > 0) { var first = nodes[t]; nodes.RemoveAt(t); nodes.Insert(0, first); }
            }
            return nodes;
        }

        // The screen aggregates an Ajax Refresh node refreshes, from its `_targets` {property: name | [names]}: known is false when there are no targets to
        // read. `unknown` lists the names that cannot be decided: not a widget of this element, or a widget that holds a block instance, a table or list
        // whose source is not readable, or one fed by an aggregate that was not built.
        (List<string> aggs, List<string> unknown, bool known) RefreshTargets(JsonObject r)
        {
            var aggs = new List<string>(); var unknown = new List<string>();
            var names = new List<string>();
            if (r["_targets"] is JsonObject t)
                foreach (var (_, v) in t.Where(kv => !kv.Key.Equals("target", StringComparison.OrdinalIgnoreCase)))   // target is the next node
                    if (v is JsonArray a) names.AddRange(a.Select(x => S(x)).Where(x => !Blank(x))!);
                    else if (S(v) is { Length: > 0 } one) names.Add(one);
            if (names.Count == 0) return (aggs, unknown, false);
            foreach (var nm in names.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!widgetByName.TryGetValue(nm, out var w)) { unknown.Add(nm); continue; }
                var found = new List<string>(); var ok = true;
                void Walk(JsonObject x)
                {
                    var kind = WType(x);
                    // A block of this module may hold data of its own; the list and library blocks hold none (ListBlock, UiLibraryMap).
                    if (kind == "blockinstance" && S(x["sourceBlock"]) is var sb && !(UiLibraryMap.IsLibrary(sb ?? "") || Regex.IsMatch(Leaf(sb ?? ""), "^List_(Navigation|Counter|SortColumn)$")))
                        ok = false;
                    if (kind is "tablerecords" or "listrecords")
                    {
                        var src = Prop(x, "source", "sourceRecordList");
                        var head = src is null ? null : Chains(src).FirstOrDefault()?.Split('.')[0];
                        if (src is null || (head is not null && Regex.IsMatch(src.Trim(), @"^\w+\.List$") && !aggregates.Contains(head))) ok = false;
                    }
                    foreach (var text in (x["props"] as JsonObject ?? []).Concat(x["attrs"] as JsonObject ?? []).Concat(x["args"] as JsonObject ?? []).Select(kv => S(kv.Value)))
                        foreach (var c in Chains(text))
                        {
                            var head = c.Split('.')[0];
                            if (aggregates.Contains(head)) found.Add(aggregates.First(g => g.Equals(head, StringComparison.OrdinalIgnoreCase)));
                            else if (tables.TryGetValue(head, out var tsrc) && aggregates.Contains(tsrc.Split('.')[0])) found.Add(tsrc.Split('.')[0]);
                        }
                    foreach (var child in Children(x)) Walk(child);
                }
                Walk(w);
                if (!ok) { unknown.Add(nm); continue; }
                foreach (var g in found) if (!aggs.Contains(g, StringComparer.OrdinalIgnoreCase)) aggs.Add(g);
            }
            return (aggs, unknown, true);
        }

        static readonly string[] Connectors = ["next", "true", "false", "cycle", "otherwise"];

        // One node of a translatable client flow, in the spec's own shape (keys of that kind only, no `_` facts).
        JsonObject Node(JsonObject n, string an)
        {
            var kind = NodeKind(n);
            var at = $"the action {an}";
            var o = new JsonObject();
            void Copy(params string[] keys) { foreach (var k in keys) if (n[k] is { } v && S(v) is not { Length: 0 }) o[k] = v.DeepClone(); }
            void Expr(string key) { if (S(n[key]) is { } s) o[key] = Rw(s, at); }
            void Args()
            {
                if (n["args"] is JsonObject args && args.Count > 0) o["args"] = RwTree(args, at);
            }
            switch (kind)
            {
                case "assign":
                    o["kind"] = "assign"; Copy("name");
                    var map = new JsonObject();
                    foreach (var (k, v) in n["assign"] as JsonObject ?? [])
                    {
                        if (!serverSide && Regex.IsMatch(k, @"^\s*Site\.\w+\s*$"))   // a site property is set on the server only
                        {
                            Todo($"{at} sets the site property {k.Trim()}, which a screen action cannot do in Reactive; set it in a server action that the action calls");
                            map[k] = Rw(S(v), at);
                            continue;
                        }
                        map[Rw(k, at)] = Rw(S(v), at);
                    }
                    o["assign"] = map; Copy("next");
                    break;
                case "if": o["kind"] = "if"; Copy("name"); Expr("condition"); Copy("true", "false"); break;
                case "switch":
                    o["kind"] = "switch"; Copy("name");
                    var cases = new JsonArray();
                    foreach (var c in Objs(n["cases"])) cases.Add(new JsonObject { ["condition"] = Rw(S(c["condition"]), at), ["next"] = S(c["next"]) });
                    o["cases"] = cases; Copy("otherwise");
                    break;
                case "foreach": o["kind"] = "forEach"; Copy("name"); Expr("recordList"); Copy("cycle", "next"); break;
                case "download":   // Reactive downloads from a client action too (the content still comes from the server: an aggregate or a call before it)
                    o["kind"] = "download"; Copy("name"); Expr("fileContent"); Expr("fileName"); Expr("mimeType"); Copy("saveToDisk"); break;
                case "execute": Execute(n, o, at); break;
                case "destination" when External(n):   // Reactive opens an address with a Destination to the External Site (System) RedirectToURL
                    o["kind"] = "destination"; Copy("name"); o["screen"] = "RedirectToURL";
                    o["args"] = new JsonObject { ["URL"] = Rw(S((n["args"] as JsonObject)?["URL"]) ?? "\"\"", at) };
                    break;
                case "destination": o["kind"] = "destination"; Copy("name"); o["screen"] = Leaf(S(n["screen"])!); Args(); break;
                case "exceptionhandler": o["kind"] = "exceptionHandler"; Copy("name", "exception", "logError", "next"); break;   // client actions have handlers too (and Log Error); abort transaction is server only
                case "raiseexception": o["kind"] = "raiseException"; Copy("name", "exception"); Expr("message"); break;
                case "message": o["kind"] = "message"; Copy("name"); Expr("message"); Copy("type", "next"); if (o["type"] is null) o["type"] = "info"; break;
                case "comment": o["kind"] = "comment"; o["text"] = S(n["text"]) ?? ""; break;   // its name is made up (Comment1) and nothing connects to it
                case "javascript":
                    o["kind"] = "javaScript"; Copy("name", "javaScript", "inputs", "outputs"); Args(); Copy("next");
                    if (Flag(n["_async"]) == true) Todo($"{at} has the JavaScript node {S(n["name"])}, which is asynchronous in the original; the spec has no key for that, so set it in Service Studio");
                    break;
                case "end": o["kind"] = "end"; Copy("name"); break;
                case "refreshdata": o["kind"] = "refreshData"; Copy("name", "dataSource", "next"); Args(); break;
            }
            return o;
        }

        // ---------- stored session variables written in a screen action ----------

        // An Assign of a screen action that writes SessionValues.<X> (the rewrite of Session.<X> for a stored variable) writes a screen local
        // Session<X> instead: it is loaded from SessionValues before the Assign, saved with SetSession_<X> after it, and SessionValues is
        // refreshed, so what the screen shows follows.
        void StoreWrites(JsonObject action)
        {
            if (cx.StoreVariables is not { Count: > 0 } || action["flow"] is not JsonArray flow) return;
            foreach (var n in flow.OfType<JsonObject>().Where(x => S(x["kind"]) == "assign").ToList())
            {
                if (n["assign"] is not JsonObject map) continue;
                var written = map.Select(kv => Regex.Match(kv.Key, @"^SessionValues\.(\w+)")).Where(m => m.Success).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (written.Count == 0) continue;
                var name0 = S(n["name"]) ?? "Assign";
                var after = S(n["next"]) ?? (flow.IndexOf(n) + 1 < flow.Count ? S(((JsonObject)flow[flow.IndexOf(n) + 1]!)["name"]) ?? "End" : "End");
                var fixedMap = new JsonObject();
                string Local(string text) => written.Aggregate(text, (t, x) => Regex.Replace(t, @"(?<![\w.])SessionValues\." + Regex.Escape(x) + @"(?!\w)", "Session" + x));
                foreach (var (k, v) in map) fixedMap[Local(k)] = v is JsonValue jv && jv.GetValueKind() == System.Text.Json.JsonValueKind.String ? Local(jv.ToString()) : v?.DeepClone();
                n["assign"] = fixedMap;
                var load = new JsonObject { ["kind"] = "assign", ["name"] = "Load" + name0, ["assign"] = new JsonObject(written.Select(x => KeyValuePair.Create("Session" + x, (JsonNode?)JsonValue.Create($"{SessionValues}.{x}")))), ["next"] = name0 };
                var chain = new List<JsonObject>();
                foreach (var x in written)
                {
                    extraLocals["Session" + x] = new JsonObject { ["name"] = "Session" + x, ["type"] = cx.StoreVariables[x] };
                    varTypes["Session" + x] = cx.StoreVariables[x];
                    chain.Add(new JsonObject { ["kind"] = "execute", ["name"] = $"Save{x}{name0}", ["action"] = $"SetSession_{x}", ["args"] = new JsonObject { ["SessionKey"] = "Client.SessionKey", ["Value"] = "Session" + x } });
                }
                chain.Add(new JsonObject { ["kind"] = "refreshData", ["name"] = "Refresh" + name0, ["dataSource"] = SessionValues });
                for (var i = 0; i < chain.Count; i++) chain[i]["next"] = i + 1 < chain.Count ? S(chain[i + 1]["name"]) : after;
                n["next"] = S(chain[0]["name"]);
                foreach (var other in flow.OfType<JsonObject>())
                {
                    foreach (var key in Connectors) if (S(other[key]) == name0 && !ReferenceEquals(other, n)) other[key] = "Load" + name0;
                    foreach (var cse in Objs(other["cases"])) if (S(cse["next"]) == name0) cse["next"] = "Load" + name0;
                }
                var at = flow.IndexOf(n);
                flow.Insert(at, load);
                for (var i = 0; i < chain.Count; i++) flow.Insert(at + 2 + i, chain[i]);
            }
        }

        // ---------- consecutive server calls become one server action ----------

        readonly List<JsonObject> serverActions = [];   // the merged server actions, hoisted to the spec's serverActions by the plan (_serverActions)
        static readonly string[] NameKeys = ["kind", "name", "next", "true", "false", "cycle", "otherwise", "action", "dataSource", "event", "screen", "exception", "type"];

    }
}

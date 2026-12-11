using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Migrate;

static partial class ScreenTranslator
{
    internal sealed partial class Run
    {
        const string SetOutputs = "SetOutputs";

        string? DataAction(
            List<JsonObject> calls, List<JsonObject> comments, List<JsonObject> logic, JsonArray screenAggs)
        {
            if (DataShape(calls, logic) is { } shape) return shape;
            var graph = new PrepGraph(calls);
            if (calls.Any(
                n =>
                    Connectors.Select(k => S(n[k])).Concat(Objs(n["cases"]).Select(c => S(c["next"])))
                        .Any(t => t is not null && t != "End" && !graph.Has(t))))
                return "a connector names a node that is not in the Preparation";

            if (DataMoves(calls, logic, out var moved, out var refetch, out var written) is { } unmoved) return unmoved;
            if (DataReads(graph, calls, logic, moved, out var outputs, out var reads) is { } unread) return unread;

            var renames = DataRenames(graph, written, outputs, out var taken);
            var hasOutputs = outputs.Count > 0;
            var mark =
                (
                    todo: todo.Count,
                    actions: entityActions.Count,
                    server: new SortedDictionary<string, (string, string)>(
                        serverValues, StringComparer.OrdinalIgnoreCase));
            var an = UniqueAction("Preparation");
            var flow = DataNodes(graph, calls, moved, renames, hasOutputs, taken, an);
            if (daProblem is { } problem)
            {
                todo.RemoveRange(mark.todo, todo.Count - mark.todo);
                entityActions.RemoveRange(mark.actions, entityActions.Count - mark.actions);
                serverValues.Clear(); foreach (var (k, v) in mark.server) serverValues[k] = v;
                actionNames.Remove(an);
                return problem;
            }
            DataPublish(flow, comments, outputs, reads, renames, an, hasOutputs);
            DataBackOnScreen(screenAggs, moved, refetch, renames, an);
            return null;
        }

        static string? DataShape(List<JsonObject> calls, List<JsonObject> logic)
        {
            var bad = logic.Where(n => !DataKinds.Contains(NodeKind(n))).ToList();
            if (bad.Count > 0)
                return $"{Summary(bad)} cannot run in a data action, which runs on the server and cannot navigate or show a message";
            foreach (var x in logic.Where(n => NodeKind(n) == "execute"))
            {
                var act = S(x["action"]) ?? S(x["_ref"]) ?? "";
                if (IsNotify(x) || Leaf(act).Equals("Feedback_Message", StringComparison.OrdinalIgnoreCase)
                    || (UiLibraryMap.IsLibrary(act) || !act.Contains('.'))
                        && UiLibraryMap.Action(
                            act.Contains('.') ? act : "RichWidgets." + Leaf(act)) is { ReactiveKind: "clientAction" })
                    return $"it calls {act}, which runs in the browser";
            }
            var names = calls.Select(n => S(n["name"])).ToList();
            if (names.Any(Blank) || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
                return "its nodes have no unique names";
            return null;
        }

        static HashSet<string> RootsIn(IEnumerable<string> texts, HashSet<string> among) =>
            texts.SelectMany(Chains).Select(Root).Where(among.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // What the logic assigns, which aggregates go into the data action, and which stay but refetch after it.
        string? DataMoves(
            List<JsonObject> calls,
            List<JsonObject> logic,
            out HashSet<string> moved,
            out List<string> refetch,
            out HashSet<string> written)
        {
            moved = []; refetch = []; written = [];
            var aggNames =
                calls.Where(n => NodeKind(n) == "aggregate").Select(n => S(n["name"])!)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var logicNames = logic.Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Locals and inputs the logic assigns; Session.X cannot be written from a data action.
            var targets =
                logic.Where(n => NodeKind(n) == "assign")
                    .SelectMany(n => (n["assign"] as JsonObject ?? []).Select(kv => Chains(kv.Key).FirstOrDefault()))
                    .OfType<string>().Select(Root).ToList();
            if (targets.FirstOrDefault(t => t.StartsWith("Session.", StringComparison.OrdinalIgnoreCase)) is { } sw)
                return $"it sets {sw}, which a data action cannot";
            if (targets.FirstOrDefault(
                t => !varTypes.ContainsKey(t) && !t.Equals("Site", StringComparison.OrdinalIgnoreCase)) is { } unknown)
                return $"it assigns {unknown}, which is not an input or local of the screen";
            var wrote = targets.Where(varTypes.ContainsKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // The aggregates that go in: read by the logic, or reading a node's output. The others stay; one that reads
            // an assigned local refetches after.
            var goes = RootsIn(logic.SelectMany(n => Texts(n)), aggNames);
            var refetches = new List<string>();
            foreach (var a in calls.Where(n => NodeKind(n) == "aggregate" && !goes.Contains(S(n["name"])!)))
            {
                var roots =
                    AggregateExprs(a).SelectMany(Chains).Select(Root).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (roots.Any(logicNames.Contains)) goes.Add(S(a["name"])!);
                else if (roots.Any(wrote.Contains)) refetches.Add(S(a["name"])!);
            }
            (moved, refetch, written) = (goes, refetches, wrote);
            foreach (var m in goes)
            {
                if (paging.Values.Any(p => p.Agg.Equals(m, StringComparison.OrdinalIgnoreCase))
                    || sorting.Values.Any(s => s.Agg.Equals(m, StringComparison.OrdinalIgnoreCase)))
                    return $"the aggregate {m} pages or sorts a list and its logic reads it";
                if (afterFills.Any(f => f.agg.Equals(m, StringComparison.OrdinalIgnoreCase))
                    || forms.Values.Any(f => f.StartsWith(m + ".", StringComparison.OrdinalIgnoreCase)))
                    return $"a form shows a record of the aggregate {m}, which its logic reads";
            }
            return null;
        }

        // What the screen reads of the nodes that go in: every text outside the Preparation, and the aggregates that
        // stay.
        string? DataReads(PrepGraph graph, List<JsonObject> calls, List<JsonObject> logic, HashSet<string> moved,
            out List<(string Name, string Type, string Value)> outputs,
                out Dictionary<string, (string Kind, string Record)> reads)
        {
            var logicNames = logic.Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var outside = Texts(el["widgets"]).Concat(Texts(el["actions"])).Concat(S(el["title"]) is { } tt ? [tt] : [])
                .Concat(
                    calls.Where(n => NodeKind(n) == "aggregate" && !moved.Contains(S(n["name"])!))
                        .SelectMany(n => AggregateExprs(n)));
            var inside = moved.Concat(logicNames).ToHashSet(StringComparer.OrdinalIgnoreCase);
            outputs = [];
            reads = new Dictionary<string, (string Kind, string Record)>(StringComparer.OrdinalIgnoreCase);
            foreach (var chain in outside.SelectMany(Chains).Where(c => inside.Contains(c.Split('.')[0]))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList())
            {
                var parts = chain.Split('.');
                var node = graph[parts[0]];
                var nn = S(node["name"])!;
                switch (NodeKind(node))
                {
                    case "aggregate" or "sql":
                        if (parts.Length < 2) continue;
                        var record = QueryRecord(node);
                        if (record is null)
                            return $"the screen reads {nn}, whose records hold several entities or computed values, which a data action output cannot hold";
                        reads[nn] = ("query", record);
                        if (parts[1].Equals("List", StringComparison.OrdinalIgnoreCase)
                            && !outputs.Any(o => o.Name.Equals(nn + "List", StringComparison.OrdinalIgnoreCase)))
                            outputs.Add((nn + "List", "List of " + record, nn + ".List"));
                        else if (parts[1].Equals("Count", StringComparison.OrdinalIgnoreCase)
                            && NodeKind(node) == "aggregate"
                            && !outputs.Any(o => o.Name.Equals(nn + "Count", StringComparison.OrdinalIgnoreCase)))
                            outputs.Add((nn + "Count", "Long Integer", nn + ".Count"));
                        else if (!parts[1].Equals("List", StringComparison.OrdinalIgnoreCase)
                            && !parts[1].Equals("Count", StringComparison.OrdinalIgnoreCase))
                            return $"the screen reads {chain}, which a data action output does not give";
                        break;
                    case "execute":
                        if (parts.Length < 2) continue;
                        var act = S(node["action"]) ?? S(node["_ref"]) ?? "";
                        if (cx.ServerOutputs?.GetValueOrDefault(act)?.FirstOrDefault(
                            kv =>
                                kv.Key.Equals(
                                    parts[1],
                                    StringComparison.OrdinalIgnoreCase)) is not { Key: { } ok, Value: { } type })
                            return $"the screen reads {chain}, an output of {act} whose type is not known here";
                        reads[nn] = ("call", "");
                        if (!outputs.Any(o => o.Name.Equals($"{nn}_{ok}", StringComparison.OrdinalIgnoreCase)))
                            outputs.Add(($"{nn}_{ok}", type, $"{nn}.{ok}"));
                        break;
                    default: return $"the screen reads {chain}, a node of the Preparation";
                }
            }
            return null;
        }

        // What a local or input the logic assigns is called in the data action: <Name>Value, or a numbered variant when
        // that is taken. taken collects every name the data action's nodes and outputs use.
        Dictionary<string, string> DataRenames(
            PrepGraph graph,
            HashSet<string> written,
            List<(string Name, string Type, string Value)> outputs,
            out HashSet<string> taken)
        {
            taken =
                new HashSet<string>(
                    varTypes.Keys.Concat(graph.Names).Concat(outputs.Select(o => o.Name)),
                    StringComparer.OrdinalIgnoreCase);
            var renames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in written.Order(StringComparer.OrdinalIgnoreCase))
            {
                var r = w + "Value";
                for (var i = 2; !taken.Add(r); i++) r = w + "Value" + i;
                renames[w] = r;
            }
            return renames;
        }

        // The data action's nodes: the start values of what the logic writes, then the nodes (connectors made explicit,
        // around the aggregates that stay). The caller adds the outputs the screen reads, then End.
        JsonArray DataNodes(
            PrepGraph graph,
            List<JsonObject> calls,
            HashSet<string> moved,
            Dictionary<string, string> renames,
            bool hasOutputs,
            HashSet<string> taken,
            string an)
        {
            string Resolve(string t)
            {
                for (var g = 0; g < 200 && t != "End" && NodeKind(graph[t]) == "aggregate" && !moved.Contains(t); g++)
                    t = S(graph[t]["next"]) ?? graph.Implicit(graph[t]);
                return t;
            }
            string To(string? t, JsonObject n)
            {
                t = Resolve(t ?? graph.Implicit(n));
                return t == "End" && hasOutputs ? SetOutputs : t == "End" ? "End" : S(graph[t]["name"])!;
            }
            var entry = Resolve(graph.Start);
            var flow = new JsonArray();
            if (renames.Count > 0)
                flow.Add(new JsonObject
                {
                    ["kind"] = "assign",
                    ["name"] = UniqueIn(taken, "Start" + "Values"),
                    ["assign"] =
                        new JsonObject(
                            renames.Select(kv => KeyValuePair.Create(kv.Value, (JsonNode?)JsonValue.Create(kv.Key)))),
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
                            o =
                                (JsonObject)RwTree(
                                    c,
                                    $"the node {S(c["name"])}",
                                    [.. NameKeys, "sql", "outputs", "_path", "dataType"])!;
                            o.Remove("_path");
                            o["next"] = To(S(c["next"]), c);
                            break;
                        default:
                            switch (NodeKind(c))
                            {
                                case "if": c["true"] = To(S(c["true"]), c); c["false"] = To(S(c["false"]), c); break;
                                case "switch":
                                    foreach (var cs in Objs(c["cases"])) cs["next"] = To(S(cs["next"]), c);
                                    c["otherwise"] = To(S(c["otherwise"]), c);
                                    break;
                                case "foreach":
                                    c["cycle"] = To(S(c["cycle"]), c);
                                    c["next"] = To(S(c["next"]), c);
                                    break;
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

        // The data action itself: the outputs the screen reads at the end of the flow, the comments, and the action
        // with its outputs.
        void DataPublish(
            JsonArray flow,
            List<JsonObject> comments,
            List<(string Name, string Type, string Value)> outputs,
            Dictionary<string, (string Kind, string Record)> reads,
                Dictionary<string, string> renames,
                string an,
                bool hasOutputs)
        {
            if (hasOutputs)
                flow.Add(
                    new JsonObject
                    {
                        ["kind"] = "assign",
                        ["name"] = SetOutputs,
                        ["assign"] =
                            new JsonObject(
                                outputs.Select(o => KeyValuePair.Create(o.Name, (JsonNode?)JsonValue.Create(o.Value)))),
                        ["next"] = "End"
                    });
            foreach (var cm in comments)
                flow.Add(new JsonObject { ["kind"] = "comment", ["text"] = S(cm["text"]) ?? "" });
            var outs =
                renames.Select(kv => (Name: kv.Value, Type: varTypes[kv.Key]))
                    .Concat(outputs.Select(o => (o.Name, o.Type)));
            prepName = an;
            prepAction = new JsonObject
            {
                ["name"] = an,
                ["description"] =
                    "The Preparation of the Traditional screen, on the server in one request (oml migrate).",
                ["outputs"] =
                    new JsonArray(
                        outs.Select(o => (JsonNode?)new JsonObject { ["name"] = o.Name, ["type"] = o.Type }).ToArray()),
                ["flow"] = flow,
            };
            foreach (var (k, v) in reads) prepReads[k] = v;
        }

        // Back on the screen: the moved aggregates go, the locals take the values, the aggregates that read them fetch
        // again.
        void DataBackOnScreen(
            JsonArray screenAggs,
            HashSet<string> moved,
            List<string> refetch,
            Dictionary<string, string> renames,
            string an)
        {
            foreach (var a in screenAggs.OfType<JsonObject>().Where(a => moved.Contains(S(a["name"]) ?? "")).ToList())
                screenAggs.Remove(a);
            foreach (var m in moved) { aggregates.Remove(m); aggDefs.Remove(m); }
            if (renames.Count > 0 || refetch.Count > 0)
            {
                var hflow = new JsonArray();
                var steps = new List<JsonObject>();
                if (renames.Count > 0)
                    steps.Add(
                        new JsonObject
                        {
                            ["kind"] = "assign",
                            ["name"] = "TakeValues",
                            ["assign"] =
                                new JsonObject(
                                    renames.Select(
                                        kv =>
                                            KeyValuePair.Create(
                                                kv.Key, (JsonNode?)JsonValue.Create($"{an}.{kv.Value}"))))
                        });
                foreach (var r in refetch)
                {
                    steps.Add(
                        new JsonObject { ["kind"] = "refreshData", ["name"] = "Refresh" + r, ["dataSource"] = r });
                    if (screenAggs.OfType<JsonObject>()
                        .FirstOrDefault(
                            a => string.Equals(S(a["name"]), r, StringComparison.OrdinalIgnoreCase)) is { } sa)
                        sa["fetch"] = "onDemand";
                }
                for (var i = 0; i < steps.Count; i++)
                {
                    steps[i]["next"] = i + 1 < steps.Count ? S(steps[i + 1]["name"]) : "End";
                    hflow.Add(steps[i]);
                }
                prepHandler = new JsonObject { ["name"] = UniqueAction(an + "OnAfterFetch"), ["flow"] = hflow };
                prepAction!["onAfterFetch"] = S(prepHandler["name"]);
            }
        }
    }
}

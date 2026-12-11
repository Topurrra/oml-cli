using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Migrate;

static partial class ScreenTranslator
{
    internal sealed partial class Run
    {
        static readonly string[] LiftKinds = ["assign", "if", "switch", "execute", "destination", "raiseexception"];

        string UniqueAction(string baseName)
        {
            var u = baseName;
            for (var i = 2; actionNames.Contains(u); i++) u = baseName + i;
            actionNames.Add(u);
            return u;
        }

        // The Preparation has logic besides its aggregates. Returns null when the logic was lifted, else why it was not
        // (the caller says so). Reactive aggregates fetch on their own, so the logic cannot run "between" them as in
        // Traditional. The nodes that read no aggregate and come before the first one that does go to onInitialize; the
        // rest go to the onAfterFetch of the ONE aggregate they all read. Anything that would need more than that (two
        // aggregates read, SQL, an order that matters because a node writes what a filter reads, a branch that sends
        // some paths around the aggregates, a flow that cannot be cut cleanly in two) is not translated: a wrong order
        // is worse than a Todo.
        string? Lift(List<JsonObject> calls, List<JsonObject> comments, List<JsonObject> logic)
        {
            if (LiftShape(calls, logic) is { } shape) return shape;
            var graph = new PrepGraph(calls);
            if (LiftReach(graph, calls, logic, out var entry) is { } unreached) return unreached;
            if (LiftOrder(calls, logic, out var writes) is { } clash) return clash;
            if (LiftSplit(graph, calls, logic, entry, out var split) is { } uncut) return uncut;

            // Proven: build the client actions. Every connector is made explicit (through the removed aggregates) and
            // one that leaves the group says End.
            if (split.A.Count > 0)
            {
                inInitialize = true;
                initAction = LiftFlow(graph, UniqueAction("OnInitialize"), split.A, entry, split.InA);
                inInitialize = false;
            }
            if (split.B.Count > 0)
                afterFetch[split.Target!] =
                    LiftFlow(graph, UniqueAction(split.Target + "OnAfterFetch"), split.B, split.BEntry!, split.InB);
            // Comments of the Preparation go to the first handler, after its nodes.
            if ((initAction ?? afterFetch.GetValueOrDefault(split.Target ?? "")) is { } home
                && home["flow"] is JsonArray hf)
                foreach (var cm in comments)
                    hf.Add(new JsonObject { ["kind"] = "comment", ["text"] = S(cm["text"]) ?? "" });
            foreach (var w in writes) prepWrites.Add(w);
            var calling =
                logic.Where(
                    n =>
                        NodeKind(n) == "execute"
                        && !Leaf(S(n["action"]) ?? S(n["_ref"]) ?? "")
                            .Equals("Feedback_Message", StringComparison.OrdinalIgnoreCase)).Select(n => S(n["name"]))
                            .ToList();
            if (calling.Count > 0)
            {
                var homes = new[]
                {
                    initAction is null ? null : $"the client action {S(initAction["name"])} (onInitialize, runs once)",
                    split.B.Count == 0 ? null
                        : $"the client action {S(afterFetch[split.Target!]["name"])} (onAfterFetch of {split.Target}, runs after every fetch)"
                }.Where(x => x is not null);
                Todo(
                    $"its Preparation logic became {string.Join(" and ", homes)} and calls server actions ({string.Join(", ", calling)}): each call costs a request, so these are candidates for a data action");
            }
            return null;
        }

        static string? LiftShape(List<JsonObject> calls, List<JsonObject> logic)
        {
            var bad = logic.Where(n => !LiftKinds.Contains(NodeKind(n))).ToList();
            if (bad.Count > 0)
                return $"{Summary(bad)} cannot be client logic here"
                    + (bad.Any(n => NodeKind(n) == "sql") ? " (a SQL node needs a server action)" : "");
            var names = calls.Select(n => S(n["name"])).ToList();
            if (names.Any(Blank) || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
                return "its nodes have no unique names";
            foreach (var d in logic.Where(n => NodeKind(n) == "destination"))
                // an External URL is RedirectToURL
                if (!External(d) && (S(d["screen"]) is not { Length: > 0 } scr || scr.Contains('.')))
                    return $"its Destination {S(d["name"])} does not name a screen of this module";
            return null;
        }

        // The Preparation's nodes in export order, with the connectors that name no target resolved to the next node.
        sealed class PrepGraph
        {
            readonly List<string> order;
            readonly Dictionary<string, JsonObject> byName;

            public PrepGraph(List<JsonObject> calls)
            {
                byName = calls.ToDictionary(n => S(n["name"])!, StringComparer.OrdinalIgnoreCase);
                order = calls.Select(n => S(n["name"])!).ToList();
            }

            public string Start => order[0];
            public IReadOnlyList<string> Names => order;
            public JsonObject this[string name] => byName[name];
            public bool Has(string name) => byName.ContainsKey(name);

            public string Implicit(JsonObject n)
            {
                var i = order.FindIndex(x => x.Equals(S(n["name"]), StringComparison.OrdinalIgnoreCase));
                return i + 1 < order.Count ? order[i + 1] : "End";
            }

            public List<string> Succ(JsonObject n) => NodeKind(n) switch
            {
                "if" => [S(n["true"]) ?? "End", S(n["false"]) ?? "End"],
                "switch" => Objs(n["cases"]).Select(c => S(c["next"]) ?? "End").Append(S(n["otherwise"]) ?? "End")
                    .ToList(),
                "destination" or "raiseexception" => [],
                _ => [S(n["next"]) ?? Implicit(n)],
            };

            public string Resolve(string t)
            {
                for (var g = 0; g < 200 && t != "End" && NodeKind(byName[t]) == "aggregate"; g++)
                    t = Succ(byName[t])[0];
                return t;
            }
        }

        // Every connector leads to a node, the first logic node exists, every logic node is reached, and every
        // aggregate sits on every path.
        static string? LiftReach(PrepGraph graph, List<JsonObject> calls, List<JsonObject> logic, out string entry)
        {
            entry = "End";
            if (calls.SelectMany(graph.Succ).Any(t => t != "End" && !graph.Has(t)))
                return "a connector names a node that is not in the Preparation";
            entry = graph.Resolve(graph.Start);
            if (entry == "End") return "no logic node is reached";

            var reach = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var todo = new Stack<string>();
            todo.Push(entry);
            while (todo.Count > 0)
            {
                var t = todo.Pop();
                if (t == "End" || !reach.Add(t)) continue;
                foreach (var x in graph.Succ(graph[t])) todo.Push(graph.Resolve(x));
            }
            if (logic.FirstOrDefault(n => !reach.Contains(S(n["name"])!)) is { } lost)
                return $"the node {S(lost["name"])} is not reached";

            // An aggregate on only some paths would be fetched on all of them in Reactive.
            foreach (var g in calls.Where(n => NodeKind(n) == "aggregate"))
            {
                var gn = S(g["name"])!;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { gn };
                var stack = new Stack<string>();
                stack.Push(graph.Start);
                var end = false;
                while (stack.Count > 0)
                {
                    var t = stack.Pop(); if (t == "End")
                    {
                        end = true;
                        break;
                    }
                    if (!seen.Add(t)) continue; foreach (var x in graph.Succ(graph[t])) stack.Push(x);
                }
                if (end)
                    return $"the aggregate {gn} is not on every path of the Preparation, and a Reactive aggregate always fetches";
            }
            return null;
        }

        // What the aggregates read must not change under them, nor come from a node of the logic. Gives the roots the
        // logic assigns.
        static string? LiftOrder(List<JsonObject> calls, List<JsonObject> logic, out HashSet<string> writes)
        {
            var logicNames = logic.Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var filterRoots =
                calls.Where(n => NodeKind(n) == "aggregate").SelectMany(n => AggregateExprs(n)).SelectMany(Chains)
                    .Select(Root).ToHashSet(StringComparer.OrdinalIgnoreCase);
            writes =
                logic.Where(n => NodeKind(n) == "assign")
                    .SelectMany(n => (n["assign"] as JsonObject ?? []).Select(kv => Chains(kv.Key).FirstOrDefault()))
                    .Where(c => c is not null).Select(c => Root(c!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (writes.FirstOrDefault(filterRoots.Contains) is { } clash)
                return $"it assigns {clash}, which an aggregate reads in its filter or sort, so the order of the assignment and the fetch matters";
            if (logicNames.FirstOrDefault(x => filterRoots.Contains(x)) is { } fromNode)
                return $"an aggregate reads the output of the node {fromNode}";
            return null;
        }

        static HashSet<string> ReadsOf(IEnumerable<JsonObject> group, HashSet<string> among) =>
            group.SelectMany(NodeExprs).SelectMany(Chains).Select(c => c.Split('.')[0]).Where(among.Contains)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The logic before the first node that reads an aggregate (A, onInitialize) and the rest (B, the onAfterFetch
        // of the one aggregate it reads).
        sealed record LiftGroups(
            List<JsonObject> A,
            List<JsonObject> B,
            HashSet<string> InA,
            HashSet<string> InB,
            string? BEntry,
            string? Target);

        static string? LiftSplit(
            PrepGraph graph, List<JsonObject> calls, List<JsonObject> logic, string entry, out LiftGroups split)
        {
            var aggNames =
                calls.Where(n => NodeKind(n) == "aggregate").Select(n => S(n["name"])!)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var first = logic.FindIndex(n => ReadsOf([n], aggNames).Count > 0);
            var groupA = first < 0 ? logic : logic.Take(first).ToList();
            var groupB = first < 0 ? [] : logic.Skip(first).ToList();
            var inA = groupA.Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var inB = groupB.Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string? bEntry = null; string? target = null;
            split = new LiftGroups(groupA, groupB, inA, inB, null, null);
            if (groupB.Count > 0)
            {
                var read = ReadsOf(groupB, aggNames);
                if (read.Count != 1)
                    return $"the nodes after the first aggregate read {read.Count} aggregates ({string.Join(", ", read.Order(StringComparer.OrdinalIgnoreCase))}) and a handler belongs to one";
                target = read.First();
                if (groupB.SelectMany(NodeExprs).SelectMany(Chains).Select(c => c.Split('.')[0])
                    .FirstOrDefault(inA.Contains) is { } crossed)
                    return $"the nodes after the first aggregate read the output of {crossed}, which runs earlier";
                if (groupB.Any(n => graph.Succ(n).Select(graph.Resolve).Any(inA.Contains)))
                    return "the flow goes back from the nodes that read an aggregate to the ones that do not";
                if (groupA.Count > 0)
                {
                    if (!inA.Contains(entry))
                        return "the Preparation starts with a node that reads an aggregate, after others that do not";
                    if (groupA.Any(n => NodeKind(n) is "destination" or "raiseexception"))
                        return "a path of the nodes before the first aggregate ends in a Destination or Raise Exception, so the later nodes would not always run";
                    var exits =
                        groupA.SelectMany(n => graph.Succ(n).Select(graph.Resolve)).Where(t => !inA.Contains(t))
                            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (exits.Count != 1 || !inB.Contains(exits[0]))
                        return "the nodes before the first aggregate do not all lead into the same node after it, so the flow cannot be cut in two";
                    bEntry = exits[0];
                }
                else bEntry = entry;
            }
            else if (!inA.Contains(entry)) return "no logic node is reached";
            split = new LiftGroups(groupA, groupB, inA, inB, bEntry, target);
            return null;
        }

        JsonObject LiftFlow(
            PrepGraph graph, string actionName, List<JsonObject> group, string groupEntry, HashSet<string> members)
        {
            string To(string t)
            {
                t = t == "End" ? t : graph.Resolve(t);
                return t != "End" && members.Contains(t) ? S(graph[t]["name"])! : "End";
            }
            var flow = new JsonArray();
            foreach (var n in group.OrderBy(
                n => S(n["name"])!.Equals(groupEntry, StringComparison.OrdinalIgnoreCase) ? 0 : 1))
            {
                var c = (JsonObject)n.DeepClone();
                switch (NodeKind(c))
                {
                    case "if": c["true"] = To(S(c["true"]) ?? "End"); c["false"] = To(S(c["false"]) ?? "End"); break;
                    case "switch":
                        foreach (var cs in Objs(c["cases"])) cs["next"] = To(S(cs["next"]) ?? "End");
                        c["otherwise"] = To(S(c["otherwise"]) ?? "End"); break;
                    case "destination" or "raiseexception": break;
                    default: c["next"] = To(S(c["next"]) ?? graph.Implicit(n)); break;
                }
                flow.Add(Node(c, actionName));
            }
            return new JsonObject { ["name"] = actionName, ["flow"] = flow };
        }
    }
}

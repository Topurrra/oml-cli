using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Migrate;

static partial class ScreenTranslator
{
    internal sealed partial class Run
    {
        // A Traditional screen action ran its server calls in one request and one transaction; a Reactive client action
        // that calls server actions one after another pays a request for each and commits each on its own. Two or more
        // calls in a row (each reached only from the one before) become one server action, as Service Studio's
        // converter does. A query (aggregate or SQL) cannot run in the browser at all, so it goes into a server action
        // even alone, with the calls next to it. Its inputs are the screen and action variables the nodes read (by name
        // and type), and outputs of calls that ran before (<Node>_<Output>); its outputs are what later nodes read:
        // <Node>_<Output> of a call, <Query>_List (List of the query's one entity or structure: List.Current.<Entity>.X
        // becomes .Current.X) and <Query>_Count. It starts with the screen's access check, because a server action that
        // a screen calls is a public endpoint. A run of calls that reads anything else (a widget, an aggregate of the
        // screen, a client variable) stays as it is. The Assigns and Ifs (and Switches) between the server nodes go in
        // too, as the converter keeps a Traditional action's server logic in one place: the run is a part of the flow
        // with one way in and one way out, and a variable it assigns comes back as the output <Var>Value, which the
        // client action copies into the variable after the call. Returns null, or why a query could not be moved (the
        // caller makes a stub).
        string? Merge(JsonObject action)
        {
            if (action["flow"] is not JsonArray flow) return null;
            var outs = cx.ServerOutputs ?? new Dictionary<string, IReadOnlyDictionary<string, string>>();
            var an = S(action["name"]) ?? "Action";
            var nodes = flow.OfType<JsonObject>().ToList();
            var real = nodes.Where(n => S(n["kind"]) != "comment").ToList();
            string NextOf(JsonObject n) =>
                S(n["next"])
                ?? (real.IndexOf(n) + 1 < real.Count ? S(real[real.IndexOf(n) + 1]["name"]) ?? "End" : "End");
            IEnumerable<string> Targets(JsonObject n)
            {
                switch (S(n["kind"]))
                {
                    case "if": yield return S(n["true"]) ?? "End"; yield return S(n["false"]) ?? "End"; break;
                    case "switch":
                        foreach (var c in Objs(n["cases"])) yield return S(c["next"]) ?? "End";
                        yield return S(n["otherwise"]) ?? "End";
                        break;
                    case "forEach": yield return S(n["cycle"]) ?? "End"; yield return NextOf(n); break;
                    case "destination" or "raiseException" or "download" or "end": break;
                    default: yield return NextOf(n); break;
                }
            }
            bool IsServer(JsonObject n) =>
                IsQuery(n) || S(n["kind"]) == "execute" && S(n["name"]) is not null && S(n["action"]) is { } a
                && outs.ContainsKey(a);
            if (!real.Any(IsServer)) return null;
            var preds = new Dictionary<string, List<JsonObject>>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in real) foreach (var t in Targets(n))
            {
                if (!preds.TryGetValue(t, out var l)) preds[t] = l = [];
                l.Add(n);
            }
            var byName =
                real.Where(n => S(n["name"]) is not null).GroupBy(n => S(n["name"])!, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in Objs(action["inputs"]).Concat(Objs(action["outputs"])).Concat(Objs(action["locals"])))
                if (S(v["name"]) is { } vn) inputs[vn] = S(v["type"]) ?? "Text";
            // call -> outputs of the server actions made here
            var made = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            var used = new HashSet<JsonObject>(ReferenceEqualityComparer.Instance);
            var count = 0;
            string? why = null;
            // An Assign joins when every target is a variable of the action or the screen; an If or a Switch always
            // (its reads are checked like any node's).
            bool IsLogic(JsonObject n) => S(n["kind"]) switch
            {
                "if" or "switch" => true,
                "assign" => n["assign"] is JsonObject m && m.Count > 0
                    && m.All(kv => AssignRoot(kv.Key) is { } r && (inputs.ContainsKey(r) || varTypes.ContainsKey(r))),
                _ => false,
            };
            HashSet<string> NamesOf(IEnumerable<JsonObject> ns) =>
                ns.Select(x => S(x["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int Exits(List<JsonObject> part)
            {
                var names = NamesOf(part);
                return part.SelectMany(Targets).Where(t => !names.Contains(t))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Count();
            }
            foreach (var start in real.ToList())
            {
                if (used.Contains(start) || S(start["name"]) is not { } startName
                    || !(IsServer(start) || S(start["kind"]) is "if" or "switch")) continue;
                if (!IsServer(start)
                    && NodeReads(start, [], NamesOf([start]), real, inputs, outs, made, new RunReads()) is not null)
                    continue;
                // Grow: a node joins when the run reaches it, every node that leads to it is in the run, and the server
                // can read what it reads.
                var run = new List<JsonObject> { start };
                for (var grew = true; grew;)
                {
                    grew = false;
                    foreach (var t in run.SelectMany(Targets).ToList())
                    {
                        if (t == "End" || !byName.TryGetValue(t, out var nn) || run.Contains(nn) || used.Contains(nn)
                            || !(IsServer(nn) || IsLogic(nn))) continue;
                        if (preds.GetValueOrDefault(t)?.All(run.Contains) != true) continue;
                        if (NodeReads(
                            nn,
                            run,
                            NamesOf(run.Append(nn)),
                            real,
                            inputs,
                            outs,
                            made,
                            new RunReads()) is not null) continue;
                        run.Add(nn); grew = true;
                    }
                }
                // The longest part with one way out, without the logic after its last server node.
                while (run.Count > 1 && Exits(run) != 1) run.RemoveAt(run.Count - 1);
                while (run.Count > 1 && !IsServer(run[^1]) && Exits(run[..^1]) == 1) run.RemoveAt(run.Count - 1);
                if (run.Count(IsServer) < 2 && !run.Any(IsQuery)) continue;
                var after = run.SelectMany(Targets).First(t => !NamesOf(run).Contains(t));
                foreach (var n in run) used.Add(n);
                if (MergeRun(an, flow, real, run, inputs, outs, made, NextOf, after, ++count) is { } no)
                {
                    count--;
                    if (run.Any(IsQuery)) why ??= no;
                }
            }
            return why;
        }

        static bool IsQuery(JsonObject n) => S(n["kind"]) is "aggregate" or "sql" && S(n["name"]) is not null;

        // The name from -> to in an expression, outside its string literals ("Left: " + Left -> "Left: " + LeftValue)
        // and not after a dot.
        static string RenameOutsideStrings(string text, string from, string to) =>
            string.Concat(Regex.Split(text, "(\"(?:[^\"]|\"\")*\")").Select(part => part.StartsWith('"') ? part
                : Regex.Replace(
                    part,
                    @"(?<![\w.])" + Regex.Escape(from) + @"(?!\w)",
                    to,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)));

        // The variable an assignment target writes: Total, or Order of Order.Total; null for anything else (an indexed
        // list, a call).
        static string? AssignRoot(string target) =>
            Regex.Match(target, @"^\s*(\w+)(?:\.\w+)*\s*$") is { Success: true } m ? m.Groups[1].Value : null;

        // What a merged server action needs for its nodes: its inputs, the argument that fills each one, the client
        // variables among them, and the outputs of calls before the run that it reads (<Node>_<Output>).
        sealed class RunReads
        {
            public readonly SortedDictionary<string, string> Inputs = new(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, string> Args = new(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> ClientInputs = new(StringComparer.OrdinalIgnoreCase);
            public readonly List<(string node, string output, string input)> NodeInputs = [];
        }

        // Whether a server action can read what one node reads, given the run's nodes before it (before) and all of its
        // nodes (runNames): null when it can (and what it needs is added to r), else why not.
        string? NodeReads(
            JsonObject n,
            IReadOnlyList<JsonObject> before,
            HashSet<string> runNames,
            List<JsonObject> real,
            Dictionary<string, string> actionVars,
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> outs,
                Dictionary<string, IReadOnlyDictionary<string, string>> made,
                RunReads r)
        {
            var serverRoots = new[] { "Entities", "Site", "Roles", "Resources", "True", "False" };
            // The output of a call before the run: one of a server action's (known types) or of a server action made
            // here.
            (string Name, string Type)? Earlier(string node, string output)
            {
                IReadOnlyDictionary<string, string>? sig = made.GetValueOrDefault(node);
                if (sig is null
                    && real.FirstOrDefault(
                        x =>
                            S(x["kind"]) == "execute"
                            && string.Equals(S(x["name"]), node, StringComparison.OrdinalIgnoreCase)) is { } ex
                            && S(ex["action"]) is { } act) sig = outs.GetValueOrDefault(act);
                return sig?.FirstOrDefault(
                    kv => kv.Key.Equals(output, StringComparison.OrdinalIgnoreCase)) is { Key: { } k, Value: { } t }
                        ? (k, t) : null;
            }
            var own = IsQuery(n) ? QueryNames(n) : null;
            foreach (var text in own is not null ? Texts(n) : Strings(n))
                foreach (var chain in Chains(text))
                {
                    var root = chain.Split('.')[0];
                    // a function call
                    if (Regex.IsMatch(text, @"(?<![\w.])" + Regex.Escape(chain) + @"\s*\(")) continue;
                    if (serverRoots.Contains(root, StringComparer.OrdinalIgnoreCase) || own?.Contains(root) == true)
                        continue;
                    if (runNames.Contains(root))
                    {
                        if (!before.Any(x => string.Equals(S(x["name"]), root, StringComparison.OrdinalIgnoreCase)))
                            return $"{S(n["name"])} reads {root}, which runs after it";
                        continue;
                    }
                    if (actionVars.TryGetValue(root, out var t) || varTypes.TryGetValue(root, out t))
                    {
                        r.Inputs[root] = t;
                        r.Args[root] = root;
                        continue;
                    }
                    // A client variable reaches the server action as an input of its name (Client.X -> X).
                    if (root.Equals("Client", StringComparison.OrdinalIgnoreCase) && chain.Split('.') is [_, var cv, ..]
                        && cx.ClientTypes?.TryGetValue(cv, out var ct) == true
                        && !actionVars.ContainsKey(cv) && !varTypes.ContainsKey(cv))
                    { r.Inputs[cv] = ct!; r.Args[cv] = "Client." + cv; r.ClientInputs.Add(cv); continue; }
                    // read on the server again
                    if (root.Equals(ServerValuesName, StringComparison.OrdinalIgnoreCase)
                        && chain.Split('.') is [_, var sv, ..] && serverValues.ContainsKey(sv)) continue;
                    if (chain.Split('.') is [_, var o, ..] && Earlier(root, o) is { } eo)
                    {
                        var input = $"{root}_{eo.Name}";
                        r.Inputs[input] = eo.Type; r.Args[input] = $"{root}.{eo.Name}";
                        if (!r.NodeInputs.Any(x => x.input.Equals(input, StringComparison.OrdinalIgnoreCase)))
                            r.NodeInputs.Add((root, eo.Name, input));
                        continue;
                    }
                    var what =
                        aggregates.Contains(root) || root.Equals(prepName, StringComparison.OrdinalIgnoreCase)
                        || root.Equals(SessionValues, StringComparison.OrdinalIgnoreCase) ? $"the screen's data {root}"
                        : widgetByName.ContainsKey(root) || forms.ContainsKey(root) || tables.ContainsKey(root)
                            ? $"the widget {root}" : chain;
                    return $"{S(n["name"])} reads {what}, which a server action cannot get as an input";
                }
            return null;
        }

        // One run: returns why not (and changes nothing) when the nodes read something a server action cannot get as an
        // input, or later nodes read something of them an output cannot give.
        string? MergeRun(
            string an,
            JsonArray flow,
            List<JsonObject> real,
            List<JsonObject> run,
            Dictionary<string, string> actionVars,
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> outs,
                Dictionary<string, IReadOnlyDictionary<string, string>> made,
                Func<JsonObject, string> nextOf,
                string after,
                int index)
        {
            var runNames = run.Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var rr = new RunReads();
            for (var i = 0; i < run.Count; i++)
                if (NodeReads(run[i], run.Take(i).ToList(), runNames, real, actionVars, outs, made, rr) is { } no)
                    return no;
            var (inputs, args, clientInputs, nodeInputs) = (rr.Inputs, rr.Args, rr.ClientInputs, rr.NodeInputs);
            var written = RunWrites(run, actionVars, inputs, args);
            if (RunOutputs(real, run, runNames, outs, out var outputs, out var queries) is { } unread) return unread;
            var hasQuery = run.Any(IsQuery);
            var hasLogic = run.Any(x => !IsQuery(x) && S(x["kind"]) != "execute");
            foreach (var w in written.Keys.ToList())
            {
                var o = written[w].output;
                for (var i =
                    2; inputs.ContainsKey(o) || outputs.ContainsKey(o)
                    || written.Any(
                        x => x.Key != w && x.Value.output.Equals(o, StringComparison.OrdinalIgnoreCase)); i++)
                    o = w + "Value" + i;
                written[w] = (written[w].type, o);
            }
            var serverName =
                UniqueServer($"{name}_{an}" + (index > 1 ? index.ToString(CultureInfo.InvariantCulture) : ""));
            var callName = an + "OnServer" + (index > 1 ? index.ToString(CultureInfo.InvariantCulture) : "");
            var body = ServerBody(run, runNames, nextOf, written, outputs, clientInputs, nodeInputs);
            var what =
                (hasQuery ? "queries and server calls" : "server calls")
                + (hasLogic ? " and the logic between them" : "");
            var sa = new JsonObject
            {
                ["name"] = serverName,
                ["description"] = $"The {what} of the screen action {an} of {name}, in one request (oml migrate)."
            };
            if (inputs.Count > 0)
                sa["inputs"] =
                    new JsonArray(
                        inputs.Select(
                            kv => (JsonNode?)new JsonObject
                            {
                                ["name"] = kv.Key,
                                ["type"] = kv.Value,
                                ["mandatory"] = false
                            }).ToArray());
            var allOutputs =
                outputs.Select(kv => (kv.Key, kv.Value.type))
                    .Concat(written.Values.Select(v => (Key: v.output, v.type))).ToList();
            if (allOutputs.Count > 0)
                sa["outputs"] =
                    new JsonArray(
                        allOutputs.Select(o => (JsonNode?)new JsonObject { ["name"] = o.Key, ["type"] = o.type })
                            .ToArray());
            sa["flow"] = body;
            serverActions.Add(sa);
            made[callName] = allOutputs.ToDictionary(o => o.Key, o => o.type, StringComparer.OrdinalIgnoreCase);
            ReplaceRunByCall(flow, run, serverName, callName, after, inputs, args, written, outputs, queries);
            return null;
        }

        // The variables its Assigns write: each one is an input (a branch may leave it as it was) and comes back as the
        // output <Var>Value.
        SortedDictionary<string, (string type, string output)> RunWrites(
            List<JsonObject> run,
            Dictionary<string, string> actionVars,
            SortedDictionary<string, string> inputs,
            Dictionary<string, string> args)
        {
            var written = new SortedDictionary<string, (string type, string output)>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in run.Where(x => S(x["kind"]) == "assign"))
                foreach (var (k, _) in (JsonObject)n["assign"]!)
                    if (AssignRoot(k) is { } w && !written.ContainsKey(w))
                    {
                        var type = actionVars.TryGetValue(w, out var vt) ? vt : varTypes[w];
                        inputs[w] = type; args[w] = w;
                        written[w] = (type, w + "Value");
                    }
            return written;
        }

        // What later nodes read of the run: Node.Output of a call, Query.List and Query.Count, each one an output of
        // the server action. Returns why not when one of them cannot be an output.
        static string? RunOutputs(
            List<JsonObject> real,
            List<JsonObject> run,
            HashSet<string> runNames,
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> outs,
            out SortedDictionary<string, (string node, string output, string type)> outputs,
                out Dictionary<string, string> queries)
        {
            outputs =
                new SortedDictionary<string, (string node, string output, string type)>(
                    StringComparer.OrdinalIgnoreCase);
            // query -> its record ("" when only Count is read)
            queries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in real.Where(x => !run.Contains(x)))
                foreach (var text in Strings(n))
                    foreach (var chain in Chains(text))
                    {
                        var parts = chain.Split('.');
                        if (parts.Length < 2 || !runNames.Contains(parts[0])) continue;
                        var node = run.First(x => S(x["name"])!.Equals(parts[0], StringComparison.OrdinalIgnoreCase));
                        var nn = S(node["name"])!;
                        if (IsQuery(node))
                        {
                            if (parts[1].Equals("List", StringComparison.OrdinalIgnoreCase))
                            {
                                if (QueryRecord(node) is not { } record)
                                    return $"a later node reads {nn}.List, whose records hold several entities or computed values, which a server action output cannot hold";
                                outputs[$"{nn}_List"] = (nn, "List", "List of " + record); queries[nn] = record;
                            }
                            else if (parts[1].Equals("Count", StringComparison.OrdinalIgnoreCase)
                                && S(node["kind"]) == "aggregate")
                            { outputs[$"{nn}_Count"] = (nn, "Count", "Long Integer"); queries.TryAdd(nn, ""); }
                            else return $"a later node reads {chain}, which a server action output does not give";
                            continue;
                        }
                        if (S(node["kind"]) != "execute") continue;   // an Assign or an If has no outputs
                        if (!outs.TryGetValue(S(node["action"])!, out var sig)
                            || sig.FirstOrDefault(
                                kv =>
                                    kv.Key.Equals(
                                        parts[1],
                                        StringComparison.OrdinalIgnoreCase)) is not { Key: { } ok, Value: { } type })
                            return $"a later node reads {chain}, an output whose type is not known here";
                        outputs[$"{nn}_{ok}"] = (nn, ok, type);
                    }
            return null;
        }

        static string FreeName(string wanted, IEnumerable<string> taken)
        {
            var nm = wanted;
            for (var i = 2; taken.Contains(nm, StringComparer.OrdinalIgnoreCase); i++) nm = wanted + i;
            return nm;
        }
    }
}

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Migrate;

static partial class ScreenTranslator
{
    internal sealed partial class Run
    {
        // The server action's flow: the access check, the written variables taken from the inputs, the nodes (their
        // names and connectors kept; a connector out of the run goes to the outputs), the outputs.
        JsonArray ServerBody(
            List<JsonObject> run,
            HashSet<string> runNames,
            Func<JsonObject, string> nextOf,
            SortedDictionary<string, (string type, string output)> written,
            SortedDictionary<string, (string node, string output, string type)> outputs,
                HashSet<string> clientInputs,
                List<(string node, string output, string input)> nodeInputs)
        {
            var exit = outputs.Count > 0 ? "SetOutputs" : "End";
            string Map(string? t) => t is not null && runNames.Contains(t) ? t : exit;
            var initName = written.Count > 0 ? FreeName("TakeInputs", runNames) : null;
            var body = new JsonArray();
            foreach (var check in AccessCheck(initName ?? S(run[0]["name"])!)) body.Add(check);
            if (initName is not null)
                body.Add(
                    new JsonObject
                    {
                        ["kind"] = "assign",
                        ["name"] = initName,
                        ["assign"] =
                            new JsonObject(
                                written.Select(
                                    kv => KeyValuePair.Create(kv.Value.output, (JsonNode?)JsonValue.Create(kv.Key)))),
                        ["next"] = S(run[0]["name"])
                    });
            for (var i = 0; i < run.Count; i++)
            {
                var c = (JsonObject)run[i].DeepClone();
                if (written.Count > 0)
                {
                    // In the server action a written variable is its output (an input cannot be assigned); the names of
                    // a call's parameters stay.
                    var argKeys = (c["args"] as JsonObject)?.Select(kv => kv.Key).ToList();
                    foreach (var (w, (_, o)) in written) ReplaceText(c, text => RenameOutsideStrings(text, w, o));
                    if (argKeys is not null && c["args"] is JsonObject na)
                        c["args"] =
                            new JsonObject(
                                na.Select((kv, j) => KeyValuePair.Create(argKeys[j], kv.Value?.DeepClone())));
                }
                foreach (var cv in clientInputs) ReplaceClient(c, cv);
                foreach (var (node, output, input) in nodeInputs)
                    ReplaceText(
                        c,
                        text =>
                            Regex.Replace(
                                text,
                                @"(?<![\w.])" + Regex.Escape(node) + @"\." + Regex.Escape(output) + @"(?!\w)",
                                input,
                                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
                ReplaceServerValues(c);
                switch (S(c["kind"]))
                {
                    case "if":
                        c["true"] = Map(S(run[i]["true"]) ?? "End");
                        c["false"] = Map(S(run[i]["false"]) ?? "End");
                        break;
                    case "switch":
                        foreach (var cse in Objs(c["cases"])) cse["next"] = Map(S(cse["next"]) ?? "End");
                        c["otherwise"] = Map(S(run[i]["otherwise"]) ?? "End"); break;
                    default: c["next"] = Map(nextOf(run[i])); break;
                }
                body.Add(c);
            }
            if (outputs.Count > 0)
                body.Add(
                    new JsonObject
                    {
                        ["kind"] = "assign",
                        ["name"] = "SetOutputs",
                        ["assign"] =
                            new JsonObject(
                                outputs.Select(
                                    kv =>
                                        KeyValuePair.Create(
                                            kv.Key,
                                            (JsonNode?)JsonValue.Create($"{kv.Value.node}.{kv.Value.output}")))),
                        ["next"] = "End"
                    });
            return body;
        }

        // The client action: one call where the run was (then the written variables copied back); connectors to the
        // run's first node and reads of its outputs follow.
        static void ReplaceRunByCall(
            JsonArray flow,
            List<JsonObject> run,
            string serverName,
            string callName,
            string after,
            SortedDictionary<string, string> inputs,
            Dictionary<string, string> args,
            SortedDictionary<string, (string type, string output)> written,
                SortedDictionary<string, (string node, string output, string type)> outputs,
                Dictionary<string, string> queries)
        {
            var call = new JsonObject { ["kind"] = "execute", ["name"] = callName, ["action"] = serverName };
            if (inputs.Count > 0)
                call["args"] =
                    new JsonObject(
                        inputs.Keys.Select(k => KeyValuePair.Create(k, (JsonNode?)JsonValue.Create(args[k]))));
            JsonObject? back = null;
            if (written.Count > 0)
            {
                var backName =
                    FreeName(
                        callName + "Values",
                        flow.OfType<JsonObject>().Where(x => !run.Contains(x)).Select(x => S(x["name"]) ?? "")
                            .Append(callName));
                back = new JsonObject
                {
                    ["kind"] = "assign",
                    ["name"] = backName,
                    ["assign"] =
                        new JsonObject(
                            written.Select(
                                kv =>
                                    KeyValuePair.Create(
                                        kv.Key, (JsonNode?)JsonValue.Create($"{callName}.{kv.Value.output}")))),
                    ["next"] = after
                };
                call["next"] = backName;
            }
            else call["next"] = after;
            var at = flow.IndexOf(run[0]);
            foreach (var n in run) flow.Remove(n);
            flow.Insert(at, call);
            if (back is not null) flow.Insert(at + 1, back);
            var startName = S(run[0]["name"])!;
            var callReads =
                outputs.Values.Where(o => !queries.ContainsKey(o.node)).Select(o => (o.node, o.output)).ToList();
            foreach (var n in flow.OfType<JsonObject>()
                .Where(x => !ReferenceEquals(x, call) && !ReferenceEquals(x, back)))
            {
                foreach (var key in Connectors)
                    if (S(n[key]) is { } t && t.Equals(startName, StringComparison.OrdinalIgnoreCase))
                        n[key] = callName;
                foreach (var cse in Objs(n["cases"]))
                    if (S(cse["next"]) is { } t2 && t2.Equals(startName, StringComparison.OrdinalIgnoreCase))
                        cse["next"] = callName;
                if (queries.Count > 0) ReplaceQueryReads(n, queries, callName);
                if (callReads.Count > 0) ReplaceReads(n, callReads, callName);
            }
        }

        // Query.List (and Query.List.Current.<Record>) -> Call.Query_List (.Current), Query.Count -> Call.Query_Count,
        // in every expression of a node.
        static void ReplaceQueryReads(JsonObject n, Dictionary<string, string> queries, string call) =>
            ReplaceText(n, text =>
            {
                foreach (var (q, record) in queries)
                {
                    var cur = record.Length > 0 ? @"(?<cur>\.Current\." + Regex.Escape(Leaf(record)) + @"(?!\w))?" : "";
                    text =
                        Regex.Replace(
                            text,
                            @"(?<![\w.])" + Regex.Escape(q) + @"\.(?:List" + cur + @"|(?<count>Count))(?!\w)",
                        m =>
                            m.Groups["count"].Success ? $"{call}.{q}_Count"
                            : $"{call}.{q}_List" + (m.Groups["cur"].Success ? ".Current" : ""), RegexOptions.IgnoreCase
                            | RegexOptions.CultureInvariant);
                }
                return text;
            });

        // The access check at the start of a merged server action: no signed-in user raises NotRegisteredException; a
        // user without one of the screen's roles raises the user exception AccessDenied, which the plan adds to the new
        // module (a Raise Exception node cannot raise SecurityException, and a spec cannot name a role's Not<Role>
        // exception). An anonymous screen has none; a block does not know its screens' roles, so it says so.
        List<JsonObject> AccessCheck(string firstNode)
        {
            var checks = new List<JsonObject>();
            if (block)
            {
                Todo(
                    $"a merged server action of this block has no access check: add the roles of the screens that use the block");
                return checks;
            }
            var access = el["access"] as JsonObject;
            if (access is null || Flag(access["anonymous"]) == true) return checks;
            var roles =
                (access["roles"] as JsonArray ?? []).Select(r => S(r)).Where(r => !Blank(r)).Select(r => Leaf(r!))
                    .ToList();
            checks.Add(
                new JsonObject
                {
                    ["kind"] = "if",
                    ["name"] = "SignedIn",
                    ["condition"] = "GetUserId() <> NullIdentifier()",
                    ["true"] = roles.Count > 0 ? "HasRole" : firstNode,
                    ["false"] = "NotSignedIn"
                });
            checks.Add(
                new JsonObject
                {
                    ["kind"] = "raiseException",
                    ["name"] = "NotSignedIn",
                    ["exception"] = "NotRegisteredException",
                    ["message"] = "\"Sign in first.\""
                });
            if (roles.Count > 0)
            {
                checks.Add(
                    new JsonObject
                    {
                        ["kind"] = "if",
                        ["name"] = "HasRole",
                        ["condition"] = string.Join(" or ", roles.Select(r => $"Check{r}Role()")),
                        ["true"] = firstNode,
                        ["false"] = "NoRole"
                    });
                checks.Add(
                    new JsonObject
                    {
                        ["kind"] = "raiseException",
                        ["name"] = "NoRole",
                        ["exception"] = AccessDenied,
                        ["message"] = "\"You cannot do this.\""
                    });
            }
            return checks;
        }

        string UniqueServer(string wanted)
        {
            var nm = wanted; var i = 2;
            while (cx.ServerOutputs?.ContainsKey(nm) == true
                || serverActions.Any(s => string.Equals(S(s["name"]), nm, StringComparison.OrdinalIgnoreCase)))
                nm = wanted + i++;
            return nm;
        }

        // Every expression text of a spec node (names, connectors and kinds are not expressions).
        static IEnumerable<string> Strings(JsonNode? n, string? key = null)
        {
            switch (n)
            {
                case JsonObject o:
                    foreach (var (k, v) in o)
                    {
                        if (key is null && NameKeys.Contains(k)) continue;
                        foreach (var s in Strings(v, k)) yield return s;
                    }
                    break;
                case JsonArray a: foreach (var x in a) foreach (var s in Strings(x, key)) yield return s; break;
                case JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String:
                    yield return v.ToString();
                    break;
            }
        }

        // Client.X -> X in every expression of a node (a merged server action gets the client variable as the input X).
        static void ReplaceClient(JsonObject n, string variable) =>
            ReplaceText(
                n, text => Regex.Replace(text, @"(?<![\w.])Client\." + Regex.Escape(variable) + @"(?!\w)", variable));

        // In a merged server action, ServerValues.X is read on the server again (Site.X, CheckXRole()).
        void ReplaceServerValues(JsonObject n) =>
            ReplaceText(
                n,
                text =>
                    Regex.Replace(
                        text,
                        @"(?<![\w.])" + ServerValuesName + @"\.(\w+)(?!\w)",
                        m => serverValues.TryGetValue(m.Groups[1].Value, out var sv) ? sv.Expr : m.Value));

        // Every expression string of a node (names kept), the keys and strings of its maps (assign targets and values,
        // arguments), and its lists.
        static void ReplaceText(JsonObject n, Func<string, string> Fix)
        {
            foreach (var (k, v) in n.ToList())
            {
                if (NameKeys.Contains(k)) continue;
                if (v is JsonValue jv && jv.GetValueKind() == System.Text.Json.JsonValueKind.String)
                    n[k] = Fix(jv.ToString());
                else if (v is JsonObject jo)
                {
                    var copy = new JsonObject();
                    foreach (var (k2, v2) in jo) copy[Fix(k2)] =
                        v2 is JsonValue sv && sv.GetValueKind() == System.Text.Json.JsonValueKind.String
                        ? Fix(sv.ToString()) : v2?.DeepClone();
                    n[k] = copy;
                }
                else if (v is JsonArray ja)   // a query's filters, sorts, joins and parameters
                    for (var i = 0; i < ja.Count; i++)
                        if (ja[i] is JsonValue av && av.GetValueKind() == System.Text.Json.JsonValueKind.String)
                            ja[i] = Fix(av.ToString());
                        else if (ja[i] is JsonObject ao) ReplaceText(ao, Fix);
            }
        }

        // Node.Output -> Call.Node_Output in every expression of a node (keys of an assign map are expressions too).
        static void ReplaceReads(JsonObject n, List<(string node, string output)> reads, string call)
        {
            string Fix(string text)
            {
                foreach (var (node, output) in reads)
                    text =
                        Regex.Replace(
                            text,
                            @"(?<![\w.])" + Regex.Escape(node) + @"\." + Regex.Escape(output) + @"(?!\w)",
                            $"{call}.{node}_{output}");
                return text;
            }
            foreach (var (k, v) in n.ToList())
            {
                if (NameKeys.Contains(k)) continue;
                if (v is JsonValue jv && jv.GetValueKind() == System.Text.Json.JsonValueKind.String)
                    n[k] = Fix(jv.ToString());
                else if (v is JsonObject jo)
                {
                    var copy = new JsonObject();
                    foreach (var (k2, v2) in jo) copy[Fix(k2)] =
                        v2 is JsonValue sv && sv.GetValueKind() == System.Text.Json.JsonValueKind.String
                        ? Fix(sv.ToString()) : v2?.DeepClone();
                    n[k] = copy;
                }
            }
        }

        static readonly Regex EntityAction =
            new(@"^(CreateOrUpdate|Create|Update|Delete)([A-Za-z][A-Za-z0-9_]*)$", RegexOptions.CultureInvariant);

        // System actions of a Traditional request that mean nothing in a client action, and what to do instead.
        static readonly Dictionary<string, string> PageOnly = new(StringComparer.OrdinalIgnoreCase)
        {
            ["RunJavaScript"] = "use a JavaScript node with the same code",
            ["AddJavaScriptTag"] = "add the script to the module's Scripts and require it on the screen",
            ["AddStyleSheetTag"] = "move the style sheet to the screen's or the theme's style sheet",
            ["AddMetaTag"] = "set meta tags in the layout or with a JavaScript node",
            ["AddFavicon"] = "the module's icon is the favicon in Reactive; remove the call",
            ["AddPostProcessingFilter"] = "there is no rendered HTML to filter; remove the call",
            ["CommitTransaction"] =
                "each server call commits on its own in Reactive; remove the call, or commit inside the server action that does the work",
            ["AbortTransaction"] = "abort inside the server action that does the work, or raise an exception there",
        };
    }
}

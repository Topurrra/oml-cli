using System.Text.Json.Nodes;
using OmlCli.Core.Authoring;
using OmlCli.Core.Inspection;
using OmlCli.Core.Reviews;
using OutSystems.Model;
using OutSystems.Model.UI;

namespace OmlCli.Core.Specs;

static partial class Export
{
    sealed partial class Reader
    {
        // The flow of an action or a preparation. The main path from Start comes first (its first node is the one Start
        // leads to, as a spec takes it), then comments, then each exception handler with its path. End nodes are not
        // listed: a connector to one is "End". A node without a name gets one (Kind1, Kind2, ...) for the connectors.
        JsonObject Flow(IObjectSignature owner, string ownerPath)
        {
            // Sorted by key (the model's order changes between runs), so comments and stray nodes are listed the same
            // way each time.
            var nodes = Describe.Nodes(owner);
            var unsupported = new JsonArray();
            // Default equality, as describe's walker compares nodes.
            var names = new Dictionary<object, string>();
            var taken = new HashSet<string>(nodes.Select(Model.NameOf).OfType<string>(), StringComparer.Ordinal)
            {
                "Start",
                "End"
            };
            string NodeName(object node)
            {
                if (names.TryGetValue(node, out var known)) return known;
                var kind = Describe.Kind(node);
                string name;
                if (kind == "EndNode") name = "End";
                else if (kind == "StartNode") name = "Start";
                else if (!kind.Contains("Comment", StringComparison.Ordinal) && Model.NameOf(node) is { } given)
                    name = given;
                else
                {
                    var stem = kind.EndsWith("Node", StringComparison.Ordinal) && kind.Length > 4 ? kind[..^4] : kind;
                    var i = 1;
                    while (!taken.Add(stem + i)) i++;
                    name = stem + i;
                }
                return names[node] = name;
            }

            var order = new List<object>();
            var seen = new HashSet<object>();
            void Walk(object? from)
            {
                var stack = new Stack<object>();
                if (from is not null) stack.Push(from);
                while (stack.TryPop(out var current))
                {
                    if (!seen.Add(current)) continue;
                    var kind = Describe.Kind(current);
                    if (kind is not ("StartNode" or "EndNode")) order.Add(current);
                    var next = Successors(current, kind);
                    for (var i = next.Count - 1; i >= 0; i--) stack.Push(next[i]);
                }
            }
            Walk(nodes.FirstOrDefault(n => Describe.Kind(n) == "StartNode"));
            foreach (var comment in nodes.Where(n => Describe.Kind(n).Contains("Comment", StringComparison.Ordinal)))
                if (seen.Add(comment)) order.Add(comment);
            var mainCount = order.Count;
            foreach (var handler in ElementPaths.Ordered(
                nodes.OfType<IObjectSignature>()
                    .Where(n => Describe.Kind(n).Contains("ExceptionHandler", StringComparison.Ordinal))))
                Walk(handler);
            // Nodes no path reaches (the model warns about them): listed with the main path, so their End is the main
            // End.
            var stray =
                nodes.Where(n => !seen.Contains(n) && Describe.Kind(n) is not ("StartNode" or "EndNode")).ToList();
            order.InsertRange(mainCount, stray);
            // Unnamed nodes are numbered in the order they are listed (If1 is the first If from Start, its true branch
            // before its false one), not in the model's order.
            foreach (var node in order.Concat(nodes)) NodeName(node);
            var repeated =
                names.Values.Where(n => n is not ("Start" or "End")).GroupBy(n => n, StringComparer.Ordinal)
                    .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);

            string? TargetName(object? target) => target is null ? null : NodeName(target);
            var list = new JsonArray();
            foreach (var node in order)
            {
                var path = ownerPath + "/" + Seg(node, owner);
                void Unsupported(string why) =>
                    unsupported.Add(new JsonObject { ["path"] = path, ["kind"] = Describe.Kind(node), ["why"] = why });
                if (stray.Contains(node)) Unsupported("no path from Start or an exception handler reaches it");
                var name = NodeName(node);
                if (repeated.Contains(name))
                    Unsupported($"another node of this flow is also named {name}; a spec names each node once");
                list.Add(
                    Unreadable.Try(
                        () => "node " + path,
                        () => Node(node, name, path, TargetName, Unsupported),
                        new JsonObject { ["kind"] = Describe.Kind(node), ["name"] = name, ["_path"] = path }));
            }
            var flow = new JsonObject
            {
                ["nodes"] = list,
                ["complete"] = unsupported.Count == 0,
                ["unsupported"] = unsupported
            };
            if (verify) AttachFlowVerify(flow, nodes, NodeName);
            return flow;
        }

        static List<object> Successors(object node, string kind)
        {
            var next = new List<object?>();
            if (kind == "IfNode") { next.Add(Describe.Target(node, "True")); next.Add(Describe.Target(node, "False")); }
            else if (kind == "SwitchNode")
            {
                next.AddRange(Describe.List(node, "Conditions").Select(Describe.CaseTarget));
                next.Add(Describe.Target(node, "Otherwise"));
            }
            else if (kind == "ForEachNode")
            {
                next.Add(Describe.Target(node, "Cycle"));
                next.Add(Describe.Target(node, "Sequence"));
            }
            else next.Add(Describe.Target(node, "Sequence"));
            return next.OfType<object>().ToList();
        }

        // One node in the spec's format, in the order of describe's node reader (Describe.Writer.Node).
        JsonObject Node(object n, string name, string path, Func<object?, string?> target, Action<string> unsupported)
        {
            var c = new NodeCtx(n, name, target, unsupported);
            if (!Control(c) && !Calls(c) && !Content(c)) Unknown(c);
            c.O["_path"] = path;
            if (c.Reference is not null) c.O["_ref"] = c.Reference;
            if (verify) AttachNodeVerify(c.O, n);
            return c.O;
        }

        void Args(NodeCtx c, object owner)
        {
            if (ArgsOf(owner, c.Unsupported) is { Count: > 0 } args) c.O["args"] = args;
            if (verify) AttachArgsVerify(c.O, owner);
        }

        // Branches and assignments.
        bool Control(NodeCtx c)
        {
            var n = c.N;
            var o = c.O;
            var kind = c.Kind;
            var unsupported = c.Unsupported;

            if (kind == "IfNode")
            {
                c.Spec("if");
                o["condition"] = Describe.Expr(n, "Condition");
                if (verify) o["_conditionExpr"] = ExprMeta(Reflect.Get(n, "Condition"));
                c.Connect("true", "True");
                c.Connect("false", "False");
                return true;
            }
            if (kind == "SwitchNode")
            {
                c.Spec("switch");
                var cases = new JsonArray();
                foreach (var item in Describe.List(n, "Conditions"))
                {
                    var next = c.Resolve(Describe.CaseTarget(item));
                    if (next is null) unsupported("a case leads nowhere");
                    var entry = new JsonObject { ["condition"] = Describe.Expr(item, "Value"), ["next"] = next };
                    if (verify) entry["_conditionExpr"] = ExprMeta(Reflect.Get(item, "Value"));
                    cases.Add(entry);
                }
                o["cases"] = cases;
                c.Connect("otherwise", "Otherwise");
                return true;
            }
            if (kind == "ForEachNode")
            {
                c.Spec("forEach");
                o["recordList"] = Describe.Expr(n, "RecordList");
                c.Connect("cycle", "Cycle");
                c.Connect("next", "Sequence");
                return true;
            }
            if (kind == "AssignNode")
            {
                c.Spec("assign");
                var assign = new JsonObject();
                var writes = verify ? new JsonArray() : null;
                foreach (var a in Describe.List(n, "Assignments"))
                {
                    var variableObj = Reflect.Get(a, "Variable");
                    var valueObj = Reflect.Get(a, "Value");
                    var variable = Describe.Text(variableObj);
                    var value = Describe.Text(valueObj);
                    if (FieldMappings.Suffix(a) is { Length: > 0 } fields)
                        unsupported(
                            $"it sets {variable} field by field ({fields.Trim()}); a spec assign takes one expression per variable");
                    if (assign.ContainsKey(variable))
                    {
                        if (!verify)
                            unsupported($"it sets {variable} twice; a spec assign sets each variable once");
                    }
                    else assign[variable] = value;
                    if (writes is not null)
                        writes.Add(new JsonObject
                        {
                            ["key"] = KeyOf(a),
                            ["variable"] = variable,
                            ["variableExpr"] = ExprMeta(variableObj),
                            ["value"] = value,
                            ["valueExpr"] = ExprMeta(valueObj)
                        });
                }
                o["assign"] = assign;
                if (writes is not null) o["_writes"] = writes;
                c.Connect("next", "Sequence");
                return true;
            }
            return false;
        }

        // Nodes that call, query, raise, navigate or send.
        bool Calls(NodeCtx c)
        {
            var n = c.N;
            var o = c.O;
            var kind = c.Kind;
            var unsupported = c.Unsupported;

            if (Reflect.Get(n, "Action") is { } action)
            {
                c.Spec("execute");
                c.Reference = RefName(action);
                o["action"] = c.Reference;
                if (verify) AttachCallVerify(o, action);
                Args(c, n);
                c.Connect("next", "Sequence");
                return true;
            }
            if (Reflect.Property(n, "AsDatabaseAggregate") is not null)
            {
                c.Spec("aggregate");
                Query(n, o, unsupported);
                c.Connect("next", "Sequence");
                return true;
            }
            if (kind == "SQLNode")
            {
                c.Spec("sql");
                Sql(n, o, unsupported);
                c.Connect("next", "Sequence");
                return true;
            }
            if (kind == "RaiseExceptionNode")
            {
                c.Spec("raiseException");
                var exception = Reflect.Get(n, "Exception");
                c.Reference = ExceptionName(exception);
                o["exception"] = c.Reference;
                o["message"] = Describe.Expr(n, "ExceptionMessage");
                if (verify)
                {
                    o["_refKey"] = KeyOf(exception);
                    o["_messageExpr"] = ExprMeta(Reflect.Get(n, "ExceptionMessage"));
                }
                return true;
            }
            if (kind.Contains("Destination", StringComparison.Ordinal))
            {
                c.Spec("destination");
                var destination = Reflect.Get(n, "Destination");
                if (destination is not null) c.Reference = RefName(destination);
                if (destination is IScreenSignature) o["screen"] = c.Reference;
                else
                    unsupported(
                        $"it goes to {Describe.Name(destination)}, not to a screen; a spec destination names a screen");
                Args(c, n);
                return true;
            }
            if (kind == "AjaxRefreshNode")
            {
                c.Spec("ajaxRefresh");
                o["widget"] = Describe.Name(Reflect.Get(n, "WidgetOrWebBlock"));
                if (Reflect.Get(n, "AnimationEffect")?.ToString() is { } effect && effect != "None")
                    o["animationEffect"] = effect;
                if (Describe.Expr(n, "RowNumber") is { Length: > 0 } row) o["rowNumber"] = row;
                c.Connect("next", "Sequence");
                return true;
            }
            if (kind == "TriggerNode")
            {
                c.Spec("triggerEvent");
                o["event"] = Describe.Name(Reflect.Get(n, "Event"));
                Args(c, n);
                c.Connect("next", "Sequence");
                return true;
            }
            if (kind == "SendEmailNode" || Reflect.Property(n, "EmailScreen") is not null)
            {
                c.Spec("sendEmail");
                var email = Reflect.Get(n, "Email") ?? Reflect.Get(n, "EmailScreen");
                o["email"] = email is null ? "?" : RefName(email);
                o["from"] = Describe.Expr(n, "From");
                o["to"] = Describe.Expr(n, "To");
                SpecKeys(n, o, unsupported, false, ("cc", false), ("bcc", false), ("logContent", true));
                Args(c, n);
                c.Connect("next", "Sequence");
                return true;
            }
            if (kind == "RefreshDataNode")
            {
                c.Spec("refreshData");
                var source = Reflect.Get(n, "DataSource");
                o["dataSource"] = Describe.Name(source);
                // A screen's or block's aggregate or data action, or an aggregate of a Traditional screen's or block's
                // Preparation.
                if (source is IObjectSignature { Parent: { } holder }
                    && !(holder is IScreenSignature || Inspect.IsBlock(holder))
                    && !(holder is IObjectSignature { Parent: { } owner }
                        && ReferenceEquals(Reflect.Get(owner, "Preparation"), holder)))
                    unsupported(
                        $"it refreshes {Describe.Name(source)}, which is not an aggregate or data action of a screen or block (a Preparation aggregate); a spec refreshData names one of those");
                Args(c, n);
                c.Connect("next", "Sequence");
                return true;
            }
            return false;
        }

        // Nodes with their own text, script or data keys.
        bool Content(NodeCtx c)
        {
            var n = c.N;
            var o = c.O;
            var kind = c.Kind;
            var unsupported = c.Unsupported;

            if (kind == "JavaScriptNode")
            {
                c.Spec("javaScript");
                o["javaScript"] = Describe.Expr(n, "JavaScript");
                if (Variables(n, "InputParameters", withDefault: false) is { Count: > 0 } inputs) o["inputs"] = inputs;
                if (Variables(n, "OutputParameters", withDefault: false) is { Count: > 0 } outputs)
                    o["outputs"] = outputs;
                Args(c, n);
                if (Reflect.Get(n, "IsAsynchronous") is true) o["_async"] = true;
                c.Connect("next", "Sequence");
                return true;
            }
            if (kind == "MessageNode")
            {
                c.Spec("message");
                o["message"] = Describe.Expr(n, "Message");
                o["type"] = (Reflect.Get(n, "Type")?.ToString() ?? "Info").ToLowerInvariant();
                c.Connect("next", "Sequence");
                return true;
            }
            if (kind.Contains("Comment", StringComparison.Ordinal))
            {
                c.Spec("comment");
                o["text"] = Describe.CommentText(n);
                SpecKeys(n, o, unsupported, false, ("isReminder", true));
                return true;
            }
            if (kind.Contains("ExceptionHandler", StringComparison.Ordinal))
            {
                c.Spec("exceptionHandler");
                o["exception"] = ExceptionName(Reflect.Get(n, "Exception"));
                if (Reflect.Get(n, "AbortTransaction") is bool abort) o["abortTransaction"] = abort;
                if (Reflect.Get(n, "LogError") is bool log) o["logError"] = log;
                c.Connect("next", "Sequence");
                return true;
            }
            if (kind == "JSONSerializeNode")
            {
                c.Spec("jsonSerialize");
                o["data"] = Describe.Expr(n, "Data");
                c.Connect("next", "Sequence");
                return true;
            }
            if (kind == "JSONDeserializeNode")
            {
                c.Spec("jsonDeserialize");
                o["jsonString"] = Describe.Expr(n, "JSONString");
                o["dataType"] = Describe.TypeOf(m, n);
                c.Connect("next", "Sequence");
                return true;
            }
            if (GenericKinds.TryGetValue(kind, out var shape))
            {
                c.Spec(shape.spec);
                SpecKeys(n, o, unsupported, true, shape.keys);
                if (shape.missing is { } missing) unsupported(missing);
                if (Describe.Target(n, "Sequence") is not null) c.Connect("next", "Sequence");
                return true;
            }
            return false;
        }

        // A kind the spec cannot build: its real kind, what could be read, and why it is unsupported.
        void Unknown(NodeCtx c)
        {
            var n = c.N;
            var o = c.O;
            var kind = c.Kind;
            var name = c.Name;
            var unsupported = c.Unsupported;
            o["kind"] = kind;
            o["name"] = name;
            var props = new JsonObject();
            foreach (var (key, value) in GenericProps(n)) props[key] = value;
            o["_props"] = props;
            // The elements it points at (an Ajax Refresh node's widgets), which _props cannot hold because they are
            // lists.
            if (GenericTargets(n) is { Count: > 0 } targets) o["_targets"] = targets;
            if (Describe.Target(n, "Sequence") is not null) c.Connect("next", "Sequence");
            unsupported(kind.Contains("Ajax", StringComparison.Ordinal)
                ? "a spec flow has no Ajax Refresh node (Traditional Web only); the properties that could be read are in _props, and the widgets it refreshes are in _targets when they could be read"
                : $"a spec flow has no {kind} node; the properties that could be read are in _props, and the elements it points at in _targets");
        }

        // The arguments that have a value, by parameter name, as a spec's "args" takes them.
        static JsonObject ArgsOf(object owner, Action<string> unsupported)
        {
            var args = new JsonObject();
            foreach (var a in Describe.ArgItems(owner)) args[Describe.ArgName(a)] = Describe.Expr(a, "Value");
            foreach (var a in Describe.List(owner, "Arguments"))
                if (FieldMappings.Suffix(a) is { Length: > 0 } fields)
                    unsupported(
                        $"its argument {Describe.ArgName(a)} is set field by field ({fields.Trim()}); a spec argument takes one expression");
            return args;
        }

        // An SQL node: statement, parameters (in their order, with the argument that fills each), outputs, max records.
        void Sql(object n, JsonObject o, Action<string> unsupported)
        {
            o["sql"] = Describe.Expr(n, "Statement");
            var arguments = Describe.List(n, "Arguments").ToList();
            var parameters = Describe.List(n, "InputParameters").ToList();
            if (parameters.Count == 0)
                parameters =
                    arguments.Select(a => Reflect.Get(a, "Parameter")).OfType<object>()
                        .OrderBy(Describe.Name, StringComparer.Ordinal).ToList();
            var list = new JsonArray();
            foreach (var p in parameters)
            {
                var argument = arguments.FirstOrDefault(a => ReferenceEquals(Reflect.Get(a, "Parameter"), p));
                var entry = new JsonObject
                {
                    ["name"] = Describe.Name(p),
                    ["type"] = Describe.TypeOf(m, p),
                    ["value"] = argument is null ? "" : Describe.Expr(argument, "Value")
                };
                SpecKeys(p, entry, unsupported, false, ("expandInline", true));
                list.Add(entry);
            }
            if (list.Count > 0) o["params"] = list;
            o["outputs"] = Strings(Describe.List(n, "Outputs").Select(Describe.Name));
            if (Describe.Expr(n, "MaxRecords") is { Length: > 0 } max) o["maxRecords"] = max;
        }

        // An aggregate's spec keys (flow aggregate or screen aggregate), from the same parts describe's query line
        // reads.
        void Query(object node, JsonObject o, Action<string> unsupported)
        {
            var db = Describe.QueryBody(node);
            var sources = new List<string>();
            foreach (var s in Describe.List(db, "Sources").OrderBy(Describe.Name, StringComparer.Ordinal))
            {
                if (Reflect.Get(s, "Source") is not { } entity)
                {
                    unsupported($"its source {Describe.Name(s)} could not be read");
                    continue;
                }
                if (Describe.Name(s) != Describe.Name(entity))
                    unsupported(
                        $"its source {Describe.Name(s)} is {Describe.Name(entity)} under another name; spec sources are entity names");
                sources.Add(RefName(entity));
            }
            o["sources"] = Strings(sources);
            var joins = new JsonArray();
            foreach (var j in Describe.List(db, "Joins"))
            {
                if (Reflect.Get(j, "JoinType")?.ToString() is not ("Inner" or "Left" or "Full"))
                    unsupported(
                        $"its join with {Describe.Name(Reflect.Get(j, "RightSource"))} has the type {Reflect.Get(j, "JoinType")}, which a spec does not take");
                joins.Add(new JsonObject
                {
                    ["type"] = Describe.JoinWords(j),
                    ["left"] = Describe.Name(Reflect.Get(j, "LeftSource")),
                    ["right"] = Describe.Name(Reflect.Get(j, "RightSource")),
                    ["condition"] = Describe.Expr(j, "Condition"),
                });
            }
            if (joins.Count > 0) o["joins"] = joins;
            void Texts(string key, string list, string property)
            {
                var values = Describe.List(db, list).Select(x => Describe.Expr(x, property)).ToList();
                if (values.Count > 0) o[key] = Strings(values);
            }
            void Sorts(string key, string list)
            {
                var sorts = new JsonArray();
                foreach (var a in Describe.List(db, list))
                {
                    var sort = new JsonObject { ["attribute"] = Describe.Expr(a, "Attribute") };
                    if (Describe.Descending(a)) sort["descending"] = true;
                    if (Reflect.Get(a, "IsDynamic") is true) sort["dynamic"] = true;
                    sorts.Add(sort);
                }
                if (sorts.Count > 0) o[key] = sorts;
            }
            void Named(string key, string list, Func<object, JsonObject> read)
            {
                var items = new JsonArray(Describe.List(db, list).Select(x => (JsonNode?)read(x)).ToArray());
                if (items.Count > 0) o[key] = items;
            }
            Texts("filters", "Filters", "Condition");
            Sorts("sorts", "Sorts");
            Named(
                "groupBy",
                "GroupByAttributes",
                a => new JsonObject { ["attribute"] = Describe.Expr(a, "Attribute"), ["as"] = Describe.Name(a) });
            Named("aggregates", "AggregateAttributes", a =>
            {
                var function = Reflect.Get(a, "AggregationType")?.ToString() ?? "";
                if (!new[] { "count", "sum", "avg", "min", "max" }.Contains(function.ToLowerInvariant()))
                    unsupported(
                        $"its output {Describe.Name(a)} uses the function '{function}', which a spec does not take (Count, Sum, Avg, Min, Max)");
                return new JsonObject
                {
                    ["name"] = Describe.Name(a),
                    ["function"] = function,
                    ["attribute"] = Describe.Expr(a, "Attribute")
                };
            });
            Named(
                "calculated",
                "CalculatedAttributes",
                a => new JsonObject { ["name"] = Describe.Name(a), ["expression"] = Describe.Expr(a, "Value") });
            Texts("groupFilters", "FiltersInGroupBy", "Condition");
            Sorts("groupSorts", "SortsInGroupBy");
            Named(
                "groupCalculated",
                "CalculatedAttributesInGroupBy",
                a => new JsonObject { ["name"] = Describe.Name(a), ["expression"] = Describe.Expr(a, "Value") });
            if (Describe.Expr(node, "MaxRecords") is { Length: > 0 } max) o["maxRecords"] = max;
            if (GenericProps(node).FirstOrDefault(p => p.Key == "StartIndex").Value is { Length: > 0 } start
                && start != "0") o["startIndex"] = start;
            if (Reflect.Get(node, "Fetch")?.ToString() is { } fetch)
                o["fetch"] = fetch == "OnDemand" ? "onDemand" : "atStart";
            if (Describe.Handler(node, "OnAfterFetch") is { } after) o["onAfterFetch"] = Describe.Name(after);
            if (Reflect.Get(node, "CacheInMinutes") is int cache && cache > 0) o["cacheInMinutes"] = cache;
            if (Reflect.Get(node, "Timeout") is int timeout && timeout > 0) o["timeout"] = timeout;
        }
    }

    // One node being written: its spec object, and the connectors it still has to lead somewhere.
    sealed class NodeCtx(object n, string name, Func<object?, string?> target, Action<string> unsupported)
    {
        public object N { get; } = n;
        public string Name { get; } = name;
        public string Kind { get; } = Describe.Kind(n);
        public Action<string> Unsupported { get; } = unsupported;
        public JsonObject O { get; } = new();
        public string? Reference { get; set; }

        public string? Resolve(object? node) => target(node);

        public void Spec(string specKind) { O["kind"] = specKind; O["name"] = Name; }

        public void Connect(string key, string connector)
        {
            if (target(Describe.Target(N, connector)) is { } to) O[key] = to;
            else Unsupported($"its {connector} connector leads nowhere");
        }
    }
}

using System.Collections;
using System.Text;
using OmlCli.Core.Authoring;
using OmlCli.Core.Specs;
using OutSystems.Model;
using OutSystems.Model.Types;
using OutSystems.Model.UI;

namespace OmlCli.Core.Inspection;

static partial class Describe
{
    sealed class Writer
    {
        public readonly StringBuilder Buffer = new();
        public readonly Dictionary<string, object> Calls = new(StringComparer.Ordinal);
        public readonly SortedSet<string> Raises = new(StringComparer.Ordinal), Entities =
            new(StringComparer.Ordinal), Structures = new(StringComparer.Ordinal), Screens =
            new(StringComparer.Ordinal);
        readonly HashSet<object> described = new();
        readonly IESpace module;
        readonly List<IESpace> producers;
        IESpace m;
        public Writer(IESpace module, List<IESpace> producers)
        {
            this.module = module;
            this.producers = producers;
            m = module;
        }
        void Line(int indent, string text) => Buffer.Append(' ', indent * 2).AppendLine(text);
        // One part of the text. When it cannot be read, its lines are dropped and, with an indent, one line says so.
        // `at` is the element, so the unreadable entry carries its path.
        public void Part(string part, Action write, int indent = -1, object? at = null)
        {
            var length = Buffer.Length;
            if (Unreadable.Try(() => at is null ? part : part + " at " + Unreadable.Where(at), write)) return;
            Buffer.Length = length;
            if (indent >= 0) Line(indent, part + " [unreadable]");
        }
        string TypeOf(object p) => Describe.TypeOf(m, p);
        // Parameters in model order: it is the saved order, and a function action is called by position.
        object[] Parameters(object o, string key) =>
            List(o, key).Select(p => (object)new { name = Name(p), type = TypeOf(p) }).ToArray();
        // An input's default value follows its type, as Service Studio shows it: Size: Text = "md".
        string ParametersText(object o, string key) =>
            string.Join(", ", List(o, key).Select(p => Name(p) + ": " + TypeOf(p)
            + (key == "InputParameters" && Expr(p, "DefaultValue") is { Length: > 0 } value ? " = " + value : "")));
        public object Signature(object o) =>
            new { inputs = Parameters(o, "InputParameters"), outputs = Parameters(o, "OutputParameters") };
        string Header(object o) => Kind(o) + " " + Name(o) + "(" + ParametersText(o, "InputParameters") + ")"
            + (ParametersText(o, "OutputParameters") is { Length: > 0 } outputs ? " -> " + outputs : "")
            + (Reflect.Get(o, "Public") is true ? " [public]" : "")
            + (Reflect.Get(o, "Fetch") is { } fetch ? (fetch.ToString() == "OnDemand" ? " [on demand]" : "")
                + (Reflect.Get(o, "ServerRequestTimeout") is int timeout ? " timeout " + timeout + " s" : "")
                    + AfterFetch(o) : ""); // data actions
        static string AfterFetch(object o) =>
            Handler(o, "OnAfterFetch") is { } handler ? " on after fetch -> " + Name(handler) : "";

        public void Element(object root, int indent)
        {
            described.Add(root);
            Line(indent, Header(root));
            if (Reflect.Property(root, "HTTPMethod") is not null)
                Line(indent + 1, Reflect.Get(root, "HTTPMethod") + " " + Expr(root, "URLPath"));
            var locals = ParametersText(root, "LocalVariables");
            if (locals.Length > 0) Line(indent + 1, "locals " + locals);
            TrackUses(root);
            if (root is IEmail)
            {
                Line(indent + 1, "subject " + Expr(root, "Subject"));
                Widgets(root, indent + 1);
            }
            else if (root is IScreenSignature || Inspect.IsBlock(root))
            {
                var roles = List(root, "Roles").Select(Name).Order(StringComparer.Ordinal).ToArray();
                if (roles.Length > 0) Line(indent + 1, "roles " + string.Join(", ", roles));
                foreach (var evt in List(root, "Events").OrderBy(Name, StringComparer.Ordinal))
                    Part(
                        "event " + Name(evt),
                        () =>
                            Line(
                                indent + 1,
                                "event " + Name(evt) + "(" + ParametersText(
                                    evt,
                                    "InputParameters") + ")"
                                        + (Reflect.Get(evt, "IsMandatory") is true ? " [mandatory]" : "")),
                        indent + 1,
                        evt);
                foreach (var key in new[]
                {
                    "OnInitialize",
                    "OnReady",
                    "OnRender",
                    "OnDestroy",
                    "OnAfterFetch",
                    "OnParametersChanged"
                })
                    if (Handler(root, key) is { } handler) Line(indent + 1, key + " -> " + Name(handler));
                foreach (var aggregate in List(root, "ScreenAggregates").OrderBy(Name, StringComparer.Ordinal))
                    Part("query " + Name(aggregate), () => Line(indent + 1, Query(aggregate)), indent + 1, aggregate);
                foreach (var action in List(root, "DataActions").OrderBy(Name, StringComparer.Ordinal))
                    Part("data action " + Name(action), () => Element(action, indent + 1), indent + 1, action);
                foreach (var action in List(root, "ScreenActions").OrderBy(Name, StringComparer.Ordinal))
                    Part("action " + Name(action), () => Element(action, indent + 1), indent + 1, action);
                if (Reflect.Get(root, "Preparation") is { } preparation)
                    Part("preparation", () => Element(preparation, indent + 1), indent + 1);
                Part("widgets", () => Widgets(root, indent + 1), indent + 1);
            }
            else if (List(root, "Attributes").Any())
            {
                foreach (var attr in List(root, "Attributes"))
                    Line(
                        indent + 1,
                        Name(attr) + ": " + TypeOf(
                            attr) + (Reflect.Get(attr, "IsMandatory") is true ? " [mandatory]" : "")
                        + (Reflect.Get(attr, "DataType") is OutSystems.Model.Types.IIdentifierType
                            && Reflect.Get(attr, "DeleteRule") is { } rule && rule.ToString() is "Delete" or "Ignore"
                            ? $" [delete rule: {Reflect.Get(attr, "DeleteRule")}]" : "")
                        + (Reflect.Get(attr, "NameInJSON") is string { Length: > 0 } json && json != Name(attr)
                            ? $" [JSON: {json}]" : ""));
                if (root is OutSystems.Model.Data.IEntitySignature entity && entity.EntityKind.ToString() != "Static")
                    Part("entity options", () => EntityOptions(entity, indent + 1), indent + 1);
                if (Reflect.Get(root, "EntityKind")?.ToString() == "Static")
                    foreach (var record in List(root, "Records")
                        .OrderBy(r => Reflect.Get(r, "Identifier")?.ToString(), StringComparer.Ordinal))
                        Part(
                            "record " + Reflect.Get(record, "Identifier"),
                            () => Line(indent + 1, "record " + Reflect.Get(record, "Identifier") + ": "
                            + string.Join(
                                ", ",
                                List(record, "AttributeValues")
                                    .OrderBy(v => Name(Reflect.Get(v, "Attribute")), StringComparer.Ordinal)
                                    .Select(v => Name(Reflect.Get(v, "Attribute")) + " = " + Expr(v, "Value")))), indent
                                    + 1, record);
            }
            else
            {
                var nodes = Nodes(root);
                var visited = new HashSet<object>();
                var start = nodes.FirstOrDefault(n => Kind(n) == "StartNode");
                if (start is not null) Flow(start, indent + 1, visited);
                else if (nodes.Length == 0 && Expr(root, "JavaScript").Length == 0
                    && Expr(root, "Statement").Length == 0) Line(indent + 1, "[signature only]");
                // Exception handlers are separate entry points, not successors of Start.
                foreach (var handler in ElementPaths.Ordered(
                    nodes.OfType<IObjectSignature>().Where(n => Kind(n).Contains("ExceptionHandler"))))
                    Part("exception handler " + Name(handler), () =>
                    {
                        var options =
                            (Reflect.Get(handler, "AbortTransaction") is false ? " [keep transaction]" : "")
                            + (Reflect.Get(handler, "LogError") is false ? " [no log]" : "");
                        Line(indent + 1, "on exception " + Name(Reflect.Get(handler, "Exception")) + options);
                        Flow(handler, indent + 2, visited);
                    }, indent + 1, handler);
                // Comments are not connected to the flow: their text is the developer's own explanation.
                foreach (var comment in nodes.Where(n => Kind(n).Contains("Comment")))
                    if (CommentText(comment) is { Length: > 0 } note)
                        Line(
                            indent + 1,
                            "comment: " + System.Text.RegularExpressions.Regex.Replace(note, @"\s+", " ").Trim());
                // A JavaScript node, a Script element or a SQL node described on its own: its code.
                foreach (var key in new[] { "JavaScript", "Statement" })
                    if (start is null && Expr(root, key) is { Length: > 0 } code)
                    {
                        Line(indent + 1, key == "Statement" ? "sql:" : "javascript:");
                        Code(code, indent + 2);
                    }
            }
        }

        // Only what differs from a new entity's defaults, so plain entities stay short.
        void EntityOptions(OutSystems.Model.Data.IEntitySignature e, int indent)
        {
            if (e.IdentifierAttribute is { } id
                && (id.Name != "Id" || id.IsAutoNumber != OutSystems.Model.Enumerations.AutoNumber.Yes))
                Line(
                    indent,
                    "identifier " + id.Name
                        + (id.IsAutoNumber == OutSystems.Model.Enumerations.AutoNumber.Yes ? " [auto number]" : ""));
            foreach (var (label, attribute) in new[]
            {
                ("label attribute", e.LabelAttribute),
                ("order by attribute", e.OrderByAttribute),
                ("is active attribute", e.IsActiveAttribute)
            })
                if (attribute is not null) Line(indent, label + " " + attribute.Name);
            // Model defaults for a regular entity: Expose Read Only Yes, Update Behavior All Attributes.
            if (!e.ExposeReadOnly) Line(indent, "expose read only: no");
            if (e.UpdateBehavior == OutSystems.Model.Enumerations.UpdateEntityBehaviorType.Optimized)
                Line(indent, "update behavior: changed attributes");
            foreach (var index in OmlCli.Core.Specs.EntityOptions.Indexes(e)
                .OrderBy(i => OmlCli.Core.Specs.EntityOptions.IndexName(i), StringComparer.Ordinal))
                Line(
                    indent,
                    "index " + OmlCli.Core.Specs.EntityOptions.IndexName(index) + "(" + string.Join(
                        ", ",
                        OmlCli.Core.Specs.EntityOptions.Columns(index)) + ")"
                            + (Reflect.Get(index, "Unique") is true ? " [unique]" : ""));
        }

        void Flow(object? node, int indent, HashSet<object> visited)
        {
            while (node is not null)
            {
                if (!visited.Add(node)) { Line(indent, "-> continue at " + Name(node)); return; }
                var kind = Kind(node);
                if (kind == "StartNode") { node = Target(node, "Sequence"); continue; }
                var current = node;
                var stop = false;
                Part(kind + " " + Name(current), () => stop = Node(current, kind, indent, visited), indent, current);
                if (stop) return;
                node = Target(node, "Sequence");
            }
        }

        // One flow node's lines. True when the node ends this path (its branches were written).
        bool Node(object node, string kind, int indent, HashSet<object> visited)
        {
            if (kind == "IfNode")
            {
                Line(indent, "if " + Expr(node, "Condition") + ":");
                Flow(Target(node, "True"), indent + 1, visited);
                Line(indent, "else:"); Flow(Target(node, "False"), indent + 1, visited); return true;
            }
            if (kind == "SwitchNode")
            {
                Line(indent, "switch:");
                foreach (var c in List(node, "Conditions"))
                { Line(indent + 1, "case " + Expr(c, "Value") + ":"); Flow(CaseTarget(c), indent + 2, visited); }
                Line(indent + 1, "otherwise:"); Flow(Target(node, "Otherwise"), indent + 2, visited); return true;
            }
            if (kind == "ForEachNode")
            {
                Line(indent, "for each " + Expr(node, "RecordList") + ":");
                Flow(Target(node, "Cycle"), indent + 1, visited);
            }
            else if (kind == "AssignNode")
                foreach (var a in List(node, "Assignments"))
                    Line(indent, "set " + Expr(a, "Variable") + " = " + Expr(a, "Value") + FieldMappings.Suffix(a));
            else if (Reflect.Get(node, "Action") is { } action)
            {
                var qualified = Qualified(m, action); Calls.TryAdd(qualified, action);
                Line(
                    indent,
                    "call " + (EntityAction(action) ? Name(action) : qualified) + "(" + Args(
                        node) + ")" + (Name(node) != Name(action) ? " -> " + Name(node) : "")
                            + (EntityAction(action) ? "  [entity action]" : ""));
            }
            else if (Reflect.Property(node, "AsDatabaseAggregate") is not null) Line(indent, Query(node));
            else if (kind == "SQLNode")
            {
                // The whole statement, on one line (describe --sql prints it as written).
                var sql = System.Text.RegularExpressions.Regex.Replace(Expr(node, "Statement"), @"\s+", " ").Trim();
                Line(
                    indent,
                    "sql " + Name(node) + "(" + Args(node) + ") -> " + string.Join(
                        ", ", List(node, "Outputs").Select(Name)) + ": "
                    + sql);
            }
            else if (kind == "RaiseExceptionNode")
            {
                var ex = Reflect.Get(node, "Exception");
                Raises.Add(Qualified(m, ex ?? node));
                Line(indent, "raise " + Name(ex) + "(" + Expr(node, "ExceptionMessage") + ")");
            }
            else if (kind.Contains("Destination"))
                Line(indent, "navigate to " + Name(Reflect.Get(node, "Destination")) + "(" + Args(node) + ")");
            else if (kind == "TriggerNode")
                Line(indent, "trigger " + Name(Reflect.Get(node, "Event")) + "(" + Args(node) + ")");
            else if (node.GetType().FullName == "ServiceStudio.Model.TestNodes+Assert")
                Line(indent, "assert " + Name(node) + ": " + Expr(node, "Condition"));
            else if (kind == "SendEmailNode" || Reflect.Property(node, "EmailScreen") is not null)
                Line(
                    indent,
                    "send email " + Name(
                        Reflect.Get(node, "Email") ?? Reflect.Get(node, "EmailScreen")) + " from " + Expr(
                            node, "From") + " to " + Expr(node, "To") + "(" + Args(node) + ")");
            // A refresh node usually has no name: its path is "refresh <data source>" (or the index form shown when
            // that repeats).
            else if (kind == "RefreshDataNode")
                Line(indent, "refresh " + Name(Reflect.Get(node, "DataSource")) + RefreshHandle(node));
            else if (kind == "JavaScriptNode")
            {
                var outputs = string.Join(", ", List(node, "OutputParameters").Select(p => Name(p) + ": " + TypeOf(p)));
                Line(
                    indent,
                    "javascript " + Name(node) + "(" + Args(
                        node) + ")" + (outputs.Length > 0 ? " -> " + outputs : "")
                            + (Reflect.Get(node, "IsAsynchronous") is true ? " [async]" : "") + ":");
                Code(Expr(node, "JavaScript"), indent + 1);
            }
            else if (kind == "MessageNode")
                Line(
                    indent,
                    "message " + (Reflect.Get(node, "Type")?.ToString() ?? "Info") + ": " + Expr(node, "Message"));
            else if (kind.Contains("ExceptionHandler")) { } // its "on exception" line says it
            else if (kind == "JSONSerializeNode")
                Line(indent, "json serialize " + Expr(node, "Data") + " -> " + Name(node));
            else if (kind == "JSONDeserializeNode")
                Line(
                    indent,
                    "json deserialize " + Expr(node, "JSONString") + " -> " + Model.Describe(
                        m, Reflect.Get(node, "DataType") as ITypeSignature));
            else if (kind == "EndNode") Line(indent, "end");
            else Line(indent, kind + " " + Name(node));
            return false;
        }

        // Code as written (JavaScript, SQL), line by line under its node. Tabs become two spaces, blank lines at the
        // ends go.
        void Code(string code, int indent)
        {
            var lines =
                code.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "  ").Split('\n').Select(l => l.TrimEnd())
                    .ToList();
            while (lines.Count > 0 && lines[0].Length == 0) lines.RemoveAt(0);
            while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
            if (lines.Count == 0) { Line(indent, "(empty)"); return; }
            var common = lines.Where(l => l.Length > 0).Min(l => l.Length - l.TrimStart().Length);
            foreach (var l in lines) Line(indent, l.Length >= common ? l[common..] : l);
        }

        string Query(object node)
        {
            var db = QueryBody(node);
            var sources = List(db, "Sources").OrderBy(Name, StringComparer.Ordinal).ToArray();
            foreach (var s in sources) if (Reflect.Get(s, "Source") is { } source) Entities.Add(Qualified(m, source));
            var joins = List(db, "Joins").ToArray();
            var text =
                "query " + Name(node) + ": " + string.Join(
                    ", ",
                    sources.Where(s => !joins.Any(j => ReferenceEquals(Reflect.Get(j, "RightSource"), s)))
                        .Select(Name));
            foreach (var j in joins)
                text += " " + JoinWords(j) + " " + Name(Reflect.Get(j, "RightSource")) + " on " + Expr(j, "Condition");
            void Add(string key, string label, Func<object, string> render)
            {
                var values = List(db, key).Select(render).ToArray();
                if (key.Contains("Attributes")) Array.Sort(values, StringComparer.Ordinal);
                if (values.Length > 0) text += " " + label + " " + string.Join(", ", values);
            }
            Add("Filters", "where", f => Expr(f, "Condition"));
            // A computed group shows its output name: group by Year = Year(Order.PlacedOn).
            Add(
                "GroupByAttributes",
                "group by",
                a =>
                    Expr(a, "Attribute") is var e
                    && (e == Name(a) || e.EndsWith("." + Name(a), StringComparison.Ordinal)) ? e : Name(a) + " = " + e);
            Add(
                "AggregateAttributes",
                "aggregate",
                a => Name(a) + " = " + Reflect.Get(a, "AggregationType") + "(" + Expr(a, "Attribute") + ")");
            Add("CalculatedAttributes", "calculate", a => Name(a) + " = " + Expr(a, "Value"));
            Add("FiltersInGroupBy", "having", f => Expr(f, "Condition"));
            Add("CalculatedAttributesInGroupBy", "calculate grouped", a => Name(a) + " = " + Expr(a, "Value"));
            string Sort(object a) =>
                Expr(
                    a,
                    "Attribute") + (Descending(a) ? " desc" : "")
                        + (Reflect.Get(a, "IsDynamic") is true ? " [dynamic]" : "");
            Add("Sorts", "order by", Sort);
            Add("SortsInGroupBy", "order groups by", Sort);
            if (Expr(node, "MaxRecords") is { Length: > 0 } max) text += " max " + max;
            if (Expr(node, "StartIndex") is { Length: > 0 } start && start != "0") text += " start " + start;
            if (Reflect.Get(node, "Fetch")?.ToString() == "OnDemand") text += " [on demand]";
            if (Reflect.Get(node, "CacheInMinutes") is int cache and > 0) text += " cache " + cache + " min";
            if (Reflect.Get(node, "Timeout") is int timeout) text += " timeout " + timeout + " s";
            text += AfterFetch(node);
            return text;
        }

        void Widgets(object root, int indent)
        {
            var lines = new List<(int depth, string text)>();
            var visited = new HashSet<object>();
            void Walk(object o, int depth)
            {
                if (!visited.Add(o)) return;
                if (o is IWidgetSignature
                    && !Unreadable.Try(() => "widget " + Unreadable.Where(o), () => lines.Add((depth, WidgetLine(o)))))
                    lines.Add((depth, ElementPaths.Kind(o) + " " + Name(o) + " [unreadable]"));
                if (o is IWidgetSignature) depth++;
                var at = lines.Count;
                if (o is IObjectSignature obj)
                    foreach (var child in Unreadable.Try(
                        () => "children of " + Unreadable.Where(o),
                        () => ElementPaths.Children(obj).Where(c => c is not IExpression).ToArray(),
                        [])) Walk(child, depth);
                // An empty slot (a block's placeholder that holds nothing new) is noise.
                if (lines.Count == at && at > 0 && ElementPaths.Kind(o) == "CustomPlaceholderWidget")
                    lines.RemoveAt(at - 1);
            }
            string WidgetLine(object o)
            {
                var properties = WidgetFacts(o).Select(f => f.Text).ToList();
                return ElementPaths.Kind(
                    o) + (Model.NameOf(o) is { Length: > 0 } name ? " " + name : "")
                        + (properties.Count > 0 ? " " + string.Join(" ", properties) : "");
            }
            foreach (var w in List(root, "Widgets")) Walk(w, 0);
            foreach (var line in lines) Line(indent + line.depth, line.text);
        }

        void TrackUses(object root)
        {
            var owned = new HashSet<object>();
            void Walk(object o)
            {
                if (!owned.Add(o)) return;
                if (Reflect.Get(o, "Destination") is IScreenSignature screen)
                    Unreadable.Try(
                        () => "destination of " + Unreadable.Where(o), () => Screens.Add(Qualified(m, screen)));
                if (o is IObjectSignature obj)
                    foreach (var child in Unreadable.Try(
                        () => "children of " + Unreadable.Where(o),
                        () => ElementPaths.Children(obj).ToArray(),
                        [])) Walk(child);
            }
            Walk(root);
            bool Used(object element)
            {
                var pending = new Queue<object>();
                pending.Enqueue(element);
                foreach (var attribute in List(element, "Attributes")) pending.Enqueue(attribute);
                var seen = new HashSet<object>();
                while (pending.TryDequeue(out var item))
                {
                    if (!seen.Add(item)) continue;
                    foreach (var referer in List(item, "Referers"))
                    {
                        if (owned.Contains(referer)) return true;
                        if (referer is ITypeSignature) pending.Enqueue(referer);
                        else if (referer is IObjectSignature { Parent: ITypeSignature parent })
                        { pending.Enqueue(parent); pending.Enqueue(referer); }
                    }
                }
                return false;
            }
            foreach (var (owner, element) in Unreadable.Try("module elements", () => Refs.All(m).ToArray(), []))
            {
                var target = element is OutSystems.Model.Data.IEntitySignature ? Entities
                    : element is OutSystems.Model.Data.IStructureSignature ? Structures : null;
                if (target is not null
                    && Unreadable.Try("uses of " + owner + "." + Name(element), () => Used(element), false))
                        target.Add(owner + "." + Name(element));
            }
        }

        public void Expand(int depth)
        {
            var pending = Calls.ToArray();
            var expanded = new HashSet<string>(StringComparer.Ordinal);
            for (var level = 0; level <= depth && pending.Length > 0; level++)
            {
                foreach (var call in pending)
                {
                    if (!expanded.Add(call.Key)) continue;
                    Part("call " + call.Key, () => ExpandOne(call, level, depth), 0);
                    m = module;
                }
                pending = Calls.Where(c => !expanded.Contains(c.Key)).ToArray();
            }
        }

        void ExpandOne(KeyValuePair<string, object> call, int level, int depth)
        {
            object action = call.Value;
            var owner = call.Key[..call.Key.IndexOf('.')];
            var producer = producers.FirstOrDefault(p => ((OutSystems.Model.Applications.IModule)p).Name == owner);
            if (producer is not null)
            {
                m = producer;
                action =
                    Refs.All(producer).FirstOrDefault(c => c.owner == owner && Name(c.element) == Name(call.Value))
                        .element ?? action;
            }
            var available = owner == ((OutSystems.Model.Applications.IModule)m).Name;
            if (!described.Contains(action))
            {
                Line(0, "");
                if (level < depth && available && List(action, "Nodes").Any()) Element(action, 0);
                // Say why the body is missing, so the next command is clear.
                else
                    Line(
                        0,
                        Header(
                            action)
                                + (!available
                                ? " [signature only: in " + owner + "; add --in <" + owner + ".oml or its folder>]"
                    : level >= depth && List(action, "Nodes").Any()
                        ? " [signature only: --depth " + (depth + 1) + " shows it]" : " [signature only]"));
            }
        }
    }
}

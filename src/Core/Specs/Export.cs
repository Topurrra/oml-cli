using System.Text.Json.Nodes;
using OmlCli.Core.Authoring;
using OmlCli.Core.Inspection;
using OmlCli.Core.Reviews;
using OutSystems.Model;
using OutSystems.Model.UI;

namespace OmlCli.Core.Specs;

// `oml export <module.oml> <Element>...`: a screen, block, email, server action or OnException action as structured
// JSON, for code that transforms it (the first is `oml migrate`). It reads the facts describe prints, with describe's
// readers, and writes flows as a spec `flow` list takes them. Keys that start with `_` are facts a spec does not take.
// What cannot be read is said: in a flow's `unsupported` (then `complete` is false) or in the element's `notes`.
// Nothing is guessed.
static partial class Export
{
    internal sealed record ExportError(string element, string error);

    // One result per name, in the order asked; a name that fails gives an ExportError in its place.
    public static List<object> Many(IESpace m, IReadOnlyList<string> paths, bool verify = false)
    {
        var results = new List<object>();
        foreach (var path in paths)
            try { results.Add(One(m, path, verify)); }
            catch (ModelError e) { results.Add(new ExportError(path, e.Message)); }
        return results;
    }

    internal static JsonObject One(IESpace m, string path, bool verify = false)
    {
        try
        {
            var root = ElementPaths.Resolve(m, path);
            var kind =
                root is IEmail ? "Email" : Inspect.IsBlock(root) ? "Block" : root is IScreenSignature ? "Screen"
                : Describe.Kind(root) == "ServerAction" ? "ServerAction" : root is IOnExceptionAction ? "OnException"
                : null;
            if (kind is null)
                throw new ModelError(
                    $"'{path}' is {Describe.Kind(root)} {Describe.Name(root)}: export reads screens, blocks, emails, server actions and OnException actions. Read other elements with oml describe.");
            if (ElementPaths.Referenced(root))
                throw new ModelError(
                    $"'{path}' is {kind} {Describe.Name(root)} of a referenced module: export it from its producer module.");
            using var unreadable = new Unreadable();
            var reader = new Reader(m, verify);
            var element =
                kind is "ServerAction" or "OnException" ? reader.Action(root, kind) : reader.Element(root, kind);
            if (verify) reader.FinishVerify(element, root);
            foreach (var item in unreadable.Items() ?? Array.Empty<Unreadable.Item>())
                if (!FactSources.Any(p => item.part.EndsWith(" property " + p, StringComparison.Ordinal)))   // the typed readers read it already
                    reader.Notes.Add($"could not read {item.part}: {item.reason}");
            element["notes"] = Strings(reader.Notes.Distinct(StringComparer.Ordinal));
            return element;
        }
        catch (System.Reflection.TargetInvocationException e)
        { throw new ModelError($"export '{path}': {(e.InnerException ?? e).Message}"); }
    }

    static JsonArray Strings(IEnumerable<string> items) =>
        new(items.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
    static string Lower(string key) => key.Length == 0 ? key : char.ToLowerInvariant(key[0]) + key[1..];

    // Widget properties that describe's facts already read (under other keys: style, inlineStyle, confirm, ...): the
    // generic reader does not add them again.
    static readonly HashSet<string> FactSources = new(StringComparer.OrdinalIgnoreCase)
    {
        "Value",
            "Text",
            "Variable",
            "Source",
            "SourceBlock",
            "Visible",
            "Condition",
            "TargetWidget",
            "Style",
            "StyleClasses",
            "CustomStyle",
        "Tag",
            "Icon",
            "MarginLeft",
            "InputType",
            "Prompt",
            "Mandatory",
            "Enabled",
            "IsDefault",
            "ConfirmationMessage",
            "Image",
            "SourceEntity",
    };
    // "Url" is not in the list: describe writes url only for an Image, so a Link's address must come from the generic
    // reader, which skips a key the facts already wrote.

    // Node kinds the spec has but no typed reader here reads: their spec keys are read from the generic properties, by
    // name. A flag key is a boolean in the spec. `missing` is a part that cannot be read this way.
    static readonly Dictionary<string, (string spec, (string key, bool flag)[] keys, string? missing)> GenericKinds =
        new()
        {
            ["AttachFileNode"] =
            ("attachFile", new[] { ("fileContent", false), ("fileName", false), ("mimeType", false) }, null),
            ["DownloadNode"] =
            (
                "download",
                new[] { ("fileContent", false), ("fileName", false), ("mimeType", false), ("saveToDisk", true) },
                null),
            ["ExcelToRecordListNode"] =
            ("excelToRecordList", new[] { ("fileContent", false), ("sheetName", false), ("dataType", false) }, null),
            ["RecordListToExcelNode"] =
            (
                "recordListToExcel",
                new[] { ("recordList", false) },
                "its attributeSelection is a list that the reader does not read"),
        };

    sealed partial class Reader
    {
        readonly IESpace m;
        readonly string own;
        readonly bool verify;
        public readonly List<string> Notes = new();
        public Reader(IESpace module, bool verify = false)
        {
            m = module;
            own = ((OutSystems.Model.Applications.IModule)module).Name;
            this.verify = verify;
        }

        // How a spec names an element: by its name in this module (an action of the same screen or block too), and as
        // Module.Name when it lives in a referenced module.
        string RefName(object o)
        {
            if (o is IObjectSignature { Parent: { } scope } && (scope is IScreenSignature || Inspect.IsBlock(scope)))
                return Describe.Name(o);
            var qualified =
                Unreadable.Try(
                    () => "name of " + Unreadable.Where(o), () => Describe.Qualified(m, o), Describe.Name(o));
            return qualified.StartsWith(own + ".", StringComparison.Ordinal) ? qualified[(own.Length + 1)..]
                : qualified;
        }

        // A built-in exception by the module property that holds it (the name a spec takes), else its spec name.
        string ExceptionName(object? exception)
        {
            if (exception is null) return "?";
            foreach (var key in Refs.SystemExceptions)
                if (ReferenceEquals(Reflect.Get(m, key), exception)) return key;
            return RefName(exception);
        }

        string ModuleKind() => WebUi.UiType(m);

        // The part of a tree path for `child` under `parent`, as tree prints it; its name or kind when the parent does
        // not list it.
        static string Seg(object child, IObjectSignature parent)
        {
            if (child is not IObjectSignature element) return Describe.Name(child);
            return Unreadable.Try<string>(() => "path of " + Unreadable.Where(element),
                () =>
                    ElementPaths.Children(parent).Contains(element) ? ElementPaths.Segment(element, parent)
                    : Model.NameOf(element) ?? ElementPaths.Kind(element),
                ElementPaths.Kind(element));
        }

        // Every readable property, read generically (ReviewModel): for what the typed readers do not read.
        SortedDictionary<string, string> GenericProps(object o)
        {
            if (o is not IObjectSignature element) return new(StringComparer.Ordinal);
            var failures = new List<Unreadable.Item>();
            var props =
                Unreadable.Try(
                    () => "properties of " + Unreadable.Where(o),
                    () => ReviewModel.Properties(m, element, failures),
                new SortedDictionary<string, string>(StringComparer.Ordinal));
            foreach (var f in failures)
                if (!FactSources.Any(p => f.part.EndsWith(" property " + p, StringComparison.Ordinal)))   // the typed readers read it already
                    Notes.Add($"could not read {f.part}: {f.reason}");
            return props;
        }

        // The elements its properties point at, read generically (ReviewModel.Targets): { "<property>": "<name>" |
        // ["<names>"] }.
        JsonObject GenericTargets(object o)
        {
            var targets = new JsonObject();
            if (o is not IObjectSignature element) return targets;
            var failures = new List<Unreadable.Item>();
            var found =
                Unreadable.Try(
                    () => "properties of " + Unreadable.Where(o),
                    () => ReviewModel.Targets(element, failures),
                new List<(string property, bool list, string[] names)>());
            foreach (var f in failures) Notes.Add($"could not read {f.part}: {f.reason}");
            foreach (var (property, list, names) in found) targets[Lower(property)] =
                list ? (JsonNode?)Strings(names) : JsonValue.Create(names[0]);
            return targets;
        }

        // Spec keys read from the generic properties by name, ignoring case. A key that is not there is unsupported
        // when required.
        void SpecKeys(
            object owner,
            JsonObject o,
            Action<string> unsupported,
            bool required,
            params (string key, bool flag)[] keys)
        {
            var props = GenericProps(owner);
            foreach (var (key, flag) in keys)
            {
                var hit = props.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
                if (hit.Value is null) { if (required) unsupported($"its {key} could not be read"); continue; }
                if (!flag) o[key] = hit.Value;
                else if (bool.TryParse(hit.Value, out var value)) o[key] = value;
                else unsupported($"its {key} is '{hit.Value}', not True or False");
            }
        }

        public JsonObject Element(IObjectSignature root, string kind)
        {
            var name = Describe.Name(root);
            var flow =
                Inspect.Screens(m).FirstOrDefault(s => ReferenceEquals(s.screen, root)).flow
                ?? (root.Parent is { } parent ? Model.NameOf(parent) : null);
            var path = flow is null ? name : flow + "/" + name;
            var o = new JsonObject
            {
                ["kind"] = kind,
                ["name"] = name,
                ["flow"] = flow,
                ["path"] = path,
                ["moduleKind"] = ModuleKind()
            };
            // Each part is read on its own: a part that cannot be read is left out and named in notes.
            void Part(string key, Func<JsonNode?> read) =>
                Unreadable.Try(() => key + " of " + Unreadable.Where(root), () => { o[key] = read(); });
            if (Reflect.Property(root, "Title") is not null
                && Describe.Text(Reflect.Get(root, "Title")) is { Length: > 0 } title) o["title"] = title;
            if (root is IEmail) o["subject"] = Describe.Expr(root, "Subject");
            Part("inputs", () => Variables(root, "InputParameters", withDefault: true));
            Part("locals", () => Variables(root, "LocalVariables", withDefault: true));
            if (kind != "Email") Part("access", () => Access(root));
            if (Reflect.Property(root, "StyleSheet") is not null)
                o["styleSheet"] = Reflect.Get(root, "StyleSheet") as string ?? "";
            if (Reflect.Property(root, "JavaScript") is not null) o["javaScript"] = Describe.Expr(root, "JavaScript");
            // Only a Traditional screen, block or email has a Preparation (a Reactive one has none, so no key).
            if (WebUi.IsTraditional(m))
            {
                if (kind != "Email" || Reflect.Property(root, "Preparation") is not null)
                    Part(
                        "preparation",
                        () =>
                            Reflect.Get(root, "Preparation") is IObjectSignature preparation
                            ? Flow(preparation, path + "/" + Seg(preparation, root)) : null);
                else Notes.Add("the email's Preparation could not be read");
            }
            Part(
                "actions",
                () => new JsonArray(Describe.List(root, "ScreenActions").OrderBy(Describe.Name, StringComparer.Ordinal)
                .Select(a => (JsonNode?)ScreenAction(a, root, path)).ToArray()));
            // Reactive and Mobile parts (a Traditional screen has none of them): screen aggregates and data actions in
            // the spec's shape, lifecycle handlers and block events.
            if (Describe.List(root, "ScreenAggregates").Any())
                Part(
                    "aggregates",
                    () =>
                        new JsonArray(
                            Describe.List(root, "ScreenAggregates").OrderBy(Describe.Name, StringComparer.Ordinal)
                    .Select(a => (JsonNode?)ScreenAggregate(a, root, path)).ToArray()));
            if (Describe.List(root, "DataActions").Any())
                Part(
                    "dataActions",
                    () =>
                        new JsonArray(Describe.List(root, "DataActions").OrderBy(Describe.Name, StringComparer.Ordinal)
                    .Select(a => (JsonNode?)DataAction(a, root, path)).ToArray()));
            foreach (var key in new[] { "OnInitialize", "OnReady", "OnRender", "OnDestroy", "OnParametersChanged" })
                if (Describe.Handler(root, key) is { } handler) o[Lower(key)] = Describe.Name(handler);
            if (Describe.List(root, "Events").Any())
                Part(
                    "events",
                    () =>
                        new JsonArray(
                            Describe.List(root, "Events").OrderBy(Describe.Name, StringComparer.Ordinal)
                                .Select(e => (JsonNode?)new JsonObject
                                {
                                    ["name"] = Describe.Name(e),
                                    ["mandatory"] = Reflect.Get(e, "IsMandatory") is true,
                                    ["inputs"] = Variables(e, "InputParameters", withDefault: false),
                                }).ToArray()));
            Part("widgets", () => Widgets(root, path));
            return o;
        }

        // A server action in the spec's serverActions shape: function, public, inputs, locals, outputs and flow (oml
        // migrate reads its functions, to copy the ones screens use as client functions). A UI flow's OnException
        // action: its UI flow (uiFlow), locals and flow, its exception handlers first (it has no Start), as the spec's
        // onException takes them.
        public JsonObject Action(IObjectSignature root, string kind)
        {
            var name = Describe.Name(root);
            var o = new JsonObject { ["kind"] = kind, ["name"] = name, ["moduleKind"] = ModuleKind() };
            var path = name;
            if (kind == "ServerAction")
            {
                o["function"] = Reflect.Get(root, "IsFunction") is true || Reflect.Get(root, "Function") is true;
                o["public"] = Reflect.Get(root, "Public") is true;
            }
            else if (root.Parent is { } flow && Model.NameOf(flow) is { } flowName)
            {
                o["uiFlow"] = flowName;
                path = flowName + "/" + name;
            }
            if (Reflect.Get(root, "Description") is string { Length: > 0 } description) o["description"] = description;
            void Part(string key, Func<JsonNode?> read) =>
                Unreadable.Try(() => key + " of " + Unreadable.Where(root), () => { o[key] = read(); });
            if (kind == "ServerAction") Part("inputs", () => Variables(root, "InputParameters", withDefault: false));
            Part("locals", () => Variables(root, "LocalVariables", withDefault: false));
            if (kind == "ServerAction") Part("outputs", () => Variables(root, "OutputParameters", withDefault: false));
            Part("flow", () => Flow(root, path));
            return o;
        }

        // Inputs, locals and outputs in the spec's variable shape. withDefault: always give "default" (an element's
        // inputs and locals); else only when there is one, so a node's variables go into a spec unchanged.
        JsonArray Variables(object owner, string key, bool withDefault)
        {
            var list = new JsonArray();
            foreach (var p in Describe.List(owner, key))
            {
                var v = new JsonObject { ["name"] = Describe.Name(p), ["type"] = Describe.TypeOf(m, p) };
                if (key == "InputParameters" && Reflect.Get(p, "IsMandatory") is bool mandatory)
                    v["mandatory"] = mandatory;
                if (key != "OutputParameters" && Describe.Expr(p, "DefaultValue") is var value
                    && (withDefault || value.Length > 0)) v["default"] = value;
                if (Reflect.Get(p, "Description") is string { Length: > 0 } description) v["description"] = description;
                if (verify) AttachVarVerify(v, p);
                list.Add(v);
            }
            return list;
        }

        // Who may open it. The model widens access by itself: Anonymous includes Registered and every role.
        JsonObject Access(object root)
        {
            var roles = Describe.List(root, "Roles").ToList();
            var anonymous = Reflect.Get(m, "AnonymousRole");
            var registered = Reflect.Get(m, "RegisteredRole");
            return new JsonObject
            {
                ["anonymous"] = anonymous is not null && roles.Contains(anonymous),
                ["registered"] = registered is not null && roles.Contains(registered),
                ["roles"] =
                    Strings(
                        roles.Where(r => !Equals(r, anonymous) && !Equals(r, registered)).Select(RefName)
                            .Order(StringComparer.Ordinal)),
            };
        }

        JsonObject ScreenAction(object action, IObjectSignature owner, string ownerPath)
        {
            var path = ownerPath + "/" + Seg(action, owner);
            var o = new JsonObject
            {
                ["name"] = Describe.Name(action),
                ["inputs"] = Variables(action, "InputParameters", withDefault: false),
                ["locals"] = Variables(action, "LocalVariables", withDefault: false),
                ["outputs"] = Variables(action, "OutputParameters", withDefault: false),
                ["flow"] = action is IObjectSignature body ? Flow(body, path) : null,
            };
            o["_path"] = path;
            return o;
        }

        JsonObject DataAction(object action, IObjectSignature owner, string ownerPath)
        {
            var o = ScreenAction(action, owner, ownerPath);
            if (Reflect.Get(action, "Fetch")?.ToString() is { } fetch)
                o["fetch"] = fetch == "OnDemand" ? "onDemand" : "atStart";
            if (Reflect.Get(action, "ServerRequestTimeout") is int timeout) o["timeout"] = timeout;
            if (Describe.Handler(action, "OnAfterFetch") is { } after) o["onAfterFetch"] = Describe.Name(after);
            return o;
        }

        JsonObject ScreenAggregate(object aggregate, IObjectSignature owner, string ownerPath)
        {
            var path = ownerPath + "/" + Seg(aggregate, owner);
            var o = new JsonObject { ["name"] = Describe.Name(aggregate) };
            Query(aggregate, o, why => Notes.Add($"{path}: {why}"));
            o["_path"] = path;
            return o;
        }
    }
}

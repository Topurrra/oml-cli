using System.Collections;
using System.Text;
using OmlCli.Core.Authoring;
using OmlCli.Core.Specs;
using OutSystems.Model;
using OutSystems.Model.Types;
using OutSystems.Model.UI;

namespace OmlCli.Core.Inspection;

// Read only summaries. Connector children are the persisted source of flow topology.
static partial class Describe
{
    internal static IEnumerable<object> List(object o, string key)
    {
        // Reactive screen actions implement IAction but this build throws for its output contract.
        if (key == "OutputParameters" && o is OutSystems.Model.UI.Mobile.IScreenAction) return [];
        return Reflect.Get(o, key) is IEnumerable xs
            ? Unreadable.Try(() => key + " of " + Unreadable.Where(o), () => xs.Cast<object>().ToArray(), []) : [];
    }
    // The nodes of a flow. The model lists them in hash order, which changes from one run to the next: sorted by key,
    // so what is read from them (comments, generated node names) comes out the same on every run.
    internal static object[] Nodes(object flow) =>
        List(flow, "Nodes").OrderBy(n => (n as IObjectSignature)?.GlobalKey.ToString(), StringComparer.Ordinal)
            .ToArray();
    // The edits path of a refresh node when it differs from "refresh <data source>" (which works when it is unique).
    static string RefreshHandle(object node)
    {
        if (node is not IObjectSignature n || n.Parent is not { } owner) return "";
        if (Model.NameOf(n) is { Length: > 0 } named) return "  [path " + named + "]";
        var alias = "refresh " + Name(Reflect.Get(n, "DataSource"));
        var same =
            ElementPaths.Children(owner)
                .Count(c => c is OutSystems.Model.Logic.Nodes.IRefreshDataNode && Model.NameOf(c) is null
                                                            && "refresh " + Name(
                                                                Reflect.Get(c, "DataSource")) == alias);
        return same == 1 ? "" : "  [path " + ElementPaths.Segment(n, owner) + "]";
    }

    internal static string Name(object? o) =>
        o is null ? "?" : Model.NameOf(o) ?? Reflect.Get(o, "DisplayName") as string ?? ElementPaths.Kind(o);
    internal static string Expr(object o, string key) => Text(Reflect.Get(o, key));
    internal static string Text(object? o) => o is IExpression e ? e.Text : o as string ?? "";
    internal static string Kind(object o)
    {
        if (FieldMappings.Is(o)) return FieldMappings.Kind;
        if (Reflect.Property(o, "HTTPMethod") is not null) return "RESTMethod";
        if (Reflect.Get(o, "EntityKind")?.ToString() == "Static") return "StaticEntity";
        if (Inspect.IsBlock(o)) return "Block";
        if (o is IScreenSignature) return "Screen";
        if (o is IObjectSignature s && s.GetInterface() is { } face) return face.Name[1..].Replace("Signature", "");   // none: a test case, an assert
        return ElementPaths.Kind(o);
    }
    // The kind every command prints for an element. A UI flow, screen or block has one name (Screen, Block, MobileFlow
    // or WebFlow, as inspect and export print it), not the runtime class (WebScreen in a Reactive web app); other
    // elements keep the name path segments use (ElementPaths.Kind).
    internal static string Shown(object o) =>
        ElementPaths.Kind(
            o) is "WebFlow" or "WebScreen" or "WebBlock" or "MobileFlow" or "MobileScreen" or "MobileBlock" ? Kind(o)
                : ElementPaths.Kind(o);
    internal static string Qualified(IESpace m, object o)
    {
        var hit = Refs.All(m).FirstOrDefault(x => ReferenceEquals(x.element, o));
        var name = Name(o);
        if (hit.element is null && o is IObjectSignature { Parent: { } scope }
            && (scope is IScreenSignature || Inspect.IsBlock(scope)))
            name = Name(scope) + "/" + name;
        if (o is IObjectSignature { Parent: { } parent } && Reflect.Property(o, "HTTPMethod") is not null)
            name = Name(parent) + "." + name;
        return (hit.owner ?? ((OutSystems.Model.Applications.IModule)m).Name) + "." + name;
    }
    static bool EntityAction(object o) => o.GetType().GetInterfaces().Any(i => i.Name.Contains("EntityAction"))
        || o.GetType().Name.Contains("EntityAction");

    // Readers that describe and export share: describe prints these facts as text, export as JSON.
    // A parameter's or variable's type as a spec writes it ("Customer Identifier", "List of Order").
    internal static string TypeOf(IESpace m, object p) =>
        Unreadable.Try(
            () => "type of " + Unreadable.Where(p),
            () => Model.Describe(m, Reflect.Get(p, "DataType") as ITypeSignature),
            "?");
    // The handler of a lifecycle or widget event (OnInitialize, OnAfterFetch, ...), or null.
    internal static object? Handler(object o, string key) =>
        Reflect.Get(o, key) is { } evt ? Reflect.Get(evt, "Destination") : null;
    // The arguments that have a value, by parameter name.
    internal static IEnumerable<object> ArgItems(object o) =>
        List(o, "Arguments").Where(a => Expr(a, "Value").Length > 0).OrderBy(ArgName, StringComparer.Ordinal);
    internal static string ArgName(object argument) => Name(Reflect.Get(argument, "Parameter"));
    internal static string Args(object o) =>
        string.Join(
            ", ", ArgItems(o).Select(a => ArgName(a) + " = " + OneLine(Expr(a, "Value")) + FieldMappings.Suffix(a)));
    // An expression typed over several lines in Service Studio stays on its describe line, whole.
    static string OneLine(string text)
    {
        if (text.Contains('\n'))
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\s*[\r\n]+\s*", " ").Trim();
        return text;
    }
    // The node a connector of this kind (Sequence, True, False, Cycle, Otherwise) leads to, or null.
    internal static object? Target(object node, string kind)
    {
        if (node is not IObjectSignature obj) return null;
        return Unreadable.Try(() => $"{kind} connector of {Unreadable.Where(node)}", () =>
            ElementPaths.Children(obj)
                .FirstOrDefault(
                    c => ElementPaths.Kind(c).Equals(kind, StringComparison.OrdinalIgnoreCase)) is { } connector
                ? Reflect.Get(connector, "TargetNode") : null, null);
    }
    // The node a switch case leads to: the target of its Link connector.
    internal static object? CaseTarget(object condition) =>
        Reflect.Get(Reflect.Get(condition, "Link") ?? condition, "TargetNode");
    internal static string CommentText(object comment)
    {
        foreach (var key in new[] { "Text", "Comment", "Label", "Description" })
            if (Text(Reflect.Get(comment, key)) is { Length: > 0 } t) return t;
        return "";
    }
    // The query part of a flow or screen aggregate (sources, joins, filters, ...).
    internal static object QueryBody(object node) => Reflect.Get(node, "AsDatabaseAggregate") ?? node;
    // A join's type in the words of Service Studio and the spec: only with (Inner), with or without (Left), with.
    internal static string JoinWords(object join) => Reflect.Get(join, "JoinType")?.ToString() switch
    {
        "Inner" => "only with",
        "Left" => "with or without",
        _ => "with"
    };
    internal static bool Descending(object sort) => Reflect.Get(sort, "SortDirection")?.ToString() == "Descending";

    // One fact of a widget line: describe prints Text; export reads Group, Key and Value. Group is "prop", "attr"
    // (an HTML attribute), "args" (the widget's own arguments) or "event" (a block instance's event handler).
    // Source is the event object of onClick, onChange and an event handler, for their arguments.
    internal sealed record WidgetFact(string Group, string Key, string Value, string Text, object? Source = null);

    // The facts describe prints for one widget, in its order.
    internal static List<WidgetFact> WidgetFacts(object o)
    {
        var facts = new List<WidgetFact>();
        void Add(string key, string value, string text, string group = "prop", object? source = null) =>
            facts.Add(new(group, key, value, text, source));
        foreach (var key in new[] { "Value", "Text", "Variable", "Source", "SourceBlock", "Visible", "Condition" })
            if (Reflect.Get(o, key) is { } v && (Text(v).Length > 0 || v is IObjectSignature))
            {
                if (key == "Text" && Expr(o, "Value") == Text(v) || key == "Visible"
                    && Text(v).Equals("True", StringComparison.OrdinalIgnoreCase)) continue;
                var label = char.ToLowerInvariant(key[0]) + key[1..];
                var value = Text(v).Length > 0 ? Text(v) : Name(v);
                Add(label, value, label + "=" + value);
            }
        if (Reflect.Get(o, "TargetWidget") is IObjectSignature target)
        {
            var targetName = Name(target);
            Add("targetWidget", targetName, "targetWidget=" + targetName);
        }
        // Traditional Image and List Box (Service Studio's own classes): the image, and the source record list and its
        // attributes.
        if (Reflect.Get(o, "ActualImage") is IObjectSignature picture)
            Add("image", Name(picture), "image=" + Name(picture));
        // A Traditional Combo Box also takes its options from a Source Entity (no record list), and adds its Special
        // List entries.
        if (o.GetType().Name is "Image" or "ListBox" or "ComboBox"
            && o.GetType().FullName!.StartsWith("ServiceStudio.Model.WebWidgets+", StringComparison.Ordinal))
        {
            if (o.GetType().Name == "Image" && Reflect.Get(o, "Type")?.ToString() is { } imageType
                && imageType != "Static") Add("imageType", imageType, "imageType=" + imageType);
            foreach (var key in new[] { "SourceRecordList" })   // url: the generic reader writes it
                if (Text(Reflect.Get(o, key)) is { Length: > 0 } text) Add("source", text, "source=" + text);
            // Source Entity is, in the model, a Source Attribute Parent (an attribute of the entities in scope) whose
            // type is the entity.
            if (o.GetType().Name == "ComboBox" && Text(Reflect.Get(o, "SourceRecordList")).Length == 0
                && Reflect.Get(o, "SourceAttributeParent") is { } entityParent
                    && Reflect.Get(entityParent, "DataType") is OutSystems.Model.Data.IEntitySignature sourceEntity)
                Add("sourceEntity", Name(sourceEntity), "sourceEntity=" + Name(sourceEntity));
            if (List(o, "SpecialList").ToList() is { Count: > 0 } special)
            {
                var entries =
                    string.Join(
                        "; ",
                        special.Select(
                            e =>
                                string.Join(
                                    ", ",
                                    ElementPaths.Children((IObjectSignature)e).Select(Text).Where(t => t.Length > 0))));
                Add("specialList", entries, "specialList=" + entries);
            }
            foreach (var key in new[] { "SourceAttribute", "SourceIdentifierAttribute", "SelectionAttribute" })
                if (Reflect.Get(o, key) is IObjectSignature attribute)
                {
                    var path =
                        (Reflect.Get(o, key + "Parent") is IObjectSignature parent ? Name(parent) + "." : "") + Name(
                            attribute);
                    var label = char.ToLowerInvariant(key[0]) + key[1..];
                    Add(label, path, label + "=" + path);
                }
        }
        // How it looks and behaves: classes, inline style, HTML tag and attributes, input options.
        if (Reflect.Get(o, "Style") is IExpression styleClasses && styleClasses.Text is { Length: > 0 } classes
            && classes != "\"\"") Add("style", classes, "style=" + classes);
        else if (Text(Reflect.Get(o, "StyleClasses")) is { Length: > 0 } classNames && classNames != "\"\"")
            Add("style", classNames, "style=" + classNames);
        if (Reflect.Get(o, "CustomStyle") is string inline && inline.Trim().Length > 0)
            Add("inlineStyle", inline.Trim(), "inlineStyle=\"" + inline.Trim() + "\"");
        if (Reflect.Get(o, "Tag") is string tag && tag.Length > 0) Add("tag", tag, "tag=" + tag);
        if (Reflect.Get(o, "Icon") is string icon && icon.Length > 0) Add("icon", icon, "icon=" + icon);
        if (Reflect.Get(o, "MarginLeft") is { } marginLeft && marginLeft.ToString() is { Length: > 0 } ml)
            Add("marginLeft", ml, "marginLeft=" + ml);
        if (Reflect.Property(o, "InputType") is not null && Reflect.Get(o, "InputType")?.ToString() is { } inputType
            && inputType != "Text") Add("inputType", inputType, "type=" + inputType);
        if (Expr(o, "Prompt") is { Length: > 0 } prompt) Add("prompt", prompt, "prompt=" + prompt);
        if (Expr(o, "Mandatory") is { Length: > 0 } mandatory
            && !mandatory.Equals("False", StringComparison.OrdinalIgnoreCase))
            Add("mandatory", mandatory, "mandatory=" + mandatory);
        if (Expr(o, "Enabled") is { Length: > 0 } enabled
            && !enabled.Equals("True", StringComparison.OrdinalIgnoreCase))
            Add("enabled", enabled, "enabled=" + enabled);
        if (Reflect.Get(o, "IsDefault") is true) Add("isDefault", "True", "[default button]");
        // Reactive keeps the confirmation on the widget, Traditional Web on its On Click event.
        if ((Expr(o, "ConfirmationMessage") is { Length: > 0 } c1 ? c1 : Reflect.Get(o, "OnClick") is { } onClick
            ? Expr(onClick, "ConfirmationMessage") : null) is { Length: > 0 } confirm)
            Add("confirm", confirm, "confirm=" + confirm);
        if (ElementPaths.Kind(o) == "Image")
        {
            if (Reflect.Get(o, "Image") is IObjectSignature image)
            {
                var imageName = Name(image);
                Add("image", imageName, "image=" + imageName);
            }
            else if (Expr(o, "Url") is { Length: > 0 } url) Add("url", url, "url=" + url);
        }
        foreach (var attribute in List(o, "ExtendedProperties"))
            if (Reflect.Get(attribute, "Property") is string attributeName && attributeName.Length > 0)
            {
                var value = Expr(attribute, "Value");
                Add(attributeName, value, "attr " + attributeName + "=" + value, "attr");
            }
        var arguments = Args(o);
        if (arguments.Length > 0) Add("args", arguments, "args=(" + arguments + ")", "args");
        var click = Reflect.Get(o, "OnClick");
        if (click is not null && Reflect.Get(click, "Destination") is { } destination)
        {
            var handler = Name(destination);
            Add(
                "onClick",
                handler,
                "onClick=" + handler + (Args(click) is { Length: > 0 } args ? "(" + args + ")" : ""),
                source: click);
        }
        if (Reflect.Get(o, "OnChange") is { } change && Reflect.Get(change, "Destination") is { } changeHandler)
        {
            var handler = Name(changeHandler);
            Add(
                "onChange",
                handler,
                "onChange=" + handler + (Args(change) is { Length: > 0 } changeArgs ? "(" + changeArgs + ")" : ""),
                source: change);
        }
        // The model gives a widget's events and a block instance's handlers in no fixed order (another order on each
        // load): sorted by event name, so the same module always prints the same text.
        foreach (var evt in List(o, "Events").OrderBy(Name, StringComparer.Ordinal))
            if (Reflect.Get(evt, "Handler") is { } handler)
            {
                var eventName = Name(evt);
                var handlerName = Name(handler);
                Add(eventName, handlerName, eventName + "=" + handlerName);
            }
        foreach (var h in List(o, "EventHandlers").OrderBy(h => Name(Reflect.Get(h, "Event")), StringComparer.Ordinal))
            if (Reflect.Get(h, "Handler") is { } handler)
            {
                var eventName = Name(Reflect.Get(h, "Event"));
                var handlerName = Name(handler);
                Add(eventName, handlerName, "event " + eventName + "=" + handlerName + "(" + Args(h) + ")", "event", h);
            }
        return facts;
    }

    internal sealed record DescribeError(string element, string error);

    // A record, not an anonymous type, so that `history` is left out (also with --pretty) unless it was asked for.
    sealed record Result(string element, string kind, bool? @public, object signature, string text,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization
            .JsonIgnoreCondition.WhenWritingNull)] History.Info? history,
        string[] calls, string[] raises, object uses,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization
            .JsonIgnoreCondition.WhenWritingNull)] Unreadable.Item[]? unreadable);

    // `describe --css`: the whole style sheet of a screen, block, email or theme, to edit before a restyle replaces it.
    public static Sheet StyleSheet(IESpace m, string path)
    {
        var o = ElementPaths.Resolve(m, path);
        if (Reflect.Property(o, "StyleSheet") is null)
            throw new ModelError(
                $"{Kind(o)} {Name(o)} has no style sheet: --css reads screens, blocks, emails and themes.");
        return new Sheet(ElementPaths.PathTo(m, o) ?? Name(o), Kind(o), Reflect.Get(o, "StyleSheet") as string ?? "");
    }

    // `describe --js`: the whole JavaScript of a Script element or a JavaScript node, byte for byte (the text view
    // re-indents it). `inspect` names this command in place of a script body over Inspect.BodyLimit characters.
    public static JsBody JavaScript(IESpace m, string path)
    {
        var o = ElementPaths.Resolve(m, path);
        if (Reflect.Property(o, "JavaScript") is null)
            throw new ModelError(
                $"{Kind(o)} {Name(o)} has no JavaScript: --js reads Script elements and JavaScript nodes.");
        return new JsBody(ElementPaths.PathTo(m, o) ?? Name(o), Kind(o), Expr(o, "JavaScript"));
    }

    // Serialized as { element, kind, javaScript }.
    internal sealed record JsBody(string element, string kind, string javaScript);

    // Serialized as { element, kind, styleSheet }, as before.
    internal sealed record Sheet(string element, string kind, string styleSheet);

    // `describe --css --all`: every theme, screen and block with a style sheet, as { element, kind, styleSheet }.
    public static List<object> AllStyleSheets(IESpace m)
    {
        var owners = new List<object>();
        foreach (var key in new[] { "MobileThemes", "WebThemes" })
            if (Reflect.Get(m, key) is System.Collections.IEnumerable themes) owners.AddRange(themes.Cast<object>());
        owners.AddRange(Inspect.Screens(m).Select(s => (object)s.screen));
        // The model's collections are in hash order: themes first, then by element, so the list is the same on every
        // run.
        return owners.Distinct()
            .Select(o => (o, css: Reflect.Get(o, "StyleSheet") as string ?? ""))
            .Where(x => x.css.Trim().Length > 0)
            .Select(
                x =>
                    (
                        element: (x.o is IObjectSignature s ? ElementPaths.PathTo(m, s) : null) ?? Name(x.o),
                        kind: Kind(x.o),
                        x.css))
            .OrderBy(x => x.kind.Contains("Theme", StringComparison.Ordinal) ? 0 : 1)
                .ThenBy(x => x.element, StringComparer.Ordinal)
            .Select(x => (object)new { x.element, x.kind, styleSheet = x.css })
            .ToList();
    }

    public static object Run(IESpace m, string path, int depth, List<string> searchIn, bool history = false) =>
        Many(m, [path], depth, searchIn, collectErrors: false, history)[0];

    // The readable text of one element without the bodies of what it calls: `oml review --prepare` and `--import` use
    // it.
    internal static string Text(IESpace m, string path) =>
        ((Result)One(m, path, 0, [], false)).text.Replace("\r\n", "\n");

    // One load of the module and of each producer file, however many elements are described.
    // collectErrors: a name that does not resolve becomes a DescribeError entry instead of failing the call.
    public static List<object> Many(
        IESpace m,
        IReadOnlyList<string> paths,
        int depth,
        List<string> searchIn,
        bool collectErrors,
        bool history = false)
    {
        var producers = new List<IESpace>();
        try
        {
            foreach (var input in searchIn)
            {
                var full = Path.GetFullPath(input);
                IEnumerable<string> files =
                    Directory.Exists(full)
                    ? Directory.EnumerateFiles(full, "*.oml", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                    : new[] { full };
                foreach (var file in files.Distinct(StringComparer.OrdinalIgnoreCase))
                    producers.Add(Model.LoadShared(file));
            }
            var results = new List<object>();
            foreach (var path in paths)
                try { results.Add(One(m, path, depth, producers, history)); }
                catch (ModelError e) when (collectErrors) { results.Add(new DescribeError(path, e.Message)); }
            return results;
        }
        finally { foreach (var p in producers) Model.Release(p); }
    }

    static Result One(IESpace m, string path, int depth, List<IESpace> producers, bool history)
    {
        try
        {
            IObjectSignature root;
            using var unreadable = new Unreadable();
            try { root = ElementPaths.Resolve(m, path); }
            catch (ModelError e) when (e is not AmbiguousPathError && path.Contains('.'))
            {
                var own = ((OutSystems.Model.Applications.IModule)m).Name;
                if (path.StartsWith(own + ".", StringComparison.Ordinal)) path = path[(own.Length + 1)..];
                var methods = RestModel.Integrations(m, false).Concat(RestModel.Integrations(m, true))
                    .SelectMany(i => RestModel.Actions(i).Where(a => Name(i) + "." + Name(a) == path))
                        .Cast<IObjectSignature>().ToArray();
                root =
                    methods.Length == 1 ? methods[0] : (IObjectSignature)Refs.Find(m, path, typeof(IObjectSignature));
            }
            var writer = new Writer(m, producers);
            writer.Part("element " + Name(root), () => writer.Element(root, 0));
            // The line follows the element's own text, before any callee body that --depth adds.
            var changes = history ? History.Of(root) : null;
            if (History.Line(changes) is { } line) writer.Buffer.AppendLine().AppendLine(line);
            writer.Expand(depth);
            var signature =
                Unreadable.Try(
                    "signature",
                    () => writer.Signature(root),
                    new { inputs = Array.Empty<object>(), outputs = Array.Empty<object>() });
            return new Result(
                Unreadable.Try("qualified name", () => Qualified(m, root), Name(root)),
                Kind(root),
                Reflect.Get(root, "Public") as bool?,
                signature,
                writer.Buffer.ToString().TrimEnd(),
                changes,
                writer.Calls.Keys.ToArray(), writer.Raises.ToArray(),
                new
                {
                    entities = writer.Entities.ToArray(),
                    structures = writer.Structures.ToArray(
                    ),
                    screens = writer.Screens.ToArray()
                }, unreadable.Items());
        }
        catch (System.Reflection.TargetInvocationException e)
        { throw new ModelError($"describe '{path}': {(e.InnerException ?? e).Message}"); }
    }
}

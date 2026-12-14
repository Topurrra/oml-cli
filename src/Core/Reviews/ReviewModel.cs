using System.Collections;
using System.Globalization;
using System.Reflection;
using OmlCli.Core.Authoring;
using OmlCli.Core.Inspection;
using OmlCli.Shared;
using OutSystems.Model;
using OutSystems.Model.Types;

namespace OmlCli.Core.Reviews;

// `oml review`: one module as a flat list of its own elements, keyed by the model's GlobalKey, so a renamed element is
// still the same element. Each element keeps its readable properties as text. Parts that are not changes of their own
// are folded into their owner: expressions into the property that holds them, a node's connectors into its "next"
// steps, arguments, assignments, widget attributes and event handlers into properties of the node or widget.
static class ReviewModel
{
    internal sealed class Item
    {
        public required string Key, Kind;
        public string? Name;
        public string? Parent;       // key of the element that holds it; null at the top
        public required string Unit; // key of the top element it belongs to: an entity, an action, a screen, a reference...
        public readonly SortedDictionary<string, string> Props = new(StringComparer.Ordinal);
        public readonly List<(string label, string target)> Next = new(); // a flow node's connectors: label -> target node key
        public bool IsNode, IsWidget;
        static readonly string[] MainProps =
            [
                "Identifier",
                "Condition",
                "Value",
                "Attribute",
                "Source",
                "Variable",
                "Text",
                "SourceBlock",
                "Action",
                "Destination"];
        public string Label => Name ?? Main ?? Kind;
        // What an unnamed element is about: a filter's condition, a sort's attribute, a widget's value.
        public string? Main => MainProps
            .Select(p => Props.GetValueOrDefault(p)).FirstOrDefault(v => !string.IsNullOrEmpty(v));
    }

    internal sealed class Snapshot
    {
        public required string Module, Key;
        public readonly Dictionary<string, Item> Items = new(StringComparer.Ordinal);
        public readonly List<string> Order = new(); // walk order, for a stable report
        public readonly List<Unreadable.Item> Unreadable = new(); // parts whose getters threw; they are left out of the comparison
        public void Fail(Func<string> part, TargetInvocationException e) =>
            Unreadable.Add(new(part(), $"{(e.InnerException ?? e).GetType().Name}: {(e.InnerException ?? e).Message}"));
    }

    // Properties that are not something a person changes: identity, canvas position, Service Studio's authorship
    // record, validation state, values derived from other elements, and child lists (the children are compared
    // themselves).
    static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
    {
        "Name",
            "GlobalKey",
            "Key",
            "Parent",
            "Children",
            "Referers",
            "WasDeleted",
            "ObjectKey",
            "ESpace",
            "Module",
            "Digest",
            "IsValid",
        "HorizontalPosition", "VerticalPosition",
        "CreatedBy", "LastModifiedBy", "LastModifiedDate", "LastMergedBy", "LastMergedDate",
        "TargetNode",
            "SourceNode",
            "Target",
            "Targets",
            "TrueTarget",
            "FalseTarget",
            "CycleTarget",
            "OtherwiseTarget",
            "IncomingConnectors",
        "Nodes", "Arguments", "Conditions", "Link", "Widgets", "Entries", "Sources", "Filters", "Sorts",
        "Owner",
            "OwnerESpace",
            "IsInitialized",
            "HasValidationProperties",
            "IsValidationAggregator",
            "HasGridColsWidth",
            "HasFillParentWidth",
        "Icon",
            "ParentStructure",
            "TypeKind",
            "ListElementType",
            "VisibleWasExpression",
            "WidgetTypesToProcess",
            "IsAnonymous",
            "IsStaticEntity",
        "EffectiveMarginLeft",
            "EffectiveWidth",
            "ThemeBeingUsed",
            "HasScreenDestination",
            "ElementType",
            "ParentFolder",
            "RuntimePath",
        "ExpandedInWebEditor",
            "DesignMode",
            "AsFullAggregate",
            "AsDatabaseAggregate",
            "RootOperation",
            "SourceOperation",
        "ContextForAfterReplaceData", "IsFunction", "IdentifierType", "IsDisabled",
        "CheckRoleAction", "GrantRoleAction", "RevokeRoleAction", // generated; the system roles throw for them
    };
    // The only lists that are compared as a property: they hold references to other elements, not children.
    static readonly HashSet<string> Lists = new(StringComparer.Ordinal) { "Roles", "RequiredScripts" };

    static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, PropertyInfo[]> readable = new();
    static PropertyInfo[] Readable(object o) => readable.GetOrAdd(o.GetType(), _ =>
    {
        var all = Reflect.Interfaces(o)
            .SelectMany(i => i.GetProperties())
                .Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && !Skip.Contains(p.Name))
            .Where(
                p =>
                    !typeof(IEnumerable).IsAssignableFrom(p.PropertyType) || p.PropertyType == typeof(string)
                    || p.PropertyType == typeof(byte[]) || Lists.Contains(p.Name))
            .GroupBy(p => p.Name).Select(g => g.First()).OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
        // On parameters and attributes, Type repeats DataType. Elsewhere (a Traditional Web input) it is a setting of
        // its own.
        return all.Any(p => p.Name == "DataType") ? all.Where(p => p.Name != "Type").ToArray() : all;
    });

    static bool IsConnector(object o) =>
        Reflect.Interfaces(o).Any(i => i.Name.EndsWith("Connector", StringComparison.Ordinal))
        && Reflect.Property(o, "TargetNode") is not null;
    static bool IsArgument(object o) => Reflect.Interfaces(o).Any(i => i.Name is "IArgumentSignature" or "IArgument");

    // Folded into the owner's properties or "next" steps instead of being elements of their own.
    static bool Folded(IObjectSignature o) =>
        o is IExpression || o is OutSystems.Model.Logic.Nodes.ISwitchCondition || IsConnector(o) || IsArgument(o)
        || Kind(o) is "Assignment" or "UILifeCycleEvent" or "ExtendedProperty";
    // Made by the platform from their owner (entity actions, a role's or timer's actions, a process's launch action,
    // derived types such as identifier, list and aggregate output types): never changed by a person, so not compared.
    // Entities, structures and the structures of a REST API are types too, and are compared.
    internal static bool Generated(IObjectSignature o) => Kind(o) is "EntityAction" or "Action" or "RoleException"
        || o is ITypeSignature && o is not OutSystems.Model.Data.IEntitySignature
            && o is not OutSystems.Model.Data.IStructureSignature && Kind(o) != "RestStructure";
    // Containers that only group elements: a UI flow, a folder, an aggregate's internal operations.
    static bool Transparent(IObjectSignature o) =>
        Kind(o) is var kind && (kind.EndsWith("Flow", StringComparison.Ordinal) && o is not IFlowNodeSignature
        || kind.EndsWith("Folder", StringComparison.Ordinal) || kind.EndsWith("Operation", StringComparison.Ordinal));

    public static Snapshot Read(IESpace m)
    {
        var snap = new Snapshot
        {
            Module = ((OutSystems.Model.Applications.IModule)m).Name,
            Key = ((IObjectSignature)m).GlobalKey.ToString()!
        };
        var seen = new HashSet<IObjectSignature>();
        void Visit(IObjectSignature o, string? parent, string? unit, string? flow)
        {
            foreach (var child in Children(o, snap))
            {
                if (!seen.Add(child) || Folded(child) || Generated(child)) continue;
                // A UI flow passes its name to its screens and blocks: moving one to another flow changes its URL.
                if (Transparent(child))
                {
                    Visit(
                        child,
                        parent,
                        unit,
                        unit is null && Kind(child).EndsWith("Flow", StringComparison.Ordinal) ? Model.NameOf(child)
                            : flow);
                    continue;
                }
                // A static record is known by its identifier.
                var name =
                    Model.NameOf(child)
                    ?? (child is OutSystems.Model.Data.IRecord ? Get(child, "Identifier", snap)?.ToString() : null);
                if (unit is null && name is null) continue; // platform parts of the module (system exceptions, built-in destinations)
                var key = child.GlobalKey.ToString()!;
                var item = new Item
                {
                    Key = key,
                    Kind = Kind(child),
                    Name = name,
                    Parent = parent,
                    Unit = unit ?? key,
                    IsNode =
                        child is IFlowNodeSignature
                        && !(o is OutSystems.Model.UI.IScreenSignature || Inspect.IsBlock(o)),
                    IsWidget = child is OutSystems.Model.UI.IWidgetSignature
                };
                if (!snap.Items.TryAdd(key, item)) continue;
                snap.Order.Add(key);
                if (child is IReference) { References(child, key, snap); continue; }
                Fill(m, child, item, snap);
                if (unit is null && flow is not null && item.Kind is "Screen" or "Block") item.Props["ui flow"] = flow;
                // A role's and a timer's children are generated actions; a static record's are its values (in Fill).
                if (item.Kind is not ("Role" or "Timer" or "Record")) Visit(child, key, unit ?? key, flow);
            }
        }
        Visit(m, null, null, null);
        return snap;
    }

    // A widget subtree as text: kinds, names and readable properties, without keys. replaceWidgets compares the widgets
    // it removes with the ones it built: equal text means the spec asked for what the module already has.
    internal static string Fingerprint(IESpace m, IEnumerable<IObjectSignature> roots)
    {
        var snap = new Snapshot { Module = "", Key = "" };
        // Widgets keep their order; other children (a block instance's event handlers) are sorted, as their order means
        // nothing.
        string Walk(IObjectSignature o, int depth)
        {
            if (Folded(o) || Generated(o)) return "";
            var item = new Item { Key = "", Kind = Kind(o), Name = Model.NameOf(o), Unit = "" };
            Fill(m, o, item, snap);
            var text =
                new System.Text.StringBuilder().Append(depth).Append('|').Append(item.Kind).Append('|')
                    .Append(item.Name);
            // An unnamed event handler is keyed by its element key in Fill: compare its value only.
            static bool Keyed(string key) =>
                !key.Contains(' ') && !System.Text.RegularExpressions.Regex.IsMatch(key, "^[A-Za-z]+$");
            foreach (var (key, value) in item.Props.OrderBy(
                p => Keyed(p.Key) ? "~event " + p.Value : p.Key, StringComparer.Ordinal))
                text.Append('|').Append(Keyed(key) ? "event" : key).Append('=').Append(value);
            text.AppendLine();
            var children = Children(o, snap);
            foreach (var child in children.Where(c => c is OutSystems.Model.UI.IWidgetSignature))
                text.Append(Walk(child, depth + 1));
            foreach (var other in children.Where(c => c is not OutSystems.Model.UI.IWidgetSignature)
                .Select(c => Walk(c, depth + 1)).Order(StringComparer.Ordinal)) text.Append(other);
            return text.ToString();
        }
        return string.Concat(roots.Select(r => Walk(r, 0)));
    }

    // Every readable property of one element as text, read generically (no member names), as review compares them; also
    // its arguments, attributes, assignments and event handlers under keys with a space. Export reads with it what its
    // typed readers do not cover. Parts whose getters throw are added to `unreadable` and left out.
    internal static SortedDictionary<string, string> Properties(
        IESpace m, IObjectSignature o, List<Unreadable.Item> unreadable)
    {
        var snap = new Snapshot { Module = "", Key = "" };
        var item = new Item { Key = "", Kind = Kind(o), Name = Model.NameOf(o), Unit = "" };
        Fill(m, o, item, snap);
        unreadable.AddRange(snap.Unreadable);
        return item.Props;
    }

    // Lists of the elements that point at this one, not elements it points at.
    static readonly HashSet<string> Incoming = new(StringComparer.Ordinal) { "Referers", "IncomingConnectors" };

    // Every property whose value is another element or a list of elements, as names: what Properties leaves out (a
    // list, such as the widgets an Ajax Refresh node refreshes). Export puts them in a node's `_targets`. The element's
    // own parts, the elements it sits in, expressions, types and unnamed elements are left out. Properties come from
    // the same model interfaces as Readable's (without its Skip list: a node's widgets are there); getters that throw
    // are added to `unreadable`, as Properties does.
    internal static List<(string property, bool list, string[] names)> Targets(
        IObjectSignature o, List<Unreadable.Item> unreadable)
    {
        var snap = new Snapshot { Module = "", Key = "" };
        var above = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var up = Get(o, "Parent", snap);
        while (up is IObjectSignature parent && above.Add(parent)) up = Get(parent, "Parent", snap);
        bool Wanted(object x) =>
            x is IObjectSignature element && x is not IExpression && x is not ITypeSignature && !ReferenceEquals(x, o)
            && !above.Contains(x) && !Owns(o, element) && Model.NameOf(x) is { Length: > 0 };
        var targets = new List<(string property, bool list, string[] names)>();
        var properties = Reflect.Interfaces(o)
            .SelectMany(i => i.GetProperties())
                .Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && !Incoming.Contains(p.Name)
                && !p.PropertyType.IsValueType && p.PropertyType != typeof(string) && p.PropertyType != typeof(byte[]))
            .GroupBy(p => p.Name).Select(g => g.First()).OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
        foreach (var p in properties)
        {
            object? v;
            try { v = p.GetValue(o); }
            catch (TargetInvocationException e)
            {
                snap.Fail(() => Unreadable.Where(o) + " property " + p.Name, e);
                continue;
            }
            if (v is IObjectSignature single)
            {
                if (Wanted(single)) targets.Add((p.Name, false, new[] { Model.NameOf(single)! }));
            }
            else if (v is IEnumerable items)
            {
                string[] names;
                try { names = items.Cast<object>().Where(Wanted).Select(x => Model.NameOf(x)!).ToArray(); }
                catch (TargetInvocationException e)
                {
                    snap.Fail(() => Unreadable.Where(o) + " property " + p.Name, e);
                    continue;
                }
                if (names.Length > 0) targets.Add((p.Name, true, names));
            }
        }
        unreadable.AddRange(snap.Unreadable);
        return targets;
    }

    // A reference lists the elements this module uses from another module, by name: their insides belong to the
    // producer. Screens and blocks sit inside the reference's UI flows (and folders), so those are walked through, not
    // listed.
    static void References(IObjectSignature reference, string key, Snapshot snap)
    {
        foreach (var element in Children(reference, snap))
        {
            if (Transparent(element)) { References(element, key, snap); continue; }
            if (Model.NameOf(element) is not { } name) continue;
            var item = new Item
            {
                Key = element.GlobalKey.ToString()!,
                Kind = Kind(element),
                Name = name,
                Parent = key,
                Unit = key
            };
            if (snap.Items.TryAdd(item.Key, item)) snap.Order.Add(item.Key);
        }
    }

    static IObjectSignature[] Children(IObjectSignature o, Snapshot snap)
    {
        try { return ElementPaths.Children(o).ToArray(); }
        catch (TargetInvocationException e) { snap.Fail(() => "children of " + Unreadable.Where(o), e); return []; }
    }

    // Describe's kind names, or the concrete type for platform objects that name no model interface.
    internal static string Kind(IObjectSignature o)
    {
        try { return Describe.Kind(o); }
        catch (NullReferenceException) { return ElementPaths.Kind(o); }
    }

    static void Fill(IESpace m, IObjectSignature o, Item item, Snapshot snap)
    {
        foreach (var p in Readable(o))
            // A flow node's Label and a static record's Identifier are its name, already compared; a Traditional Web
            // button's Label is its text.
            if (Value(m, o, p, snap) is { Length: > 0 } text
                && !(p.Name is "Label" or "Identifier" && text == item.Name)) item.Props[p.Name] = text;
        // A secret site property's default is never carried: the snapshot, the packet and the reports hold the mask.
        if (SecretValue.IsSecret(o) && item.Props.ContainsKey("DefaultValue"))
            item.Props["DefaultValue"] = SecretValue.Mask;
        // A static record's values share their keys with the entity's attributes: they are properties of the record.
        if (o is OutSystems.Model.Data.IRecord)
            foreach (var value in Get(o, "AttributeValues", snap) as IEnumerable ?? Array.Empty<object>())
                item.Props[
                    "value " + (Get(value, "Attribute", snap) is { } attribute ? Model.NameOf(attribute) : "?")] =
                        Text(Get(value, "Value", snap));
        if (o is OutSystems.Model.Data.IEntitySignature)
            foreach (var index in EntityIndexes.Indexes(o))
                item.Props["index " + EntityIndexes.IndexName(index)] =
                    string.Join(
                        ", ", EntityIndexes.Columns(index)) + (Reflect.Get(index, "Unique") is true ? " (unique)" : "");
        var cases = 0;
        foreach (var c in Children(o, snap))
        {
            if (IsConnector(c)) item.Next.Add((ElementPaths.Kind(c), Target(c, snap)));
            else if (IsArgument(c) && Get(c, "Value", snap) is IExpression { Text.Length: > 0 } value)
            {
                var argument =
                    "argument " + (Get(c, "Parameter", snap) is { } parameter ? Model.NameOf(parameter) : "?");
                item.Props[argument] = value.Text;
                Mappings(c, argument, item);
            }
            else if (c is OutSystems.Model.Logic.Nodes.ISwitchCondition)
                item.Next.Add(
                    (
                        "case "
                            + (Get(c, "Value", snap) is IExpression { Text.Length: > 0 } e ? e.Text
                            : (++cases).ToString(CultureInfo.InvariantCulture)),
                        Target(Get(c, "Link", snap) ?? c, snap)));
            else if (c is IExpression) continue;
            else if (Kind(c) == "Assignment")
            {
                item.Props["set " + Text(Get(c, "Variable", snap))] = Text(Get(c, "Value", snap));
                Mappings(c, "set " + Text(Get(c, "Variable", snap)), item);
            }
            else if (Kind(c) == "ExtendedProperty")
                item.Props["attribute " + (Model.NameOf(c) ?? Text(Get(c, "Property", snap)))] =
                    Text(Get(c, "Value", snap));
            else if (Kind(c) == "UILifeCycleEvent" && Get(c, "Destination", snap) is IObjectSignature handler)
            {
                var args =
                    Children(c, snap).Where(IsArgument)
                        .Select(
                            a =>
                                (
                                    name: Get(a, "Parameter", snap) is { } p ? Model.NameOf(p) : "?",
                                    value: Text(Get(a, "Value", snap))))
                    .Where(a => a.value.Length > 0).OrderBy(a => a.name, StringComparer.Ordinal)
                        .Select(a => a.name + " = " + a.value).ToList();
                var key = c.GlobalKey.ToString()!;
                item.Props[Model.NameOf(c) ?? key[(key.LastIndexOf('#') + 1)..]] =
                    (Model.NameOf(handler) ?? Kind(handler))
                    + (args.Count > 0 ? "(" + string.Join(", ", args) + ")" : "");
            }
        }
        item.Next.Sort(
            (a, b) =>
                string.CompareOrdinal(a.label, b.label) is var byLabel and not 0 ? byLabel
                : string.CompareOrdinal(a.target, b.target));
    }

    // The per-field mappings of an argument or assignment are part of its value: `argument Item.LastId`.
    static void Mappings(IObjectSignature owner, string key, Item item)
    {
        foreach (var mapping in FieldMappings.Of(owner))
            if (FieldMappings.Text(mapping) is { Length: > 0 } text)
                item.Props[key + "." + FieldMappings.Field(mapping)] = Expressions.Canonical(text) ?? text;
    }

    static string Target(object connector, Snapshot snap) =>
        Get(connector, "TargetNode", snap) is IObjectSignature t ? t.GlobalKey.ToString()! : "";
    static string Text(object? o) =>
        o is IExpression e ? Expressions.Canonical(e.Text) ?? e.Text : o as string
        ?? (o is not null ? Model.NameOf(o) ?? "" : "");

    static object? Get(object o, string name, Snapshot snap)
    {
        try { return Reflect.Property(o, name)?.GetValue(o); }
        catch (TargetInvocationException e)
        {
            snap.Fail(() => Unreadable.Where(o) + " property " + name, e);
            return null;
        }
    }

    // Some platform types (the None type) throw for Parent: they belong to no element.
    static bool Owns(object o, IObjectSignature child)
    {
        try { return ReferenceEquals(child.Parent, o); }
        catch (InvalidOperationException) { return false; }
    }

    // The "GroupBy" source that a grouped aggregate's group sorts and filters read: the model's Source getter casts it
    // to an AddSource and throws ("Unable to cast object of type 'GroupBy' ..."). The operation named in the message is
    // the source.
    static string? GroupSource(PropertyInfo p, TargetInvocationException e) =>
        p.Name == "Source" && e.InnerException is InvalidCastException { Message: var text }
            && System.Text.RegularExpressions.Regex.Match(
                text, "object of type '(\\w*GroupBy\\w*)'") is { Success: true } hit ? hit.Groups[1].Value : null;

    static string? Value(IESpace m, IObjectSignature o, PropertyInfo p, Snapshot snap)
    {
        object? v;
        try { v = p.GetValue(o); }
        catch (TargetInvocationException e) when (GroupSource(p, e) is { } group) { return group; }
        catch (TargetInvocationException e)
        {
            snap.Fail(() => Unreadable.Where(o) + " property " + p.Name, e);
            return null;
        }
        switch (v)
        {
            case null: return null;
            case string s: return s;
            case IExpression e: return Expressions.Canonical(e.Text) ?? e.Text;
            case ITypeSignature t: return Model.Describe(m, t);
            // Platform elements have no name but a display name ("All Exceptions").
            case IObjectSignature r:
                return Owns(o, r) ? null : Model.NameOf(r) ?? Get(r, "DisplayName", snap) as string ?? Kind(r);
            case byte[] bytes:
                return bytes.Length == 0 ? null
                    : $"{bytes.Length} bytes, SHA-256 {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..12]}";
            case bool or int or long or decimal or double or Enum:
                return Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
            case IEnumerable list:
                var names = list.Cast<object>().Select(x => Model.NameOf(x) ?? "?").Order(StringComparer.Ordinal);
                return string.Join(", ", names);
            default: return null;
        }
    }
}

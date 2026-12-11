using System.Globalization;
using System.Text.RegularExpressions;
using OmlCli.Core.Checks;
using OmlCli.Core.Inspection;
using OmlCli.Core.Specs;
using OmlCli.Shared;
using OutSystems.Model;

namespace OmlCli.Core.Models;

class AmbiguousPathError(string message, IReadOnlyList<string>? paths = null) : ModelError(message)
{
    // The exact path of each match (the ones that have one): a read can show them all.
    public IReadOnlyList<string> Paths { get; } = paths ?? [];
}

// Element paths, the one syntax that describe, tree, edits, copy, folders and tidyFlows read:
//   Name a name; from the module: this module's own top-level element, then a referenced one, then a nested one
//   A/B/C         each part searched breadth-first under the one before (B need not be a direct child of A)
//   Kind:Name     only elements of that kind (Screen:Orders, Entity:Orders, Flow:Admin)
//   Module.Name   first part only: an element of that module (this module or a reference)
//   Kind[i]       the i-th child of that kind, as tree prints unnamed parts
// Directly under an action, a name that an input or output parameter and a flow node both carry means the parameter
// when it ends the path (`Pick/Response`); `Pick/Assign:Response` is the node. Before another part, the rest of the
// path chooses. Each part takes the first group of candidates that has a match (own top-level, referenced, then each
// breadth-first level). Within that group, the rest of the path picks; it never falls through to a later group.
static class ElementPaths
{
    public static string Kind(object o) =>
        FieldMappings.Is(o) ? FieldMappings.Kind : Reflect.Get(o, "CustomWidgetDescriptor") is { } descriptor
        ? descriptor.GetType().Name.Replace("Descriptor", "") : o.GetType().Name;

    // Children in an order that is the same on every load. The model's Children enumeration varies between loads (the
    // saved order does not) for flow nodes, connectors, switch conditions, arguments, and the members of a screen or
    // block (inputs, locals, aggregates, actions, events). Those follow the parent's Conditions list or their
    // parameter's position, then their GlobalKey, after the other children (widgets and the rest) in model order.
    public static IEnumerable<IObjectSignature> Children(IObjectSignature o)
    {
        if (Remembered.Children is { } memo)
        {
            if (memo.TryGetValue(o, out var known)) return known;
            // A child list that cannot be read whole is not remembered: the caller meets the failure as without a memo.
            try { return memo[o] = ChildrenNow(o).ToArray(); }
            catch (Exception e) when (e is not OutOfMemoryException) { return ChildrenNow(o); }
        }
        return ChildrenNow(o);
    }

    // While a module is only read and many elements are visited (a read store build: ReadStoreBuild), Children, PathTo
    // and Refs.All remember their answers for that module; outside such a scope nothing is remembered (the default).
    // The model must not change inside the scope.
    internal static class Remembered
    {
        [ThreadStatic] internal static Dictionary<IObjectSignature, IObjectSignature[]>? Children;
        [ThreadStatic] internal static Dictionary<IObjectSignature, string?>? Paths;
        [ThreadStatic] internal static IObjectSignature? PathsRoot;
        [ThreadStatic] internal static Dictionary<object, List<(string owner, object element)>>? Refs;
        // Groups' indexes (IndexedGroups): per scope its breadth levels by name and by Kind[i]; per parent each child's
        // Kind[i] place; per module its own top-level and referenced elements by name.
        [ThreadStatic] internal static Dictionary<IObjectSignature,
            Dictionary<string, List<(int level, int pos, IObjectSignature o)>>>? ByName, ByIndex;
        [ThreadStatic] internal static Dictionary<IObjectSignature, Dictionary<IObjectSignature, int>>? Places;
        [ThreadStatic] internal static Dictionary<IESpace,
            (Dictionary<string, List<(int pos, IObjectSignature o)>> own,
            Dictionary<string, List<(int pos, IObjectSignature o)>> refs)>? Tops;
    }

    public static IDisposable Remember()
    {
        var outer =
            (
                Remembered.Children,
                Remembered.Paths,
                Remembered.PathsRoot,
                Remembered.Refs,
                Remembered.ByName,
                Remembered.ByIndex,
                Remembered.Places,
                Remembered.Tops);
        Remembered.Children = new(ReferenceEqualityComparer.Instance);
        Remembered.Paths = new(ReferenceEqualityComparer.Instance);
        Remembered.PathsRoot = null;
        Remembered.Refs = new(ReferenceEqualityComparer.Instance);
        Remembered.ByName = new(ReferenceEqualityComparer.Instance);
        Remembered.ByIndex = new(ReferenceEqualityComparer.Instance);
        Remembered.Places = new(ReferenceEqualityComparer.Instance);
        Remembered.Tops = new(ReferenceEqualityComparer.Instance);
        return new Forget(
            () =>
                (
                    Remembered.Children,
                    Remembered.Paths,
                    Remembered.PathsRoot,
                    Remembered.Refs,
                    Remembered.ByName,
                    Remembered.ByIndex,
                    Remembered.Places,
                    Remembered.Tops) = outer);
    }
    sealed class Forget(Action undo) : IDisposable { public void Dispose() => undo(); }

    static IEnumerable<IObjectSignature> ChildrenNow(IObjectSignature o)
    {
        // A field mapping holds its source expression; an argument or assignment holds its mappings (see
        // FieldMappings).
        if (FieldMappings.Is(o)) return FieldMappings.Source(o) is IObjectSignature { } source ? [source] : [];
        var mappings = FieldMappings.Of(o);
        return mappings.Count == 0 ? Direct(o) : Direct(o).Concat(mappings);
    }

    static IEnumerable<IObjectSignature> Direct(IObjectSignature o)
    {
        var all = o.Children.Distinct().ToList();
        // Test cases (Service Studio's Tests) and entity diagrams are module children the public model leaves out.
        if (o is IESpace)
            foreach (var hidden in new[] { "TestCases", "EntityDiagrams" })
                if (Reflect.Get(o, hidden) is System.Collections.IEnumerable items)
                    all.AddRange(items.OfType<IObjectSignature>().Where(t => !all.Contains(t)));
        var member = Cached(holders, o, () => o is OutSystems.Model.UI.IScreenSignature || Inspect.IsBlock(o));
        bool Moves(IObjectSignature c) => member ? c is not OutSystems.Model.UI.IWidgetSignature : Varies(c);
        if (!all.Any(Moves)) return all;
        return all.Where(c => !Moves(c)).Concat(Ordered(all.Where(Moves), o));
    }

    // Per concrete type: Children runs for every object a reader or the resolver visits.
    static readonly Dictionary<Type, bool> holders = new(), varies = new();
    static bool Cached(Dictionary<Type, bool> cache, object o, Func<bool> compute)
    {
        lock (cache)
        {
            if (!cache.TryGetValue(o.GetType(), out var value)) cache[o.GetType()] = value = compute();
            return value;
        }
    }
    static bool Varies(IObjectSignature c) =>
        Cached(varies, c, () => c is IFlowNodeSignature or OutSystems.Model.Logic.Nodes.ISwitchCondition
        || c.GetType().GetInterfaces()
            .Any(
                i =>
                    i.Name is "IArgumentSignature" or "IArgument"
                    || i.Name.EndsWith("Connector", StringComparison.Ordinal))) || Sorted(c);

    // Children the model keeps in unordered collections, with no list or parameter to follow: entity, role and process
    // actions (CreateEntity, CheckRole, ...), an entity's static records and indexes, process callbacks
    // (OnProcessStart, OnActivityClose, ...), an aggregate's operations (AddSource, CombineSources, GroupBy) and a
    // join's sources, a block instance's event handlers, and a static record's values. They sort by kind, then
    // attribute position (record values), then name, then GlobalKey, so that Kind[i] names the same element on every
    // load.
    static readonly Dictionary<Type, bool> sorted = new();
    static bool Sorted(object c) =>
        Cached(sorted, c, () => c.GetType().Name.EndsWith("EntityIndex", StringComparison.Ordinal)
        || c.GetType().GetInterfaces()
            .Any(i => i.Name is "ISystemAction" or "ICallback" or "IRecord" or "IOperation" or "IAliasedSource"
            or "ICustomEventHandler" or "IRecordAttributeValue"));
    // A static record has no name for paths but its identifier (Name); an event handler: the event it handles.
    static string SortName(object c) => Model.NameOf(c) is { Length: > 0 } name ? name
        : Reflect.Get(c, "Name") is string { Length: > 0 } identifier ? identifier
        : Reflect.Get(c, "Event") is { } handled ? Model.NameOf(handled) ?? "" : "";

    // Switch conditions keep their evaluation order. Screen members sort by GlobalKey: their typed lists vary too.
    static readonly string[] TypedLists = ["Conditions"];

    // Elements of a list whose model order varies (also describe's exception handlers and inspect's process nodes), in
    // the same stable order on every load.
    public static IEnumerable<T> Ordered<T>(
        IEnumerable<T> items, IObjectSignature? parent = null) where T : IObjectSignature
    {
        // A referenced module's proxy may throw for these getters: the element then sorts by GlobalKey only.
        static object? Get(object o, string key)
        {
            try { return Reflect.Property(o, key)?.GetValue(o); }
            catch (System.Reflection.TargetInvocationException) { return null; }
        }
        var lists =
            parent is null ? []
            : TypedLists.Select(
                key => Get(parent, key) is System.Collections.IEnumerable xs ? xs.Cast<object>().ToList() : null)
                    .ToList();
        (int, int) Rank(T c)
        {
            for (var i = 0; i < lists.Count; i++)
                if (lists[i]?.IndexOf(c) is int at && at >= 0) return (i, at);
            if (Get(c, "Parameter") is IObjectSignature { Parent: { } owner } parameter
                && Get(owner, "InputParameters") is System.Collections.IEnumerable inputs
                && inputs.Cast<object>().ToList().IndexOf(parameter) is var position && position >= 0)
                    return (lists.Count, position);
            return (int.MaxValue, 0);
        }
        return items.OrderBy(Rank)
            .ThenBy(c => Sorted(c) ? Kind(c) : "", StringComparer.Ordinal)
            .ThenBy(c => Sorted(c) && Get(c, "AttributeIndex") is int position ? position : 0)
            .ThenBy(c => Sorted(c) ? SortName(c) : "", StringComparer.Ordinal)
            .ThenBy(c => c.GlobalKey.ToString(), StringComparer.Ordinal);
    }

    // A name that a path can carry: no '/', and no "[digits]" at the end (that reads as an index).
    static bool Plain(string? name) =>
        !string.IsNullOrEmpty(name) && !name.Contains('/') && !Regex.IsMatch(name, @"\[\d+\]$");

    public static string Segment(IObjectSignature o, IObjectSignature parent)
    {
        var name = Model.NameOf(o);
        if (Plain(name) && Children(parent).Count(c => Model.NameOf(c) == name) == 1) return name!;
        // A Traditional Web screen's, block's or email's preparation has no name: "Preparation", as describe prints it
        // and oml studio layout gives its flow (WebPreparation[0] still reaches it), unless a sibling is named so.
        if (name is null && IsPreparation(o) && !Children(parent).Any(c => Model.NameOf(c) == PreparationName))
            return PreparationName;
        var kind = Kind(o);
        return $"{kind}[{Children(parent).Where(c => Kind(c) == kind).ToList().IndexOf(o)}]";
    }

    const string PreparationName = "Preparation";
    static readonly Dictionary<Type, bool> preparations = new();
    // The unnamed preparation flow of a Traditional Web screen, block or email (its parent's Preparation).
    static bool IsPreparation(IObjectSignature o) =>
        Cached(preparations, o, () => o.GetType().GetInterfaces().Any(i => i.Name == "IPreparation"))
            && o.Parent is { } parent
        && ReferenceEquals(Reflect.Get(parent, PreparationName), o);

    // write: the element is changed. Every part must then match one element of its group (the rest of the path does
    // not choose), and a referenced module's element (a proxy) is refused.
    public static IObjectSignature Resolve(IObjectSignature root, string path, bool write = false)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ModelError("element path is required");
        var failure = new Failure(write);
        var parts = path.Split('/');
        var hits = Matches(root, root, parts, 0, failure);
        if (failure.Several is { } several)
            throw parts.Length == 1 ? Ambiguous(root, path, several.group)
                : Ambiguous(root, path, several.group, parts[several.part]);
        if (hits.Count == 0) throw new ModelError(Elsewhere(root, parts, failure) + failure.Message(path));
        // A read: a logic folder can share its name with an action, and then the action is meant (Folder:Name still
        // reads the folder).
        if (hits.Count > 1 && !write && hits.Where(h => !IsFolder(h)).ToList() is [var element]
            && hits.Count(IsFolder) == hits.Count - 1) return element;
        if (hits.Count > 1) throw Ambiguous(root, path, hits);
        if (write && Referenced(hits[0]))
            throw ProductionRules.Consumed(hits[0]);
        return hits[0];
    }

    static bool IsFolder(IObjectSignature o) => Kind(o).EndsWith("Folder", StringComparison.Ordinal);

    // A part that is missing under its parent may be elsewhere in the module (a screen in another UI flow): the full
    // path that works, first in the message, since an agent may keep only its start.
    static string Elsewhere(IObjectSignature root, string[] parts, Failure failure)
    {
        if (failure.Depth < 0 || failure.Depth >= parts.Length) return "";
        // The missing part itself, else the part after it (a UI flow that does not exist: Common/Dashboard/...).
        for (var k = failure.Depth; k < parts.Length && k <= failure.Depth + 1; k++)
        {
            var hits = Matches(root, root, [parts[k]], 0, new Failure()).ToList();
            if (hits.Count == 0) continue;
            var tail = string.Join("", parts[(k + 1)..].Select(p => "/" + p));
            return $"'{parts[k]}' is at {string.Join(", ", hits.Select(h => $"{CheckRules.PathOf(h)} ({Describe.Shown(h)})"))}"
                + (tail.Length > 0 ? $": {string.Join(", ", hits.Select(h => CheckRules.PathOf(h) + tail))}. " : ". ");
        }
        return "";
    }

    public static bool Referenced(IObjectSignature o)
    {
        for (var p = o.Parent; p is not null; p = p.Parent) if (p is IReference) return true;
        return false;
    }

    // Every candidate with its kind and an exact path, sorted. Only the shown ones get the (slower) path search.
    // part: for a write, the part of the path that matched several elements; the paths listed are for that part.
    static AmbiguousPathError Ambiguous(
        IObjectSignature root, string path, List<IObjectSignature> hits, string? part = null)
    {
        string Chain(IObjectSignature o) =>
            o.Parent is { } p && !ReferenceEquals(o, root) ? Chain(p) + "/" + Model.NameOf(o) : "";
        var shown =
            hits.OrderBy(h => Chain(h), StringComparer.Ordinal)
                .ThenBy(h => h.GlobalKey.ToString(), StringComparer.Ordinal);
        var listed = shown.Select(h => PathTo(root, h) is { } p
            ? p.Split('/')[^1].StartsWith(Describe.Kind(h) + ":", StringComparison.Ordinal) ? p
                : $"{p} ({Describe.Kind(h)})"
            : $"{Describe.Kind(h)} {Model.NameOf(h)} (no exact path; give it a unique name)")
                .Order(StringComparer.Ordinal);
        var more = string.Join(", ", listed);
        // Every match's exact path (no cap: a read shows them all), only when each one has an exact path.
        var exact =
            part is null && shown.All(h => PathTo(root, h) is not null) ? shown.Select(h => PathTo(root, h)!).ToList()
            : null;
        return new AmbiguousPathError(part is null
            ? $"ambiguous path '{path}': {hits.Count} elements match. Use one of these exact paths: " + more
            : $"ambiguous path '{path}': '{part}' matches {hits.Count} elements, and a change must name one. Use one of these exact paths for '{part}': " + more, exact);
    }

    // The shortest path that resolves to exactly this element: Name, Module.Name, Kind:Name, then the parent's path.
    // Null when no form resolves to it alone.
    public static string? PathTo(IObjectSignature root, IObjectSignature o)
    {
        if (Remembered.Paths is { } memo
            && (Remembered.PathsRoot is null || ReferenceEquals(Remembered.PathsRoot, root)))
        {
            Remembered.PathsRoot = root;
            if (memo.TryGetValue(o, out var known)) return known;
            return memo[o] = PathNow(root, o);
        }
        return PathNow(root, o);
    }

    static string? PathNow(IObjectSignature root, IObjectSignature o)
    {
        foreach (var path in Forms(root, o))
            if (Exact(root, path, o)) return path;
        return null;
    }

    // The whole path of an element from the top of the module (Common/Benchmark/GetBenchmarkData), through every
    // ancestor that lists it; null when an ancestor has no path. Resolves like any other path.
    public static string? FullPath(IObjectSignature root, IObjectSignature o)
    {
        for (var parent = o.Parent; parent is not null; parent = parent.Parent)
        {
            if (!Children(parent).Contains(o)) continue;
            if (ReferenceEquals(parent, root)) return Segment(o, parent);
            return FullPath(root, parent) is { } above ? above + "/" + Segment(o, parent) : null;
        }
        return null;
    }

    // `path` when it means this element alone under the write rules, else the shortest path that does, else `path`.
    // For messages: the path they print must work in describe, tree and edits.
    public static string Best(IObjectSignature root, IObjectSignature o, string path) =>
        Exact(root, path, o) ? path : PathTo(root, o) ?? path;

    // True when the path means this element alone under the write rules (each part one element), so it works in
    // describe, tree and edits alike.
    public static bool Exact(IObjectSignature root, string path, IObjectSignature o)
    {
        var failure = new Failure(write: true);
        return Matches(root, root, path.Split('/'), 0, failure) is [var only] && failure.Several is null
            && ReferenceEquals(only, o);
    }

    static IEnumerable<string> Forms(IObjectSignature root, IObjectSignature o)
    {
        var name = Model.NameOf(o);
        if (Plain(name))
        {
            yield return name!;
            var owner = root is IESpace m ? Refs.All(m).FirstOrDefault(x => ReferenceEquals(x.element, o)).owner : null;
            if (owner is not null) yield return owner + "." + name;
            yield return Describe.Kind(o) + ":" + name;
            if (owner is not null) yield return Describe.Kind(o) + ":" + owner + "." + name;
        }
        // The tree parent: the nearest ancestor that lists this element as a child and has a path itself. A widget's
        // model parent is a content area, which lists it but has no path; its widget lists it too (tree shows that).
        for (var parent = o.Parent; parent is not null; parent = parent.Parent)
        {
            if (!Children(parent).Contains(o)) continue;
            if (ReferenceEquals(parent, root)) { yield return Segment(o, parent); yield break; }
            if (PathTo(root, parent) is not { } above) continue;
            yield return above + "/" + Segment(o, parent);
            if (Plain(name)) yield return above + "/" + Describe.Kind(o) + ":" + name;
            yield break;
        }
    }

    // Why a path found nothing: the deepest part that had no match, and the elements it was looked for under.
    sealed class Failure(bool write = false)
    {
        public readonly bool Write = write;
        public (int part, List<IObjectSignature> group)? Several;
        int depth = -1;
        string part = "";
        string? under;
        readonly SortedSet<string> kinds = new(StringComparer.Ordinal);
        readonly List<IObjectSignature> scopes = [];
        public int Depth => depth;
        public string Part => part;
        IObjectSignature? top;
        public void Note(int i, string[] parts, IObjectSignature scope, bool fromRoot)
        {
            if (i < depth) return;
            if (i > depth)
            {
                depth = i;
                part = parts[i];
                under = fromRoot ? null : parts[i - 1];
                kinds.Clear();
                scopes.Clear();
            }
            if (!fromRoot) { kinds.Add(Describe.Kind(scope)); scopes.Add(scope); }
            else top = scope;
        }
        // A name close to the missing part: it holds it, it is held by it, or it is a near spelling of it.
        bool Close(string n) =>
            n.Contains(part, StringComparison.OrdinalIgnoreCase) || part.Length >= 3
            && part.Contains(n, StringComparison.OrdinalIgnoreCase) && n.Length >= 3
            || CliUsage.Distance(n.ToLowerInvariant(), part.ToLowerInvariant()) <= Math.Max(1, part.Length / 3);
        // Names that hold the part (or that it holds) first, then the nearest spelling: OrderDto before Order for
        // OrderDt.
        int Rank(string n) =>
            (n.Contains(part, StringComparison.OrdinalIgnoreCase)
            || part.Contains(n, StringComparison.OrdinalIgnoreCase) ? 0 : 1000) + CliUsage.Distance(
                n.ToLowerInvariant(), part.ToLowerInvariant());
        // The names that are there, the close ones first, so a guessed name (Send for SendMessage) costs no second call
        // to look. Every one of them (no cut).
        string Near()
        {
            // An unnamed preparation is listed by the name its path takes (it was left out, so the error hid it).
            var names =
                scopes.SelectMany(
                    s => Children(s).Select(c => Model.NameOf(c) ?? (IsPreparation(c) ? Segment(c, s) : null)))
                        .OfType<string>().Where(n => n.Length > 0).Distinct(StringComparer.Ordinal)
                .OrderBy(Rank).ThenBy(n => n, StringComparer.Ordinal).ToList();
            return names.Count > 0 ? $"; under it: {string.Join(", ", names)}" : "";
        }
        // A name missing from the module: its elements and the referenced ones with a close name, each with its kind
        // (whole list); none close: where to look next.
        string NearTop()
        {
            if (top is not IESpace m) return "";
            var own = ((OutSystems.Model.Applications.IModule)m).Name;
            var close = Unreadable.Try("elements of " + own, () => Refs.All(m).ToArray(), [])
                .Select(x => (x.owner, element: x.element as IObjectSignature, name: Model.NameOf(x.element)))
                .Where(x => x.element is not null && x.name is { Length: > 0 } n && Close(n))
                .Select(
                    x =>
                        (
                            x.name!,
                            shown: (x.owner == own ? x.name! : x.owner + "." + x.name)
                                + $" ({Describe.Kind(x.element!)})"))
                .DistinctBy(x => x.shown).OrderBy(x => Rank(x.Item1)).ThenBy(x => x.shown, StringComparer.Ordinal)
                    .Select(x => x.shown).ToList();
            if (close.Count > 0) return $". Close names in {own}: {string.Join(", ", close)}";
            // The module's folder with --in: a bare oml find needs a project or .oml files in the current folder.
            static string Q(string s) => s.Contains(' ') ? "\"" + s + "\"" : s;
            var folder = Model.FileOf(m) is { } file ? Path.GetDirectoryName(file) : null;
            return folder is not null
                ? $". No close name in {own} or its references: oml find {Q(part)} --in {Q(folder)} searches every module in its folder, oml inspect <module.oml> lists this one's elements"
                : $". No close name in {own} or its references: oml find {Q(part)} --in <folder of the modules> searches every module there, oml inspect <module.oml> lists this one's elements";
        }
        public string Message(string path) => under is null
            ? $"no element '{part}' in path '{path}'{NearTop()}"
            : $"no element '{part}' under '{under}' ({string.Join(", ", kinds)}) in path '{path}'{Near()}";
    }

    // Every element the rest of the path can mean from `scope`. The first group with a match decides (see Groups);
    // the rest of the path only chooses among that group's candidates.
    static List<IObjectSignature> Matches(
        IObjectSignature root, IObjectSignature scope, string[] parts, int i, Failure failure)
    {
        if (i == parts.Length) return [scope];
        using var groups = Groups(root, scope, parts[i], i == 0).GetEnumerator();
        while (groups.MoveNext())
        {
            var (all, breadth) = groups.Current;
            var group = all;
            if (group.Count == 0) continue;
            // A write whose first part is a name found breadth-first from the module: the same name on an element of
            // the same kind deeper down (another screen's widget) is a candidate too. The shallowest is not chosen
            // silently: a change in another screen is the worst fault. Under a named scope that holds screens or blocks
            // (a flow: MainFlow/Caption), only a match in another screen or block joins; inside one screen the path has
            // chosen where to look.
            var fromRoot = i == 0 && ReferenceEquals(scope, root);
            if (failure.Write && breadth && (fromRoot || HoldsScreens(scope)) && !Regex.IsMatch(parts[i], @"\[\d+\]$"))
            {
                var kinds = group.Select(Kind).ToHashSet(StringComparer.Ordinal);
                var holders = fromRoot ? null : group.Select(Holder).ToHashSet();
                var deeper = new List<IObjectSignature>();
                while (groups.MoveNext())
                    if (groups.Current.breadth)
                        deeper.AddRange(
                            groups.Current.group.Where(
                                o =>
                                    kinds.Contains(Kind(o)) && holders?.Contains(Holder(o)) != true
                                    && !group.Contains(o) && !deeper.Contains(o)));
                if (deeper.Count > 0) group = group.Concat(deeper).ToList();
            }
            // The last part, directly under an action: its own input or output parameter wins over a flow node of the
            // same name (`Action/Response`); the typed form `Action/Kind:Name` still reaches the node. A middle part
            // keeps the old rule (the rest of the path chooses), so a path that worked still reaches the same element.
            if (i == parts.Length - 1 && group.Count > 1 && group.All(o => ReferenceEquals(o.Parent, scope))
                && group.Where(o => o is IInputParameterSignature or IOutputParameterSignature)
                    .ToList() is { Count: > 0 } own) group = own;
            if (failure.Write && group.Count > 1) { failure.Several ??= (i, group); return []; }
            var found = new List<IObjectSignature>();
            foreach (var candidate in group)
                foreach (var hit in Matches(root, candidate, parts, i + 1, failure))
                    if (!found.Contains(hit)) found.Add(hit);
            return found;
        }
        failure.Note(i, parts, scope, ReferenceEquals(scope, root) && i == 0);
        return [];
    }

    // The screen, block or email an element is in, else the module's own element that holds it (an action, an entity, a
    // flow).
    static IObjectSignature Holder(IObjectSignature o)
    {
        var x = o;
        while (x.Parent is IObjectSignature up && up is not IESpace && !IsUi(x)) x = up;
        return x;
    }

    static bool HoldsScreens(IObjectSignature scope) => Children(scope).Any(IsUi);
    static readonly Dictionary<Type, bool> uis = new();
    static bool IsUi(IObjectSignature o) =>
        Cached(
            uis,
            o,
            () => o is OutSystems.Model.UI.IScreenSignature or OutSystems.Model.UI.IEmail || Inspect.IsBlock(o));

    // Candidates for one part, best group first. From the module, a plain name looks at this module's own top-level
    // elements, then at referenced ones, then breadth-first through everything. Under an element, breadth-first only.
    static IEnumerable<(List<IObjectSignature> group, bool breadth)> Groups(
        IObjectSignature root, IObjectSignature scope, string part, bool first)
    {
        // Inside Remember: the same groups from an index of the scope's levels (by name, by Kind[i]) instead of a walk
        // per part.
        if (Remembered.Children is not null && IndexedGroups(root, scope, part, first) is { } indexed)
        {
            foreach (var g in indexed) yield return g;
            yield break;
        }
        var index = Regex.Match(part, @"^(.+)\[(\d+)\]$");
        if (index.Success)
        {
            bool At(IObjectSignature o) =>
                Kind(o).Equals(index.Groups[1].Value, StringComparison.OrdinalIgnoreCase) && o.Parent is { } parent
                && Children(parent).Where(c => Kind(c) == Kind(o)).ToList()
                    .IndexOf(o) == int.Parse(index.Groups[2].Value, CultureInfo.InvariantCulture);
            foreach (var level in Levels(scope, null)) yield return (level.Where(At).ToList(), true);
            yield break;
        }
        // A literal name may hold ':' (a node label "Note: x"), so it is also matched as written.
        var colon = part.IndexOf(':');
        var (kind, name) = colon > 0 ? (part[..colon], part[(colon + 1)..]) : ((string?)null, part);
        bool Fits(IObjectSignature o) =>
            Model.NameOf(o) is { } n ? n == part || kind is not null && n == name && KindIs(o, kind)
            // An unnamed refresh node answers to "refresh <data source>", as describe prints it.
            : o is OutSystems.Model.Logic.Nodes.IRefreshDataNode
                && part.StartsWith("refresh ", StringComparison.OrdinalIgnoreCase)
              && Reflect.Get(o, "DataSource") is { } source
                  && string.Equals(Model.NameOf(source), part[8..].Trim(), StringComparison.Ordinal)
            // A Traditional Web preparation answers to "Preparation", the name describe and oml studio layout give it,
            // unless a sibling is named so (Segment then prints WebPreparation[0], and "Preparation" is that sibling's
            // path).
            || part == PreparationName && IsPreparation(o) && o.Parent is { } owner
                && !Children(owner).Any(c => Model.NameOf(c) == PreparationName);
        if (first && ReferenceEquals(scope, root) && root is IESpace m)
        {
            var own = ((OutSystems.Model.Applications.IModule)m).Name;
            var references = m.References.Cast<object>().ToHashSet();
            var dot = name.IndexOf('.');
            var module = dot > 0 ? name[..dot] : null;
            if (module is not null && (module == own || m.References.Any(r => r.Name == module)))
            {
                var element = name[(dot + 1)..];
                bool Named(IObjectSignature o) => Model.NameOf(o) == element && (kind is null || KindIs(o, kind));
                if (module == own)
                {
                    yield return (TopLevel(m, own).Where(Named).ToList(), false);
                    foreach (var level in Levels(m, references)) yield return (level.Where(Named).ToList(), true);
                }
                else
                    yield return (
                        Refs.All(m).Where(x => x.owner == module).Select(x => x.element).OfType<IObjectSignature>()
                            .Where(Named).Distinct().ToList(),
                        false);
                yield break;
            }
            yield return (TopLevel(m, own).Where(Fits).ToList(), false);
            yield return (
                Refs.All(m).Where(x => x.owner != own).Select(x => x.element).OfType<IObjectSignature>().Where(Fits)
                    .Distinct().ToList(),
                false);
        }
        foreach (var level in Levels(scope, null)) yield return (level.Where(Fits).ToList(), true);
    }

    // Groups' answer from indexes, for the parts where Fits and At reduce to a lookup: a plain name (no ':', not
    // "refresh ...", not "Preparation", not Module.Name) is the elements whose name is that text; Kind[i] the elements
    // of that kind at that place among their parent's children of that kind. Null: a part the index does not answer
    // (Groups walks as always). Empty groups are left out: every caller skips them.
    static List<(List<IObjectSignature> group, bool breadth)>? IndexedGroups(
        IObjectSignature root, IObjectSignature scope, string part, bool first)
    {
        if (Remembered.ByName is not { } byName || Remembered.ByIndex is not { } byIndex
            || Remembered.Tops is not { } tops) return null;
        if (part.Any(c => c > '\x7F')) return null; // case-insensitive kinds compare as the walk does only for ASCII
        try
        {
            static List<(List<IObjectSignature>, bool)> Levelled(
                IEnumerable<(int level, int pos, IObjectSignature o)> hits) =>
                hits.GroupBy(h => h.level).OrderBy(g => g.Key)
                    .Select(g => (g.OrderBy(h => h.pos).Select(h => h.o).ToList(), true)).ToList();
            var index = Regex.Match(part, @"^(.+)\[(\d+)\]$");
            if (index.Success)
            {
                if (!int.TryParse(index.Groups[2].Value, CultureInfo.InvariantCulture, out var at)) return null;
                return Levelled(
                    LevelIndex(scope, byName, byIndex).byIndex
                        .GetValueOrDefault(index.Groups[1].Value.ToLowerInvariant() + "[" + at + "]") ?? []);
            }
            if (part == PreparationName || part.StartsWith("refresh ", StringComparison.OrdinalIgnoreCase)) return null;
            // Kind:Name also matches an element named "Kind:Name" itself (a node label with ':'), as Fits does.
            var colon = part.IndexOf(':');
            var (kind, name) = colon > 0 ? (part[..colon], part[(colon + 1)..]) : ((string?)null, part);
            IEnumerable<T> Fitting<T>(
                Dictionary<string, List<T>> names, Func<T, IObjectSignature> element, Func<T, (int, int)> order)
            {
                var exact = names.GetValueOrDefault(part) ?? [];
                if (kind is null) return exact;
                var typed = (names.GetValueOrDefault(name) ?? []).Where(x => KindIs(element(x), kind));
                return exact.Concat(typed).DistinctBy(x => element(x), ReferenceEqualityComparer.Instance)
                    .OrderBy(x => order(x).Item1).ThenBy(x => order(x).Item2).ToList();
            }
            var groups = new List<(List<IObjectSignature>, bool)>();
            if (first && ReferenceEquals(scope, root) && root is IESpace m)
            {
                var own = ((OutSystems.Model.Applications.IModule)m).Name;
                var dot = name.IndexOf('.');
                if (dot > 0 && (name[..dot] == own || m.References.Any(r => r.Name == name[..dot]))) return null;
                if (!tops.TryGetValue(m, out var top))
                {
                    static Dictionary<string, List<(int pos, IObjectSignature o)>> ByName(List<IObjectSignature> items)
                    {
                        var d = new Dictionary<string, List<(int, IObjectSignature)>>(StringComparer.Ordinal);
                        for (var i = 0; i < items.Count; i++) if (Model.NameOf(items[i]) is { } n)
                        {
                            if (!d.TryGetValue(n, out var l)) d[n] = l = [];
                            l.Add((i, items[i]));
                        }
                        return d;
                    }
                    tops[m] = top =
                        (
                            ByName(TopLevel(m, own).ToList()),
                            ByName(
                                Refs.All(m).Where(x => x.owner != own).Select(x => x.element).OfType<IObjectSignature>()
                                    .Distinct().ToList()));
                }
                if (Fitting(top.own, x => x.o, x => (0, x.pos)).Select(x => x.o).ToList() is { Count: > 0 } mine)
                    groups.Add((mine, false));
                if (Fitting(top.refs, x => x.o, x => (0, x.pos)).Select(x => x.o).ToList() is { Count: > 0 } theirs)
                    groups.Add((theirs, false));
            }
            groups.AddRange(
                Levelled(Fitting(LevelIndex(scope, byName, byIndex).byName, x => x.o, x => (x.level, x.pos))));
            return groups;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    static (Dictionary<string, List<(int level, int pos, IObjectSignature o)>> byName,
        Dictionary<string, List<(int level, int pos, IObjectSignature o)>> byIndex) LevelIndex(
        IObjectSignature scope,
        Dictionary<IObjectSignature,
            Dictionary<string, List<(int level, int pos, IObjectSignature o)>>> byNameMemo,
        Dictionary<IObjectSignature,
            Dictionary<string, List<(int level, int pos, IObjectSignature o)>>> byIndexMemo)
    {
        if (byNameMemo.TryGetValue(scope, out var names) && byIndexMemo.TryGetValue(scope, out var places))
            return (names, places);
        names = new(StringComparer.Ordinal);
        places = new(StringComparer.Ordinal);
        var level = 0;
        foreach (var items in Levels(scope, null))
        {
            for (var pos = 0; pos < items.Count; pos++)
            {
                var o = items[pos];
                if (Model.NameOf(o) is { } n)
                {
                    if (!names.TryGetValue(n, out var l)) names[n] = l = [];
                    l.Add((level, pos, o));
                }
                if (o.Parent is { } parent && PlaceOf(parent, o) is { } at)
                {
                    var key = Kind(o).ToLowerInvariant() + "[" + at + "]";
                    if (!places.TryGetValue(key, out var l)) places[key] = l = [];
                    l.Add((level, pos, o));
                }
            }
            level++;
        }
        byNameMemo[scope] = names;
        byIndexMemo[scope] = places;
        return (names, places);
    }

    // Where o is among its parent's children of its kind (what Kind[i] counts), or null when the parent does not list
    // it.
    static int? PlaceOf(IObjectSignature parent, IObjectSignature o)
    {
        var memo = Remembered.Places!;
        if (!memo.TryGetValue(parent, out var places))
        {
            places = new(ReferenceEqualityComparer.Instance);
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var c in Children(parent))
            {
                var k = Kind(c);
                var i = counts.GetValueOrDefault(k);
                places.TryAdd(c, i);   // IndexOf: the first place of an element listed twice
                counts[k] = i + 1;
            }
            memo[parent] = places;
        }
        return places.TryGetValue(o, out var at) ? at : null;
    }

    // This module's own top-level elements: what the module holds directly (not its references), plus the screens,
    // blocks, generated entity actions and role actions that a spec names as if they were top-level.
    static IEnumerable<IObjectSignature> TopLevel(IESpace m, string own) =>
        Children(m).Where(c => c is not IReference)
            .Concat(Refs.All(m).Where(x => x.owner == own).Select(x => x.element).OfType<IObjectSignature>())
                .Distinct();

    // Breadth-first levels under scope, each element once; `skip` subtrees are not entered.
    static IEnumerable<List<IObjectSignature>> Levels(IObjectSignature scope, HashSet<object>? skip)
    {
        var visited = new HashSet<IObjectSignature> { scope };
        var level = Children(scope).Where(c => skip?.Contains(c) != true).ToList();
        while (level.Count > 0)
        {
            level = level.Where(visited.Add).ToList();
            yield return level;
            level = level.SelectMany(Children).Where(c => skip?.Contains(c) != true).Distinct().ToList();
        }
    }

    // The kind before ':' or '[': the kind describe and the error list print, the concrete type tree prints,
    // or a model interface name (Entity, Flow, Action).
    static bool KindIs(IObjectSignature o, string kind) =>
        Describe.Kind(o).Equals(kind, StringComparison.OrdinalIgnoreCase)
            || Kind(o).Equals(kind, StringComparison.OrdinalIgnoreCase)
        || o.GetType().GetInterfaces()
            .Any(i => i.Namespace?.StartsWith("OutSystems.Model", StringComparison.Ordinal) == true
            && Regex.Replace(i.Name, "^I|Signature$", "").Equals(kind, StringComparison.OrdinalIgnoreCase));
}

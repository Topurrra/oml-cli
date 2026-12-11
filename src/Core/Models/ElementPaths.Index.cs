using System.Globalization;
using System.Text.RegularExpressions;
using OmlCli.Core.Inspection;
using OutSystems.Model;

namespace OmlCli.Core.Models;

static partial class ElementPaths
{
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

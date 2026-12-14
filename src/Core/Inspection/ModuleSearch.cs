using OmlCli.Core.Reviews;
using OmlCli.Shared.Search;
using OmlSearch.Adapters.OutSystems;
using OmlSearch.Index;
using OmlSearch.Models;
using OutSystems.Model;

namespace OmlCli.Core.Inspection;

// `oml find <module.oml> --text "<words>"`: this module's own elements ranked by the search engine of `oml doc
// --search`. Three fields: the element's name (strongest), its description, and the text inside it (expressions, SQL,
// labels, weakest). Each hit has the path that describe, tree and edits accept, and says which fields matched.
static class ModuleSearch
{
    // The ranking and the answer are ModuleSearchRank's (no model types), shared with the read store (ReadStore).
    internal static SearchOptions Options => ModuleSearchRank.Options;

    // Several modules: one index over all their elements, so the scores compare across modules. Each module is read and
    // closed before the next (`open` gives it and its owner to dispose); a module that cannot be read is an error
    // entry. Only the hits get a path, from their module opened again: a path for every element of every module grew
    // much faster than the module (a 5.5 MB module ran for minutes), and the hits are at most --top. `located` in the
    // output counts the paths worked out, so tests/search-check.ps1 holds it to --top.
    // stored: a module's fresh read store with find (ReadStore), whose documents and paths are the ones Read and PathTo
    // give; null reads the module. loaded: called with each module read live, while it is open (Cli refreshes its store
    // there).
    public static object FindMany(
        List<string> files,
        Func<string, (IESpace module, IDisposable owner)> open,
        string query,
        int top,
        Func<string, ReadStore.FindData?>? stored = null, Action<string, IESpace>? loaded = null)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var unreadable = new Unreadable();
        var fromStore = new Dictionary<int, ReadStore.FindData?>();
        ReadStore.FindData? Stored(int i) => fromStore.TryGetValue(i, out var s) ? s : fromStore[i] =
            stored?.Invoke(files[i]);
        var result = ModuleSearchRank.Many(files, (i, prefix) =>
        {
            if (Stored(i) is { } s) return new ModuleSearchRank.Source(s.Module, s.Documents(prefix));
            var (m, owner) = open(files[i]);
            using (owner)
            {
                var source = new ModuleSearchRank.Source(m.Name, Read(m, prefix).docs);
                loaded?.Invoke(files[i], m);
                return source;
            }
        }, (i, hits) =>
        {
            if (Stored(i) is { } s) return s.Paths(hits);
            var (m, owner) = open(files[i]);
            using (owner)
            {
                var found = Locate(m, hits.Select(h => h.key).ToHashSet(StringComparer.Ordinal));
                var paths = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var (key, title) in hits)
                    if (found.TryGetValue(key, out var element))
                        paths[key] =
                            Unreadable.Try(() => "path of " + title, () => ElementPaths.PathTo(m, element), null);
                return paths;
            }
        }, query, top, watch);
        if (unreadable.Items() is { } items)
            result["unreadable"] = System.Text.Json.JsonSerializer.SerializeToNode(items);
        return result;
    }

    // The elements with these GlobalKeys, found the way Read walks the module (the first of a key, as Read keeps).
    static Dictionary<string, IObjectSignature> Locate(IESpace m, HashSet<string> keys)
    {
        var found = new Dictionary<string, IObjectSignature>(StringComparer.Ordinal);
        var seen = new HashSet<IObjectSignature>();
        var pending = new Stack<IObjectSignature>();
        pending.Push((IObjectSignature)m);
        while (found.Count < keys.Count && pending.TryPop(out var o))
            foreach (var c in Unreadable.Try(
                () => "children of " + Unreadable.Where(o), () => ElementPaths.Children(o).ToArray(), []))
            {
                if (!seen.Add(c) || c is IReference || c is IExpression) continue;
                if (c.GlobalKey.ToString() is { } key && keys.Contains(key)) found.TryAdd(key, c);
                pending.Push(c);
            }
        return found;
    }

    public static object Find(IESpace m, string query, int top)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var unreadable = new Unreadable();
        var (docs, elements) = Read(m);
        var result =
            ModuleSearchRank.One(
                docs,
                d => Unreadable.Try(() => "path of " + d.Title, () => ElementPaths.PathTo(m, elements[d.Id]), null),
                query,
                top,
                watch);
        if (unreadable.Items() is { } items)
            result["unreadable"] = System.Text.Json.JsonSerializer.SerializeToNode(items);
        return result;
    }

    // One document per named element or widget of this module (not of its references). Expressions and other unnamed
    // parts (arguments, assignments, filters) give their text to the nearest element above them. Generated elements
    // (entity actions, derived types) are left out: their names only repeat their entity's.
    // The documents' ids are idPrefix plus the element's GlobalKey (several modules in one index); `elements` is keyed
    // by the GlobalKey.
    internal static (List<SearchDocument> docs, Dictionary<string, IObjectSignature> elements) Read(
        IESpace m, string idPrefix = "")
    {
        var drafts = new List<SearchDoc>();
        var elements = new Dictionary<string, IObjectSignature>(StringComparer.Ordinal);
        var text = new Dictionary<SearchDoc, List<string>>();
        var seen = new HashSet<IObjectSignature>();
        var pending = new Stack<(IObjectSignature o, SearchDoc? owner)>();
        pending.Push(((IObjectSignature)m, null));
        while (pending.TryPop(out var item))
        {
            var children =
                Unreadable.Try(
                    () => "children of " + Unreadable.Where(item.o), () => ElementPaths.Children(item.o).ToArray(), []);
            foreach (var c in children)
            {
                if (!seen.Add(c) || c is IReference) continue;
                if (c is IExpression e)
                {
                    // A secret site property's default is never put in the index.
                    if (item.owner is not null && !SecretValue.IsSecret(item.o)
                        && Unreadable.Try(
                            () => "text of " + Unreadable.Where(c),
                            () => e.Text,
                            null) is { Length: > 0 } t) text[item.owner].Add(t);
                    continue;
                }
                if (ReviewModel.Generated(c)) continue;
                var name = Model.NameOf(c);
                var widget = c is OutSystems.Model.UI.IWidgetSignature;
                if (name is null && !widget) { pending.Push((c, item.owner)); continue; }
                var kind = widget ? ElementPaths.Kind(c) : ReviewModel.Kind(c);
                var doc = new SearchDoc
                {
                    Id = c.GlobalKey.ToString()!,
                    Kind = kind,
                    Title = name ?? "",
                    Open = "",
                    Keys = (Reflect.Get(c, "Description") as string ?? "") + "\n" + kind,
                    Names = name is null ? [] : [name],
                };
                if (!elements.TryAdd(doc.Id, c)) continue;
                drafts.Add(doc);
                text[doc] = new List<string>();
                // Text that is a property and not a child expression: a SQL statement, a script, a Text widget's text.
                foreach (var property in TextProperties)
                    if (Reflect.Property(c, property) is not null && Text(Reflect.Get(c, property)) is { Length: > 0 } t
                        && t != name) text[doc].Add(t);
                pending.Push((c, doc));
            }
        }
        foreach (var doc in drafts) doc.Body = string.Join("\n", text[doc].Distinct());
        return (drafts.Select(d => d.ToDocument(idPrefix + d.Id)).ToList(), elements);
    }

    static readonly string[] TextProperties = ["Statement", "JavaScript", "Text", "Label"];
    static string? Text(object? value) => value is IExpression e ? e.Text : value as string;
}

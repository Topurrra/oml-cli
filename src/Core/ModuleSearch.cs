using OmlSearch.Adapters.OutSystems;
using OmlSearch.Index;
using OmlSearch.Models;
using OutSystems.Model;

namespace OmlCli;

// `oml find <module.oml> --text "<words>"`: this module's own elements ranked by the search engine of `oml doc --search`.
// Three fields: the element's name (strongest), its description, and the text inside it (expressions, SQL, labels,
// weakest). Each hit has the path that describe, tree and edits accept, and says which fields matched.
static class ModuleSearch
{
    // Always the words only (no Embedder): the semantic model made find --text about 70% slower on 15 modules (12,097 elements: the
    // model embeds every element), over the 20% allowed, so search.semantic does not reach it.
    // Code bodies can be long (JavaScript, SQL): a strong length normalization keeps them from outranking a matching name.
    internal static readonly SearchOptions Options = new() { TitleWeight = 4, KeysWeight = 2, BodyWeight = 0.5, BodyB = 0.9, DomainPack = OmlCli.OmlDomainPack.Instance, ParseOperators = false };
    static readonly string[] FieldNames = ["name", "description or kind", "text"];

    // The top hits of one index, each with why it matched (the fields and a snippet).
    static List<(SearchHit hit, string why)> Rank(List<SearchDocument> docs, string query, int top)
    {
        using var index = SegmentSearchIndex.Build(docs, Options);
        var terms = index.AnalyzeQuery(query).WeightedTerms.Keys.ToHashSet(StringComparer.Ordinal);
        return index.Ask(query, top).Hits.Select(h => (h, string.Join("; ", h.MatchedFields.Select(f => f == 0 ? FieldNames[f]
            : $"{FieldNames[f]}: {SearchText.Snippet(f == 1 ? h.Document.Keys : h.Document.Body, terms, true)}")))).ToList();
    }

    // Several modules: one index over all their elements, so the scores compare across modules. Each module is read and
    // closed before the next (`open` gives it and its owner to dispose); a module that cannot be read is an error entry.
    // Only the hits get a path, from their module opened again: a path for every element of every module (2.2.2) grew
    // much faster than the module (a 5.5 MB module ran for minutes), and the hits are at most --top. `located` in the
    // output counts the paths worked out, so tests/search-check.ps1 holds it to --top.
    public static object FindMany(List<string> files, Func<string, (IESpace module, IDisposable owner)> open, string query, int top)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var unreadable = new Unreadable();
        var docs = new List<SearchDocument>();
        var where = new Dictionary<string, (string module, int file, string key)>(StringComparer.Ordinal);
        var errors = new List<object>();
        for (var i = 0; i < files.Count; i++)
        {
            try
            {
                var (m, owner) = open(files[i]);
                using (owner)
                {
                    foreach (var doc in Read(m, i + ":").docs)
                    {
                        where[doc.Id] = (m.Name, i, doc.Id[(i.ToString().Length + 1)..]);
                        docs.Add(doc);
                    }
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException) { errors.Add(new { file = files[i], error = e.Message }); }
        }
        var unread = errors.Count;
        var ranked = Rank(docs, query, top);
        var paths = new Dictionary<string, string?>(StringComparer.Ordinal);
        var located = 0;
        foreach (var group in ranked.GroupBy(r => where[r.hit.Document.Id].file))
        {
            try
            {
                var (m, owner) = open(files[group.Key]);
                using (owner)
                {
                    var found = Locate(m, group.Select(r => where[r.hit.Document.Id].key).ToHashSet(StringComparer.Ordinal));
                    foreach (var (hit, _) in group)
                        paths[hit.Document.Id] = found.TryGetValue(where[hit.Document.Id].key, out var element)
                            ? Unreadable.Try(() => "path of " + hit.Document.Title, () => { located++; return ElementPaths.PathTo(m, element); }, null) : null;
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            { errors.Add(new { file = files[group.Key], error = "Read, but not again for the paths of its hits (they have none): " + e.Message }); }
        }
        var hits = ranked.Select(r => new
        {
            module = where[r.hit.Document.Id].module,
            kind = r.hit.Document.Kind,
            name = r.hit.Document.Title.Length > 0 ? r.hit.Document.Title : null,
            path = paths.GetValueOrDefault(r.hit.Document.Id),
            file = files[where[r.hit.Document.Id].file],
            r.why,
            score = r.hit.Score,
        }).ToList();
        var result = System.Text.Json.JsonSerializer.SerializeToNode(new
        {
            query,
            hits,
            modules = files.Count - unread,
            searched = docs.Count,
            located,
            ms = watch.ElapsedMilliseconds,
            errors = errors.Count > 0 ? errors : null,
            hint = hits.Count == 0 ? "No element matches. Try other words, or 'oml inspect --in <folder> --own' for the overview." : null,
        })!.AsObject();
        if (unreadable.Items() is { } items) result["unreadable"] = System.Text.Json.JsonSerializer.SerializeToNode(items);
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
            foreach (var c in Unreadable.Try(() => "children of " + Unreadable.Where(o), () => ElementPaths.Children(o).ToArray(), []))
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
        var hits = Rank(docs, query, top).Select(r => new
        {
            kind = r.hit.Document.Kind,
            name = r.hit.Document.Title.Length > 0 ? r.hit.Document.Title : null,
            path = Unreadable.Try(() => "path of " + r.hit.Document.Title, () => ElementPaths.PathTo(m, elements[r.hit.Document.Id]), null),
            r.why,
            score = r.hit.Score,
        }).ToList();
        var result = System.Text.Json.JsonSerializer.SerializeToNode(new
        {
            query,
            hits,
            searched = docs.Count,
            ms = watch.ElapsedMilliseconds,
            hint = hits.Count == 0 ? "No element matches. Try other words, or 'oml inspect <module.oml> --own' for the overview." : null,
        })!.AsObject();
        if (unreadable.Items() is { } items) result["unreadable"] = System.Text.Json.JsonSerializer.SerializeToNode(items);
        return result;
    }

    // One document per named element or widget of this module (not of its references). Expressions and other unnamed
    // parts (arguments, assignments, filters) give their text to the nearest element above them. Generated elements
    // (entity actions, derived types) are left out: their names only repeat their entity's.
    // The documents' ids are idPrefix plus the element's GlobalKey (several modules in one index); `elements` is keyed by the GlobalKey.
    internal static (List<SearchDocument> docs, Dictionary<string, IObjectSignature> elements) Read(IESpace m, string idPrefix = "")
    {
        var drafts = new List<SearchDoc>();
        var elements = new Dictionary<string, IObjectSignature>(StringComparer.Ordinal);
        var text = new Dictionary<SearchDoc, List<string>>();
        var seen = new HashSet<IObjectSignature>();
        var pending = new Stack<(IObjectSignature o, SearchDoc? owner)>();
        pending.Push(((IObjectSignature)m, null));
        while (pending.TryPop(out var item))
        {
            var children = Unreadable.Try(() => "children of " + Unreadable.Where(item.o), () => ElementPaths.Children(item.o).ToArray(), []);
            foreach (var c in children)
            {
                if (!seen.Add(c) || c is IReference) continue;
                if (c is IExpression e)
                {
                    if (item.owner is not null && Unreadable.Try(() => "text of " + Unreadable.Where(c), () => e.Text, null) is { Length: > 0 } t) text[item.owner].Add(t);
                    continue;
                }
                if (ReviewModel.Generated(c)) continue;
                var name = Model.NameOf(c);
                var widget = c is OutSystems.Model.UI.IWidgetSignature;
                if (name is null && !widget) { pending.Push((c, item.owner)); continue; }
                var kind = widget ? ElementPaths.Kind(c) : ReviewModel.Kind(c);
                var doc = new SearchDoc
                {
                    Id = c.GlobalKey.ToString()!, Kind = kind, Title = name ?? "", Open = "",
                    Keys = (Reflect.Get(c, "Description") as string ?? "") + "\n" + kind, Names = name is null ? [] : [name],
                };
                if (!elements.TryAdd(doc.Id, c)) continue;
                drafts.Add(doc);
                text[doc] = new List<string>();
                // Text that is a property and not a child expression: a SQL statement, a script, a Text widget's text.
                foreach (var property in TextProperties)
                    if (Reflect.Property(c, property) is not null && Text(Reflect.Get(c, property)) is { Length: > 0 } t && t != name) text[doc].Add(t);
                pending.Push((c, doc));
            }
        }
        foreach (var doc in drafts) doc.Body = string.Join("\n", text[doc].Distinct());
        return (drafts.Select(d => d.ToDocument(idPrefix + d.Id)).ToList(), elements);
    }

    static readonly string[] TextProperties = ["Statement", "JavaScript", "Text", "Label"];
    static string? Text(object? value) => value is IExpression e ? e.Text : value as string;
}

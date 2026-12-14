using System.Text.Json.Nodes;
using OmlSearch.Index;
using OmlSearch.Models;
using OmlSearch.Text;

namespace OmlCli.Shared.Search;

// The model-free half of `oml find --text`: ranking a module's element documents and writing the answer. ModuleSearch
// reads the documents and paths from a loaded module; ReadStore reads the same documents and paths from the module's
// read store. Both give their documents to these functions, so the answer is written by one piece of code.
// No model types: the launcher answers from the read store with it, without Core.
static class ModuleSearchRank
{
    // Always the words only (no Embedder): the semantic model made find --text about 70% slower on 15 modules (12,097
    // elements: the model embeds every element), over the 20% allowed, so search.semantic does not reach it.
    // Code bodies can be long (JavaScript, SQL): a strong length normalization keeps them from outranking a matching
    // name.
    internal static readonly SearchOptions Options = new()
    {
        TitleWeight = 4,
        KeysWeight = 2,
        BodyWeight = 0.5,
        BodyB = 0.9,
        DomainPack = OmlDomainPack.Instance,
        ParseOperators = false
    };
    static readonly string[] FieldNames = ["name", "description or kind", "text"];

    // The top hits of one index, each with why it matched (the fields and a snippet).
    internal static List<(SearchHit hit, string why)> Rank(List<SearchDocument> docs, string query, int top)
    {
        using var index = SegmentSearchIndex.Build(docs, Options);
        var terms = index.AnalyzeQuery(query).WeightedTerms.Keys.ToHashSet(StringComparer.Ordinal);
        return index.Ask(query, top).Hits
            .Select(h => (h, string.Join("; ", h.MatchedFields.Select(f => f == 0 ? FieldNames[f]
            : $"{FieldNames[f]}: {TextAnalyzer.Snippet(f == 1 ? h.Document.Keys : h.Document.Body, terms, true)}"))))
                .ToList();
    }

    // One module of a several-module search: its name and its element documents, ids already prefixed.
    internal sealed record Source(string Module, List<SearchDocument> Docs);

    // Several modules: one index over all their elements, so the scores compare across modules. read(i, prefix) gives
    // module i's documents (each id is prefix plus the element's GlobalKey); locate(i, keys) gives, for the keys of its
    // hits, the elements found and their paths (null: found, but its path could not be worked out). A module that
    // cannot be read is an error entry. `located` counts the hits whose element was found again.
    // locate gets the hits of its module in rank order, each as its key and its title.
    internal static JsonObject Many(
        List<string> files,
        Func<int, string, Source> read,
        Func<int, List<(string key, string title)>, Dictionary<string, string?>> locate,
        string query, int top, System.Diagnostics.Stopwatch watch)
    {
        var docs = new List<SearchDocument>();
        var where = new Dictionary<string, (string module, int file, string key)>(StringComparer.Ordinal);
        var errors = new List<object>();
        for (var i = 0; i < files.Count; i++)
        {
            try
            {
                var prefix = i + ":";
                var source = read(i, prefix);
                foreach (var doc in source.Docs)
                {
                    where[doc.Id] = (source.Module, i, doc.Id[prefix.Length..]);
                    docs.Add(doc);
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                errors.Add(new { file = files[i], error = e.Message });
            }
        }
        var unread = errors.Count;
        var ranked = Rank(docs, query, top);
        var paths = new Dictionary<string, string?>(StringComparer.Ordinal);
        var located = 0;
        foreach (var group in ranked.GroupBy(r => where[r.hit.Document.Id].file))
        {
            try
            {
                var found =
                    locate(group.Key, group.Select(r => (where[r.hit.Document.Id].key, r.hit.Document.Title)).ToList());
                foreach (var (hit, _) in group)
                    if (found.TryGetValue(where[hit.Document.Id].key, out var path))
                    {
                        located++;
                        paths[hit.Document.Id] = path;
                    }
                    else paths[hit.Document.Id] = null;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                errors.Add(
                    new
                    {
                        file = files[
                        group.Key],
                        error = "Read, but not again for the paths of its hits (they have none): "
                            + e.Message
                    });
            }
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
        return System.Text.Json.JsonSerializer.SerializeToNode(new
        {
            query,
            hits,
            modules = files.Count - unread,
            searched = docs.Count,
            located,
            ms = watch.ElapsedMilliseconds,
            errors = errors.Count > 0 ? errors : null,
            hint = hits.Count == 0
                ? "No element matches. Try other words, or 'oml inspect --in <folder> --own' for the overview." : null,
        })!.AsObject();
    }

    // One module: its documents (ids are the GlobalKeys) and the path of a hit (null when it cannot be worked out).
    internal static JsonObject One(
        List<SearchDocument> docs,
        Func<SearchDocument, string?> path,
        string query,
        int top,
        System.Diagnostics.Stopwatch watch)
    {
        var hits = Rank(docs, query, top).Select(r => new
        {
            kind = r.hit.Document.Kind,
            name = r.hit.Document.Title.Length > 0 ? r.hit.Document.Title : null,
            path = path(r.hit.Document),
            r.why,
            score = r.hit.Score,
        }).ToList();
        return System.Text.Json.JsonSerializer.SerializeToNode(new
        {
            query,
            hits,
            searched = docs.Count,
            ms = watch.ElapsedMilliseconds,
            hint = hits.Count == 0
                ? "No element matches. Try other words, or 'oml inspect <module.oml> --own' for the overview." : null,
        })!.AsObject();
    }
}

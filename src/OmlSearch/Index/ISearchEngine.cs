using OmlSearch.Models;

namespace OmlSearch.Index;

/// <summary>
/// Unified interface across Phase 0 baseline, Phase 1 mmap lexical engine, and Phase 2 hybrid vector engine.
/// </summary>
public interface ISearchEngine : IDisposable
{
    int Count { get; }
    SearchResult Search(string query, int top = 10, Func<SearchDocument, bool>? filter = null);

    /// <summary>
    /// Search with metadata filters (applied before scoring) and facets. The default implementation applies the filters
    /// through the document callback and returns no facets; <see cref="SegmentSearchIndex"/> and
    /// <see cref="IncrementalSearchStore"/> override it with the real thing.
    /// </summary>
    SearchResult Search(string query, SearchScope scope, int top = 10, Func<SearchDocument, bool>? filter = null)
    {
        var filters = scope.Filters;
        var idFilter = scope.IdFilter;
        return Search(query, top, filters.Count == 0 && idFilter is null
            ? filter
            : doc => (filter is null || filter(doc))
                && (idFilter is null || idFilter(doc.Id))
                && filters.All(f => f.Matches(doc)));
    }
    bool IsWeak(IReadOnlyList<SearchHit> hits, string query);
    double Coverage(SearchDocument doc, string query);
}

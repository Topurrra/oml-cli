using OmlSearch.Models;

namespace OmlSearch.Index;

/// <summary>
/// Unified interface across the baseline engine, the mmap lexical engine and the hybrid vector engine.
/// </summary>
public interface ISearchEngine : IDisposable
{
    int Count { get; }
    SearchResult Search(string query, int top = 10, Func<SearchDocument, bool>? filter = null);

    /// <summary>
    /// Search with the id filter of <paramref name="scope"/> (applied before scoring). The default implementation
    /// applies it through the document callback; <see cref="SegmentSearchIndex"/> and
    /// <see cref="IncrementalSearchStore"/> override it with the real thing.
    /// </summary>
    SearchResult Search(string query, SearchScope scope, int top = 10, Func<SearchDocument, bool>? filter = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var idFilter = scope.IdFilter;
        return Search(query, top, idFilter is null
            ? filter
            : doc => (filter is null || filter(doc)) && idFilter(doc.Id));
    }

    bool IsWeak(IReadOnlyList<SearchHit> hits, string query);
    double Coverage(SearchDocument doc, string query);
}

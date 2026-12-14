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
    /// Search with metadata filters (applied before scoring), facets, pagination, grouping and sorting. The default
    /// implementation applies the filters through the document callback and returns no facets;
    /// <see cref="SegmentSearchIndex"/> and <see cref="IncrementalSearchStore"/> override it with the real thing.
    /// </summary>
    SearchResult Search(string query, SearchScope scope, int top = 10, Func<SearchDocument, bool>? filter = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return ScopedSearch.Run(scope, top, Count, (s, n) =>
        {
            var filters = s.Filters;
            var idFilter = s.IdFilter;
            return Search(query, n, filters.Count == 0 && idFilter is null && s.Where is null
                ? filter
                : doc => (filter is null || filter(doc)) && (idFilter is null || idFilter(doc.Id))
                    && filters.All(f => f.Matches(doc)) && (s.Where is null || s.Where.Matches(doc)));
        });
    }

    /// <summary>Runs several queries and returns the results in query order (the same as one <c>Search</c> call per
    /// query).</summary>
    IReadOnlyList<SearchResult> SearchBatch(IReadOnlyList<BatchQuery> queries, int maxParallelism = 1) =>
        ScopedSearch.Batch(queries, maxParallelism, q => q.Scope is null ? Search(q.Query, q.Top)
            : Search(q.Query, q.Scope, q.Top));

    /// <summary>
    /// The documents most similar by cosine to <paramref name="queryVector"/> (vectors from <see
    /// cref="SearchDocument.Vector"/> or an embedder),
    /// with the filters, offset and grouping of <paramref name="scope"/>; <see cref="SearchHit.Score"/> is the cosine.
    /// Implemented by
    /// <see cref="SegmentSearchIndex"/> and <see cref="IncrementalSearchStore"/>.
    /// </summary>
    SearchResult SearchByVector(ReadOnlySpan<float> queryVector, SearchScope? scope = null, int top = 10) =>
        throw new NotSupportedException($"{GetType().Name} does not support vector search.");

    /// <summary>The documents most similar to the stored vector of document <paramref name="docId"/> (not itself); see
    /// <see cref="SearchByVector"/>.</summary>
    SearchResult SearchSimilar(string docId, SearchScope? scope = null, int top = 10) =>
        throw new NotSupportedException($"{GetType().Name} does not support vector search.");

    bool IsWeak(IReadOnlyList<SearchHit> hits, string query);
    double Coverage(SearchDocument doc, string query);
}

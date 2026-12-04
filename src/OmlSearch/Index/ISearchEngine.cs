using OmlSearch.Models;

namespace OmlSearch.Index;

/// <summary>
/// Unified interface across Phase 0 baseline, Phase 1 mmap lexical engine, and Phase 2 hybrid vector engine.
/// </summary>
public interface ISearchEngine : IDisposable
{
    int Count { get; }
    SearchResult Search(string query, int top = 10, Func<SearchDocument, bool>? filter = null);
    bool IsWeak(IReadOnlyList<SearchHit> hits, string query);
    double Coverage(SearchDocument doc, string query);
}

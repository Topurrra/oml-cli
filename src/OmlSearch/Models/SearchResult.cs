namespace OmlSearch.Models;

/// <summary>
/// Complete search response including hits, weak-confidence signal, and timing telemetry.
/// </summary>
public sealed record SearchResult(
    string Query,
    IReadOnlyList<SearchHit> Hits,
    bool Weak,
    int TotalDocuments,
    double ElapsedMs);

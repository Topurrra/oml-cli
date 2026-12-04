namespace OmlSearch.Models;

/// <summary>
/// A ranked hit returned by a search engine query.
/// </summary>
public sealed record SearchHit(
    SearchDocument Document,
    double Score,
    string Snippet,
    int[] MatchedFields,
    int Tier = 0);

namespace OmlSearch.Models;

/// <summary>
/// Per-query scope beyond the query text: a filter on the document id, applied before scoring.
/// </summary>
public sealed record SearchScope
{
    /// <summary>
    /// Optional filter on the document id alone, applied before scoring. Only the id is read (the stored document is
    /// not decoded), so it is much cheaper than a document callback that only looks at
    /// <see cref="SearchDocument.Id"/>, and gives the same hits. Null (default): no id filter.
    /// </summary>
    public Func<string, bool>? IdFilter { get; init; }

    /// <summary>
    /// Optional promise about <see cref="IdFilter"/>: searches whose scopes carry equal keys
    /// (<see cref="object.Equals(object)"/>) have filters that accept exactly the same ids. The engine then
    /// remembers, per segment, the answer for each document it has asked about and reuses it in later searches with
    /// an equal key, so a repeated search reads one bit instead of decoding the id and calling the filter. Use a new
    /// key whenever the accepted set may change (for example a counter bumped on every write). Results are the same
    /// as without a key. Null (default): the filter is called every time.
    /// </summary>
    public object? IdFilterKey { get; init; }
}

namespace OmlSearch.Models;

/// <summary>
/// A searchable document or section with weighted fields (Title, Keys, Body).
/// </summary>
public sealed class SearchDocument
{
    public required string Id { get; init; }
    public string Kind { get; init; } = "doc";
    public required string Title { get; init; }
    public string Open { get; init; } = "";
    public string Keys { get; init; } = "";
    public string Body { get; init; } = "";
    public string Shown { get; init; } = "";
    public string[] Names { get; init; } = [];
    public string? Parent { get; init; }
    public bool TitleIsName { get; init; } = true;
    public string[] Tags { get; init; } = [];
    public DateTimeOffset? TimestampUtc { get; init; }

    /// <summary>
    /// Free-form metadata (for example "lang", "year", "price", "published"), stored with the document. Values are
    /// strings; filters compare them as numbers or ISO dates when both sides parse as such. Not searched as text.
    /// Keys are matched case-insensitively. Empty by default (the index bytes are then unchanged).
    /// </summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = EmptyMetadata;

    internal static readonly IReadOnlyDictionary<string, string> EmptyMetadata = new Dictionary<string, string>(0);
}

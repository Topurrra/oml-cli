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
}

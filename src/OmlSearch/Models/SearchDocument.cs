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

    /// <summary>
    /// Extra terms indexed for lexical (BM25) matching in the same field as <see cref="Keys"/>, but never put into the
    /// text that is embedded for the vector index. Empty by default (index bytes and results are then unchanged).
    /// </summary>
    public string LexicalKeys { get; init; } = "";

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

    /// <summary>Keys plus lexical-only keys: what the lexical index tokenizes in the keys field.</summary>
    internal string IndexedKeys => LexicalKeys.Length == 0 ? Keys : Keys.Length == 0 ? LexicalKeys : Keys + " " + LexicalKeys;

    internal static readonly IReadOnlyDictionary<string, string> EmptyMetadata = new Dictionary<string, string>(0);
}

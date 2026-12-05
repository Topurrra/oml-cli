using OmlSearch.Models;

namespace OmlSearch.Query;

/// <summary>
/// One filter. <see cref="Field"/> is a built-in field (kind, tag, id), a text field scope (title, keys, body: the
/// terms of <see cref="Value"/> must occur in that field), or, with <see cref="Meta"/>, a document metadata key.
/// </summary>
internal sealed record FieldFilter(
    string Field,
    string Value,
    bool Negated,
    MetadataOp Op = MetadataOp.Eq,
    string? Upper = null,
    bool Meta = false)
{
    /// <summary>The metadata filter this wraps, for comparing a stored value.</summary>
    public MetadataFilter AsMetadataFilter() => new(Field, Op, Value, Upper, Negated);
}

internal sealed record ParsedQuery(
    string Raw,
    string PositiveText,
    List<string> FreeTerms,
    List<string> PositivePhrases,
    List<string> NegativePhrases,
    List<string> NegativeTerms,
    List<string> PrefixTerms,
    List<FieldFilter> Filters,
    List<string>? Warnings = null)
{
    public bool HasOperators =>
        PositivePhrases.Count > 0 ||
        NegativePhrases.Count > 0 ||
        NegativeTerms.Count > 0 ||
        PrefixTerms.Count > 0 ||
        Filters.Count > 0;
}

namespace OmlSearch.Query;

internal sealed record FieldFilter(string Field, string Value, bool Negated);

internal sealed record ParsedQuery(
    string Raw,
    string PositiveText,
    List<string> FreeTerms,
    List<string> PositivePhrases,
    List<string> NegativePhrases,
    List<string> NegativeTerms,
    List<string> PrefixTerms,
    List<FieldFilter> Filters)
{
    public bool HasOperators =>
        PositivePhrases.Count > 0 ||
        NegativePhrases.Count > 0 ||
        NegativeTerms.Count > 0 ||
        PrefixTerms.Count > 0 ||
        Filters.Count > 0;
}

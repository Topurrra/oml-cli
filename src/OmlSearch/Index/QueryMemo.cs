using System.Collections.Immutable;
using OmlSearch.Query;
using OmlSearch.Text;

namespace OmlSearch.Index;

/// <summary>
/// Remembers the last parsed query and the last tokenised text. A store search fans one query out to every segment, and
/// each segment parsed and tokenised it again (about 4 tokenisations and a parse per segment, 27 segments at 5M
/// documents: 87 us of thread time for a one-word query). One entry of each is enough: the segments of one search
/// ask in the same breath. Entries are replaced whole, so concurrent searches can only evict each other, never
/// corrupt. Nothing
/// mutable is shared: tokens come back as an <see cref="ImmutableArray{T}"/>, and every parse returns its own copy of
/// the lists (a few small lists, far cheaper than parsing), so a caller that changes its copy changes nothing else.
/// </summary>
internal static class QueryMemo
{
    private sealed record ParseEntry(string Raw, bool Operators, ParsedQuery Parsed);

    private sealed record TokenEntry(
        string Text,
        bool Normalize,
        AnalyzerMode Mode,
        ImmutableArray<(string Raw, string Term)> Tokens);

    private static ParseEntry? _parse;
    private static TokenEntry? _tokens;

    private static ParsedQuery Copy(ParsedQuery p) => p with
    {
        FreeTerms = [.. p.FreeTerms],
        PositivePhrases = [.. p.PositivePhrases],
        NegativePhrases = [.. p.NegativePhrases],
        NegativeTerms = [.. p.NegativeTerms],
        PrefixTerms = [.. p.PrefixTerms],
        Filters = [.. p.Filters],
        Warnings = p.Warnings is null ? null : [.. p.Warnings],
    };

    public static ParsedQuery Parse(string raw, bool parseOperators)
    {
        var e = Volatile.Read(ref _parse);
        if (e is not null && e.Operators == parseOperators && string.Equals(e.Raw, raw, StringComparison.Ordinal))
        {
            return Copy(e.Parsed);
        }

        var parsed = QueryParser.Parse(raw, parseOperators);
        Volatile.Write(ref _parse, new ParseEntry(raw, parseOperators, Copy(parsed)));
        return parsed;
    }

    public static ImmutableArray<(string Raw, string Term)> Tokens(string text, bool normalize, AnalyzerMode mode)
    {
        var e = Volatile.Read(ref _tokens);
        if (e is not null && e.Normalize == normalize && e.Mode == mode
            && string.Equals(e.Text, text, StringComparison.Ordinal))
        {
            return e.Tokens;
        }

        var tokens = TextAnalyzer.Tokens(text, normalize, mode).ToImmutableArray();
        Volatile.Write(ref _tokens, new TokenEntry(text, normalize, mode, tokens));
        return tokens;
    }
}

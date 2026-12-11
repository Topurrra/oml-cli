using System.Text;

namespace OmlSearch.Query;

/// <summary>
/// Parses the structured query syntax (Lucene/Tantivy-style subset) without altering hyphenated tokens (z-index) and
/// without ever throwing: malformed input is kept as plain words and reported in <see cref="ParsedQuery.Warnings"/>.
/// </summary>
/// <remarks>
/// Clauses are separated by white space:
/// <c>word</c> optional (scored), <c>+word</c> required, <c>-word</c> excluded, <c>"a phrase"</c> / <c>+"a phrase"</c>
/// required phrase, <c>-"a phrase"</c> excluded phrase, <c>prefix*</c> prefix wildcard (at least 2 letters),
/// <c>title:word</c> / <c>keys:word</c> / <c>body:word</c> (also with a quoted value, and with a leading <c>-</c>)
/// the word must occur in that field, <c>kind:x</c> / <c>tag:x</c> / <c>id:x</c> built-in filters (also with a
/// leading <c>-</c>).
/// </remarks>
internal static class QueryParser
{
    private static bool IsFieldName(string name) =>
        name.Equals("title", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("keys", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("body", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("kind", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("tag", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("id", StringComparison.OrdinalIgnoreCase);

    private static bool IsTextField(string field) => field is "title" or "keys" or "body";

    public static ParsedQuery Parse(string raw, bool parseOperators = true)
    {
        var free = new List<string>();
        var posPhrases = new List<string>();
        var negPhrases = new List<string>();
        var negTerms = new List<string>();
        var prefixes = new List<string>();
        var filters = new List<FieldFilter>();
        var warnings = new List<string>();

        if (string.IsNullOrWhiteSpace(raw))
        {
            return new ParsedQuery(raw ?? "", "", free, posPhrases, negPhrases, negTerms, prefixes, filters, warnings);
        }

        if (!parseOperators)
        {
            var plainTokens = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            foreach (var tok in plainTokens)
            {
                free.Add(tok);
            }

            return new ParsedQuery(
                raw,
                string.Join(' ', plainTokens),
                free,
                posPhrases,
                negPhrases,
                negTerms,
                prefixes,
                filters,
                warnings);
        }

        var positiveBuilder = new StringBuilder(raw.Length);
        var i = 0;
        var n = raw.Length;

        while (i < n)
        {
            while (i < n && char.IsWhiteSpace(raw[i])) i++;
            if (i >= n) break;

            var negated = false;
            var required = false;
            if (raw[i] == '-' && i + 1 < n && !char.IsWhiteSpace(raw[i + 1]))
            {
                negated = true;
                i++;
            }
            else if (raw[i] == '+' && i + 1 < n && (char.IsLetter(raw[i + 1]) || raw[i + 1] == '"'))
            {
                // Only before a letter or a quote: a sign in front of a number ("+1 nucleosomes", "+5%") stays plain
                // text.
                required = true;
                i++;
            }
            else if (raw[i] == '+' && (i + 1 >= n || char.IsWhiteSpace(raw[i + 1])))
            {
                warnings.Add("A lone '+' was ignored: write +word to require a word.");
                i++;
                continue;
            }

            // field:value and field:"quoted value"
            if (TryReadField(raw, i, out var fieldName, out var valueStart))
            {
                var field = fieldName.ToLowerInvariant();
                string value;
                if (raw[valueStart] == '"')
                {
                    var close = raw.IndexOf('"', valueStart + 1);
                    if (close < 0)
                    {
                        warnings.Add($"Unclosed quote after {field}: the rest of the value was used as plain text.");
                        var end = valueStart + 1;
                        while (end < n && !char.IsWhiteSpace(raw[end])) end++;
                        value = raw[(valueStart + 1)..end];
                        i = end;
                    }
                    else
                    {
                        value = raw[(valueStart + 1)..close];
                        i = close + 1;
                    }
                }
                else
                {
                    var end = valueStart;
                    while (end < n && !char.IsWhiteSpace(raw[end])) end++;
                    value = raw[valueStart..end].Trim('"');
                    i = end;
                }

                value = value.Trim();
                if (value.Length == 0)
                {
                    warnings.Add($"The empty value after {field}: was ignored.");
                    continue;
                }

                filters.Add(new FieldFilter(field, value, negated));
                if (!negated && IsTextField(field))
                {
                    AppendPositive(positiveBuilder, value);
                }

                continue;
            }

            if (raw[i] == '"')
            {
                var close = raw.IndexOf('"', i + 1);
                if (close > i)
                {
                    var phrase = raw[(i + 1)..close].Trim();
                    if (phrase.Length > 0)
                    {
                        if (negated)
                        {
                            negPhrases.Add(phrase);
                        }
                        else
                        {
                            posPhrases.Add(phrase);
                            AppendPositive(positiveBuilder, phrase);
                        }
                    }
                    else
                    {
                        warnings.Add("An empty phrase \"\" was ignored.");
                    }

                    i = close + 1;
                    continue;
                }

                // Unclosed quote: consume as normal text
                warnings.Add("Unclosed quote: the rest of the query was used as plain words.");
                if (negated) i--; // keep leading char as part of fallback
            }

            var start = i;
            while (i < n && !char.IsWhiteSpace(raw[i])) i++;
            var token = raw[start..i];

            if (!negated && token.EndsWith('*') && token.Length >= 3 && token.IndexOf('*') == token.Length - 1)
            {
                var p = token[..^1].Trim('"');
                if (p.Length >= 2)
                {
                    prefixes.Add(p);
                    continue;
                }
            }

            var cleaned = token.Trim('"');
            if (cleaned.Length == 0)
            {
                continue;
            }

            if (negated)
            {
                negTerms.Add(cleaned);
            }
            else if (required)
            {
                // A required word is a one-word required phrase: the document must contain its stem.
                posPhrases.Add(cleaned);
                free.Add(cleaned);
                AppendPositive(positiveBuilder, cleaned);
            }
            else
            {
                free.Add(cleaned);
                AppendPositive(positiveBuilder, cleaned);
            }
        }

        var posText = positiveBuilder.ToString();
        return new ParsedQuery(raw, posText, free, posPhrases, negPhrases, negTerms, prefixes, filters, warnings);
    }

    private static void AppendPositive(StringBuilder sb, string text)
    {
        if (sb.Length > 0) sb.Append(' ');
        sb.Append(text);
    }

    /// <summary>True at "name:" with a known field name and at least one character right after the colon.</summary>
    private static bool TryReadField(string raw, int i, out string name, out int valueStart)
    {
        name = "";
        valueStart = 0;
        var j = i;
        while (j < raw.Length && char.IsAsciiLetter(raw[j])) j++;
        if (j == i || j + 1 >= raw.Length || raw[j] != ':' || char.IsWhiteSpace(raw[j + 1]))
        {
            return false;
        }

        name = raw[i..j];
        if (!IsFieldName(name))
        {
            return false;
        }

        valueStart = j + 1;
        return true;
    }
}

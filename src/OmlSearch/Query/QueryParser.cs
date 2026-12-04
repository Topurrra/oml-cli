using System.Text;

namespace OmlSearch.Query;

/// <summary>
/// Parses optional structured search operators ("phrase", -"phrase", -term, kind:x, tag:x, id:x, prefix*)
/// without altering hyphenated tokens (e.g., z-index) or failing on unclosed quotes.
/// </summary>
internal static class QueryParser
{
    public static ParsedQuery Parse(string raw, bool parseOperators = true)
    {
        var free = new List<string>();
        var posPhrases = new List<string>();
        var negPhrases = new List<string>();
        var negTerms = new List<string>();
        var prefixes = new List<string>();
        var filters = new List<FieldFilter>();

        if (string.IsNullOrWhiteSpace(raw))
        {
            return new ParsedQuery(raw ?? "", "", free, posPhrases, negPhrases, negTerms, prefixes, filters);
        }

        if (!parseOperators)
        {
            var plainTokens = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            foreach (var tok in plainTokens)
            {
                free.Add(tok);
            }

            return new ParsedQuery(raw, string.Join(' ', plainTokens), free, posPhrases, negPhrases, negTerms, prefixes, filters);
        }

        var positiveBuilder = new StringBuilder(raw.Length);
        var i = 0;
        var n = raw.Length;

        while (i < n)
        {
            while (i < n && char.IsWhiteSpace(raw[i])) i++;
            if (i >= n) break;

            var negated = false;
            if (raw[i] == '-' && i + 1 < n && !char.IsWhiteSpace(raw[i + 1]))
            {
                negated = true;
                i++;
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

                    i = close + 1;
                    continue;
                }

                // Unclosed quote: consume as normal text
                if (negated) i--; // keep leading char as part of fallback
            }

            var start = i;
            while (i < n && !char.IsWhiteSpace(raw[i])) i++;
            var token = raw[start..i];

            if (TryParseFilter(token, negated, out var filter))
            {
                filters.Add(filter);
                continue;
            }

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
            else
            {
                free.Add(cleaned);
                AppendPositive(positiveBuilder, cleaned);
            }
        }

        var posText = positiveBuilder.ToString();
        return new ParsedQuery(raw, posText, free, posPhrases, negPhrases, negTerms, prefixes, filters);
    }

    private static void AppendPositive(StringBuilder sb, string text)
    {
        if (sb.Length > 0) sb.Append(' ');
        sb.Append(text);
    }

    private static bool TryParseFilter(string token, bool negated, out FieldFilter filter)
    {
        var colon = token.IndexOf(':');
        if (colon > 0 && colon + 1 < token.Length)
        {
            var key = token[..colon].ToLowerInvariant();
            if (key is "kind" or "tag" or "id")
            {
                var val = token[(colon + 1)..].Trim('"');
                if (val.Length > 0)
                {
                    filter = new FieldFilter(key, val, negated);
                    return true;
                }
            }
        }

        filter = default!;
        return false;
    }
}

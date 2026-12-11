using System.Text;

namespace OmlMemory.Extraction;

/// <summary>
/// Turns a request for advice ("Can you suggest some accessories for my photography setup?", "I've been thinking about
/// a cocktail for a get-together. Any suggestions?") into the statement-like words a stored record would hold, without
/// an LLM: the question frame ("can you", "do you", "what should") and the request frame ("suggest", "any tips",
/// "ideas") are dropped, and everything else (the topic, the speaker's own "I" and "my") is kept in order. The frame is
/// what such a request shares with every other request and every advice reply in the store; the evidence is the
/// speaker's own earlier statement about the topic. English only: text without request words comes back unchanged.
/// </summary>
internal static class QueryFocus
{
    private static readonly HashSet<string> Frame = new(StringComparer.OrdinalIgnoreCase)
    {
        // question words and auxiliaries
        "what", "what's", "whats", "which", "who", "who's", "whom", "whose", "when", "where", "where's", "why", "how",
        "how's",
        "do", "does", "did", "is", "are", "was", "were", "can", "could", "would", "will", "should", "shall", "may",
        "might",
        "you", "your", "you've", "you'd",
        // request frame
        "recommend", "recommends", "recommended", "recommendation", "recommendations", "suggest", "suggests",
        "suggestion", "suggestions", "advice", "advise", "tip", "tips", "idea", "ideas", "any", "some", "please",
        "think", "know", "tell", "give", "help", "me",
    };

    /// <summary>Words that make a query a request for advice; only such a query is rewritten (see
    /// <see cref="Rewrite"/>).</summary>
    private static readonly HashSet<string> RequestWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "recommend", "recommends", "recommendation", "recommendations", "suggest", "suggestion", "suggestions",
        "advice", "advise", "tip", "tips", "idea", "ideas",
    };

    /// <summary>Whether the query asks for advice (holds one of <see cref="RequestWords"/>).</summary>
    internal static bool IsRequest(string query)
    {
        var lookup = RequestWords.GetAlternateLookup<ReadOnlySpan<char>>();
        var i = 0;
        while (i < query.Length)
        {
            if (!IsWordChar(query[i])) { i++; continue; }
            var start = i;
            while (i < query.Length && IsWordChar(query[i])) i++;
            if (lookup.Contains(query.AsSpan(start, i - start))) return true;
        }

        return false;
    }

    /// <summary>
    /// The focused form of a request for advice. Any other query, and a request with no words left once the frame is
    /// dropped, comes back unchanged: on plain questions (LoCoMo) dropping the frame measured worse with one model and
    /// better with the other (RESULTS.md, M9), so only requests are touched.
    /// </summary>
    internal static string Rewrite(string query)
    {
        if (string.IsNullOrWhiteSpace(query) || !IsRequest(query)) return query;
        var sb = new StringBuilder(query.Length);
        var dropped = 0;
        var kept = 0;
        var i = 0;
        while (i < query.Length)
        {
            var c = query[i];
            if (!IsWordChar(c))
            {
                if (c != '?') sb.Append(c);
                i++;
                continue;
            }

            var start = i;
            while (i < query.Length && IsWordChar(query[i])) i++;
            var word = query.AsSpan(start, i - start);
            if (IsFrame(word))
            {
                dropped++;
                continue;
            }

            kept++;
            sb.Append(word);
        }

        if (dropped == 0 || kept == 0) return query;
        return CollapseSpaces(sb);
    }

    private static bool IsFrame(ReadOnlySpan<char> word)
    {
        var lookup = Frame.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.Contains(word)) return true;
        // a curly apostrophe ("what’s") is looked up as a straight one
        return word.IndexOf('’') >= 0 && Frame.Contains(word.ToString().Replace('’', '\''));
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '\'' or '’' or '-' or '_';

    private static string CollapseSpaces(StringBuilder sb)
    {
        var o = new StringBuilder(sb.Length);
        var space = false;
        for (var i = 0; i < sb.Length; i++)
        {
            var c = sb[i];
            if (char.IsWhiteSpace(c))
            {
                space = o.Length > 0;
                continue;
            }

            if (space) o.Append(' ');
            space = false;
            o.Append(c);
        }

        return o.ToString();
    }
}

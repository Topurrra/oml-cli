namespace OmlSearch.Text;

/// <summary>
/// Fast allocation-light passage &amp; breadcrumb snippet extractor without per-line Regex overhead.
/// </summary>
internal static class PassageSnippet
{
    public static string Extract(
        string body,
        IReadOnlyCollection<string> terms,
        bool normalize,
        int max = int.MaxValue,
        AnalyzerMode mode = AnalyzerMode.None)
    {
        if (string.IsNullOrEmpty(body))
        {
            return "";
        }

        var span = body.AsSpan();
        var bestLine = "";
        var bestBread = "";
        var bestScore = -1;
        var bestIdx = int.MaxValue;

        string? currentHeading = null;
        var lineIndex = 0;
        var start = 0;

        while (start <= span.Length)
        {
            var relNl = span[start..].IndexOf('\n');
            var end = relNl < 0 ? span.Length : start + relNl;
            var rawLine = span[start..end];
            start = end + 1;

            if (rawLine.Length > 0 && rawLine[^1] == '\r')
            {
                rawLine = rawLine[..^1];
            }

            var trimmed = rawLine.Trim();
            if (!trimmed.IsEmpty && trimmed[0] == '#')
            {
                var heading = CleanLine(trimmed);
                if (heading.Length > 0)
                {
                    currentHeading = heading;
                }
            }

            var cleaned = CleanLine(trimmed);
            if (cleaned.Length > 0)
            {
                var count = CountDistinctMatches(cleaned, terms, normalize, mode);
                if (count > bestScore || (count == bestScore && lineIndex < bestIdx))
                {
                    bestScore = count;
                    bestIdx = lineIndex;
                    bestLine = cleaned;
                    bestBread = currentHeading is not null
                        && !string.Equals(currentHeading, cleaned, StringComparison.Ordinal)
                        ? currentHeading
                        : "";
                }

                lineIndex++;
            }

            if (relNl < 0)
            {
                break;
            }
        }

        if (bestLine.Length == 0)
        {
            return "";
        }

        var text = bestBread.Length > 0
            && bestLine.Length + bestBread.Length + 3 <= max
            && !bestLine.Contains(bestBread, StringComparison.OrdinalIgnoreCase)
            ? $"{bestBread} — {bestLine}"
            : bestLine;

        if (text.Length <= max)
        {
            return text;
        }

        int at = 0, pos = 0;
        if (bestScore > 0)
        {
            foreach (var word in TextAnalyzer.Words(text, mode))
            {
                pos = text.IndexOf(word, pos, StringComparison.Ordinal);
                if (TextAnalyzer.Terms(word, normalize, mode).Any(terms.Contains))
                {
                    at = pos;
                    break;
                }

                pos += word.Length;
            }
        }

        var from = at <= max / 3 ? 0 : text.LastIndexOf(' ', Math.Max(0, at - max / 3)) + 1;
        var sliceEnd = Math.Min(text.Length, from + Math.Max(1, max - 6));
        if (sliceEnd < text.Length
            && text.LastIndexOf(' ', sliceEnd - 1, sliceEnd - from) is var space
            && space > from + max / 2)
        {
            sliceEnd = space;
        }

        return (from > 0 ? "..." : "") + text[from..sliceEnd].Trim() + (sliceEnd < text.Length ? "..." : "");
    }

    /// <summary>
    /// The words of <paramref name="snippet"/> that match one of the query <paramref name="terms"/> (their analysed
    /// forms, as the
    /// index matches them), in order, as UTF-16 spans of the whole word. Overlap-free by construction.
    /// </summary>
    public static Models.HighlightSpan[] Highlights(
        string snippet, IReadOnlyCollection<string> terms, bool normalize, AnalyzerMode mode)
    {
        if (snippet.Length == 0 || terms.Count == 0)
        {
            return [];
        }

        var spans = new List<Models.HighlightSpan>();
        var pos = 0;
        foreach (var word in TextAnalyzer.Words(snippet, mode))
        {
            var at = snippet.IndexOf(word, pos, StringComparison.Ordinal);
            if (at < 0)
            {
                continue;
            }

            pos = at + word.Length;
            foreach (var t in TextAnalyzer.Terms(word, normalize, mode))
            {
                if (terms.Contains(t))
                {
                    spans.Add(new Models.HighlightSpan(at, word.Length));
                    break;
                }
            }
        }

        return spans.ToArray();
    }

    private static int CountDistinctMatches(
        string line, IReadOnlyCollection<string> terms, bool normalize, AnalyzerMode mode)
    {
        if (terms.Count == 0)
        {
            return 0;
        }

        // Fast small-set distinct match count without HashSet alloc when line is short
        var matched = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, t) in TextAnalyzer.Tokens(line, normalize, mode))
        {
            if (terms.Contains(t) && seen.Add(t))
            {
                matched++;
            }
        }

        return matched;
    }

    private static string CleanLine(ReadOnlySpan<char> t)
    {
        if (t.StartsWith("|---", StringComparison.Ordinal) || t.StartsWith("```", StringComparison.Ordinal))
        {
            return "";
        }

        if (t.StartsWith("//", StringComparison.Ordinal))
        {
            t = t.TrimStart('/').Trim();
        }

        t = t.TrimStart("#-*>| ".AsSpan()).TrimEnd("| ".AsSpan());
        if (t.IsEmpty)
        {
            return "";
        }

        Span<char> buf = t.Length <= 512 ? stackalloc char[t.Length] : new char[t.Length];
        var w = 0;
        var prevSpace = false;

        for (var i = 0; i < t.Length; i++)
        {
            var c = t[i];
            if (c == '*' && i + 1 < t.Length && t[i + 1] == '*')
            {
                i++;
                continue;
            }

            if (c == '|' && i > 0 && t[i - 1] == ' ' && i + 1 < t.Length && t[i + 1] == ' ')
            {
                if (w > 0 && buf[w - 1] == ' ') w--;
                buf[w++] = ';';
                buf[w++] = ' ';
                prevSpace = true;
                i++;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace && w > 0)
                {
                    buf[w++] = ' ';
                    prevSpace = true;
                }
            }
            else
            {
                buf[w++] = c;
                prevSpace = false;
            }
        }

        while (w > 0 && buf[w - 1] == ' ')
        {
            w--;
        }

        return new string(buf[..w]);
    }
}

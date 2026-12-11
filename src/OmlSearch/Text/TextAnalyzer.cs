using System.Text;
using System.Text.RegularExpressions;

namespace OmlSearch.Text;

/// <summary>
/// Domain-neutral, identifier-aware English tokenizer, stemmer, OSA distance, and snippet extractor.
/// </summary>
public static partial class TextAnalyzer
{
    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "and", "or", "of", "to", "in", "on", "at", "by", "for", "with", "from", "into", "onto",
        "about",
        "is", "are", "was", "were", "be", "been", "being", "am", "it", "its", "this", "that", "these", "those",
        "there", "here",
        "i", "me", "my", "we", "our", "us", "you", "your", "he", "she", "they", "them", "their",
        "do", "does", "did", "doing", "done", "how", "what", "why", "when", "where", "which", "who", "whom",
        "can", "could", "should", "would", "will", "shall", "may", "might", "must", "so", "if", "then", "than",
        "not", "no", "some", "any", "very", "just", "also", "too", "please", "want", "need", "way", "get", "got",
        "e", "g", "eg", "ie", "etc",
    };

    private static readonly Dictionary<string, string> Fixed = new(StringComparer.Ordinal)
    {
        ["logged"] = "logged",
        ["setting"] = "setting",
        ["settings"] = "setting",
        ["typing"] = "typing",
        ["paging"] = "paging",
        ["date"] = "date",
        ["dates"] = "date",
        ["locale"] = "locale",
        ["locales"] = "locale",
        ["site"] = "site",
        ["sites"] = "site",
        ["none"] = "none",
        ["note"] = "note",
        ["notes"] = "note",
        ["bare"] = "bare",
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    public static bool IsStopWord(string word) => Stop.Contains(word);

    /// <summary>
    /// Letters and digits only, lower-cased: canonical form for exact identifier matching.
    /// </summary>
    public static string Norm(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Extracts words, preserving inner '.', '_', '#', and '-' between letters or digits.
    /// </summary>
    public static IEnumerable<string> Words(string text, AnalyzerMode mode = AnalyzerMode.None)
    {
        var start = -1;
        var cjk = (mode & AnalyzerMode.Scripts) != 0;
        for (var i = 0; i <= text.Length; i++)
        {
            var c = i < text.Length ? text[i] : ' ';
            if (cjk && ScriptText.IsCjk(c))
            {
                if (start >= 0)
                {
                    yield return text[start..i];
                    start = -1;
                }

                var j = i + 1;
                while (j < text.Length && ScriptText.IsCjk(text[j]))
                {
                    j++;
                }

                if (j - i == 1)
                {
                    yield return text.Substring(i, 1);
                }
                else
                {
                    for (var k = i; k < j - 1; k++)
                    {
                        yield return text.Substring(k, 2);
                    }
                }

                i = j - 1;
                continue;
            }

            var inner = c is '.' or '_' or '#' or '-' && start >= 0 && i + 1 < text.Length &&
                        char.IsLetterOrDigit(text[i + 1]);
            if (char.IsLetterOrDigit(c) || inner)
            {
                if (start < 0)
                {
                    start = i;
                }

                continue;
            }

            if (start >= 0)
            {
                yield return text[start..i];
                start = -1;
            }
        }
    }

    /// <summary>
    /// Splits identifiers at separators, camelCase transitions, acronym boundaries, and letter-digit boundaries.
    /// </summary>
    public static List<string> Parts(string word)
    {
        if (IsSinglePart(word))
        {
            // Common case (plain word): same result without the StringBuilder and substring copies.
            return word.Length == 0 ? [] : [word];
        }

        var parts = new List<string>();
        var sb = new StringBuilder();

        void Flush()
        {
            if (sb.Length > 0)
            {
                parts.Add(sb.ToString());
                sb.Clear();
            }
        }

        for (var i = 0; i < word.Length; i++)
        {
            var c = word[i];
            if (c is '.' or '_' or '#' or '-')
            {
                Flush();
                continue;
            }

            if (sb.Length > 0)
            {
                var p = word[i - 1];
                var split = (char.IsUpper(c) && (char.IsLower(p) || char.IsDigit(p)))
                            || (char.IsUpper(c) && char.IsUpper(p) && i + 1 < word.Length && char.IsLower(word[i + 1]))
                            || (char.IsDigit(c) != char.IsDigit(p));
                if (split)
                {
                    Flush();
                }
            }

            sb.Append(c);
        }

        Flush();
        return parts;
    }

    /// <summary>True when <see cref="Parts"/> would return the word itself (no separator, no split point).</summary>
    private static bool IsSinglePart(string word)
    {
        for (var i = 0; i < word.Length; i++)
        {
            var c = word[i];
            if (c is '.' or '_' or '#' or '-')
            {
                return false;
            }

            if (i > 0)
            {
                var p = word[i - 1];
                if ((char.IsUpper(c) && (char.IsLower(p) || char.IsDigit(p)))
                    || (char.IsUpper(c) && char.IsUpper(p) && i + 1 < word.Length && char.IsLower(word[i + 1]))
                    || (char.IsDigit(c) != char.IsDigit(p)))
                {
                    return false;
                }
            }
        }

        return true;
    }

    public static List<string> Terms(string text, bool normalize = true, AnalyzerMode mode = AnalyzerMode.None) =>
        Tokens(text, normalize, mode).Select(static t => t.Term).ToList();

    /// <summary>
    /// Removes from <paramref name="remaining"/> every term of <paramref name="text"/> (the terms <see cref="Tokens"/>
    /// returns, in the same order) and stops reading as soon as the set is empty. True when it emptied the set.
    /// </summary>
    internal static bool RemoveTerms(string text, bool normalize, AnalyzerMode mode, HashSet<string> remaining)
    {
        if (remaining.Count == 0)
        {
            return true;
        }

        if (!normalize)
        {
            var start = -1;
            for (var i = 0; i <= text.Length; i++)
            {
                if (i < text.Length && char.IsLetterOrDigit(text[i]))
                {
                    if (start < 0) start = i;
                    continue;
                }

                if (start >= 0)
                {
                    // Lower-cased per character, as Tokens builds it.
                    var s = string.Create(i - start, (text, start), static (dest, st) =>
                    {
                        for (var k = 0; k < dest.Length; k++) dest[k] = char.ToLowerInvariant(st.text[st.start + k]);
                    });
                    start = -1;
                    if (remaining.Remove(s) && remaining.Count == 0) return true;
                }
            }

            return false;
        }

        foreach (var word in Words(text, mode))
        {
            var parts = Parts(word);
            foreach (var part in parts)
            {
                var lower = Lower(part, mode);
                if (!Stop.Contains(lower) && remaining.Remove(Stem(lower, mode)) && remaining.Count == 0)
                {
                    return true;
                }
            }

            if (parts.Count > 1 && remaining.Remove(Stem(Norm(word, mode), mode)) && remaining.Count == 0)
            {
                return true;
            }
        }

        return false;
    }

    public static List<(string Raw, string Term)> Tokens(
        string text, bool normalize = true, AnalyzerMode mode = AnalyzerMode.None)
    {
        var tokens = new List<(string, string)>();
        if (!normalize)
        {
            var sb = new StringBuilder();
            foreach (var c in text)
            {
                if (char.IsLetterOrDigit(c))
                {
                    sb.Append(char.ToLowerInvariant(c));
                }
                else if (sb.Length > 0)
                {
                    var s = sb.ToString();
                    tokens.Add((s, s));
                    sb.Clear();
                }
            }

            if (sb.Length > 0)
            {
                var s = sb.ToString();
                tokens.Add((s, s));
            }

            return tokens;
        }

        foreach (var word in Words(text, mode))
        {
            var parts = Parts(word);
            foreach (var part in parts)
            {
                var lower = Lower(part, mode);
                if (!Stop.Contains(lower))
                {
                    tokens.Add((lower, Stem(lower, mode)));
                }
            }

            if (parts.Count > 1)
            {
                var joined = Norm(word, mode);
                tokens.Add((joined, Stem(joined, mode)));
            }
        }

        return tokens;
    }

    /// <summary>Like <see cref="Norm(string)"/>, additionally folding Georgian Mtavruli to Mkhedruli under
    /// <see cref="AnalyzerMode.Scripts"/>.</summary>
    public static string Norm(string s, AnalyzerMode mode)
    {
        if ((mode & AnalyzerMode.Scripts) == 0)
        {
            return Norm(s);
        }

        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(ScriptText.LowerGeorgian(char.ToLowerInvariant(c)));
            }
        }

        return sb.ToString();
    }

    /// <summary>Invariant lower-casing; under <see cref="AnalyzerMode.Scripts"/> Georgian Mtavruli folds to
    /// Mkhedruli.</summary>
    public static string Lower(string part, AnalyzerMode mode)
    {
        var lower = part.ToLowerInvariant();
        if ((mode & AnalyzerMode.Scripts) == 0 || !lower.AsSpan().ContainsAnyInRange('Ა', 'Ჿ'))
        {
            return lower;
        }

        return string.Create(lower.Length, lower, static (dest, src) =>
        {
            for (var i = 0; i < src.Length; i++)
            {
                dest[i] = ScriptText.LowerGeorgian(src[i]);
            }
        });
    }

    private static string StemNonAscii(string w, AnalyzerMode mode)
    {
        if ((mode & AnalyzerMode.FoldDiacritics) != 0)
        {
            var folded = ScriptText.FoldDiacritics(w);
            if (!ReferenceEquals(folded, w))
            {
                w = folded;
                if (!w.AsSpan().ContainsAnyExceptInRange('\0', '\u007F'))
                {
                    return Stem(w);
                }
            }
        }

        if ((mode & AnalyzerMode.Scripts) != 0)
        {
            if (w.Contains('ς'))
            {
                w = w.Replace('ς', 'σ');
            }

            w = ScriptText.StemGeorgian(w);
        }

        return w;
    }

    private static bool Vowel(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u';

    private static string Undouble(string w) =>
        w.Length > 2 && w[^1] == w[^2] && !Vowel(w[^1]) && w[^1] is not ('l' or 's' or 'z')
            ? w[..^1]
            : w;

    /// <summary>
    /// Light English suffix normalization for search recall parity.
    /// </summary>
    /// <remarks>Kept as its own one-argument overload so callers can still pass <c>TextAnalyzer.Stem</c> as a
    /// method group (an optional parameter breaks <c>.Select(TextAnalyzer.Stem)</c> in dependent code such as
    /// OmlMemory).</remarks>
    public static string Stem(string w) => Stem(w, AnalyzerMode.None);

    /// <summary>
    /// Suffix normalization; <paramref name="mode"/> enables the script-aware rules (Georgian etc.).
    /// </summary>
    public static string Stem(string w, AnalyzerMode mode)
    {
        if (mode != AnalyzerMode.None && w.AsSpan().ContainsAnyExceptInRange('\0', '\u007F'))
        {
            return StemNonAscii(w, mode);
        }

        if (w.Length <= 3 || w.AsSpan().ContainsAnyExceptInRange('a', 'z'))
        {
            return w;
        }

        if (Fixed.TryGetValue(w, out var fixedStem))
        {
            return fixedStem;
        }

        if (w.EndsWith("ies", StringComparison.Ordinal) && w.Length > 4)
        {
            w = w[..^3] + "y";
        }
        else if (w.EndsWith("sses", StringComparison.Ordinal))
        {
            w = w[..^2];
        }
        else if (w.EndsWith("xes", StringComparison.Ordinal)
                 || w.EndsWith("ches", StringComparison.Ordinal)
                 || w.EndsWith("shes", StringComparison.Ordinal)
                 || w.EndsWith("zes", StringComparison.Ordinal))
        {
            w = w[..^2];
        }
        else if (w.EndsWith('s')
                 && !w.EndsWith("ss", StringComparison.Ordinal)
                 && !w.EndsWith("us", StringComparison.Ordinal)
                 && !w.EndsWith("is", StringComparison.Ordinal))
        {
            w = w[..^1];
        }

        if (w.EndsWith("ely", StringComparison.Ordinal) || w.EndsWith("ally", StringComparison.Ordinal))
        {
            w = w[..^2];
        }
        else if (w.EndsWith("able", StringComparison.Ordinal) && w.Length > 6)
        {
            w = w[..^4];
        }

        if (w.EndsWith("ing", StringComparison.Ordinal) && w.Length >= 6)
        {
            w = Undouble(w[..^3]);
        }
        else if (w.EndsWith("ed", StringComparison.Ordinal) && w.Length >= 5 &&
                 !w.EndsWith("eed", StringComparison.Ordinal))
        {
            w = Undouble(w[..^2]);
        }

        if (w.EndsWith('e') && w.Length > 3)
        {
            w = w[..^1];
        }

        return w;
    }

    /// <summary>
    /// Optimal String Alignment edit distance with early cut above <paramref name="max"/>.
    /// </summary>
    public static int Distance(string a, string b, int max = int.MaxValue)
    {
        if (Math.Abs(a.Length - b.Length) > max)
        {
            return max + 1;
        }

        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            var best = int.MaxValue;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = Math.Min(
                    Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                    d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    cost = Math.Min(cost, d[i - 2, j - 2] + 1);
                }

                d[i, j] = cost;
                if (cost < best)
                {
                    best = cost;
                }
            }

            if (best > max)
            {
                return max + 1;
            }
        }

        return d[a.Length, b.Length];
    }

    public static string Snippet(
        string body,
        IReadOnlyCollection<string> terms,
        bool normalize,
        int max = int.MaxValue,
        AnalyzerMode mode = AnalyzerMode.None)
    {
        var lines = body.Split('\n').Select(Clean).Where(static l => l.Length > 0).ToList();
        if (lines.Count == 0)
        {
            return "";
        }

        var best = lines
            .Select((line, i) =>
                (line, i, n: Terms(line, normalize, mode).Distinct(StringComparer.Ordinal).Count(terms.Contains)))
            .OrderByDescending(static x => x.n)
            .ThenBy(static x => x.i)
            .First();

        var text = best.line;
        if (text.Length <= max)
        {
            return text;
        }

        int at = 0, pos = 0;
        if (best.n > 0)
        {
            foreach (var word in Words(text, mode))
            {
                pos = text.IndexOf(word, pos, StringComparison.Ordinal);
                if (Terms(word, normalize, mode).Any(terms.Contains))
                {
                    at = pos;
                    break;
                }

                pos += word.Length;
            }
        }

        var from = at <= max / 3 ? 0 : text.LastIndexOf(' ', Math.Max(0, at - max / 3)) + 1;
        var end = Math.Min(text.Length, from + Math.Max(1, max - 6));
        if (end < text.Length && text.LastIndexOf(' ', end - 1, end - from) is var space && space > from + max / 2)
        {
            end = space;
        }

        return (from > 0 ? "..." : "") + text[from..end].Trim() + (end < text.Length ? "..." : "");
    }

    private static string Clean(string line)
    {
        var t = line.Trim();
        if (t.StartsWith("|---", StringComparison.Ordinal) || t.StartsWith("```", StringComparison.Ordinal) ||
            t.StartsWith("//", StringComparison.Ordinal))
        {
            t = t.TrimStart('/').Trim();
        }

        if (t.StartsWith("|---", StringComparison.Ordinal) || t.StartsWith("```", StringComparison.Ordinal))
        {
            return "";
        }

        t = t.TrimStart('#', '-', '*', '>', ' ')
            .Replace("**", "", StringComparison.Ordinal)
            .Replace(" | ", "; ", StringComparison.Ordinal)
            .Trim('|', ' ');
        return MultiSpaceRegex().Replace(t, " ");
    }
}

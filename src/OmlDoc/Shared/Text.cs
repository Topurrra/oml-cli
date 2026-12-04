using System.Globalization;
using System.Text;

namespace OmlDoc.Shared;

/// Shared text normalization (port of shared/text.rs).
public static class Text
{
    /// Drop control characters and layout-only invisibles, convert NBSP to a
    /// regular space, strip soft hyphens. Line breaks become single spaces; a
    /// CRLF pair is one break. ZWNJ and ZWJ are preserved.
    public static string CleanText(string text)
    {
        ReadOnlySpan<char> span = text.AsSpan();
        int firstDirty = -1;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if ((uint)(c - ' ') < 95u || c == '\t') continue;
            if (c is '\u00a0' or '\u00ad' or '\u200b' or '\ufeff' or '\r' or '\n' || char.IsControl(c))
            {
                firstDirty = i;
                break;
            }
        }
        if (firstDirty < 0) return text;

        var sb = new StringBuilder(span.Length);
        sb.Append(span[..firstDirty]);
        for (int i = firstDirty; i < span.Length; i++)
        {
            char c = span[i];
            switch (c)
            {
                case '\u00a0': sb.Append(' '); break;
                case '\u00ad':
                case '\u200b':
                case '\ufeff': break;
                case '\t': sb.Append('\t'); break;
                case '\r':
                    if (i + 1 < span.Length && span[i + 1] == '\n') i++;
                    sb.Append(' ');
                    break;
                case '\n': sb.Append(' '); break;
                default:
                    if (!char.IsControl(c)) sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// Collapse whitespace runs to single spaces.
    public static string CollapseWs(string text)
    {
        ReadOnlySpan<char> span = text.AsSpan();
        bool clean = true;
        bool prevSpace = false;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (char.IsWhiteSpace(c))
            {
                if (c != ' ' || prevSpace) { clean = false; break; }
                prevSpace = true;
            }
            else
            {
                prevSpace = false;
            }
        }
        if (clean) return text;

        var sb = new StringBuilder(span.Length);
        prevSpace = false;
        foreach (char c in span)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace) sb.Append(' ');
                prevSpace = true;
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }
        return sb.ToString();
    }
}

/// String/Unicode helpers that mirror Rust's std semantics closely enough for
/// byte-exact Markdown parity.
internal static class Str
{
    /// Rust str::lines(): split on '\n', strip a trailing '\r', and do not yield
    /// a final empty line for a trailing newline.
    public static IEnumerable<string> Lines(string s)
    {
        if (s.Length == 0) yield break;
        int start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\n')
            {
                int end = i;
                if (end > start && s[end - 1] == '\r') end--;
                yield return s.Substring(start, end - start);
                start = i + 1;
            }
        }
        if (start < s.Length)
        {
            int end = s.Length;
            if (end > start && s[end - 1] == '\r') end--;
            yield return s.Substring(start, end - start);
        }
    }

    /// Approximation of Rust char::is_alphanumeric (Alphabetic || Numeric):
    /// letters, decimal/letter/other numbers, and combining/spacing marks
    /// (Rust's Other_Alphabetic covers most Mn/Mc marks, e.g. Devanagari vowel
    /// signs). The slug code adds explicit ranges for the marks this misses.
    public static bool IsAlphanumeric(char c) =>
        char.IsLetter(c) || CharUnicodeInfo.GetUnicodeCategory(c) is
            UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber
            or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

    /// Rust char::is_ascii_punctuation (the exact ASCII set, including symbols
    /// like $ + < = > ^ ` | ~ that Unicode classifies as Sm/Sc).
    public static bool IsAsciiPunctuation(char c) =>
        c is (>= '!' and <= '/') or (>= ':' and <= '@') or (>= '[' and <= '`') or (>= '{' and <= '~');

    public static bool IsAsciiAlphanumeric(char c) =>
        c is (>= '0' and <= '9') or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z');

    public static bool IsAsciiDigit(char c) => c is >= '0' and <= '9';

    public static bool IsAsciiAlphabetic(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z');

    public static char ToLowerAscii(char c) => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;

    public static string ToLowerAscii(this string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] is >= 'A' and <= 'Z')
            {
                return string.Create(s.Length, s, static (dst, src) =>
                {
                    for (int j = 0; j < src.Length; j++) dst[j] = ToLowerAscii(src[j]);
                });
            }
        }
        return s;
    }

    /// Combining-mark blocks is_alphanumeric misses (viramas, cantillation/stress).
    public static bool IsCombiningMark(char c) => c is
        (>= '\u0300' and <= '\u036f') or
        (>= '\u0483' and <= '\u0489') or
        (>= '\u0900' and <= '\u0903') or
        (>= '\u093a' and <= '\u094f') or
        (>= '\u0951' and <= '\u0957') or
        (>= '\u0962' and <= '\u0963') or
        (>= '\u1ab0' and <= '\u1aff') or
        (>= '\u1dc0' and <= '\u1dff') or
        (>= '\u20d0' and <= '\u20ff') or
        (>= '\ufe20' and <= '\ufe2f');

    /// Connector punctuation (category Pc): joins words, kept like '_'.
    public static bool IsConnectorPunctuation(char c) => c is
        '\u005f' or '\u203f' or '\u2040' or '\u2054' or
        '\ufe33' or '\ufe34' or (>= '\ufe4d' and <= '\ufe4f') or '\uff3f';
}

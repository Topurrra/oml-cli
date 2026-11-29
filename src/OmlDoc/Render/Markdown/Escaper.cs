using System.Text;
using OmlDoc.Shared;

namespace OmlDoc.Render.Markdown;

/// Where an inline run is being rendered; controls which characters can be
/// syntax there.
internal enum InlineContext
{
    Block,
    Heading,
    TableCell,
}

/// Fine-grained escaping context beyond InlineContext.
internal struct EscapeOpts
{
    public bool AtLineStart;
    public bool Styled;
    public bool TrailingActive;
    public bool TrailingNonspace;
    public Delims TrailingDelims;
    public bool InLabel;
}

/// Set of pairable delimiter characters (* _ ~ ` ] $) as a 6-bit mask.
/// A struct with an int field so copies are independent (Rust Delims is Copy).
internal struct Delims
{
    private int _bits;

    public static int Slot(char c) => c switch
    {
        '*' => 0,
        '_' => 1,
        '~' => 2,
        '`' => 3,
        ']' => 4,
        '$' => 5,
        _ => -1,
    };

    public void Insert(char c)
    {
        int slot = Slot(c);
        if (slot >= 0) _bits |= 1 << slot;
    }

    /// Record the partners text contributes when emitted as document text.
    public void InsertClosers(string text)
    {
        char[] chars = text.ToCharArray();
        int j = 0;
        while (j < chars.Length)
        {
            int end = Escaper.RunEnd(chars, j);
            int slot = Escaper.PartnerSlot(chars, j, end);
            if (slot >= 0) _bits |= 1 << slot;
            j = end;
        }
    }

    public void Union(Delims other) => _bits |= other._bits;

    public bool Contains(int slot) => (_bits & (1 << slot)) != 0;
}

/// Context-sensitive minimal escaping (port of render/markdown/escape.rs).
internal static class Escaper
{
    /// End of the run of identical characters starting at j.
    internal static int RunEnd(char[] chars, int j)
    {
        int end = j + 1;
        while (end < chars.Length && chars[end] == chars[j]) end++;
        return end;
    }

    /// Slot for the delimiter run j..end when it can act as a pairing partner,
    /// or -1. Backticks and ] always can; * _ ~ pair by flanking; $ closes math
    /// only after a non-space and before a non-digit.
    internal static int PartnerSlot(char[] chars, int j, int end)
    {
        int slot = Delims.Slot(chars[j]);
        if (slot < 0) return -1;
        bool closes = chars[j] switch
        {
            '`' or ']' => true,
            '$' => CanCloseMath(chars, j, end),
            _ => CanClose(chars, j, end),
        };
        return closes ? slot : -1;
    }

    private static bool CanCloseMath(char[] chars, int j, int end)
    {
        char? prev = j > 0 ? chars[j - 1] : null;
        char? next = end < chars.Length ? chars[end] : null;
        return !(prev.HasValue && char.IsWhiteSpace(prev.Value))
            && !(next.HasValue && Str.IsAsciiDigit(next.Value));
    }

    private static bool CanClose(char[] chars, int j, int end)
    {
        char? prev = j > 0 ? chars[j - 1] : null;
        char? next = end < chars.Length ? chars[end] : null;
        if (prev.HasValue && char.IsWhiteSpace(prev.Value)) return false;
        if (prev.HasValue && Str.IsAsciiPunctuation(prev.Value) && next.HasValue && Str.IsAlphanumeric(next.Value))
            return false;
        return chars[j] != '_'
            || !(prev.HasValue && Str.IsAlphanumeric(prev.Value) && next.HasValue && Str.IsAlphanumeric(next.Value));
    }

    /// Escape Markdown syntax in document text.
    public static string EscapeText(string text, InlineContext ctx, EscapeOpts opts)
    {
        char[] chars = text.ToCharArray();
        int[] last = [-1, -1, -1, -1, -1, -1]; // * _ ~ ` ] $
        int j = 0;
        while (j < chars.Length)
        {
            int end = RunEnd(chars, j);
            int slot = PartnerSlot(chars, j, end);
            if (slot >= 0) last[slot] = end - 1;
            j = end;
        }

        var sb = new StringBuilder(text.Length + 8);
        bool lineHasContent = !(opts.AtLineStart && ctx == InlineContext.Block);
        int i = 0;
        while (i < chars.Length)
        {
            char c = chars[i];
            if (c == '\n')
            {
                sb.Append('\n');
                if (ctx == InlineContext.Block) lineHasContent = false;
                i++;
                continue;
            }
            bool startOfLine = !lineHasContent;
            if (!char.IsWhiteSpace(c)) lineHasContent = true;
            char? next = i + 1 < chars.Length ? chars[i + 1] : null;
            bool nextNonspace = next.HasValue ? !char.IsWhiteSpace(next.Value) : opts.TrailingActive || opts.TrailingNonspace;

            bool Paired(int slot) =>
                opts.TrailingActive || opts.TrailingDelims.Contains(slot) || last[slot] > i;

            if (c == '&' && EntityAhead(chars, i))
            {
                sb.Append("&amp;");
                i++;
                continue;
            }
            if (c is >= '0' and <= '9' && startOfLine)
            {
                int k = i;
                while (k < chars.Length && Str.IsAsciiDigit(chars[k])) k++;
                if (k < chars.Length && (chars[k] == '.' || chars[k] == ')')
                    && (k + 1 >= chars.Length || char.IsWhiteSpace(chars[k + 1])))
                {
                    sb.Append(chars, i, k - i);
                    sb.Append('\\');
                    sb.Append(chars[k]);
                    i = k + 1;
                    continue;
                }
            }

            bool escape = c switch
            {
                '\\' => true,
                '$' => nextNonspace && Paired(5),
                ']' when opts.InLabel => true,
                '`' => opts.Styled || Paired(3),
                '*' => opts.Styled || startOfLine || (nextNonspace && Paired(0)),
                '_' => opts.Styled || (nextNonspace
                    && !(i > 0 && Str.IsAlphanumeric(chars[i - 1]) && next.HasValue && Str.IsAlphanumeric(next.Value))
                    && Paired(1)),
                '~' => opts.Styled || (nextNonspace && Paired(2)),
                '[' => opts.InLabel || Paired(4),
                '<' => next.HasValue && (Str.IsAsciiAlphabetic(next.Value) || next.Value is '/' or '!' or '?'),
                '!' => !next.HasValue && opts.TrailingActive,
                '|' when ctx == InlineContext.TableCell => true,
                '#' when startOfLine => HashEscapes(chars, i),
                '-' when startOfLine => !nextNonspace || LineIsOnly(chars, i, '-'),
                '+' when startOfLine => !nextNonspace,
                '>' when startOfLine => true,
                '=' when startOfLine => LineIsOnly(chars, i, '='),
                _ => false,
            };
            if (escape) sb.Append('\\');
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private static bool HashEscapes(char[] chars, int i)
    {
        int k = i;
        while (k < chars.Length && chars[k] == '#') k++;
        return k >= chars.Length || char.IsWhiteSpace(chars[k]);
    }

    /// True when the rest of the current line is just c, spaces, and tabs.
    private static bool LineIsOnly(char[] chars, int start, char c)
    {
        for (int k = start; k < chars.Length && chars[k] != '\n'; k++)
        {
            if (!(chars[k] == c || chars[k] == ' ' || chars[k] == '\t')) return false;
        }
        return true;
    }

    private static bool EntityAhead(char[] chars, int start)
    {
        int i = start + 1;
        if (i < chars.Length && chars[i] == '#') return true;
        int seen = 0;
        while (i < chars.Length && Str.IsAsciiAlphanumeric(chars[i])) { i++; seen++; }
        return seen > 0 && i < chars.Length && chars[i] == ';';
    }

    private const string Hex = "0123456789ABCDEF";

    /// Format a link destination, angle-bracketing when needed.
    public static string FormatUrl(string url)
    {
        var sb = new StringBuilder(url.Length);
        foreach (char c in url)
        {
            if (c == '<') sb.Append("%3C");
            else if (c == '>') sb.Append("%3E");
            else if (c == '|') sb.Append("%7C");
            else if (char.IsControl(c))
            {
                foreach (byte b in Encoding.UTF8.GetBytes(c.ToString()))
                {
                    sb.Append('%');
                    sb.Append(Hex[b >> 4]);
                    sb.Append(Hex[b & 0x0F]);
                }
            }
            else sb.Append(c);
        }
        string escaped = sb.ToString();
        foreach (char c in escaped)
        {
            if (char.IsWhiteSpace(c) || c == '(' || c == ')') return $"<{escaped}>";
        }
        return escaped;
    }

    public static string EscapeUrlAsText(string url, InlineContext ctx)
    {
        var sb = new StringBuilder(url.Length);
        foreach (char c in url) sb.Append(char.IsControl(c) ? ' ' : c);
        return EscapeText(sb.ToString(), ctx, new EscapeOpts { TrailingActive = true, InLabel = true });
    }

    /// Prepare a code span's text for a table cell: double a backslash run in
    /// front of a pipe so the escape survives cell splitting.
    public static string EscapeCellCodeSpan(string text)
    {
        var sb = new StringBuilder(text.Length);
        int backslashes = 0;
        foreach (char c in text)
        {
            if (c == '|')
            {
                for (int k = 0; k <= backslashes; k++) sb.Append('\\');
                backslashes = 0;
            }
            else if (c == '\\') backslashes++;
            else backslashes = 0;
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// Shortest backtick fence longer than any backtick run in text.
    public static string BacktickFence(string text, int min)
    {
        int longest = 0, cur = 0;
        foreach (char c in text)
        {
            if (c == '`') { cur++; if (cur > longest) longest = cur; }
            else cur = 0;
        }
        return new string('`', Math.Max(longest + 1, min));
    }
}

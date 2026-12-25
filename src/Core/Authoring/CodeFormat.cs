using System.Text;

namespace OmlCli.Core.Authoring;

// Zero-dependency, syntax-safe JavaScript and CSS prettifier for minified/single-line snippets.
// Leaves short snippets and already formatted multi-line code untouched.
internal static class CodeFormat
{
    const int MinJsLength = 100;
    const int MinCssLength = 120;
    const int LongLineThreshold = 160;
    const int MaxFormatLength = 65_536;
    const string IndentUnit = "  ";

    static readonly HashSet<string> RegexPrevKeywords = new(StringComparer.Ordinal)
    {
        "return", "case", "throw", "typeof", "in", "of", "else", "void", "delete", "new", "yield", "await"
    };

    public static string FormatJsIfMinified(string code)
    {
        if (string.IsNullOrEmpty(code)) return code;
        var norm = code.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (norm.Length <= MinJsLength || norm.Length > MaxFormatLength || MaxLineLength(norm) <= LongLineThreshold)
            return norm;
        if (!norm.Contains(';') && !norm.Contains('{'))
            return norm;
        return FormatJs(norm);
    }

    public static string FormatCssIfMinified(string css)
    {
        if (string.IsNullOrEmpty(css)) return css;
        var norm = css.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (norm.Length <= MinCssLength || norm.Length > MaxFormatLength || !HasMinifiedCssLine(norm))
            return norm;
        if (!norm.Contains('{') || !norm.Contains(';'))
            return norm;
        return FormatCss(norm);
    }

    static bool HasMinifiedCssLine(string text)
    {
        var start = 0;
        while (start < text.Length)
        {
            var nl = text.IndexOf('\n', start);
            var end = nl < 0 ? text.Length : nl;
            if (end - start > LongLineThreshold)
            {
                var line = text.AsSpan(start, end - start);
                if (line.IndexOfAny('{', '}') >= 0) return true;
            }
            if (nl < 0) break;
            start = nl + 1;
        }
        return false;
    }

    static int MaxLineLength(string text)
    {
        var max = 0;
        var start = 0;
        while (start < text.Length)
        {
            var nl = text.IndexOf('\n', start);
            var len = (nl < 0 ? text.Length : nl) - start;
            if (len > max) max = len;
            if (nl < 0) break;
            start = nl + 1;
        }
        return max;
    }

    static string FormatJs(string text)
    {
        var sb = new StringBuilder(text.Length + text.Length / 4);
        var i = 0;
        var n = text.Length;
        var indent = 0;
        var parenDepth = 0;
        var parenStack = new Stack<int>();
        var lineStart = true;
        var lastNonWs = '\0';
        var lastWord = "";

        void EnsureIndent()
        {
            if (!lineStart) return;
            for (var k = 0; k < indent; k++) sb.Append(IndentUnit);
            lineStart = false;
        }

        void NewLine()
        {
            while (sb.Length > 0 && sb[^1] is ' ' or '\t') sb.Length--;
            if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
            lineStart = true;
        }

        bool CanStartRegex()
        {
            if (lastNonWs == '\0') return true;
            if (RegexPrevKeywords.Contains(lastWord)) return true;
            return lastNonWs is '(' or ',' or '=' or ':' or '[' or '!' or '&' or '|' or '?' or '{' or '}' or ';' or '+' or '-' or '*' or '%' or '<' or '>' or '~' or '^';
        }

        int SkipWs(int pos)
        {
            while (pos < n && char.IsWhiteSpace(text[pos])) pos++;
            return pos;
        }

        // Keep tiny flat object literals like {x:9,y:9} on one line for readability.
        int TryInlineObjectEnd(int openBrace)
        {
            if (openBrace + 1 >= n) return -1;
            var p = openBrace + 1;
            var limit = Math.Min(n, openBrace + 42);
            while (p < limit)
            {
                var ch = text[p];
                if (ch is '"' or '\'' or '`')
                {
                    var q = ch;
                    p++;
                    while (p < limit && text[p] != q)
                    {
                        if (text[p] == '\\') p++;
                        p++;
                    }
                    if (p >= limit) return -1;
                }
                else if (ch is ';' or '{' or '\n')
                {
                    return -1;
                }
                else if (ch == '}')
                {
                    return p;
                }
                p++;
            }
            return -1;
        }

        while (i < n)
        {
            var c = text[i];

            if (char.IsWhiteSpace(c))
            {
                if (c == '\n')
                {
                    if (!lineStart) NewLine();
                }
                else if (!lineStart && sb.Length > 0 && sb[^1] != ' ' && sb[^1] != '\n')
                {
                    var next = SkipWs(i + 1);
                    if (next < n && text[next] is not (';' or ',' or ')' or '}' or ']'))
                        sb.Append(' ');
                }
                i++;
                continue;
            }

            // String and template literals.
            if (c is '"' or '\'' or '`')
            {
                EnsureIndent();
                var q = c;
                sb.Append(text[i++]);
                while (i < n)
                {
                    var sc = text[i++];
                    sb.Append(sc);
                    if (sc == '\\' && i < n) sb.Append(text[i++]);
                    else if (sc == q) break;
                }
                lastNonWs = q;
                lastWord = "";
                continue;
            }

            // Comments and regex literals.
            if (c == '/' && i + 1 < n)
            {
                var next = text[i + 1];
                if (next == '*')
                {
                    EnsureIndent();
                    var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    var sliceEnd = end < 0 ? n : end + 2;
                    sb.Append(text, i, sliceEnd - i);
                    i = sliceEnd;
                    continue;
                }
                if (next == '/')
                {
                    EnsureIndent();
                    var end = text.IndexOf('\n', i + 2);
                    var sliceEnd = end < 0 ? n : end;
                    sb.Append(text, i, sliceEnd - i);
                    i = sliceEnd;
                    NewLine();
                    continue;
                }
                if (CanStartRegex())
                {
                    EnsureIndent();
                    sb.Append(text[i++]);
                    var inClass = false;
                    while (i < n)
                    {
                        var rc = text[i++];
                        sb.Append(rc);
                        if (rc == '\\' && i < n) sb.Append(text[i++]);
                        else if (rc == '[') inClass = true;
                        else if (rc == ']') inClass = false;
                        else if (rc == '/' && !inClass) break;
                        else if (rc == '\n') break;
                    }
                    while (i < n && char.IsLetter(text[i])) sb.Append(text[i++]);
                    lastNonWs = '/';
                    lastWord = "";
                    continue;
                }
            }

            // Identifiers / keywords (keep $parameters, $actions, $resolve intact).
            if (char.IsLetter(c) || c is '_' or '$')
            {
                EnsureIndent();
                var start = i;
                while (i < n && (char.IsLetterOrDigit(text[i]) || text[i] is '_' or '$')) i++;
                var word = text[start..i];
                sb.Append(word);
                lastWord = word;
                lastNonWs = word[^1];
                continue;
            }

            if (c == '(') { EnsureIndent(); sb.Append(c); parenDepth++; lastNonWs = c; lastWord = ""; i++; continue; }
            if (c == ')') { EnsureIndent(); sb.Append(c); if (parenDepth > 0) parenDepth--; lastNonWs = c; lastWord = ""; i++; continue; }

            if (c == '{')
            {
                var after = SkipWs(i + 1);
                if (after < n && text[after] == '}')
                {
                    EnsureIndent();
                    sb.Append("{}");
                    i = after + 1;
                    lastNonWs = '}';
                    lastWord = "";
                    continue;
                }
                // Keep small flat object literals inline when used as a value (after = : , [ () or return).
                if (lastNonWs is '=' or ':' or ',' or '[' or '(' || lastWord == "return")
                {
                    var objEnd = TryInlineObjectEnd(i);
                    if (objEnd > i)
                    {
                        EnsureIndent();
                        sb.Append(text, i, objEnd - i + 1);
                        i = objEnd + 1;
                        lastNonWs = '}';
                        lastWord = "";
                        continue;
                    }
                }
                if (!lineStart && sb.Length > 0 && sb[^1] is not (' ' or '\n' or '(' or '['))
                    sb.Append(' ');
                EnsureIndent();
                sb.Append('{');
                indent++;
                parenStack.Push(parenDepth);
                parenDepth = 0;
                i++;
                lastNonWs = '{';
                lastWord = "";
                NewLine();
                continue;
            }

            if (c == '}')
            {
                if (indent > 0) indent--;
                if (parenStack.Count > 0) parenDepth = parenStack.Pop();
                NewLine();
                EnsureIndent();
                sb.Append('}');
                i++;
                lastNonWs = '}';
                lastWord = "";

                var next = SkipWs(i);
                if (next < n && text[next] is ';' or ',' or ')' or ']')
                {
                    i = next;
                    continue;
                }
                if (next < n && StartsWithKeyword(text, next, out var kw)
                    && kw is "else" or "catch" or "finally" or "while")
                {
                    sb.Append(' ');
                    i = next;
                    continue;
                }
                NewLine();
                continue;
            }

            if (c == ';')
            {
                EnsureIndent();
                sb.Append(';');
                i++;
                lastNonWs = ';';
                lastWord = "";
                if (parenDepth == 0)
                {
                    var next = SkipWs(i);
                    if (next < n && text[next] != '}') NewLine();
                }
                else
                {
                    sb.Append(' ');
                }
                continue;
            }

            EnsureIndent();
            sb.Append(c);
            lastNonWs = c;
            lastWord = "";
            i++;
        }

        return sb.ToString().TrimEnd();
    }

    static bool StartsWithKeyword(string text, int pos, out string keyword)
    {
        var end = pos;
        while (end < text.Length && char.IsLetter(text[end])) end++;
        keyword = text[pos..end];
        return keyword.Length > 0;
    }

    static string FormatCss(string text)
    {
        var sb = new StringBuilder(text.Length + text.Length / 4);
        var i = 0;
        var n = text.Length;
        var indent = 0;
        var lineStart = true;

        void EnsureIndent()
        {
            if (!lineStart) return;
            for (var k = 0; k < indent; k++) sb.Append(IndentUnit);
            lineStart = false;
        }

        void NewLine()
        {
            while (sb.Length > 0 && sb[^1] is ' ' or '\t') sb.Length--;
            if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
            lineStart = true;
        }

        while (i < n)
        {
            var c = text[i];

            if (char.IsWhiteSpace(c))
            {
                if (c == '\n') { if (!lineStart) NewLine(); }
                else if (!lineStart && sb.Length > 0 && sb[^1] is not (' ' or '\n')) sb.Append(' ');
                i++;
                continue;
            }

            if (c == '/' && i + 1 < n && text[i + 1] == '*')
            {
                EnsureIndent();
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                var sliceEnd = end < 0 ? n : end + 2;
                sb.Append(text, i, sliceEnd - i);
                i = sliceEnd;
                continue;
            }

            // Preserve strings and url(...) verbatim so semicolons inside data:image/svg+xml never split.
            if (c is '"' or '\'')
            {
                EnsureIndent();
                var q = c;
                sb.Append(text[i++]);
                while (i < n)
                {
                    var sc = text[i++];
                    sb.Append(sc);
                    if (sc == '\\' && i < n) sb.Append(text[i++]);
                    else if (sc == q) break;
                }
                continue;
            }

            if ((c is 'u' or 'U') && text.AsSpan(i).StartsWith("url(", StringComparison.OrdinalIgnoreCase))
            {
                EnsureIndent();
                var depth = 0;
                while (i < n)
                {
                    var uc = text[i++];
                    sb.Append(uc);
                    if (uc is '"' or '\'')
                    {
                        var q = uc;
                        while (i < n)
                        {
                            var sc = text[i++];
                            sb.Append(sc);
                            if (sc == '\\' && i < n) sb.Append(text[i++]);
                            else if (sc == q) break;
                        }
                    }
                    else if (uc == '(') depth++;
                    else if (uc == ')') { depth--; if (depth <= 0) break; }
                }
                continue;
            }

            if (c == '{')
            {
                while (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
                if (!lineStart) sb.Append(' ');
                EnsureIndent();
                sb.Append('{');
                indent++;
                i++;
                NewLine();
                continue;
            }

            if (c == '}')
            {
                if (indent > 0) indent--;
                NewLine();
                EnsureIndent();
                sb.Append('}');
                i++;
                NewLine();
                if (indent == 0)
                {
                    var next = i;
                    while (next < n && char.IsWhiteSpace(text[next])) next++;
                    if (next < n && sb.Length > 0 && sb[^1] == '\n') sb.Append('\n');
                }
                continue;
            }

            if (c == ';')
            {
                EnsureIndent();
                sb.Append(';');
                i++;
                NewLine();
                continue;
            }

            EnsureIndent();
            sb.Append(c);
            i++;
        }

        return sb.ToString().TrimEnd();
    }
}

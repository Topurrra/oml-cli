using System.Text;
using OmlDoc.Model;

namespace OmlDoc.Shared;

/// Field accumulator: instruction text before the separator, result after.
public sealed class FieldFrame
{
    public string Instr { get; set; } = "";
    public bool InResult { get; set; }
    public List<Inline> Inlines { get; set; } = [];
}

/// Word field-instruction parsing (DOC, DOCX, RTF), via a small
/// case-insensitive lexer with known switch arities.
public static class Fields
{
    /// Finish a field: wrap the result in a link when the instruction is a
    /// hyperlink, otherwise pass the result content through.
    public static List<Inline> FieldResult(string instr, List<Inline> content)
    {
        if (HyperlinkTarget(instr) is { } target && !Inline.AreEmpty(content))
        {
            return [new Inline.Link(content, target)];
        }
        return content;
    }

    private abstract record Token
    {
        public sealed record Word(string Text) : Token;
        public sealed record Switch(char Value) : Token;
    }

    /// Tokenize a field instruction: quoted strings (with \" and \\
    /// escapes), backslash switches, bare words.
    private static List<Token> Tokenize(string instr)
    {
        var output = new List<Token>();
        int i = 0;
        while (i < instr.Length)
        {
            char c = instr[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == '"')
            {
                i++;
                var word = new StringBuilder();
                while (i < instr.Length)
                {
                    char d = instr[i++];
                    if (d == '"') break;
                    if (d == '\\')
                    {
                        if (i >= instr.Length) break;
                        char esc = instr[i++];
                        if (esc is '"' or '\\') word.Append(esc);
                        else
                        {
                            word.Append('\\');
                            word.Append(esc);
                        }
                    }
                    else word.Append(d);
                }
                output.Add(new Token.Word(word.ToString()));
            }
            else if (c == '\\')
            {
                i++;
                if (i < instr.Length)
                {
                    output.Add(new Token.Switch(Str.ToLowerAscii(instr[i])));
                    i++;
                }
            }
            else
            {
                var word = new StringBuilder();
                while (i < instr.Length && !char.IsWhiteSpace(instr[i])) word.Append(instr[i++]);
                output.Add(new Token.Word(word.ToString()));
            }
        }
        return output;
    }

    private static bool AsciiEqualsIgnoreCase(string a, string b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (Str.ToLowerAscii(a[i]) != Str.ToLowerAscii(b[i])) return false;
        }
        return true;
    }

    /// Interpret a HYPERLINK field instruction as a link target.
    public static LinkTarget? HyperlinkTarget(string instr)
    {
        var tokens = Tokenize(instr);
        int i = 0;
        if (i >= tokens.Count || tokens[i] is not Token.Word first || !AsciiEqualsIgnoreCase(first.Text, "HYPERLINK"))
        {
            return null;
        }
        i++;
        string? url = null;
        string? anchor = null;
        while (i < tokens.Count)
        {
            var token = tokens[i++];
            if (token is Token.Word w)
            {
                if (url is null && w.Text.Trim().Length > 0) url = w.Text.Trim();
            }
            else if (token is Token.Switch s)
            {
                // A switch's argument is the next token only when it is a
                // word; a following switch means the argument was omitted.
                string? arg = null;
                if (s.Value is 'l' or 'o' or 't' && i < tokens.Count && tokens[i] is Token.Word next)
                {
                    arg = next.Text;
                    i++;
                }
                if (s.Value == 'l' && arg is { } a && a.Trim().Length > 0) anchor = a.Trim();
            }
        }
        return (url, anchor) switch
        {
            (not null, not null) => Classify($"{url}#{anchor}"),
            (not null, null) => Classify(url),
            (null, not null) => new LinkTarget.Anchor(anchor),
            _ => null,
        };
    }

    /// Classify an OPC relationship target as a link target. External-mode
    /// targets are parsed like hyperlink field targets (scheme detection);
    /// internal-mode targets stay package-relative.
    public static LinkTarget ClassifyRelTarget(bool external, string target) =>
        external ? Classify(target) : new LinkTarget.Relative(target);

    private static LinkTarget Classify(string url)
    {
        if (url.StartsWith('#')) return new LinkTarget.Anchor(url[1..]);
        return Uris.IsAbsoluteUri(url) ? new LinkTarget.External(url) : new LinkTarget.Relative(url);
    }
}

using System.Text;

namespace OmlDoc.Shared;

internal sealed partial class Tex
{
    /// Text in math mode: symbols become control words, styled mathematical
    /// alphanumerics fold back to their base letters inside the matching font
    /// command, and TeX specials are escaped.
    public void PushMathText(string text)
    {
        (Variant V, StringBuilder Run)? pending = null;

        void Flush()
        {
            if (pending is not { } p) return;
            var inner = new Tex();
            inner.PushMathText(p.Run.ToString());
            PushCommand(p.V.Command(), inner);
            pending = null;
        }

        foreach (var r in text.EnumerateRunes())
        {
            var folded = FoldAlnum(r);
            if (folded is { } f && f.Variant != Variant.Plain)
            {
                if (pending is { } p && p.V == f.Variant) p.Run.Append(f.Base);
                else
                {
                    Flush();
                    pending = (f.Variant, new StringBuilder(f.Base.ToString()));
                }
            }
            else
            {
                Flush();
                PushMathChar(folded is { } f2 ? new Rune(f2.Base) : r);
            }
        }
        Flush();
    }

    /// One character in math mode.
    public void PushMathChar(char c) => PushMathChar(new Rune(c));

    public void PushMathChar(Rune c)
    {
        if (Symbol(c) is { } mapped)
        {
            if (mapped.StartsWith('\\')) PushMacro(mapped);
            else PushStr(mapped);
            return;
        }
        if (c.Value > 0xFFFF) { PushChar(c); return; }
        char ch = (char)c.Value;
        switch (ch)
        {
            case '{':
            case '}':
            case '$':
            case '%':
            case '&':
            case '#':
            case '_':
                PushChar('\\');
                PushChar(c);
                break;
            case '\\': PushMacro("\\backslash"); break;
            case '^': PushStr("\\char`^"); break;
            case '~': PushMacro("\\sim"); break;
            case ' ': PushStr("\\ "); break;
            default:
                if (IsWs(ch)) PushChar(' ');
                else if (!char.IsControl(ch)) PushChar(c);
                break;
        }
    }

    /// \text{...}: literal text inside a formula.
    public void PushTextMode(string text)
    {
        var inner = new Tex();
        foreach (var r in text.EnumerateRunes())
        {
            if (r.Value > 0xFFFF) { inner.PushChar(r); continue; }
            char ch = (char)r.Value;
            switch (ch)
            {
                case '{':
                case '}':
                case '$':
                case '%':
                case '&':
                case '#':
                case '_':
                    inner.PushChar('\\');
                    inner.PushChar(r);
                    break;
                case '\\': inner.PushStr("\\textbackslash{}"); break;
                case '^': inner.PushStr("\\textasciicircum{}"); break;
                case '~': inner.PushStr("\\textasciitilde{}"); break;
                case ' ': inner.PushChar('~'); break;
                default:
                    if (IsWs(ch)) inner.PushChar(' ');
                    else if (!char.IsControl(ch)) inner.PushChar(r);
                    break;
            }
        }
        PushCommand("\\text", inner);
    }
}

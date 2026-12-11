using System.Globalization;
using System.Text;
using OmlDoc.Package.Xml;

namespace OmlDoc.Shared;

/// Presentation MathML to LaTeX, for EPUB chapters and OpenDocument
/// formula objects. A TeX annotation, when the producer kept one, is taken
/// verbatim over a reconversion of the presentation tree.
public static class MathMl
{
    /// A math element as LaTeX source without delimiters.
    public static string ToTex(XmlElement math)
    {
        var tex = new Tex();
        WalkChildren(math, tex);
        return tex.Finish();
    }

    /// Whether a math element asks for display (block) layout.
    public static bool IsDisplay(XmlElement math) => math.AttrAny("display") == "block";

    private static void WalkChildren(XmlElement elem, Tex tex)
    {
        foreach (var node in elem.Children)
        {
            // Text outside token elements is layout whitespace.
            if (node is XmlElement child) WalkElem(child, tex);
        }
    }

    /// Child elements, skipping nothing: MathML layout schemata count their
    /// arguments by position.
    private static List<XmlElement> Args(XmlElement elem) => elem.ChildElems().ToList();

    private static Tex Sub(XmlElement elem)
    {
        var tex = new Tex();
        WalkElem(elem, tex);
        return tex;
    }

    private static Tex SubChildren(XmlElement elem)
    {
        var tex = new Tex();
        WalkChildren(elem, tex);
        return tex;
    }

    private static void WalkElem(XmlElement e, Tex tex)
    {
        switch (e.Local)
        {
            case "semantics":
                if (TexAnnotation(e) is { } annotation) tex.PushStr(annotation);
                else if (e.ChildElems()
                    .FirstOrDefault(c => c.Local is not ("annotation" or "annotation-xml")) is { } first)
                    WalkElem(first, tex);
                break;
            case "annotation": case "annotation-xml": break;
            case "mi": Identifier(e, tex); break;
            case "mn": tex.PushMathText(e.Text()); break;
            case "mo": Operator(e, tex); break;
            case "mtext":
            {
                string text = e.Text();
                if (text.Trim().Length > 0) tex.PushTextMode(text.Trim('\n', '\r'));
                break;
            }
            case "ms":
            {
                string text = e.Text();
                string quoted = (e.AttrAny("lquote") ?? "\"") + text.Trim('\n', '\r') + (e.AttrAny("rquote") ?? "\"");
                tex.PushTextMode(quoted);
                break;
            }
            case "mspace": MSpace(e, tex); break;
            case "mfrac": Frac(e, tex); break;
            case "msqrt": tex.PushCommand("\\sqrt", SubChildren(e)); break;
            case "mroot":
            {
                var parts = Args(e);
                tex.PushMacro("\\sqrt");
                if (parts.Count > 1)
                {
                    tex.PushChar('[');
                    tex.PushTex(Sub(parts[1]));
                    tex.PushChar(']');
                }
                if (parts.Count > 0) tex.PushGroup(Sub(parts[0]));
                break;
            }
            case "msup": case "msub": case "msubsup": Scripts(e, tex); break;
            case "munder": case "mover": case "munderover": UnderOver(e, tex); break;
            case "mmultiscripts": Multiscripts(e, tex); break;
            case "mfenced": Fenced(e, tex); break;
            case "mtable": Table(e, tex); break;
            case "mphantom": tex.PushCommand("\\phantom", SubChildren(e)); break;
            case "menclose": Enclose(e, tex); break;
            case "mglyph": case "maligngroup": case "malignmark": case "none": case "mprescripts": break;
            // mrow, mstyle, mpadded, merror, maction, math itself, and anything
            // unknown: the children carry the content.
            default: WalkChildren(e, tex); break;
        }
    }

    private static string? TexAnnotation(XmlElement semantics)
    {
        static bool IsTexEncoding(string enc) =>
            enc.Trim().ToLowerInvariant() is "application/x-tex" or "tex" or "latex" or "application/x-latex";
        var a = semantics.ChildElems().FirstOrDefault(x =>
            x.Local == "annotation" && x.AttrAny("encoding") is { } enc && IsTexEncoding(enc));
        if (a is null) return null;
        string text = a.Text().Trim();
        return text.Length > 0 ? text : null;
    }

    private static void Identifier(XmlElement e, Tex tex)
    {
        string text = e.Text().Trim();
        if (text.Length == 0) return;
        string? variant = e.AttrAny("mathvariant");
        bool single = text.EnumerateRunes().Count() == 1;
        // A multi-letter identifier renders upright: a function name where
        // LaTeX has one, otherwise roman text.
        if (!single && variant is null or "normal" && AllAlphabetic(text))
        {
            if (Tex.FunctionName(text) is { } name) tex.PushMacro(name);
            else
            {
                var inner = new Tex();
                inner.PushMathText(text);
                tex.PushCommand("\\mathrm", inner);
            }
            return;
        }
        var body = new Tex();
        body.PushMathText(text);
        if (variant is not null && Variants.FromMathvariant(variant) is { } v)
            tex.PushCommand(v.Command(), body);
        else if (variant == "normal" && single)
            tex.PushCommand("\\mathrm", body);
        else
            tex.PushTex(body);
    }

    private static bool AllAlphabetic(string text)
    {
        foreach (var r in text.EnumerateRunes())
        {
            if (r.Value <= 0xFFFF)
            {
                if (!char.IsLetter((char)r.Value)) return false;
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(r.Value) is not (
                UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or
                UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or
                UnicodeCategory.OtherLetter))
            {
                return false;
            }
        }
        return true;
    }

    private static void Operator(XmlElement e, Tex tex)
    {
        string text = e.Text().Trim();
        // <mo>lim</mo>, <mo>max</mo>: a named operator.
        if (text.Length > 1 && text.All(Str.IsAsciiAlphabetic) && Tex.FunctionName(text) is { } name)
        {
            tex.PushMacro(name);
            return;
        }
        tex.PushMathText(text);
    }

    private static void MSpace(XmlElement e, Tex tex)
    {
        // Only the sign of the width survives: zero (the default) is
        // nothing, negative a thin backspace, anything else a space.
        string width = (e.AttrAny("width") ?? "0").Trim();
        bool negative = width.StartsWith('-') || width.StartsWith("negative", StringComparison.Ordinal);
        string magStr = new(width.TrimStart('-').TakeWhile(c => Str.IsAsciiDigit(c) || c == '.').ToArray());
        double magnitude = double.TryParse(magStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double m)
            ? m
            : 1.0;
        if (magnitude == 0.0) return;
        tex.PushStr(negative ? "\\!" : "\\ ");
    }

    private static void Frac(XmlElement e, Tex tex)
    {
        var parts = Args(e);
        if (parts.Count < 2)
        {
            WalkChildren(e, tex);
            return;
        }
        var num = Sub(parts[0]);
        var den = Sub(parts[1]);
        if (e.AttrAny("bevelled") == "true")
        {
            tex.PushGroup(num);
            tex.PushChar('/');
            tex.PushGroup(den);
        }
        else if (e.AttrAny("linethickness") is { } t && t.Trim() is "0" or "0px")
        {
            tex.PushChar('{');
            tex.PushTex(num);
            tex.PushMacro("\\atop");
            tex.PushTex(den);
            tex.PushChar('}');
        }
        else
        {
            tex.PushMacro("\\frac");
            tex.PushGroup(num);
            tex.PushGroup(den);
        }
    }

    private static void Fenced(XmlElement e, Tex tex)
    {
        string open = e.AttrAny("open") ?? "(";
        string close = e.AttrAny("close") ?? ")";
        var separators = (e.AttrAny("separators") ?? ",").Where(c => !Tex.IsWs(c)).ToList();
        tex.PushMacro("\\left");
        tex.PushStr(open.Length > 0 ? Tex.Delimiter(Rune.GetRuneAt(open, 0)) : ".");
        int i = 0;
        foreach (var part in e.ChildElems())
        {
            if (i > 0)
            {
                // The last separator repeats for any further arguments.
                char? sep = i - 1 < separators.Count ? separators[i - 1]
                    : separators.Count > 0 ? separators[^1] : null;
                if (sep is { } s) tex.PushMathChar(s);
            }
            tex.PushTex(Sub(part));
            i++;
        }
        tex.PushMacro("\\right");
        tex.PushStr(close.Length > 0 ? Tex.Delimiter(Rune.GetRuneAt(close, 0)) : ".");
    }

    private static void Enclose(XmlElement e, Tex tex)
    {
        string notation = e.AttrAny("notation") ?? "longdiv";
        var inner = SubChildren(e);
        switch (notation.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())
        {
            case "box": case "roundedbox": tex.PushCommand("\\boxed", inner); break;
            case "top": tex.PushCommand("\\overline", inner); break;
            case "bottom": case "underline": tex.PushCommand("\\underline", inner); break;
            case "horizontalstrike":
            case "updiagonalstrike":
            case "downdiagonalstrike":
                tex.PushCommand("\\cancel", inner);
                break;
            default: tex.PushGroup(inner); break;
        }
    }

    private static void Scripts(XmlElement e, Tex tex)
    {
        var parts = Args(e);
        if (parts.Count == 0) return;
        var baseEl = parts[0];
        var baseTex = Sub(baseEl);
        if (IsBigOperator(baseEl)) tex.PushTex(baseTex);
        else tex.PushBase(baseTex);
        switch (e.Local)
        {
            case "msup": Script(tex, '^', parts.Count > 1 ? parts[1] : null); break;
            case "msub": Script(tex, '_', parts.Count > 1 ? parts[1] : null); break;
            default:
                Script(tex, '_', parts.Count > 1 ? parts[1] : null);
                Script(tex, '^', parts.Count > 2 ? parts[2] : null);
                break;
        }
    }

    private static void Script(Tex tex, char mark, XmlElement? arg)
    {
        if (arg is null) return;
        tex.PushChar(mark);
        tex.PushGroup(Sub(arg));
    }

    private static void UnderOver(XmlElement e, Tex tex)
    {
        var parts = Args(e);
        if (parts.Count == 0) return;
        var baseEl = parts[0];
        XmlElement? under = null, over = null;
        switch (e.Local)
        {
            case "munder": under = parts.Count > 1 ? parts[1] : null; break;
            case "mover": over = parts.Count > 1 ? parts[1] : null; break;
            default:
                under = parts.Count > 1 ? parts[1] : null;
                over = parts.Count > 2 ? parts[2] : null;
                break;
        }
        // Limits on a big operator or a named function take script form,
        // which LaTeX places under and over by itself.
        if (IsBigOperator(baseEl) || IsNamedFunction(baseEl))
        {
            tex.PushTex(Sub(baseEl));
            Script(tex, '_', under);
            Script(tex, '^', over);
            return;
        }
        // An explicit accent="false" / accentunder="false" asks for a plain
        // over- or under-script even on an accent character.
        bool plainOver = e.AttrAny("accent") == "false";
        bool plainUnder = e.AttrAny("accentunder") == "false";
        var body = Sub(baseEl);
        if (over is not null) body = Decorate(over, body, true, plainOver);
        if (under is not null) body = Decorate(under, body, false, plainUnder);
        tex.PushTex(body);
    }

    /// body with mark placed over or under it: an accent command where the
    /// mark is an accent character (unless plain), \overset / \underset
    /// otherwise.
    private static Tex Decorate(XmlElement mark, Tex body, bool over, bool plain)
    {
        var outp = new Tex();
        string text = mark.Text().Trim();
        if (!plain && text.Length > 0)
        {
            var runes = text.EnumerateRunes().ToList();
            if (runes.Count == 1 && Tex.Accent(runes[0]) is { } accentCmd)
            {
                string cmd = (accentCmd, over) switch
                {
                    ("\\underline", true) => "\\overline",
                    ("\\overline", false) => "\\underline",
                    ("\\underbrace", true) => "\\overbrace",
                    ("\\overbrace", false) => "\\underbrace",
                    _ => accentCmd,
                };
                outp.PushCommand(cmd, body);
                return outp;
            }
        }
        outp.PushMacro(over ? "\\overset" : "\\underset");
        outp.PushGroup(Sub(mark));
        outp.PushGroup(body);
        return outp;
    }

    private static void Multiscripts(XmlElement e, Tex tex)
    {
        var parts = Args(e);
        if (parts.Count == 0) return;
        var baseEl = parts[0];
        var rest = parts.Skip(1).ToList();
        int split = rest.FindIndex(p => p.Local == "mprescripts");
        if (split < 0) split = rest.Count;
        var post = rest.Take(split).ToList();
        List<XmlElement> pre = split < rest.Count ? rest.Skip(split + 1).ToList() : [];
        foreach (var pair in pre.Chunk(2))
        {
            tex.PushStr("{}");
            ScriptPair(tex, pair);
        }
        tex.PushGroup(Sub(baseEl));
        foreach (var pair in post.Chunk(2)) ScriptPair(tex, pair);
    }

    private static void ScriptPair(Tex tex, XmlElement[] pair)
    {
        if (pair.Length > 0 && pair[0].Local != "none")
        {
            tex.PushChar('_');
            tex.PushGroup(Sub(pair[0]));
        }
        if (pair.Length > 1 && pair[1].Local != "none")
        {
            tex.PushChar('^');
            tex.PushGroup(Sub(pair[1]));
        }
    }

    private static void Table(XmlElement e, Tex tex)
    {
        tex.PushStr("\\begin{matrix}");
        int i = 0;
        foreach (var row in e.ChildElems().Where(r => r.Local is "mtr" or "mlabeledtr"))
        {
            if (i > 0) tex.PushStr(" \\\\");
            int j = 0;
            foreach (var cell in row.ChildElems().Where(c => c.Local == "mtd"))
            {
                tex.PushStr(j > 0 ? " & " : " ");
                tex.PushTex(SubChildren(cell));
                j++;
            }
            i++;
        }
        tex.PushStr(" \\end{matrix}");
    }

    /// An mo holding an n-ary operator (∑, ∫, ...).
    private static bool IsBigOperator(XmlElement e)
    {
        if (e.Local != "mo") return false;
        string text = e.Text().Trim();
        var runes = text.EnumerateRunes().ToList();
        if (runes.Count != 1) return false;
        return Tex.Symbol(runes[0]) is "\\sum" or "\\prod" or "\\coprod" or "\\int" or "\\iint"
            or "\\iiint" or "\\iiiint" or "\\oint" or "\\oiint" or "\\oiiint" or "\\bigcup"
            or "\\bigcap" or "\\bigvee" or "\\bigwedge" or "\\bigoplus" or "\\bigotimes"
            or "\\bigodot" or "\\biguplus" or "\\bigsqcup";
    }

    /// An mi or mo naming a function that takes limits (lim, max).
    private static bool IsNamedFunction(XmlElement e)
    {
        if (e.Local is not ("mi" or "mo")) return false;
        string text = e.Text().Trim();
        return text.EnumerateRunes().Count() > 1 && Tex.FunctionName(text) is not null;
    }
}

using System.Text;
using OmlDoc.Package.Xml;

namespace OmlDoc.Shared;

/// Office Math (OMML) to LaTeX. The same element tree serves docx and pptx
/// directly, and rtf through its math destinations, which mirror OMML
/// element for element: there, an attribute arrives as the element's text
/// ({\mtype lin}) and a run's text sits directly in the run.
public static class Omml
{
    /// One m:oMath as LaTeX source without delimiters.
    public static string OmathToTex(XmlElement omath)
    {
        var tex = new Tex();
        WalkChildren(omath, tex, Mode.Math);
        return tex.Finish();
    }

    /// The equations of an m:oMathPara, one per m:oMath line.
    public static List<string> OmathParaToTex(XmlElement para)
    {
        var lines = para.FindAll(Ns.M, "oMath").Select(OmathToTex).Where(t => t.Length > 0).ToList();
        if (lines.Count == 0)
        {
            string whole = OmathToTex(para);
            return whole.Length == 0 ? [] : [whole];
        }
        return lines;
    }

    private enum Mode
    {
        Math,
        /// Inside m:fName: run text names a function (\sin, \lim).
        FuncName,
        /// Inside an equation-array row: &amp; marks an alignment point.
        Array,
    }

    private static void WalkChildren(XmlElement elem, Tex tex, Mode mode)
    {
        foreach (var child in elem.ChildElems()) WalkElem(child, tex, mode);
    }

    private static void WalkElem(XmlElement e, Tex tex, Mode mode)
    {
        if (e.Ns != Ns.M)
        {
            // Revision and bookmark markup from the host document.
            switch (e.Local)
            {
                case "del": case "moveFrom": case "rPr": case "pPr": break;
                default: WalkChildren(e, tex, mode); break;
            }
            return;
        }
        switch (e.Local)
        {
            case "r": Run(e, tex, mode); break;
            case "t": tex.PushMathText(e.Text()); break;
            case "f": Fraction(e, tex); break;
            case "sSup":
                tex.PushBase(Arg(e, "e", Mode.Math));
                tex.PushChar('^');
                tex.PushGroup(Arg(e, "sup", Mode.Math));
                break;
            case "sSub":
                tex.PushBase(Arg(e, "e", Mode.Math));
                tex.PushChar('_');
                tex.PushGroup(Arg(e, "sub", Mode.Math));
                break;
            case "sSubSup":
                tex.PushBase(Arg(e, "e", Mode.Math));
                tex.PushChar('_');
                tex.PushGroup(Arg(e, "sub", Mode.Math));
                tex.PushChar('^');
                tex.PushGroup(Arg(e, "sup", Mode.Math));
                break;
            case "sPre":
                tex.PushStr("{}_");
                tex.PushGroup(Arg(e, "sub", Mode.Math));
                tex.PushChar('^');
                tex.PushGroup(Arg(e, "sup", Mode.Math));
                tex.PushGroup(Arg(e, "e", Mode.Math));
                break;
            case "rad":
            {
                var deg = Arg(e, "deg", Mode.Math);
                tex.PushMacro("\\sqrt");
                if (Flag(e, "radPr", "degHide") != true && !deg.IsEmpty)
                {
                    tex.PushChar('[');
                    tex.PushTex(deg);
                    tex.PushChar(']');
                }
                tex.PushGroup(Arg(e, "e", Mode.Math));
                break;
            }
            case "d": Delimited(e, tex); break;
            case "nary": Nary(e, tex); break;
            case "func":
                if (e.Find(Ns.M, "fName") is { } name) WalkChildren(name, tex, Mode.FuncName);
                tex.PushGroup(Arg(e, "e", Mode.Math));
                break;
            case "acc":
            {
                var chr = FirstRune(Prop(e, "accPr", "chr")) ?? new Rune(0x0302);
                tex.PushCommand(Tex.Accent(chr) ?? "\\hat", Arg(e, "e", Mode.Math));
                break;
            }
            case "bar":
            {
                bool top = Prop(e, "barPr", "pos") == "top";
                tex.PushCommand(top ? "\\overline" : "\\underline", Arg(e, "e", Mode.Math));
                break;
            }
            case "borderBox": tex.PushCommand("\\boxed", Arg(e, "e", Mode.Math)); break;
            case "phant" when Flag(e, "phantPr", "show") == false:
                tex.PushCommand("\\phantom", Arg(e, "e", Mode.Math));
                break;
            case "box": case "phant": tex.PushGroup(Arg(e, "e", mode)); break;
            case "groupChr": GroupChar(e, tex); break;
            case "limLow": case "limUpp": Limit(e, tex, mode); break;
            case "m": Matrix(e, tex); break;
            case "eqArr": EquationArray(e, tex); break;
            default:
                if (e.Local.EndsWith("Pr", StringComparison.Ordinal)) break;
                WalkChildren(e, tex, mode);
                break;
        }
    }

    /// Child argument name of parent, converted on its own.
    private static Tex Arg(XmlElement parent, string name, Mode mode)
    {
        var tex = new Tex();
        if (parent.Find(Ns.M, name) is { } child) WalkChildren(child, tex, mode);
        return tex;
    }

    /// A property value: parent/pr/name/@m:val, or the element's own text
    /// where the tree came from rtf.
    private static string? Prop(XmlElement parent, string pr, string name)
    {
        var elem = parent.Find(Ns.M, pr)?.Find(Ns.M, name);
        if (elem is null) return null;
        return elem.Attr(Ns.M, "val") ?? DirectText(elem).Trim();
    }

    /// An on/off property: absent is null; present with no value is on.
    private static bool? Flag(XmlElement parent, string pr, string name)
    {
        string? value = Prop(parent, pr, name);
        if (value is null) return null;
        return value is not ("0" or "off" or "false");
    }

    private static string DirectText(XmlElement elem)
    {
        var sb = new StringBuilder();
        foreach (var node in elem.Children)
            if (node is XmlText t) sb.Append(t.Value);
        return sb.ToString();
    }

    private static Rune? FirstRune(string? s) =>
        s is { Length: > 0 } ? Rune.GetRuneAt(s, 0) : null;

    /// A run's text: its m:t children, or its own text where the tree came
    /// from rtf.
    private static string RunText(XmlElement r)
    {
        var fromT = new StringBuilder();
        bool hasT = false;
        foreach (var t in r.FindAll(Ns.M, "t"))
        {
            hasT = true;
            fromT.Append(t.Text());
        }
        if (hasT) return fromT.ToString();
        string direct = DirectText(r);
        return direct.Trim().Length == 0 ? "" : direct;
    }

    private static void Run(XmlElement r, Tex tex, Mode mode)
    {
        string text = RunText(r);
        if (text.Length == 0) return;
        // Run properties sit under m:rPr; rtf writes them on the run itself,
        // with sty and scr as numbers in their enumeration order.
        string? Value(string name)
        {
            var elem = r.Find(Ns.M, "rPr")?.Find(Ns.M, name) ?? r.Find(Ns.M, name);
            if (elem is null) return null;
            return elem.Attr(Ns.M, "val") ?? DirectText(elem).Trim();
        }
        if (Value("nor") is { } nor && nor is not ("0" or "off" or "false"))
        {
            tex.PushTextMode(text);
            return;
        }
        if (mode == Mode.FuncName && Tex.FunctionName(text) is { } fname)
        {
            tex.PushMacro(fname);
            return;
        }
        string? font = Value("scr") switch
        {
            "script" or "1" => "\\mathcal",
            "fraktur" or "2" => "\\mathfrak",
            "double-struck" or "3" => "\\mathbb",
            "sans-serif" or "4" => "\\mathsf",
            "monospace" or "5" => "\\mathtt",
            _ => Value("sty") switch
            {
                "p" or "0" => "\\mathrm",
                "b" or "1" => "\\mathbf",
                "bi" or "3" => "\\boldsymbol",
                _ => null,
            },
        };
        var inner = new Tex();
        if (mode == Mode.Array)
        {
            var pieces = text.Split('&');
            for (int i = 0; i < pieces.Length; i++)
            {
                if (i > 0) inner.PushStr(" & ");
                inner.PushMathText(pieces[i]);
            }
        }
        else inner.PushMathText(text);
        if (font is { } cmd) tex.PushCommand(cmd, inner);
        else tex.PushTex(inner);
    }

    private static void Fraction(XmlElement e, Tex tex)
    {
        var num = Arg(e, "num", Mode.Math);
        var den = Arg(e, "den", Mode.Math);
        switch (Prop(e, "fPr", "type"))
        {
            case "lin":
                tex.PushGroup(num);
                tex.PushChar('/');
                tex.PushGroup(den);
                break;
            case "skw":
                tex.PushStr("{}^");
                tex.PushGroup(num);
                tex.PushStr("/_");
                tex.PushGroup(den);
                break;
            case "noBar":
                tex.PushChar('{');
                tex.PushTex(num);
                tex.PushMacro("\\atop");
                tex.PushTex(den);
                tex.PushChar('}');
                break;
            default:
                tex.PushMacro("\\frac");
                tex.PushGroup(num);
                tex.PushGroup(den);
                break;
        }
    }

    private static void Delimited(XmlElement e, Tex tex)
    {
        // An explicitly empty character means no delimiter on that side.
        Rune? Chr(string name, char def)
        {
            string? v = Prop(e, "dPr", name);
            if (v is null) return new Rune(def);
            return v.Length > 0 ? Rune.GetRuneAt(v, 0) : null;
        }
        var beg = Chr("begChr", '(');
        var end = Chr("endChr", ')');
        var sep = Chr("sepChr", '|');
        tex.PushMacro("\\left");
        tex.PushStr(beg is { } b ? Tex.Delimiter(b) : ".");
        int i = 0;
        foreach (var part in e.FindAll(Ns.M, "e"))
        {
            if (i > 0)
            {
                if (sep is { } s)
                {
                    tex.PushMacro("\\middle");
                    tex.PushStr(Tex.Delimiter(s));
                }
                else tex.PushChar(',');
            }
            var inner = new Tex();
            WalkChildren(part, inner, Mode.Math);
            tex.PushTex(inner);
            i++;
        }
        tex.PushMacro("\\right");
        tex.PushStr(end is { } en ? Tex.Delimiter(en) : ".");
    }

    private static void Nary(XmlElement e, Tex tex)
    {
        var chr = FirstRune(Prop(e, "naryPr", "chr")) ?? new Rune(0x222B);
        string? op = Tex.Symbol(chr);
        if (op is { Length: > 0 } && op[0] == '\\') tex.PushMacro(op);
        else
        {
            tex.PushMacro("\\operatorname*");
            var inner = new Tex();
            inner.PushMathChar(chr);
            tex.PushGroup(inner);
        }
        char c = (char)chr.Value;
        bool integral = c is '∫' or '∬' or '∭' or '⨌' or '∮' or '∯' or '∰';
        switch (Prop(e, "naryPr", "limLoc"))
        {
            case "undOvr" when integral: tex.PushMacro("\\limits"); break;
            case "subSup" when !integral: tex.PushMacro("\\nolimits"); break;
        }
        if (Flag(e, "naryPr", "subHide") != true)
        {
            var sub = Arg(e, "sub", Mode.Math);
            if (!sub.IsEmpty)
            {
                tex.PushChar('_');
                tex.PushGroup(sub);
            }
        }
        if (Flag(e, "naryPr", "supHide") != true)
        {
            var sup = Arg(e, "sup", Mode.Math);
            if (!sup.IsEmpty)
            {
                tex.PushChar('^');
                tex.PushGroup(sup);
            }
        }
        tex.PushGroup(Arg(e, "e", Mode.Math));
    }

    private static void GroupChar(XmlElement e, Tex tex)
    {
        var chr = FirstRune(Prop(e, "groupChrPr", "chr")) ?? new Rune(0x23DF);
        bool top = Prop(e, "groupChrPr", "pos") == "top";
        var body = Arg(e, "e", Mode.Math);
        if (Tex.Accent(chr) is { } cmd) tex.PushCommand(cmd, body);
        else
        {
            var mark = new Tex();
            mark.PushMathChar(chr);
            tex.PushMacro(top ? "\\overset" : "\\underset");
            tex.PushGroup(mark);
            tex.PushGroup(body);
        }
    }

    private static void Limit(XmlElement e, Tex tex, Mode mode)
    {
        bool upper = e.Local == "limUpp";
        var baseTex = Arg(e, "e", mode);
        var lim = Arg(e, "lim", Mode.Math);
        if (mode == Mode.FuncName)
        {
            // \lim_{x \to 0}: the operator takes its own limits.
            tex.PushTex(baseTex);
            tex.PushChar(upper ? '^' : '_');
            tex.PushGroup(lim);
            return;
        }
        tex.PushMacro(upper ? "\\overset" : "\\underset");
        tex.PushGroup(lim);
        tex.PushGroup(baseTex);
    }

    private static void Matrix(XmlElement e, Tex tex)
    {
        tex.PushStr("\\begin{matrix}");
        int i = 0;
        foreach (var row in e.FindAll(Ns.M, "mr"))
        {
            if (i > 0) tex.PushStr(" \\\\");
            int j = 0;
            foreach (var cell in row.FindAll(Ns.M, "e"))
            {
                tex.PushStr(j > 0 ? " & " : " ");
                var inner = new Tex();
                WalkChildren(cell, inner, Mode.Math);
                tex.PushTex(inner);
                j++;
            }
            i++;
        }
        tex.PushStr(" \\end{matrix}");
    }

    private static void EquationArray(XmlElement e, Tex tex)
    {
        var rows = e.FindAll(Ns.M, "e").Select(row =>
        {
            var inner = new Tex();
            WalkChildren(row, inner, Mode.Array);
            return inner;
        }).ToList();
        string env = rows.Any(r => r.Contains('&')) ? "aligned" : "gathered";
        tex.PushStr($"\\begin{{{env}}}");
        for (int i = 0; i < rows.Count; i++)
        {
            if (i > 0) tex.PushStr(" \\\\");
            tex.PushChar(' ');
            tex.PushTex(rows[i]);
        }
        tex.PushStr($" \\end{{{env}}}");
    }
}

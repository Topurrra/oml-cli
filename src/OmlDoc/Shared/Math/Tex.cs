using System.Text;

namespace OmlDoc.Shared;

/// Font variant of a mathematical alphanumeric symbol.
internal enum Variant
{
    Plain, Bold, BoldItalic, Script, Fraktur, DoubleStruck, SansSerif, Monospace,
}

internal static class Variants
{
    public static string Command(this Variant v) => v switch
    {
        Variant.Plain => "\\mathit",
        Variant.Bold => "\\mathbf",
        Variant.BoldItalic => "\\boldsymbol",
        Variant.Script => "\\mathcal",
        Variant.Fraktur => "\\mathfrak",
        Variant.DoubleStruck => "\\mathbb",
        Variant.SansSerif => "\\mathsf",
        Variant.Monospace => "\\mathtt",
        _ => "\\mathit",
    };

    /// The variant a MathML mathvariant names; null for the default and for
    /// values without a LaTeX font command.
    public static Variant? FromMathvariant(string value) => value switch
    {
        "bold" => Variant.Bold,
        "bold-italic" => Variant.BoldItalic,
        "script" or "bold-script" => Variant.Script,
        "fraktur" or "bold-fraktur" => Variant.Fraktur,
        "double-struck" => Variant.DoubleStruck,
        "sans-serif" or "bold-sans-serif" or "sans-serif-italic" or "sans-serif-bold-italic" => Variant.SansSerif,
        "monospace" => Variant.Monospace,
        _ => null,
    };
}

/// Accumulates LaTeX source, keeping control words separated from following
/// letters, with the Unicode-to-LaTeX mappings for symbols, delimiters,
/// accents and function names (port of shared/math/tex.rs).
internal sealed class Tex
{
    private readonly StringBuilder _out = new();
    private bool _afterMacro;

    public bool IsEmpty => _out.Length == 0;

    public bool Contains(char c)
    {
        for (int i = 0; i < _out.Length; i++)
            if (_out[i] == c) return true;
        return false;
    }

    public void PushStr(string s)
    {
        if (s.Length == 0) return;
        var first = Rune.GetRuneAt(s, 0);
        if (_afterMacro && first.Value < 128 && Str.IsAsciiAlphabetic((char)first.Value))
            _out.Append(' ');
        _out.Append(s);
        _afterMacro = EndsWithControlWord(s);
    }

    public void PushChar(Rune c)
    {
        if (_afterMacro && c.Value < 128 && Str.IsAsciiAlphabetic((char)c.Value))
            _out.Append(' ');
        AppendRune(c);
        _afterMacro = false;
    }

    public void PushChar(char c) => PushChar(new Rune(c));

    /// A control word, with its backslash (\alpha, \{). The backslash ends
    /// any control word before it, so no separator is needed.
    public void PushMacro(string name)
    {
        _out.Append(name);
        _afterMacro = EndsWithControlWord(name);
    }

    public void PushTex(Tex other)
    {
        if (other.IsEmpty) return;
        PushStr(other._out.ToString());
        _afterMacro = other._afterMacro;
    }

    /// {inner}.
    public void PushGroup(Tex inner)
    {
        PushChar('{');
        PushTex(inner);
        PushChar('}');
    }

    /// A script base: inner as it stands when it is one atom (a single
    /// character or control word), {inner} otherwise.
    public void PushBase(Tex inner)
    {
        string s = inner._out.ToString();
        bool atom = s.EnumerateRunes().Count() == 1
            || (s.StartsWith('\\') && s.Length > 1 && AllAsciiLetters(s[1..]));
        if (atom) PushTex(inner);
        else PushGroup(inner);
    }

    /// \name{inner}.
    public void PushCommand(string name, Tex inner)
    {
        PushMacro(name);
        PushGroup(inner);
    }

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

    public string Finish()
    {
        string s = _out.ToString();
        int start = 0, end = s.Length;
        while (start < end && IsWs(s[start])) start++;
        while (end > start && IsWs(s[end - 1])) end--;
        var sb = new StringBuilder(end - start);
        bool prevSpace = true;
        for (int i = start; i < end; i++)
        {
            char c = s[i];
            bool space = c == ' ';
            if (!(space && prevSpace)) sb.Append(c);
            prevSpace = space;
        }
        return sb.ToString();
    }

    private void AppendRune(Rune r)
    {
        if (r.Value <= 0xFFFF) _out.Append((char)r.Value);
        else _out.Append(r);
    }

    /// Rust char::is_whitespace (the White_Space property); .NET also counts
    /// U+001C..U+001F, which are controls, not whitespace.
    internal static bool IsWs(char c) =>
        char.IsWhiteSpace(c) && (c < 0x1C || c > 0x1F);

    private static bool AllAsciiLetters(string s)
    {
        foreach (char c in s)
            if (!Str.IsAsciiAlphabetic(c)) return false;
        return true;
    }

    private static bool EndsWithControlWord(string s)
    {
        int n = 0;
        for (int i = s.Length - 1; i >= 0 && Str.IsAsciiAlphabetic(s[i]); i--) n++;
        return n > 0 && n < s.Length && s[s.Length - n - 1] == '\\';
    }

    private const string GreekUpper = "ΑΒΓΔΕΖΗΘΙΚΛΜΝΞΟΠΡϴΣΤΥΦΧΨΩ";
    private const string GreekLower = "αβγδεζηθικλμνξοπρςστυφχψω";
    private const string GreekExtra = "∂ϵϑϰϕϱϖ";

    /// Fold a Mathematical Alphanumeric Symbol (or a letterlike symbol in the
    /// same role) to its base character and font variant. Italic is the
    /// default math style, so it folds to Plain.
    public static (char Base, Variant Variant)? FoldAlnum(Rune r)
    {
        int cp = r.Value;
        if (cp <= 0xFFFF)
        {
            return (char)cp switch
            {
                'ℎ' => ('h', Variant.Plain),
                'ℬ' => ('B', Variant.Script),
                'ℰ' => ('E', Variant.Script),
                'ℱ' => ('F', Variant.Script),
                'ℋ' => ('H', Variant.Script),
                'ℐ' => ('I', Variant.Script),
                'ℒ' => ('L', Variant.Script),
                'ℳ' => ('M', Variant.Script),
                'ℛ' => ('R', Variant.Script),
                'ℯ' => ('e', Variant.Script),
                'ℊ' => ('g', Variant.Script),
                'ℴ' => ('o', Variant.Script),
                'ℭ' => ('C', Variant.Fraktur),
                'ℌ' => ('H', Variant.Fraktur),
                'ℑ' => ('I', Variant.Fraktur),
                'ℜ' => ('R', Variant.Fraktur),
                'ℨ' => ('Z', Variant.Fraktur),
                'ℂ' => ('C', Variant.DoubleStruck),
                'ℍ' => ('H', Variant.DoubleStruck),
                'ℕ' => ('N', Variant.DoubleStruck),
                'ℙ' => ('P', Variant.DoubleStruck),
                'ℚ' => ('Q', Variant.DoubleStruck),
                'ℝ' => ('R', Variant.DoubleStruck),
                'ℤ' => ('Z', Variant.DoubleStruck),
                _ => null,
            };
        }
        if (cp < 0x1D400 || cp >= 0x1D800) return null;
        int offset = cp - 0x1D400;
        if (offset < 13 * 52)
        {
            Variant[] latin =
            [
                Variant.Bold, Variant.Plain, Variant.BoldItalic, Variant.Script, Variant.Script,
                Variant.Fraktur, Variant.DoubleStruck, Variant.Fraktur, Variant.SansSerif,
                Variant.SansSerif, Variant.SansSerif, Variant.SansSerif, Variant.Monospace,
            ];
            int style = offset / 52, i = offset % 52;
            char b = i < 26 ? (char)('A' + i) : (char)('a' + (i - 26));
            return (b, latin[style]);
        }
        if (cp >= 0x1D6A8)
        {
            int greek = cp - 0x1D6A8;
            if (greek < 5 * 58)
            {
                Variant[] g = [Variant.Bold, Variant.Plain, Variant.BoldItalic, Variant.SansSerif, Variant.SansSerif];
                int style = greek / 58, i = greek % 58;
                char b = i <= 24 ? GreekUpper[i] : i == 25 ? '∇' : i <= 50 ? GreekLower[i - 26] : GreekExtra[i - 51];
                return (b, g[style]);
            }
        }
        if (cp >= 0x1D7CE)
        {
            int digit = cp - 0x1D7CE;
            if (digit < 5 * 10)
            {
                Variant[] d = [Variant.Bold, Variant.DoubleStruck, Variant.SansSerif, Variant.SansSerif, Variant.Monospace];
                return ((char)('0' + digit % 10), d[digit / 10]);
            }
        }
        return null;
    }

    /// LaTeX for a Unicode math character: a control word, a literal
    /// replacement, or an empty string for characters with no visible form.
    public static string? Symbol(Rune r)
    {
        if (r.Value > 0xFFFF) return null;
        switch (r.Value)
        {
            case 0x2212: case 0x2010: case 0x2011: case 0x2012: case 0x2013: return "-";
            case 0x2009: case 0x200A: case 0x2006: return "\\,";
            case 0x2005: case 0x2004: return "\\:";
            case 0x2003: case 0x2002: return "\\;";
            case 0x2061: case 0x2062: case 0x2063: case 0x2064: case 0x200B: case 0xFEFF: return "";
        }
        return (char)r.Value switch
        {
            // Greek
            'α' => "\\alpha",
            'β' => "\\beta",
            'γ' => "\\gamma",
            'δ' => "\\delta",
            'ε' => "\\varepsilon",
            'ϵ' => "\\epsilon",
            'ζ' => "\\zeta",
            'η' => "\\eta",
            'θ' => "\\theta",
            'ϑ' => "\\vartheta",
            'ι' => "\\iota",
            'κ' => "\\kappa",
            'ϰ' => "\\varkappa",
            'λ' => "\\lambda",
            'μ' => "\\mu",
            'ν' => "\\nu",
            'ξ' => "\\xi",
            'ο' => "o",
            'π' => "\\pi",
            'ϖ' => "\\varpi",
            'ρ' => "\\rho",
            'ϱ' => "\\varrho",
            'σ' => "\\sigma",
            'ς' => "\\varsigma",
            'τ' => "\\tau",
            'υ' => "\\upsilon",
            'φ' => "\\varphi",
            'ϕ' => "\\phi",
            'χ' => "\\chi",
            'ψ' => "\\psi",
            'ω' => "\\omega",
            'Α' => "A",
            'Β' => "B",
            'Γ' => "\\Gamma",
            'Δ' => "\\Delta",
            'Ε' => "E",
            'Ζ' => "Z",
            'Η' => "H",
            'Θ' or 'ϴ' => "\\Theta",
            'Ι' => "I",
            'Κ' => "K",
            'Λ' => "\\Lambda",
            'Μ' => "M",
            'Ν' => "N",
            'Ξ' => "\\Xi",
            'Ο' => "O",
            'Π' => "\\Pi",
            'Ρ' => "P",
            'Σ' => "\\Sigma",
            'Τ' => "T",
            'Υ' => "\\Upsilon",
            'Φ' => "\\Phi",
            'Χ' => "X",
            'Ψ' => "\\Psi",
            'Ω' => "\\Omega",
            // Big operators
            '∑' => "\\sum",
            '∏' => "\\prod",
            '∐' => "\\coprod",
            '∫' => "\\int",
            '∬' => "\\iint",
            '∭' => "\\iiint",
            '⨌' => "\\iiiint",
            '∮' => "\\oint",
            '∯' => "\\oiint",
            '∰' => "\\oiiint",
            '⋃' => "\\bigcup",
            '⋂' => "\\bigcap",
            '⋁' => "\\bigvee",
            '⋀' => "\\bigwedge",
            '⨁' => "\\bigoplus",
            '⨂' => "\\bigotimes",
            '⨀' => "\\bigodot",
            '⨄' => "\\biguplus",
            '⨆' => "\\bigsqcup",
            // Binary operators
            '×' => "\\times",
            '÷' => "\\div",
            '±' => "\\pm",
            '∓' => "\\mp",
            '⋅' or '·' or '∙' => "\\cdot",
            '∗' => "\\ast",
            '∘' => "\\circ",
            '∖' => "\\setminus",
            '⊕' => "\\oplus",
            '⊖' => "\\ominus",
            '⊗' => "\\otimes",
            '⊘' => "\\oslash",
            '⊙' => "\\odot",
            '∪' => "\\cup",
            '∩' => "\\cap",
            '⊎' => "\\uplus",
            '⊓' => "\\sqcap",
            '⊔' => "\\sqcup",
            '∧' => "\\wedge",
            '∨' => "\\vee",
            '†' => "\\dagger",
            '‡' => "\\ddagger",
            '⋆' => "\\star",
            // Relations
            '≤' or '⩽' => "\\le",
            '≥' or '⩾' => "\\ge",
            '≠' => "\\ne",
            '≈' => "\\approx",
            '≡' => "\\equiv",
            '≢' => "\\not\\equiv",
            '≅' => "\\cong",
            '≃' => "\\simeq",
            '∼' => "\\sim",
            '≁' => "\\nsim",
            '∝' => "\\propto",
            '≪' => "\\ll",
            '≫' => "\\gg",
            '≺' => "\\prec",
            '≻' => "\\succ",
            '⪯' or '≼' => "\\preceq",
            '⪰' or '≽' => "\\succeq",
            '⊂' => "\\subset",
            '⊃' => "\\supset",
            '⊆' => "\\subseteq",
            '⊇' => "\\supseteq",
            '⊄' => "\\not\\subset",
            '⊈' => "\\nsubseteq",
            '⊊' => "\\subsetneq",
            '⊋' => "\\supsetneq",
            '⊏' => "\\sqsubset",
            '⊐' => "\\sqsupset",
            '⊑' => "\\sqsubseteq",
            '⊒' => "\\sqsupseteq",
            '∈' => "\\in",
            '∉' => "\\notin",
            '∋' => "\\ni",
            '∌' => "\\not\\ni",
            '≐' => "\\doteq",
            '≜' => "\\triangleq",
            '≝' => "\\overset{\\mathrm{def}}{=}",
            '≔' => "\\coloneqq",
            '⊥' => "\\perp",
            '∥' => "\\parallel",
            '∦' => "\\nparallel",
            '⊢' => "\\vdash",
            '⊣' => "\\dashv",
            '⊨' => "\\models",
            '⊤' => "\\top",
            '≍' => "\\asymp",
            '≀' => "\\wr",
            '⋈' => "\\bowtie",
            '∣' => "\\mid",
            '∤' => "\\nmid",
            // Arrows
            '→' => "\\to",
            '←' => "\\leftarrow",
            '↔' => "\\leftrightarrow",
            '⇒' => "\\Rightarrow",
            '⇐' => "\\Leftarrow",
            '⇔' => "\\Leftrightarrow",
            '↑' => "\\uparrow",
            '↓' => "\\downarrow",
            '↕' => "\\updownarrow",
            '⇑' => "\\Uparrow",
            '⇓' => "\\Downarrow",
            '⇕' => "\\Updownarrow",
            '↦' => "\\mapsto",
            '⟶' => "\\longrightarrow",
            '⟵' => "\\longleftarrow",
            '⟷' => "\\longleftrightarrow",
            '⟹' => "\\Longrightarrow",
            '⟸' => "\\Longleftarrow",
            '⟺' => "\\Longleftrightarrow",
            '⟼' => "\\longmapsto",
            '↗' => "\\nearrow",
            '↘' => "\\searrow",
            '↙' => "\\swarrow",
            '↖' => "\\nwarrow",
            '↩' => "\\hookleftarrow",
            '↪' => "\\hookrightarrow",
            '⇀' => "\\rightharpoonup",
            '↼' => "\\leftharpoonup",
            '⇌' => "\\rightleftharpoons",
            '↶' => "\\curvearrowleft",
            '↷' => "\\curvearrowright",
            // Logic and sets
            '∀' => "\\forall",
            '∃' => "\\exists",
            '∄' => "\\nexists",
            '¬' => "\\neg",
            '∅' or '⌀' => "\\emptyset",
            '∞' => "\\infty",
            '∂' => "\\partial",
            '∇' => "\\nabla",
            '∴' => "\\therefore",
            '∵' => "\\because",
            'ℵ' => "\\aleph",
            'ℶ' => "\\beth",
            'ℏ' => "\\hbar",
            'ℓ' => "\\ell",
            '℘' => "\\wp",
            '℧' => "\\mho",
            '√' => "\\surd",
            '∠' => "\\angle",
            '∡' => "\\measuredangle",
            '△' => "\\triangle",
            '□' or '◻' => "\\square",
            '◊' => "\\lozenge",
            '°' => "^{\\circ}",
            '′' => "'",
            '″' => "''",
            '‴' => "'''",
            '⁗' => "''''",
            '…' => "\\ldots",
            '⋯' => "\\cdots",
            '⋮' => "\\vdots",
            '⋱' => "\\ddots",
            '⋰' => "\\iddots",
            // Delimiters
            '⟨' or '〈' => "\\langle",
            '⟩' or '〉' => "\\rangle",
            '⌈' => "\\lceil",
            '⌉' => "\\rceil",
            '⌊' => "\\lfloor",
            '⌋' => "\\rfloor",
            '‖' => "\\Vert",
            // Spacing and invisible characters
            _ => null,
        };
    }

    /// LaTeX for a character in a \left / \right position; characters that
    /// cannot stretch are written as themselves.
    public static string Delimiter(Rune r)
    {
        if (r.Value > 0xFFFF) return ".";
        return (char)r.Value switch
        {
            '(' or '⟮' => "(",
            ')' or '⟯' => ")",
            '[' => "[",
            ']' => "]",
            '{' => "\\{",
            '}' => "\\}",
            '|' or '∣' => "|",
            '‖' or '∥' => "\\Vert",
            '⟨' or '〈' => "\\langle",
            '⟩' or '〉' => "\\rangle",
            '⌈' => "\\lceil",
            '⌉' => "\\rceil",
            '⌊' => "\\lfloor",
            '⌋' => "\\rfloor",
            '/' => "/",
            '\\' => "\\backslash",
            '↑' => "\\uparrow",
            '↓' => "\\downarrow",
            '↕' => "\\updownarrow",
            '⇑' => "\\Uparrow",
            '⇓' => "\\Downarrow",
            '⇕' => "\\Updownarrow",
            _ => ".",
        };
    }

    /// Accent command for a combining mark or its spacing equivalent, as used
    /// by OMML acc and MathML mover/munder.
    public static string? Accent(Rune r)
    {
        if (r.Value > 0xFFFF) return null;
        return (char)r.Value switch
        {
            '̀' or '`' => "\\grave",
            '́' or '´' => "\\acute",
            '̂' or '^' or 'ˆ' => "\\hat",
            '̃' or '~' or '˜' => "\\tilde",
            '̄' or '¯' or 'ˉ' => "\\bar",
            '̅' or '‾' or '⎴' => "\\overline",
            '̆' or '˘' => "\\breve",
            '̇' or '˙' => "\\dot",
            '̈' or '¨' => "\\ddot",
            '̊' or '˚' => "\\mathring",
            '̌' or 'ˇ' => "\\check",
            '̲' or '_' or '⎵' => "\\underline",
            '⃖' or '←' => "\\overleftarrow",
            '⃗' or '→' => "\\vec",
            '⃡' or '↔' => "\\overleftrightarrow",
            '⃛' => "\\dddot",
            '⃜' => "\\ddddot",
            '⃮' => "\\underleftarrow",
            '⃯' => "\\underrightarrow",
            '⏞' or '︷' => "\\overbrace",
            '⏟' or '︸' => "\\underbrace",
            _ => null,
        };
    }

    /// Control word for a function name LaTeX predefines (\sin), or an
    /// \operatorname for any other alphabetic name.
    public static string? FunctionName(string name)
    {
        string[] known =
        [
            "arccos", "arcsin", "arctan", "arg", "cos", "cosh", "cot", "coth", "csc", "deg", "det",
            "dim", "exp", "gcd", "hom", "inf", "ker", "lg", "lim", "liminf", "limsup", "ln", "log",
            "max", "min", "Pr", "sec", "sin", "sinh", "sup", "tan", "tanh",
        ];
        name = name.Trim();
        if (name.Length == 0 || !name.All(Str.IsAsciiAlphabetic)) return null;
        return Array.IndexOf(known, name) >= 0 ? $"\\{name}" : $"\\operatorname{{{name}}}";
    }
}

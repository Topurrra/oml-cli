// SpreadsheetML number format codes (ISO/IEC 29500-1 18.8.30/31).
//
// A code parses into up to four ';'-separated sections. Numeric sections
// render the value here; date/time sections are only classified, because the
// sheet reader deliberately keeps its ISO-like date output. Any construct
// outside the implemented grammar makes Parse return null and the caller
// falls back to General: approximating a format silently would be worse than
// not applying it.


namespace OmlDoc.Formats.Sheet;

internal readonly record struct DateParts(bool Date, bool Time, bool Elapsed);

/// What a resolved format asks the caller to do with a numeric value.
internal abstract record Rendered
{
    /// Render this value the way an unformatted cell renders.
    public sealed record General(double Value, string Prefix, string Suffix) : Rendered;

    /// The section is a date/time format: render the serial as the parts it
    /// asks for.
    public sealed record DateTime(DateParts Parts) : Rendered;

    /// The formatted text, ready to emit.
    public sealed record Text(string Value) : Rendered;
}

internal enum Region { Int, Frac, Exp, Num, Den }

internal enum TokKind { Digit, Decimal, Percent, Literal, BareDigits, Comma, Exp, Slash, At, Skip }

internal sealed class Tok(TokKind kind)
{
    public TokKind Kind = kind;
    public char Place;
    public Region Region;
    public string Text = "";
    public bool Plus;

    public static Tok Digit(char place, Region region) =>
        new(TokKind.Digit) { Place = place, Region = region };

    public static Tok Lit(string text) => new(TokKind.Literal) { Text = text };
}

internal enum Op { Lt, Le, Gt, Ge, Eq, Ne }

internal readonly record struct Cond(Op Op, double Operand)
{
    public bool Matches(double v) => Op switch
    {
        Op.Lt => v < Operand,
        Op.Le => v <= Operand,
        Op.Gt => v > Operand,
        Op.Ge => v >= Operand,
        Op.Eq => v == Operand,
        _ => v != Operand,
    };
}

internal sealed class NumSpec
{
    public List<Tok> Toks = [];
    public bool Grouping;
    /// Trailing commas: each divides the value by 1000.
    public uint Scale;
    /// Each '%' multiplies the value by 100.
    public uint Percents;
    public int IntPlaces;
    public int FracPlaces;
    public bool Exp;
    public int NumPlaces;
    public int DenPlaces;
    /// Fraction denominator written as literal digits.
    public ulong? FixedDen;
}

internal abstract record Body
{
    public sealed record General(string Prefix, string Suffix) : Body;
    public sealed record DateTime(DateParts Parts) : Body;
    public sealed record Number(NumSpec Spec) : Body;
    public sealed record Text(List<Tok> Toks) : Body;
}

internal sealed record Section(Cond? Condition, Body Body);

/// A parsed format code.
internal sealed partial class NumberFormat
{
    private readonly List<Section> _sections;

    private NumberFormat(List<Section> sections) => _sections = sections;

    /// Implied format codes for built-in numFmtIds. Ids 5-8 are absent
    /// deliberately: the standard leaves them to the file's own formatCode,
    /// so an unresolved reference falls back to General rather than a guessed
    /// currency format. Ids 27-36 and 50-81 are locale-specific and
    /// unresolvable without a locale.
    public static string? BuiltinCode(uint id) => id switch
    {
        1 => "0",
        2 => "0.00",
        3 => "#,##0",
        4 => "#,##0.00",
        9 => "0%",
        10 => "0.00%",
        11 => "0.00E+00",
        12 => "# ?/?",
        13 => "# ??/??",
        14 => "mm-dd-yy",
        15 => "d-mmm-yy",
        16 => "d-mmm",
        17 => "mmm-yy",
        18 => "h:mm AM/PM",
        19 => "h:mm:ss AM/PM",
        20 => "h:mm",
        21 => "h:mm:ss",
        22 => "m/d/yy h:mm",
        37 => "#,##0 ;(#,##0)",
        38 => "#,##0 ;[Red](#,##0)",
        39 => "#,##0.00;(#,##0.00)",
        40 => "#,##0.00;[Red](#,##0.00)",
        45 => "mm:ss",
        46 => "[h]:mm:ss",
        47 => "mmss.0",
        48 => "##0.0E+0",
        49 => "@",
        _ => null,
    };

    public static NumberFormat? Parse(string code)
    {
        // An empty code is not the ';;;' idiom for hiding a value, it is a
        // format that says nothing, so the caller falls back to General.
        if (code.Length == 0) return null;
        var parts = SplitSections(code);
        if (parts is null || parts.Count == 0 || parts.Count > 4) return null;
        var sections = new List<Section>();
        foreach (string p in parts)
        {
            var s = ParseSection(p);
            if (s is null) return null;
            sections.Add(s);
        }
        if (sections.Count(s => s.Condition is not null) > 2) return null;
        // A text section is only valid in last position; the fourth section
        // is the text position, so nothing else may sit there.
        int last = sections.Count - 1;
        for (int i = 0; i < sections.Count; i++)
        {
            var s = sections[i];
            bool isText = s.Body is Body.Text;
            if (isText && (i != last || s.Condition is not null)) return null;
            if (sections.Count == 4 && i == 3 && !isText && !IsEmptyBody(s.Body)) return null;
        }
        return new NumberFormat(sections);
    }

    private List<Section> NumericSections()
    {
        if (_sections[^1].Body is Body.Text) return _sections.GetRange(0, _sections.Count - 1);
        if (_sections.Count == 4) return _sections.GetRange(0, 3);
        return _sections;
    }

    public Rendered FormatNumber(double v)
    {
        if (!double.IsFinite(v)) return new Rendered.General(v, "", "");
        var picked = Select(NumericSections(), v);
        if (picked is null) return new Rendered.General(v, "", "");
        var (section, value, autoMinus) = picked.Value;
        return section.Body switch
        {
            Body.General g => new Rendered.General(value, g.Prefix, g.Suffix),
            Body.DateTime d => new Rendered.DateTime(d.Parts),
            Body.Number n => RenderNumber(n.Spec, Math.Abs(value), autoMinus && value < 0.0) is { } s
                ? new Rendered.Text(s)
                : new Rendered.General(v, "", ""),
            _ => new Rendered.General(v, "", ""),
        };
    }

    /// Apply the text section to a text value; null means the format has no
    /// section for text, so the value stays as it is.
    public string? FormatText(string text)
    {
        Section section;
        if (_sections[^1].Body is Body.Text) section = _sections[^1];
        else if (_sections.Count == 4) section = _sections[3];
        else return null;
        if (section.Body is not Body.Text t) return "";
        var outp = new System.Text.StringBuilder();
        foreach (var tok in t.Toks)
        {
            switch (tok.Kind)
            {
                case TokKind.Literal: outp.Append(tok.Text); break;
                case TokKind.Skip: outp.Append(' '); break;
                case TokKind.At: outp.Append(text); break;
            }
        }
        return outp.ToString();
    }

    private static bool IsEmptyBody(Body body) => body is Body.Number n && n.Spec.Toks.Count == 0;

    /// Pick the section for a value: the section, the value to render
    /// (magnitude only for the positional negative section), and whether a
    /// leading minus must be emitted for negative values.
    private static (Section, double, bool)? Select(List<Section> sections, double v)
    {
        if (sections.Count == 0) return null;
        if (sections.Any(s => s.Condition is not null))
        {
            foreach (var s in sections)
            {
                if (s.Condition is { } c)
                {
                    if (c.Matches(v)) return (s, v, true);
                }
                else return (s, v, true);
            }
            return null;
        }
        int idx = sections.Count switch
        {
            1 => 0,
            2 => v >= 0.0 ? 0 : 1,
            _ => v > 0.0 ? 0 : v < 0.0 ? 1 : 2,
        };
        // The positional negative section renders the magnitude; its code
        // supplies the sign (parens, a literal minus).
        bool negPositional = idx == 1;
        return (sections[idx], negPositional ? Math.Abs(v) : v, !negPositional);
    }

    /// Split a code on ';' outside quotes, brackets, and escapes.
    private static List<string>? SplitSections(string code)
    {
        var parts = new List<string> { "" };
        int i = 0;
        while (i < code.Length)
        {
            char c = code[i++];
            switch (c)
            {
                case ';':
                    parts.Add("");
                    break;
                case '"':
                case '[':
                {
                    char close = c == '"' ? '"' : ']';
                    parts[^1] += c;
                    while (true)
                    {
                        if (i >= code.Length) return null;
                        char n = code[i++];
                        parts[^1] += n;
                        if (n == close) break;
                    }
                    break;
                }
                case '\\':
                case '_':
                case '*':
                {
                    if (i >= code.Length) return null;
                    parts[^1] += c;
                    parts[^1] += code[i++];
                    break;
                }
                default:
                    parts[^1] += c;
                    break;
            }
        }
        return parts;
    }

    private static readonly string[] Colors =
        ["black", "blue", "cyan", "green", "magenta", "red", "white", "yellow"];

    /// The text literal tokens render as, used to carry the decoration
    /// around a General body.
    private static string Decoration(List<Tok> toks)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var t in toks) sb.Append(t.Kind == TokKind.Literal ? t.Text : " ");
        return sb.ToString();
    }

    /// Which parts a date/time section asks for. 'm' is minutes when an hour
    /// run precedes it or a seconds run follows it, and months otherwise.
    private static DateParts DatePartsFor(List<char> runs, bool elapsed)
    {
        bool date = false, time = false;
        for (int i = 0; i < runs.Count; i++)
        {
            switch (runs[i])
            {
                case 'y':
                case 'd':
                    date = true;
                    break;
                case 'h':
                case 's':
                case 'a':
                    time = true;
                    break;
                case 'm':
                    if ((i > 0 && runs[i - 1] == 'h') || (i + 1 < runs.Count && runs[i + 1] == 's'))
                        time = true;
                    else
                        date = true;
                    break;
            }
        }
        // An elapsed span is a duration whatever else the section names, and
        // a section with no run at all came from a bracket alone: both are a
        // time and only a time.
        if (elapsed || (!date && !time))
        {
            date = false;
            time = true;
        }
        return new DateParts(date, time, elapsed);
    }

    private static void PushLiteral(List<Tok> raw, char c)
    {
        if (raw.Count > 0 && raw[^1].Kind == TokKind.Literal) raw[^1].Text += c;
        else raw.Add(Tok.Lit(c.ToString()));
    }
}

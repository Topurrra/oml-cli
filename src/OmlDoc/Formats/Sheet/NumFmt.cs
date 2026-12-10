// SpreadsheetML number format codes (ISO/IEC 29500-1 18.8.30/31).
//
// A code parses into up to four ';'-separated sections. Numeric sections
// render the value here; date/time sections are only classified, because the
// sheet reader deliberately keeps its ISO-like date output. Any construct
// outside the implemented grammar makes Parse return null and the caller
// falls back to General: approximating a format silently would be worse than
// not applying it.

using System.Globalization;
using System.Numerics;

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
internal sealed class NumberFormat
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

    private static Section? ParseSection(string s)
    {
        char[] chars = s.ToCharArray();
        int i = 0;
        var raw = new List<Tok>();
        int generalAt = 0;
        Cond? condition = null;
        bool hasDate = false, elapsed = false, hasGeneral = false;
        // The date/time runs in order, one letter each, so 'm' can be read as
        // months or minutes from what sits beside it.
        var runs = new List<char>();
        while (i < chars.Length)
        {
            char c = chars[i];
            switch (c)
            {
                case '[':
                {
                    int end = Array.IndexOf(chars, ']', i);
                    if (end < 0) return null;
                    string inner = new(chars[(i + 1)..end]);
                    i = end + 1;
                    if (!Bracket(inner, raw, ref condition, ref hasDate, ref elapsed, runs)) return null;
                    break;
                }
                case '"':
                {
                    int end = Array.IndexOf(chars, '"', i + 1);
                    if (end < 0) return null;
                    for (int k = i + 1; k < end; k++) PushLiteral(raw, chars[k]);
                    i = end + 1;
                    break;
                }
                case '\\':
                    if (i + 1 >= chars.Length) return null;
                    PushLiteral(raw, chars[i + 1]);
                    i += 2;
                    break;
                case '_':
                    if (i + 1 >= chars.Length) return null;
                    raw.Add(new Tok(TokKind.Skip));
                    i += 2;
                    break;
                case '*':
                    // Repeat-to-fill: no column width exists here, emit nothing.
                    if (i + 1 >= chars.Length) return null;
                    i += 2;
                    break;
                case '0':
                case '#':
                case '?':
                    raw.Add(Tok.Digit(c, Region.Int));
                    i += 1;
                    break;
                case '.':
                    raw.Add(new Tok(TokKind.Decimal));
                    i += 1;
                    break;
                case ',':
                    raw.Add(new Tok(TokKind.Comma));
                    i += 1;
                    break;
                case '%':
                    raw.Add(new Tok(TokKind.Percent));
                    i += 1;
                    break;
                case '@':
                    raw.Add(new Tok(TokKind.At));
                    i += 1;
                    break;
                case 'E' or 'e' when i + 1 < chars.Length && chars[i + 1] is '+' or '-':
                    raw.Add(new Tok(TokKind.Exp) { Plus = chars[i + 1] == '+' });
                    i += 2;
                    break;
                case 'y':
                case 'Y':
                case 'd':
                case 'D':
                case 'h':
                case 'H':
                case 's':
                case 'S':
                case 'm':
                case 'M':
                    hasDate = true;
                    runs.Add(char.ToLowerInvariant(c));
                    while (i < chars.Length && EqIgnoreCase(chars[i], c)) i++;
                    break;
                case 'g':
                case 'G':
                {
                    string word = new(chars[i..Math.Min(chars.Length, i + 7)]);
                    if (!word.Equals("general", StringComparison.OrdinalIgnoreCase)) return null;
                    hasGeneral = true;
                    // Adjacent literals merge, so the split has to be recorded
                    // against the rendered text rather than a token index.
                    generalAt = RuneCount(Decoration(raw));
                    i += 7;
                    break;
                }
                case 'a':
                case 'A':
                {
                    int len = 0;
                    foreach (string t in (string[])["AM/PM", "A/P"])
                    {
                        if (chars.Length - i < t.Length) continue;
                        bool ok = true;
                        for (int k = 0; k < t.Length; k++)
                            if (!EqIgnoreCase(chars[i + k], t[k])) { ok = false; break; }
                        if (ok) { len = t.Length; break; }
                    }
                    if (len == 0) return null;
                    hasDate = true;
                    runs.Add('a');
                    i += len;
                    break;
                }
                case >= '1' and <= '9':
                {
                    int end = i;
                    while (end < chars.Length && chars[end] is >= '0' and <= '9') end++;
                    raw.Add(new Tok(TokKind.BareDigits) { Text = new string(chars[i..end]) });
                    i = end;
                    break;
                }
                case '$':
                case '-':
                case '+':
                case '(':
                case ')':
                case ':':
                case ' ':
                    PushLiteral(raw, c);
                    i += 1;
                    break;
                case '/':
                    raw.Add(new Tok(TokKind.Slash));
                    i += 1;
                    break;
                default:
                    return null;
            }
        }

        Body body;
        if (hasGeneral)
        {
            if (raw.Any(t => t.Kind is not (TokKind.Literal or TokKind.Skip))) return null;
            string text = Decoration(raw);
            int split = RuneOffset(text, generalAt);
            body = new Body.General(text[..split], text[split..]);
        }
        else if (hasDate)
        {
            if (raw.Any(t => t.Kind is TokKind.At or TokKind.Exp or TokKind.BareDigits)) return null;
            body = new Body.DateTime(DatePartsFor(runs, elapsed));
        }
        else if (raw.Any(t => t.Kind == TokKind.At))
        {
            if (raw.Any(t => t.Kind is TokKind.Digit or TokKind.Decimal or TokKind.Exp
                    or TokKind.Slash or TokKind.BareDigits)) return null;
            var toks = new List<Tok>();
            foreach (var t in raw)
            {
                toks.Add(t.Kind switch
                {
                    TokKind.Percent => Tok.Lit("%"),
                    TokKind.Comma => Tok.Lit(","),
                    _ => t,
                });
            }
            body = new Body.Text(toks);
        }
        else
        {
            var spec = ResolveNumber(raw);
            if (spec is null) return null;
            body = new Body.Number(spec);
        }
        return new Section(condition, body);
    }

    private static bool EqIgnoreCase(char a, char b) =>
        char.ToLowerInvariant(a) == char.ToLowerInvariant(b);

    private static int RuneCount(string s)
    {
        int n = 0;
        foreach (var _ in s.EnumerateRunes()) n++;
        return n;
    }

    /// The UTF-16 offset of the n-th Unicode scalar, or the end of the string.
    private static int RuneOffset(string s, int n)
    {
        int seen = 0;
        for (int i = 0; i < s.Length;)
        {
            if (seen == n) return i;
            i += char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]) ? 2 : 1;
            seen++;
        }
        return s.Length;
    }

    private static bool Bracket(
        string inner, List<Tok> raw, ref Cond? condition, ref bool hasDate, ref bool elapsed,
        List<char> runs)
    {
        if (inner.Length == 0) return false;
        char first = inner[0];
        switch (first)
        {
            case '<':
            case '>':
            case '=':
            {
                if (condition is not null) return false;
                Op op;
                string rest;
                if (inner.StartsWith(">=", StringComparison.Ordinal)) { op = Op.Ge; rest = inner[2..]; }
                else if (inner.StartsWith("<=", StringComparison.Ordinal)) { op = Op.Le; rest = inner[2..]; }
                else if (inner.StartsWith("<>", StringComparison.Ordinal)) { op = Op.Ne; rest = inner[2..]; }
                else if (inner.StartsWith('>')) { op = Op.Gt; rest = inner[1..]; }
                else if (inner.StartsWith('<')) { op = Op.Lt; rest = inner[1..]; }
                else { op = Op.Eq; rest = inner[1..]; }
                if (!double.TryParse(rest.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture,
                        out double operand)) return false;
                condition = new Cond(op, operand);
                return true;
            }
            case '$':
            {
                // [$sym-lcid]: the currency string emits literally, the locale
                // id affects nothing rendered here.
                string tail = inner[1..];
                int dash = tail.IndexOf('-');
                string sym = dash < 0 ? tail : tail[..dash];
                if (sym.Length != 0) raw.Add(Tok.Lit(sym));
                return true;
            }
            case 'h':
            case 'H':
            case 'm':
            case 'M':
            case 's':
            case 'S':
                if (inner.All(x => EqIgnoreCase(x, first)))
                {
                    hasDate = true;
                    elapsed = true;
                    runs.Add(char.ToLowerInvariant(first));
                    return true;
                }
                goto default;
            default:
            {
                string lower = inner.ToLowerInvariant();
                bool isColor = Colors.Contains(lower);
                if (!isColor && lower.StartsWith("color", StringComparison.Ordinal) &&
                    uint.TryParse(lower[5..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out uint n))
                    isColor = n is >= 1 and <= 56;
                return isColor;
            }
        }
    }

    /// Second pass over a numeric section: assign digit regions, resolve
    /// commas into grouping or scaling, and recognize the fraction form.
    private static NumSpec? ResolveNumber(List<Tok> raw)
    {
        var toks = new List<Tok>();
        var region = Region.Int;
        var spec = new NumSpec();
        int idx = 0;
        while (idx < raw.Count)
        {
            var tok = raw[idx++];
            switch (tok.Kind)
            {
                case TokKind.Digit:
                    if (spec.FixedDen is not null && region == Region.Den) return null;
                    toks.Add(Tok.Digit(tok.Place, region));
                    break;
                case TokKind.Decimal:
                    if (region != Region.Int) return null;
                    region = Region.Frac;
                    toks.Add(tok);
                    break;
                case TokKind.Exp:
                    if (spec.Exp || region is Region.Num or Region.Den) return null;
                    spec.Exp = true;
                    region = Region.Exp;
                    toks.Add(tok);
                    break;
                case TokKind.Slash:
                {
                    // A fraction bar needs a numerator run directly before it;
                    // otherwise the slash is a literal.
                    int run = 0;
                    for (int k = toks.Count - 1; k >= 0; k--)
                    {
                        if (toks[k].Kind == TokKind.Digit && toks[k].Region == Region.Int) run++;
                        else break;
                    }
                    if (run == 0 || region != Region.Int || spec.FixedDen is not null)
                    {
                        PushLiteral(toks, '/');
                        break;
                    }
                    for (int k = toks.Count - run; k < toks.Count; k++) toks[k].Region = Region.Num;
                    toks.Add(tok);
                    region = Region.Den;
                    if (idx < raw.Count && raw[idx].Kind == TokKind.BareDigits)
                    {
                        string d = raw[idx++].Text;
                        if (!ulong.TryParse(d, NumberStyles.None, CultureInfo.InvariantCulture,
                                out ulong den)) return null;
                        spec.FixedDen = den;
                        toks.Add(Tok.Lit(d));
                    }
                    break;
                }
                case TokKind.Percent:
                    spec.Percents += 1;
                    toks.Add(tok);
                    break;
                // Unquoted digits anywhere but a fixed denominator are outside
                // the grammar.
                case TokKind.BareDigits:
                    return null;
                default:
                    toks.Add(tok);
                    break;
            }
        }

        // Commas between digit placeholders group; commas after the last digit
        // placeholder scale by 1000 each; the rest are literal.
        int firstDigit = toks.FindIndex(t => t.Kind == TokKind.Digit);
        int lastDigit = toks.FindLastIndex(t => t.Kind == TokKind.Digit);
        var outp = new List<Tok>();
        for (int i = 0; i < toks.Count; i++)
        {
            var tok = toks[i];
            if (tok.Kind != TokKind.Comma) { outp.Add(tok); continue; }
            if (firstDigit >= 0 && lastDigit >= 0 && i > lastDigit) spec.Scale += 1;
            else if (firstDigit >= 0 && lastDigit >= 0 && i > firstDigit && i < lastDigit) spec.Grouping = true;
            else PushLiteral(outp, ',');
        }
        foreach (var t in outp)
        {
            if (t.Kind != TokKind.Digit) continue;
            switch (t.Region)
            {
                case Region.Int: spec.IntPlaces++; break;
                case Region.Frac: spec.FracPlaces++; break;
                case Region.Num: spec.NumPlaces++; break;
                case Region.Den: spec.DenPlaces++; break;
            }
        }
        if (spec.Exp && !outp.Any(t => t.Kind == TokKind.Digit && t.Region == Region.Exp)) return null;
        if (spec.NumPlaces > 0 && spec.DenPlaces == 0 && spec.FixedDen is null) return null;
        spec.Toks = outp;
        return spec;
    }

    private static string? RenderNumber(NumSpec spec, double vAbs, bool minus)
    {
        double v = vAbs;
        for (int i = 0; i < spec.Percents; i++) v *= 100.0;
        for (int i = 0; i < spec.Scale; i++) v /= 1000.0;
        if (!double.IsFinite(v)) return null;
        string? body;
        if (spec.Exp) body = RenderScientific(spec, v);
        else if (spec.NumPlaces > 0) body = RenderFraction(spec, v);
        else
        {
            var digits = SplitDigits(v, spec.FracPlaces);
            if (digits is null) return null;
            body = Emit(spec, digits.Value.Item1, digits.Value.Item2, "", 0);
        }
        if (body is null) return null;
        return minus ? "-" + body : body;
    }

    /// The rounded value's digits: the integer part (empty when zero, so '#'
    /// can drop it) and exactly dp fractional digits. Rounding happens on the
    /// 15-significant-digit decimal form, half away from zero, the way a
    /// spreadsheet displays.
    internal static (string, string)? SplitDigits(double v, int dp)
    {
        if (!double.IsFinite(v) || v < 0.0 || dp > 512) return null;
        if (v == 0.0) return ("", new string('0', dp));
        // E14 is the value at 15 significant decimal digits: an integer D of
        // up to 15 digits and an exponent, v = D * 10^(e-14).
        string repr = v.ToString("E14", CultureInfo.InvariantCulture);
        int sep = repr.IndexOf('E');
        if (sep < 0) return null;
        if (!int.TryParse(repr[(sep + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture,
                out int e)) return null;
        string digits = new(repr[..sep].Where(char.IsAsciiDigit).ToArray());
        long shift = (long)e - 14 + dp;
        string scaled;
        if (shift >= 0)
        {
            scaled = digits + new string('0', (int)shift);
        }
        else
        {
            long drop = -shift;
            if (drop > digits.Length) scaled = "";
            else
            {
                int keep = digits.Length - (int)drop;
                var kept = digits[..keep].ToCharArray();
                bool carry = keep < digits.Length && digits[keep] >= '5';
                bool overflow = false;
                int i = kept.Length;
                while (carry)
                {
                    if (i == 0) { overflow = true; break; }
                    i--;
                    if (kept[i] == '9') kept[i] = '0';
                    else { kept[i]++; carry = false; }
                }
                scaled = overflow ? "1" + new string(kept) : new string(kept);
            }
        }
        scaled = scaled.TrimStart('0');
        if (scaled.Length < dp) scaled = new string('0', dp - scaled.Length) + scaled;
        int cut = scaled.Length - dp;
        return (scaled[..cut], scaled[cut..]);
    }

    private static List<char> Places(List<Tok> toks, Region r) =>
        toks.Where(t => t.Kind == TokKind.Digit && t.Region == r).Select(t => t.Place).ToList();

    /// Distribute a digit string over placeholders: the first takes any
    /// excess digits, and placeholders past the available digits pad per
    /// their kind ('0' a zero, '?' a space, '#' nothing).
    private static List<string> Assign(string digits, List<char> places)
    {
        int k = places.Count;
        var outp = new List<string>(k);
        if (k == 0) return outp;
        int n = digits.Length;
        if (n > k)
        {
            outp.Add(digits[..(n - k + 1)]);
            for (int i = n - k + 1; i < n; i++) outp.Add(digits[i].ToString());
        }
        else
        {
            for (int i = 0; i < k - n; i++)
                outp.Add(places[i] switch { '0' => "0", '?' => " ", _ => "" });
            foreach (char c in digits) outp.Add(c.ToString());
        }
        return outp;
    }

    /// Walk the token list emitting digits into placeholders.
    private static string Emit(NumSpec spec, string intDigits, string fracDigits, string expDigits,
        sbyte expSign)
    {
        var intAssigned = Assign(intDigits, Places(spec.Toks, Region.Int));
        var expAssigned = Assign(expDigits, Places(spec.Toks, Region.Exp));
        int totalInt = intAssigned.Sum(s => s.Count(char.IsAsciiDigit));
        // Fractional digits kept: everything up to the rightmost '0'
        // placeholder always shows; beyond that, trailing zeros drop from '#'
        // and pad '?'.
        var fracPlaces = Places(spec.Toks, Region.Frac);
        int minFrac = fracPlaces.FindLastIndex(p => p == '0') + 1;
        int keepFrac = Math.Max(fracDigits.TrimEnd('0').Length, minFrac);
        // The point hides only when its placeholders all produced nothing; a
        // point with no placeholder at all ('0.') is written as it stands.
        bool showDecimal = keepFrac > 0 || fracPlaces.Contains('?') || fracPlaces.Count == 0;

        var outp = new System.Text.StringBuilder();
        int intI = 0, fracI = 0, expI = 0;
        int intRemaining = totalInt;
        foreach (var tok in spec.Toks)
        {
            switch (tok.Kind)
            {
                case TokKind.Digit when tok.Region == Region.Int:
                    foreach (char c in intAssigned[intI])
                    {
                        outp.Append(c);
                        if (char.IsAsciiDigit(c))
                        {
                            intRemaining--;
                            if (spec.Grouping && intRemaining > 0 && intRemaining % 3 == 0)
                                outp.Append(',');
                        }
                    }
                    intI++;
                    break;
                case TokKind.Digit when tok.Region == Region.Frac:
                    if (fracI < keepFrac) outp.Append(fracDigits[fracI]);
                    else if (tok.Place == '?') outp.Append(' ');
                    fracI++;
                    break;
                case TokKind.Digit when tok.Region == Region.Exp:
                    outp.Append(expAssigned[expI]);
                    expI++;
                    break;
                case TokKind.Digit:
                    break;
                case TokKind.Decimal:
                    if (showDecimal) outp.Append('.');
                    break;
                case TokKind.Percent:
                    outp.Append('%');
                    break;
                case TokKind.Literal:
                    outp.Append(tok.Text);
                    break;
                case TokKind.Exp:
                    outp.Append('E');
                    if (expSign < 0) outp.Append('-');
                    else if (tok.Plus) outp.Append('+');
                    break;
                case TokKind.Skip:
                    outp.Append(' ');
                    break;
            }
        }
        return outp.ToString();
    }

    private static string? RenderScientific(NumSpec spec, double v)
    {
        long nInt = Math.Max(spec.IntPlaces, 1);
        string intDigits, fracDigits;
        long exp10;
        if (v == 0.0)
        {
            var zero = SplitDigits(0.0, spec.FracPlaces);
            if (zero is null) return null;
            (intDigits, fracDigits) = zero.Value;
            exp10 = 0;
        }
        else
        {
            // The decimal exponent comes from the shortest round-trip
            // formatting; the float log10 misplaces boundaries like 1000.
            long e = DecimalExponent(v);
            // The exponent stays a multiple of the integer placeholder count
            // (engineering notation for '##0.0E+0').
            e = DivEuclid(e, nInt) * nInt;
            if (e is > int.MaxValue or < int.MinValue) return null;
            var digits = SplitDigits(v / Pow10((int)e), spec.FracPlaces);
            if (digits is null) return null;
            (intDigits, fracDigits) = digits.Value;
            // Rounding at the display precision can carry into a new digit
            // (9.99 -> 10.0): renormalize.
            if (intDigits.Length > nInt)
            {
                e += nInt;
                if (e is > int.MaxValue or < int.MinValue) return null;
                digits = SplitDigits(v / Pow10((int)e), spec.FracPlaces);
                if (digits is null) return null;
                (intDigits, fracDigits) = digits.Value;
            }
            exp10 = e;
        }
        string bare = Math.Abs(exp10).ToString(CultureInfo.InvariantCulture);
        int pad = Math.Max(0, Places(spec.Toks, Region.Exp).Count - bare.Length);
        string expDigits = new string('0', pad) + bare;
        return Emit(spec, intDigits, fracDigits, expDigits, exp10 < 0 ? (sbyte)-1 : (sbyte)1);
    }

    private static string? RenderFraction(NumSpec spec, double v)
    {
        if (v >= 1e15) return null;
        bool hasInt = spec.IntPlaces > 0;
        double whole = hasInt ? Math.Truncate(v) : 0.0;
        double target = hasInt ? v - Math.Truncate(v) : v;
        var frac = BestFraction(target, spec.FixedDen, spec.DenPlaces);
        if (frac is null) return null;
        var (num, den) = frac.Value;
        if (hasInt && num == den && den > 0)
        {
            whole += 1.0;
            num = 0;
        }
        string intDigits;
        if (whole == 0.0)
        {
            // A zero integer part still shows when the whole value is zero.
            intDigits = num == 0 ? "0" : "";
        }
        else
        {
            var digits = SplitDigits(whole, 0);
            if (digits is null) return null;
            intDigits = digits.Value.Item1;
        }
        // A zero numerator blanks the fraction: "5", not "5 0/1".
        bool hide = hasInt && num == 0;
        var intAssigned = Assign(intDigits, Places(spec.Toks, Region.Int));
        var numAssigned = Assign(num.ToString(CultureInfo.InvariantCulture), Places(spec.Toks, Region.Num));
        var denAssigned = Assign(den.ToString(CultureInfo.InvariantCulture), Places(spec.Toks, Region.Den));
        int intI = 0, numI = 0, denI = 0;
        var outp = new System.Text.StringBuilder();
        foreach (var tok in spec.Toks)
        {
            switch (tok.Kind)
            {
                case TokKind.Digit when tok.Region == Region.Int:
                    if (intI < intAssigned.Count) outp.Append(intAssigned[intI]);
                    intI++;
                    break;
                case TokKind.Digit when tok.Region == Region.Num:
                    if (!hide && numI < numAssigned.Count) outp.Append(numAssigned[numI]);
                    numI++;
                    break;
                case TokKind.Digit when tok.Region == Region.Den:
                    if (!hide && denI < denAssigned.Count) outp.Append(denAssigned[denI]);
                    denI++;
                    break;
                case TokKind.Slash:
                    if (!hide) outp.Append('/');
                    break;
                case TokKind.Literal:
                    // The fixed denominator is stored as a literal; it hides
                    // with the rest of the fraction.
                    if (!(hide && spec.FixedDen is { } fd &&
                          fd.ToString(CultureInfo.InvariantCulture) == tok.Text))
                        outp.Append(tok.Text);
                    break;
                case TokKind.Percent:
                    outp.Append('%');
                    break;
                case TokKind.Skip:
                    outp.Append(' ');
                    break;
            }
        }
        return outp.ToString().TrimEnd();
    }

    private static (ulong, ulong)? BestFraction(double x, ulong? fixedDen, int denPlaces)
    {
        if (x < 0.0 || !double.IsFinite(x)) return null;
        if (fixedDen is { } d)
        {
            double n = Math.Round(x * d, MidpointRounding.AwayFromZero);
            return n < 1e18 ? ((ulong)n, d) : null;
        }
        // Past 19 places the power of ten overflows; every u64 denominator is
        // within such a bound, so it saturates rather than dropping the format.
        ulong maxDen = ulong.MaxValue;
        if (denPlaces >= 0)
        {
            ulong pow = 1;
            bool ok = true;
            for (int i = 0; i < denPlaces; i++)
            {
                if (pow > ulong.MaxValue / 10) { ok = false; break; }
                pow *= 10;
            }
            if (ok) maxDen = pow == 0 ? 0 : pow - 1;
        }
        if (maxDen < 1) maxDen = 1;
        return ClosestRational(x, maxDen);
    }

    /// The closest rational to x with a denominator no larger than maxDen.
    ///
    /// Walks the continued fraction of the exact ratio the float stores.
    /// Repeatedly inverting the float remainder instead would compound
    /// rounding until the walk picks a non-closest fraction under large
    /// bounds. When the next term would overshoot the bound, the only other
    /// candidate is the semiconvergent with the largest term that fits, and
    /// the exact tail decides between them.
    internal static (ulong, ulong) ClosestRational(double x, ulong maxDen)
    {
        var ratio = Dyadic(x);
        if (ratio is null) return (0, 1);
        var (p, q) = ratio.Value;
        ulong pn = 0, pd = 1, n = 1, d = 0;
        while (q > 0)
        {
            UInt128 a = p / q;
            UInt128 rem = p % q;
            (ulong nn, ulong nd)? next = null;
            if (a <= ulong.MaxValue)
            {
                UInt128 nnWide = a * n + pn;
                UInt128 ndWide = a * d + pd;
                if (nnWide <= ulong.MaxValue && ndWide <= ulong.MaxValue)
                    next = ((ulong)nnWide, (ulong)ndWide);
            }
            ulong nn, nd;
            if (next is { } cand && cand.nd <= maxDen)
            {
                (nn, nd) = cand;
            }
            else if (d == 0)
            {
                // The first term alone is past every u64 numerator.
                return (0, 1);
            }
            else
            {
                ulong k = (maxDen - pd) / d;
                UInt128 snWide = (UInt128)k * n + pn;
                (ulong, ulong)? semi = snWide <= ulong.MaxValue ? ((ulong)snWide, k * d + pd) : null;
                // With the exact tail r = p/q, the semiconvergent is closer
                // iff rem*d < q*((2k - a)d + pd): certain for 2k > a,
                // impossible for 2k < a (pd < d).
                int cmp = ((UInt128)k * 2).CompareTo(a);
                bool better = cmp > 0 || (cmp == 0 && MulCmp(rem, d, q, pd) < 0);
                return semi is { } s && better ? s : (n, d);
            }
            (pn, pd) = (n, d);
            (n, d) = (nn, nd);
            (p, q) = (q, rem);
        }
        return d == 0 ? (0, 1) : (n, d);
    }

    /// A finite non-negative float as the ratio it stores exactly. Null when
    /// no exact ratio fits, which the walk treats as zero.
    private static (UInt128, UInt128)? Dyadic(double x)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(x);
        int exp = (int)(bits >> 52);
        ulong frac = bits & ((1UL << 52) - 1);
        ulong m;
        int e;
        if (exp == 0) { m = frac; e = -1074; }
        else { m = frac | (1UL << 52); e = exp - 1075; }
        if (m == 0) return (0, 1);
        if (e >= 0) return e <= 75 ? ((UInt128)m << e, 1) : null;
        int abs = -e;
        int shift = Math.Min(BitOperations.TrailingZeroCount(m), abs);
        int k = abs - shift;
        return k <= 127 ? ((UInt128)(m >> shift), (UInt128)1 << k) : null;
    }

    /// a * b against c * e, exact in 192 bits.
    private static int MulCmp(UInt128 a, ulong b, UInt128 c, ulong e)
    {
        var (ah, al) = Wide(a, b);
        var (ch, cl) = Wide(c, e);
        int hi = ah.CompareTo(ch);
        return hi != 0 ? hi : al.CompareTo(cl);
    }

    private static (UInt128 Hi, ulong Lo) Wide(UInt128 x, ulong y)
    {
        UInt128 lo = (UInt128)(ulong)x * y;
        return ((x >> 64) * y + (lo >> 64), (ulong)lo);
    }

    internal static long DivEuclid(long a, long b)
    {
        long q = a / b;
        return a % b < 0 ? q - 1 : q;
    }

    /// The decimal exponent of the shortest round-trip form of a positive
    /// finite value: the power of ten its leading digit sits at.
    private static long DecimalExponent(double v)
    {
        string s = v.ToString(CultureInfo.InvariantCulture);
        int sci = s.IndexOf('E');
        if (sci >= 0)
            return long.Parse(s[(sci + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture);
        int dot = s.IndexOf('.');
        string intPart = dot < 0 ? s : s[..dot];
        if (intPart != "0") return intPart.Length - 1;
        string frac = s[(dot + 1)..];
        int lead = 0;
        while (lead < frac.Length && frac[lead] == '0') lead++;
        return -(lead + 1);
    }

    /// 10^e by repeated squaring, the way the reference implementation's
    /// integer power does it: a library pow can differ by an ulp.
    private static double Pow10(int e)
    {
        double result = 1.0, b = 10.0;
        uint n = (uint)Math.Abs((long)e);
        while (n > 0)
        {
            if ((n & 1) != 0) result *= b;
            n >>= 1;
            if (n > 0) b *= b;
        }
        return e < 0 ? 1.0 / result : result;
    }
}

using System.Globalization;

namespace OmlDoc.Formats.Sheet;

internal sealed partial class NumberFormat
{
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
}

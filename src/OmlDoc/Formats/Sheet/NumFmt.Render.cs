using System.Globalization;

namespace OmlDoc.Formats.Sheet;

internal sealed partial class NumberFormat
{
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
}

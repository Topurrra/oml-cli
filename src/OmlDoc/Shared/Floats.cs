using System.Globalization;

namespace OmlDoc.Shared;

/// Float display shared by the spreadsheet and ODF frontends.
internal static class Floats
{
    /// Shortest round-trip digits in plain decimal notation: the reference
    /// never falls back to scientific form, however small or large the value.
    public static string Display(double v)
    {
        bool negative = v < 0.0 || (v == 0.0 && double.IsNegative(v));
        string s = Math.Abs(v).ToString(CultureInfo.InvariantCulture);
        int sci = s.IndexOf('E');
        string mantissa = sci < 0 ? s : s[..sci];
        long exp = sci < 0
            ? 0
            : long.Parse(s[(sci + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture);
        int dot = mantissa.IndexOf('.');
        string digits = dot < 0 ? mantissa : mantissa.Remove(dot, 1);
        long point = (dot < 0 ? mantissa.Length : dot) + exp;
        string body;
        if (point <= 0) body = "0." + new string('0', (int)-point) + digits;
        else if (point >= digits.Length) body = digits + new string('0', (int)(point - digits.Length));
        else body = digits[..(int)point] + "." + digits[(int)point..];
        return negative ? "-" + body : body;
    }
}

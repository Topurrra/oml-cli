using System.Globalization;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Sheet;

internal static partial class Xlsx
{
    private static string CellText(
        XmlElement c, List<string> shared, Styles styles, bool date1904, bool includeFormulas = false)
    {
        string cached;
        NumberFormat? fmt = styles.ForCell(c.AttrUnqualified("s"));
        string Value() => c.Find(Ns.Sml, "v")?.Text() ?? "";
        switch (c.AttrUnqualified("t") ?? "n")
        {
            case "s":
            {
                string v = Value();
                ulong? i = ParseIndex(v.Trim());
                if (i is { } index && index < (ulong)shared.Count)
                {
                    cached = FormatAsText(fmt, shared[(int)index]);
                }
                else
                {
                    Log.Debug($"shared string index {PathResolver.DebugQuote(v)} out of range");
                    cached = "";
                }
                break;
            }
            case "str":
                cached = FormatAsText(fmt, Text.CleanText(Value()));
                break;
            case "inlineStr":
            {
                string text = c.Find(Ns.Sml, "is") is { } item ? Text.CleanText(RichText(item)) : "";
                cached = FormatAsText(fmt, text);
                break;
            }
            case "b":
                cached = Value().Trim() switch
                {
                    "1" or "true" => "TRUE",
                    "0" or "false" => "FALSE",
                    _ => "",
                };
                break;
            case "e" or "d":
                cached = Text.CleanText(Value());
                break;
            default:
            {
                string v = Value().Trim();
                if (v.Length == 0)
                {
                    cached = "";
                }
                else if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double n))
                {
                    Log.Debug($"unparseable numeric cell value {PathResolver.DebugQuote(v)}");
                    cached = "";
                }
                else
                {
                    cached = RenderNumber(fmt, n, date1904);
                }
                break;
            }
        }
        if (includeFormulas && c.Find(Ns.Sml, "f") is { } fEl)
        {
            string formula = Text.CleanText(fEl.Text()).Trim();
            if (formula.Length > 0)
            {
                string expr = formula.StartsWith('=') ? formula : "=" + formula;
                return cached.Length == 0 ? expr : $"{cached} (formula: {expr})";
            }
        }
        return cached;
    }

    internal static string RenderNumber(NumberFormat? fmt, double n, bool date1904)
    {
        string text;
        if (fmt is null) text = SheetParser.FormatFloat(n);
        else
        {
            text = fmt.FormatNumber(n) switch
            {
                Rendered.General g => g.Prefix + SheetParser.FormatFloat(g.Value) + g.Suffix,
                Rendered.Text t => t.Value,
                Rendered.DateTime d => RenderSerial(n, d.Parts, date1904),
                _ => SheetParser.FormatFloat(n),
            };
        }
        return Text.CleanText(text);
    }

    internal static string FormatAsText(NumberFormat? fmt, string text) =>
        fmt?.FormatText(text) is { } s ? Text.CleanText(s) : text;

    internal static ulong SaturatingAdd(ulong a, ulong b) =>
        a > ulong.MaxValue - b ? ulong.MaxValue : a + b;

    private static (int Start, int Count) VisibleSpan(List<uint> map, uint lo, uint hi)
    {
        int a = PartitionPoint(map, x => x < lo);
        int b = PartitionPoint(map, x => x <= hi);
        return (a, b - a);
    }

    private static int PartitionPoint(List<uint> list, Func<uint, bool> pred)
    {
        int a = 0, b = list.Count;
        while (a < b)
        {
            int mid = (a + b) / 2;
            if (pred(list[mid])) a = mid + 1;
            else b = mid;
        }
        return a;
    }

    /// Flatten inclusive ranges into a sorted, deduplicated coordinate list.
    private static List<uint> ExpandRanges(List<(uint Min, uint Max)> ranges)
    {
        ranges.Sort();
        var outp = new List<uint>();
        uint next = 0;
        foreach (var (a, b) in ranges)
        {
            for (uint v = Math.Max(a, next); v <= b; v++) outp.Add(v);
            next = Math.Max(next, b == uint.MaxValue ? uint.MaxValue : b + 1);
        }
        return outp;
    }

    /// First coordinate in lo..=hi absent from the sorted hidden list.
    private static uint? FirstVisible(List<uint> hidden, uint lo, uint hi)
    {
        int start = PartitionPoint(hidden, h => h < lo);
        int a = 0, b = hidden.Count - start;
        while (a < b)
        {
            int mid = (a + b) / 2;
            if (hidden[start + mid] == lo + (uint)mid) a = mid + 1;
            else b = mid;
        }
        ulong first = (ulong)lo + (uint)a;
        return first <= hi ? (uint)first : null;
    }

    /// Elapsed formats render as a duration, sub-day serials as a time of day,
    /// everything else as an ISO-like date with the midnight time omitted.
    internal static string RenderSerial(double serial, DateParts parts, bool date1904)
    {
        if (!double.IsFinite(serial)) return SheetParser.FormatFloat(serial);
        if (parts.Elapsed) return SheetParser.FormatDurationDays(serial);
        if (!parts.Date) return SheetParser.FormatTimeOfDay(serial - Math.Truncate(serial));
        if (Math.Abs(serial) < 1.0)
        {
            return parts.Time ? SheetParser.FormatTimeOfDay(serial) : SheetParser.FormatFloat(serial);
        }
        if (serial < 0.0 || serial >= 2_958_466.0) return SheetParser.FormatFloat(serial);
        long days = (long)Math.Truncate(serial);
        // The fictitious 1900-02-29 has no date to render; tested before the
        // seconds carry so a value late on serial 59 keeps its own date.
        if (!date1904 && days == 60) return SheetParser.FormatFloat(serial);
        long secs = (long)Math.Round((serial - Math.Truncate(serial)) * 86_400.0, MidpointRounding.AwayFromZero);
        if (secs >= 86_400) { secs = 0; days++; }
        long civilDays = date1904
            ? days + DaysFromCivil(1904, 1, 1)
            : days - (days >= 60 ? 1 : 0) + DaysFromCivil(1899, 12, 31);
        (long y, uint m, uint d) = CivilFromDays(civilDays);
        if (y is < 1 or > 9999) return SheetParser.FormatFloat(serial);
        string outp = $"{y:D4}-{m:D2}-{d:D2}";
        if (parts.Time && secs != 0) outp += $" {secs / 3600:D2}:{secs % 3600 / 60:D2}:{secs % 60:D2}";
        return outp;
    }

    private static long DaysFromCivil(long y, uint m, uint d)
    {
        y -= m <= 2 ? 1 : 0;
        long era = NumberFormat.DivEuclid(y, 400);
        long yoe = y - era * 400;
        long mp = (m + 9) % 12;
        long doy = (153 * mp + 2) / 5 + d - 1;
        long doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
        return era * 146_097 + doe - 719_468;
    }

    private static (long Y, uint M, uint D) CivilFromDays(long z)
    {
        z += 719_468;
        long era = NumberFormat.DivEuclid(z, 146_097);
        long doe = z - era * 146_097;
        long yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
        long y = yoe + era * 400;
        long doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
        long mp = (5 * doy + 2) / 153;
        uint d = (uint)(doy - (153 * mp + 2) / 5 + 1);
        uint m = (uint)(mp < 10 ? mp + 3 : mp - 9);
        return (y + (m <= 2 ? 1 : 0), m, d);
    }

    /// A cell reference (C3) as zero-based (row, column); bijective base-26.
    internal static (uint Row, uint Col)? ParseRef(string r)
    {
        int digitsAt = -1;
        for (int i = 0; i < r.Length; i++)
        {
            if (r[i] is >= '0' and <= '9') { digitsAt = i; break; }
        }
        if (digitsAt < 0) return null;
        string letters = r[..digitsAt], digits = r[digitsAt..];
        if (letters.Length == 0) return null;
        uint col = 0;
        foreach (char ch in letters)
        {
            if (!char.IsAsciiLetter(ch)) return null;
            col = col * 26u + (uint)(char.ToUpperInvariant(ch) - 'A' + 1);
            if (col > MaxCols) return null;
        }
        if (ParseU32(digits) is not { } row || row is < 1 or > MaxRows) return null;
        return (row - 1, col - 1);
    }

    internal static (uint R1, uint C1, uint R2, uint C2)? ParseRegion(string r)
    {
        int colon = r.IndexOf(':');
        string a = colon < 0 ? r : r[..colon];
        string b = colon < 0 ? r : r[(colon + 1)..];
        if (ParseRef(a.Trim()) is not { } first || ParseRef(b.Trim()) is not { } second) return null;
        return (Math.Min(first.Row, second.Row), Math.Min(first.Col, second.Col),
                Math.Max(first.Row, second.Row), Math.Max(first.Col, second.Col));
    }

    private static bool BoolAttr(string? v) => v?.Trim() is "1" or "true";

    private static uint? ParseU32(string? s) => ParseIndex(s) is { } v && v <= uint.MaxValue ? (uint)v : null;

    /// Rust's unsigned from_str: optional '+', then ASCII digits only.
    private static ulong? ParseIndex(string? s)
    {
        if (s is null) return null;
        ReadOnlySpan<char> t = s;
        if (t.Length > 0 && t[0] == '+') t = t[1..];
        return ulong.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out ulong v) ? v : null;
    }
}

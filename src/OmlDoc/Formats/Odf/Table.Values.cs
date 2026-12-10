using System.Globalization;
using System.Text;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Odf;

internal static partial class OdfTable
{
    private static string? ValueText(XmlElement cell)
    {
        if (cell.Attr(Ns.Office, "value-type") is not { } valueType) return null;
        switch (valueType)
        {
            case "percentage":
            {
                if (ParseF64(cell.Attr(Ns.Office, "value")) is not { } v) return null;
                return Floats.Display(v * 100.0) + "%";
            }
            case "currency":
            {
                if (ParseF64(cell.Attr(Ns.Office, "value")) is not { } v) return null;
                string cur = cell.Attr(Ns.Office, "currency") ?? "";
                return cur.Length == 0 ? Floats.Display(v) : $"{Floats.Display(v)} {cur}";
            }
            case "float":
                return ParseF64(cell.Attr(Ns.Office, "value")) is { } f ? Floats.Display(f) : null;
            case "date":
                return cell.Attr(Ns.Office, "date-value");
            case "time":
                return cell.Attr(Ns.Office, "time-value") is { } iso ? DurationText(iso) : null;
            case "boolean":
                return cell.Attr(Ns.Office, "boolean-value") is { } b ? (b == "true" ? "TRUE" : "FALSE") : null;
            case "string":
                return cell.Attr(Ns.Office, "string-value");
            default:
                return null;
        }
    }

    /// Full ISO 8601 duration -> clock text: `P1DT2H` -> `26:00:00`,
    /// `PT26H30M15S` -> `26:30:15`, weeks are 7 days, and fractional values are
    /// valid on any component (`PT1.5H` -> `1:30:00`). Year/month components
    /// have no fixed length, and unrepresentably large values overflow the
    /// clock format, so both keep their raw ISO text.
    private static string DurationText(string iso)
    {
        double total = 0.0; // seconds
        var number = new StringBuilder();
        bool inTime = false;
        bool negative = false;
        foreach (char c in iso)
        {
            switch (c)
            {
                case '-' when total == 0.0 && number.Length == 0:
                    negative = true;
                    break;
                case 'P':
                    break;
                case 'T':
                    inTime = true;
                    number.Clear();
                    break;
                case 'Y' or 'M' when !inTime:
                    if (ParseF64(number.ToString()) is { } n && n != 0.0) return iso;
                    number.Clear();
                    break;
                case 'W' or 'D' when !inTime:
                    total += (ParseF64(number.ToString()) ?? 0.0) * (c == 'W' ? 604800.0 : 86400.0);
                    number.Clear();
                    break;
                case 'H' or 'M' or 'S' when inTime:
                    total += (ParseF64(number.ToString()) ?? 0.0) * (c == 'H' ? 3600.0 : c == 'M' ? 60.0 : 1.0);
                    number.Clear();
                    break;
                default:
                    if (c is >= '0' and <= '9' or '.') number.Append(c);
                    else number.Clear();
                    break;
            }
        }
        // Round to milliseconds; a value the clock format cannot represent
        // exactly keeps its source text instead of silently degrading.
        double rounded = Math.Round(total * 1000.0, MidpointRounding.AwayFromZero);
        if (!(rounded >= 0.0 && rounded < 1e18)) return iso;
        ulong totalMs = (ulong)rounded;
        string sign = negative ? "-" : "";
        ulong hours = totalMs / 3_600_000;
        ulong rest = totalMs % 3_600_000;
        ulong minutes = rest / 60_000;
        ulong ms = rest % 60_000;
        return ms % 1000 != 0
            ? $"{sign}{hours}:{minutes:D2}:{(ms / 1000.0).ToString("00.000", CultureInfo.InvariantCulture)}"
            : $"{sign}{hours}:{minutes:D2}:{ms / 1000:D2}";
    }

    private static ulong? ParseU64(string? v) =>
        ulong.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ulong n) ? n : null;

    private static uint? ParseU32(string? v) =>
        uint.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out uint n) ? n : null;

    private static double? ParseF64(string? v) =>
        double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : null;

    private static ulong SatAdd(ulong a, ulong b)
    {
        ulong sum = a + b;
        return sum < a ? ulong.MaxValue : sum;
    }

    private static ulong SatMul(ulong a, ulong b)
    {
        UInt128 product = (UInt128)a * b;
        return product > ulong.MaxValue ? ulong.MaxValue : (ulong)product;
    }
}

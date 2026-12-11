using System.Globalization;

namespace OmlSearch.Ingestion;

/// <summary>
/// Sizes written the way a person types them: <c>500MB</c>, <c>2GB</c>, <c>1.5 GiB</c>, <c>4096</c> (bytes). Binary
/// multiples (1 MB = 1,048,576 bytes).
/// </summary>
public static class ByteSize
{
    /// <summary>Parses a size; false for anything else (negative, no digits, unknown unit, overflow, zero).</summary>
    public static bool TryParse(string? text, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var s = text.Trim()
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace(",", string.Empty, StringComparison.Ordinal);
        var split = 0;
        while (split < s.Length && (char.IsAsciiDigit(s[split]) || s[split] == '.'))
        {
            split++;
        }

        if (split == 0
            || !double.TryParse(
                s.AsSpan(0, split),
                NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out var number))
        {
            return false;
        }

        double unit;
        switch (s[split..].Trim().ToUpperInvariant())
        {
            case "" or "B": unit = 1; break;
            case "K" or "KB" or "KIB": unit = 1L << 10; break;
            case "M" or "MB" or "MIB": unit = 1L << 20; break;
            case "G" or "GB" or "GIB": unit = 1L << 30; break;
            case "T" or "TB" or "TIB": unit = 1L << 40; break;
            default: return false;
        }

        var value = number * unit;
        if (value < 1 || value >= long.MaxValue)
        {
            return false;
        }

        bytes = (long)value;
        return true;
    }

    /// <summary>A short size for messages: <c>512 B</c>, <c>1.5 MB</c>, <c>2.00 GB</c>.</summary>
    public static string Format(long bytes)
    {
        var inv = CultureInfo.InvariantCulture;
        if (bytes >= 1L << 40) { return (bytes / (double)(1L << 40)).ToString("0.##", inv) + " TB"; }
        if (bytes >= 1L << 30) { return (bytes / (double)(1L << 30)).ToString("0.##", inv) + " GB"; }
        if (bytes >= 1L << 20) { return (bytes / (double)(1L << 20)).ToString("0.#", inv) + " MB"; }
        if (bytes >= 1L << 10) { return (bytes / (double)(1L << 10)).ToString("0.#", inv) + " KB"; }
        return bytes.ToString(inv) + " B";
    }
}

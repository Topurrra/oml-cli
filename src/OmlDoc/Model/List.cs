using System.Globalization;

namespace OmlDoc.Model;

/// The marker family a list level uses in the source document.
public enum MarkerKind
{
    Bullet,
    Decimal,
    LowerAlpha,
    UpperAlpha,
    LowerRoman,
    UpperRoman,
}

public static class MarkerKindExtensions
{
    public static bool Ordered(this MarkerKind kind) => kind != MarkerKind.Bullet;

    /// Marker text for ordinal n (1-based), without trailing space: 3., c., iv.
    public static string Label(this MarkerKind kind, ulong n) =>
        kind == MarkerKind.Bullet ? "-" : $"{kind.Ordinal(n)}.";

    /// Bare ordinal text for n without punctuation: 3, c, iv.
    public static string Ordinal(this MarkerKind kind, ulong n) => kind switch
    {
        MarkerKind.Bullet => "-",
        MarkerKind.Decimal => n.ToString(CultureInfo.InvariantCulture),
        MarkerKind.LowerAlpha => Alpha(n),
        MarkerKind.UpperAlpha => Alpha(n).ToUpperAscii(),
        MarkerKind.LowerRoman => Roman(n),
        MarkerKind.UpperRoman => Roman(n).ToUpperAscii(),
        _ => "-",
    };

    /// 1 -> a, 26 -> z, 27 -> aa (bijective base 26); 0 -> "0".
    private static string Alpha(ulong n)
    {
        if (n == 0) return "0";
        var chars = new List<char>();
        while (n > 0)
        {
            n -= 1;
            chars.Add((char)('a' + (int)(n % 26)));
            n /= 26;
        }
        chars.Reverse();
        return new string(chars.ToArray());
    }

    private static string Roman(ulong n)
    {
        if (n == 0 || n > 3999) return n.ToString(CultureInfo.InvariantCulture);
        (ulong Value, string Numeral)[] numerals =
        [
            (1000, "m"), (900, "cm"), (500, "d"), (400, "cd"), (100, "c"),
            (90, "xc"), (50, "l"), (40, "xl"), (10, "x"), (9, "ix"),
            (5, "v"), (4, "iv"), (1, "i"),
        ];
        var sb = new System.Text.StringBuilder();
        foreach (var (value, numeral) in numerals)
        {
            while (n >= value) { sb.Append(numeral); n -= value; }
        }
        return sb.ToString();
    }

    internal static string ToUpperAscii(this string s)
    {
        var chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (chars[i] is >= 'a' and <= 'z') chars[i] = (char)(chars[i] - 32);
        }
        return new string(chars);
    }
}

/// A fully resolved list: numbering identity and marker resolution happen in
/// the frontends, which split runs whenever the instance or marker kind changes.
public sealed class List
{
    public MarkerKind Marker { get; set; }
    public ulong Start { get; set; }
    public List<ListItem> Items { get; set; } = [];

    public bool Ordered() => Marker.Ordered();
}

/// One item of a list, which may hold nested blocks including further lists.
public sealed class ListItem
{
    public List<Block> Blocks { get; set; } = [];
    /// Literal marker text overriding the level marker (composite number text).
    public string? MarkerLabel { get; set; }
}

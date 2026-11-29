using OmlDoc.Model;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Pptx;

/// The punctuation an ST_TextAutoNumberScheme wraps around the ordinal.
internal enum NumWrap
{
    /// `1.` — matches the renderer's default label.
    Period,
    /// `1)`
    ParenR,
    /// `(1)`
    ParenBoth,
    /// Bare `1`.
    Plain,
}

internal abstract record Bullet
{
    /// Not specified at this layer; inherit from the next one.
    public sealed record Inherit() : Bullet;

    /// Explicitly no bullet (a:buNone).
    public sealed record NoBullet() : Bullet;

    /// Character bullet (a:buChar).
    public sealed record CharBullet() : Bullet;

    /// Auto-numbered (a:buAutoNum).
    public sealed record AutoNum(MarkerKind Marker, ulong Start, NumWrap Wrap) : Bullet;

    public static readonly Inherit Inherited = new();
    public static readonly NoBullet None = new();
    public static readonly CharBullet Char = new();
}

/// Properties carried by one pPr-shaped element (direct paragraph
/// properties or one lvlNpPr level).
internal readonly record struct TextProps(StyleDelta Delta, Bullet? BulletSpec)
{
    public Bullet Bullet => BulletSpec ?? Bullet.Inherited;

    /// Overlay over on this: explicit values win, Inherit falls through.
    public TextProps Merge(TextProps over) =>
        new(Delta.Merge(over.Delta), over.Bullet is Bullet.Inherit ? Bullet : over.Bullet);
}

/// Per-level text properties from a lstStyle-shaped element
/// (a:lvl1pPr..a:lvl9pPr children).
internal sealed class LevelStyle
{
    private readonly TextProps[] _levels = new TextProps[Cascade.Levels];

    public TextProps Level(int lvl) => _levels[Math.Min(lvl, Cascade.Levels - 1)];

    internal void Set(int index, TextProps props) => _levels[index] = props;
}

/// A placeholder shape's identity and level styles inside a layout/master.
internal sealed class Placeholder
{
    public string PhType { get; set; } = "";
    public string? Idx { get; set; }
    public LevelStyle Styles { get; set; } = new();
}

internal enum TitleClass
{
    Title,
    Body,
}

/// PresentationML text-property cascade: run properties resolve through
/// paragraph pPr -> shape lstStyle -> layout placeholder -> master
/// placeholder / txStyles -> presentation defaultTextStyle, with
/// explicit-off states honored at every layer.
internal static class Cascade
{
    public const int Levels = 9;

    /// The literal marker label for ordinal n; null when the default
    /// label (`n.`) is already faithful.
    public static string? Label(this NumWrap wrap, MarkerKind marker, ulong n) => wrap switch
    {
        NumWrap.ParenR => $"{marker.Ordinal(n)})",
        NumWrap.ParenBoth => $"({marker.Ordinal(n)})",
        NumWrap.Plain => marker.Ordinal(n),
        _ => null,
    };

    public static LevelStyle ParseLevelStyles(XmlElement? elem)
    {
        var outp = new LevelStyle();
        if (elem is null) return outp;
        for (int i = 0; i < Levels; i++)
        {
            string name = $"lvl{i + 1}pPr";
            if (elem.ChildElems().FirstOrDefault(e => e.Is(Ns.A, name)) is { } ppr)
                outp.Set(i, ParagraphProps(ppr));
        }
        return outp;
    }

    public static TextProps ParagraphProps(XmlElement ppr)
    {
        Bullet bullet;
        if (ppr.Find(Ns.A, "buNone") is not null)
        {
            bullet = Bullet.None;
        }
        else if (ppr.Find(Ns.A, "buAutoNum") is { } auto)
        {
            string scheme = auto.Attr(Ns.A, "type") ?? "";
            var marker = scheme.StartsWith("alphaLc", StringComparison.Ordinal) ? MarkerKind.LowerAlpha
                : scheme.StartsWith("alphaUc", StringComparison.Ordinal) ? MarkerKind.UpperAlpha
                : scheme.StartsWith("romanLc", StringComparison.Ordinal) ? MarkerKind.LowerRoman
                : scheme.StartsWith("romanUc", StringComparison.Ordinal) ? MarkerKind.UpperRoman
                : MarkerKind.Decimal;
            var wrap = scheme.EndsWith("ParenBoth", StringComparison.Ordinal) ? NumWrap.ParenBoth
                : scheme.EndsWith("ParenR", StringComparison.Ordinal) ? NumWrap.ParenR
                : scheme.EndsWith("Plain", StringComparison.Ordinal) ? NumWrap.Plain
                : NumWrap.Period;
            // ST_TextBulletStartAtNum: 1..=32767; untrusted values are clamped
            // so counters can never overflow.
            ulong start = 1;
            if (auto.Attr(Ns.A, "startAt") is { } v &&
                long.TryParse(v, System.Globalization.NumberStyles.AllowLeadingSign,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            {
                start = (ulong)Math.Clamp(parsed, 1L, 32767L);
            }
            bullet = new Bullet.AutoNum(marker, start, wrap);
        }
        else if (ppr.Find(Ns.A, "buChar") is not null)
        {
            bullet = Bullet.Char;
        }
        else
        {
            bullet = Bullet.Inherited;
        }
        var delta = ppr.Find(Ns.A, "defRPr") is { } defRpr ? RprDelta(defRpr) : default;
        return new TextProps(delta, bullet);
    }

    /// Delta from an a:rPr/a:defRPr element's attributes.
    public static StyleDelta RprDelta(XmlElement rpr)
    {
        bool? OnOff(string name) => rpr.Attr(Ns.A, name) is { } v ? v is "1" or "true" or "on" : null;
        return new StyleDelta(
            Bold: OnOff("b"),
            Italic: OnOff("i"),
            Strike: rpr.Attr(Ns.A, "strike") is { } s ? s is "sngStrike" or "dblStrike" : null,
            Code: null);
    }

    public static List<Placeholder> CollectPlaceholders(XmlElement spTree)
    {
        var outp = new List<Placeholder>();
        foreach (var sp in spTree.Descendants(Ns.P, "sp"))
        {
            if (sp.FirstDescendant(Ns.P, "ph") is not { } ph) continue;
            var styles = ParseLevelStyles(sp.Find(Ns.P, "txBody")?.Find(Ns.A, "lstStyle"));
            outp.Add(new Placeholder
            {
                PhType = ph.Attr(Ns.P, "type") ?? "body",
                Idx = ph.Attr(Ns.P, "idx"),
                Styles = styles,
            });
        }
        return outp;
    }

    /// Find the placeholder a shape inherits from: match by idx first, then
    /// by type (title variants unify).
    public static Placeholder? MatchPlaceholder(List<Placeholder> placeholders, string phType, string? idx)
    {
        if (idx is not null && placeholders.FirstOrDefault(p => p.Idx == idx) is { } hit)
            return hit;
        var cls = TitleClassOf(phType);
        return placeholders.FirstOrDefault(p =>
                   TitleClassOf(p.PhType) == cls && (cls == TitleClass.Title || p.PhType == phType))
               ?? placeholders.FirstOrDefault(p => TitleClassOf(p.PhType) == cls);
    }

    public static TitleClass TitleClassOf(string phType) =>
        phType is "title" or "ctrTitle" ? TitleClass.Title : TitleClass.Body;
}

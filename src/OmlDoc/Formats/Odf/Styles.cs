using System.Globalization;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Odf;

/// ODF style resolution: text/paragraph style chains as tri-state deltas
/// (so `font-weight: normal` can clear inherited bold), plus list styles
/// with per-level marker kinds and start values.
///
/// Chains are keyed by owned family + NUL + name strings because definitions
/// come from two separately parsed trees (`styles.xml` and `content.xml`).
internal sealed class OdfStyles
{
    public const int LevelCount = 10;

    private readonly Dictionary<string, (XmlElement Def, string? Parent)> _raw = new();
    private readonly Dictionary<string, StyleDelta> _memo = new();
    private readonly Dictionary<string, ListLevel[]> _listStyles = new();
    private readonly Dictionary<string, StyleDelta> _defaults = new();
    private ListLevel[]? _outline;

    private static string Key(string family, string name) => $"{family}{(char)0}{name}";

    /// Collect styles from one document tree (`styles.xml` or `content.xml`).
    /// Call for styles.xml first so content.xml definitions chain onto it.
    public void Collect(XmlElement tree)
    {
        foreach (var root in tree.ChildElems())
        {
            foreach (var section in root.ChildElems())
            {
                if (!(section.Is(Ns.Office, "automatic-styles") || section.Is(Ns.Office, "styles")))
                {
                    continue;
                }
                foreach (var style in section.ChildElems())
                {
                    if (style.Is(Ns.Style, "default-style")
                        && style.Attr(Ns.Style, "family") is { } family)
                    {
                        _defaults[family] = TextPropertiesDelta(style);
                    }
                    if (style.Is(Ns.Style, "style") && style.Attr(Ns.Style, "name") is { } name)
                    {
                        string fam = style.Attr(Ns.Style, "family") ?? "";
                        string? parent = style.Attr(Ns.Style, "parent-style-name") is { } p
                            ? Key(fam, p)
                            : null;
                        _raw[Key(fam, name)] = (style, parent);
                    }
                    if (style.Is(Ns.Text, "list-style") && style.Attr(Ns.Style, "name") is { } listName)
                    {
                        _listStyles[listName] = ParseListStyle(style);
                    }
                    if (style.Is(Ns.Text, "outline-style"))
                    {
                        _outline = ParseListStyle(style);
                    }
                }
            }
        }
    }

    /// Cumulative delta of a style through its `parent-style-name` chain,
    /// over the family's `style:default-style` base.
    public StyleDelta Delta(string family, string name)
    {
        string id = Key(family, name);
        if (_memo.TryGetValue(id, out var hit)) return hit;
        var chain = new List<string>();
        var visited = new HashSet<string>();
        string? cursor = _raw.ContainsKey(id) ? id : null;
        while (cursor is { } current)
        {
            if (!visited.Add(current))
            {
                throw ConvertException.Malformed(
                    $"style inheritance cycle at {PathResolver.DebugQuote(current)}");
            }
            chain.Add(current);
            cursor = _raw.TryGetValue(current, out var entry)
                && entry.Parent is { } parent
                && _raw.ContainsKey(parent)
                ? parent
                : null;
        }
        var delta = _defaults.TryGetValue(family, out var baseDelta) ? baseDelta : default;
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            string current = chain[i];
            delta = delta.Merge(TextPropertiesDelta(_raw[current].Def));
            _memo[current] = delta;
        }
        return delta;
    }

    /// The block container a paragraph style names, walking
    /// `parent-style-name`: an automatic style carries the name on the
    /// named style it derives from.
    public BlockStyle? BlockStyleOf(string name)
    {
        string id = Key("paragraph", name);
        var visited = new HashSet<string>();
        while (visited.Add(id))
        {
            if (!_raw.TryGetValue(id, out var entry)) return null;
            if (entry.Def.Attr(Ns.Style, "name") is { } styleName
                && BlockStyles.FromStyleName(styleName) is { } hit)
            {
                return hit;
            }
            if (entry.Parent is not { } parent) return null;
            id = parent;
        }
        return null;
    }

    /// True when a style (or the nearest ancestor that says) sets `text:display="none"`:
    /// the text it styles is hidden. `true` and `condition` show the text.
    public bool IsTextHidden(string family, string? styleName)
    {
        if (string.IsNullOrEmpty(styleName)) return false;
        string? cursor = Key(family, styleName);
        var visited = new HashSet<string>();
        while (cursor is not null && visited.Add(cursor) && _raw.TryGetValue(cursor, out var entry))
        {
            if (entry.Def.Find(Ns.Style, "text-properties") is { } tp &&
                tp.Attr(Ns.Text, "display") is { } disp)
            {
                return disp == "none";
            }
            cursor = entry.Parent;
        }
        return false;
    }

    public bool IsTableHidden(string? styleName)
    {
        if (string.IsNullOrEmpty(styleName)) return false;
        string? cursor = Key("table", styleName);
        var visited = new HashSet<string>();
        while (cursor is not null && visited.Add(cursor) && _raw.TryGetValue(cursor, out var entry))
        {
            if (entry.Def.Find(Ns.Style, "table-properties") is { } tp &&
                tp.Attr(Ns.Table, "display") is { } disp)
            {
                return disp == "false";
            }
            cursor = entry.Parent;
        }
        return false;
    }

    public bool IsPageHidden(string? styleName)
    {
        if (string.IsNullOrEmpty(styleName)) return false;
        string? cursor = Key("drawing-page", styleName);
        var visited = new HashSet<string>();
        while (cursor is not null && visited.Add(cursor) && _raw.TryGetValue(cursor, out var entry))
        {
            if (entry.Def.Find(Ns.Style, "drawing-page-properties") is { } dp &&
                dp.Attr(Ns.Presentation, "visibility") is { } vis)
            {
                return vis == "hidden";
            }
            cursor = entry.Parent;
        }
        return false;
    }

    public ListLevel Level(string styleName, int depth) =>
        _listStyles.TryGetValue(styleName, out var levels) && depth < levels.Length
            ? levels[depth]
            : new ListLevel();

    /// The full level array of a list style, for composite-label rendering.
    public ListLevel[]? Levels(string styleName) =>
        _listStyles.TryGetValue(styleName, out var levels) ? levels : null;

    /// The document's heading numbering (`text:outline-style`) levels.
    public ListLevel[]? OutlineLevels() => _outline;

    /// Clamp an untrusted start value so counters can never overflow.
    public static ulong? ParseStart(string? v) =>
        v is { } s && ulong.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ulong n)
            ? Math.Min(n, uint.MaxValue)
            : null;

    /// Levels of a `text:list-style` or `text:outline-style` (the level
    /// elements differ in name, not in shape).
    private static ListLevel[] ParseListStyle(XmlElement style)
    {
        var levels = new ListLevel[LevelCount];
        for (int i = 0; i < LevelCount; i++) levels[i] = new ListLevel();
        foreach (var lvl in style.ChildElems())
        {
            if (lvl.Attr(Ns.Text, "level") is not { } raw
                || !int.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n))
            {
                continue;
            }
            if (n < 1 || n > LevelCount) continue;
            var slot = levels[n - 1];
            if (lvl.Is(Ns.Text, "list-level-style-number") || lvl.Is(Ns.Text, "outline-level-style"))
            {
                slot.Marker = lvl.Attr(Ns.Style, "num-format") switch
                {
                    "a" => MarkerKind.LowerAlpha,
                    "A" => MarkerKind.UpperAlpha,
                    "i" => MarkerKind.LowerRoman,
                    "I" => MarkerKind.UpperRoman,
                    "" => MarkerKind.Bullet,
                    _ => MarkerKind.Decimal,
                };
                slot.Start = ParseStart(lvl.Attr(Ns.Text, "start-value")) ?? 1;
                slot.Prefix = lvl.Attr(Ns.Style, "num-prefix") ?? "";
                slot.Suffix = lvl.Attr(Ns.Style, "num-suffix");
                slot.DisplayLevels = ParseCount(lvl.Attr(Ns.Text, "display-levels")) ?? 1;
            }
        }
        return levels;
    }

    /// An untrusted count, clamped into `int` so later arithmetic stays sane.
    private static int? ParseCount(string? v) =>
        v is { } s && ulong.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ulong n)
            ? (int)Math.Min(n, int.MaxValue)
            : null;

    /// Delta carried by a style's `style:text-properties`.
    public static StyleDelta TextPropertiesDelta(XmlElement elem)
    {
        if (elem.Find(Ns.Style, "text-properties") is not { } props) return default;
        bool? bold = null;
        if (props.Attr(Ns.Fo, "font-weight") is { } weight)
        {
            bold = weight == "bold"
                || (uint.TryParse(weight, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out uint w)
                    && w >= 600);
        }
        bool? italic = null;
        if (props.Attr(Ns.Fo, "font-style") is { } fontStyle)
        {
            italic = fontStyle == "italic" || fontStyle == "oblique";
        }
        bool? strike = null;
        if (props.Attr(Ns.Style, "text-line-through-style") is { } lineThrough)
        {
            strike = lineThrough != "none";
        }
        return new StyleDelta(bold, italic, strike, null);
    }
}

internal sealed class ListLevel
{
    public MarkerKind Marker { get; set; } = MarkerKind.Bullet;
    public ulong Start { get; set; } = 1;

    /// `style:num-prefix` literal text before the number.
    public string Prefix { get; set; } = "";

    /// `style:num-suffix` literal text after the number; absent means the
    /// bare number is displayed.
    public string? Suffix { get; set; }

    /// `text:display-levels`: how many levels (ending at this one) display,
    /// joined by `.`.
    public int DisplayLevels { get; set; } = 1;

    /// The level's number text as the shared pattern IR, referencing the
    /// trailing `DisplayLevels` levels.
    public NumberPattern Pattern(int depth)
    {
        var text = new List<NumberText>();
        if (Prefix.Length != 0) text.Add(new NumberText.Literal(Prefix));
        int shown = Math.Clamp(DisplayLevels, 1, depth + 1);
        for (int i = 0; i < shown; i++)
        {
            if (i > 0) text.Add(new NumberText.Literal("."));
            text.Add(new NumberText.Level((byte)(depth + 1 - shown + i)));
        }
        if (Suffix is { } suffix && suffix.Length != 0) text.Add(new NumberText.Literal(suffix));
        return new NumberPattern { Text = text, Legal = false };
    }
}

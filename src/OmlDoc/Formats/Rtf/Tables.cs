using System.Text;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Rtf;

internal sealed class ListLevelDef
{
    public MarkerKind? Marker = MarkerKind.Bullet;
    public ulong Start = 1;
    public NumberPattern Pattern = new();

    public ListLevelDef Clone() => new() { Marker = Marker, Start = Start, Pattern = Pattern };
}

internal sealed class ListDef
{
    public ListLevelDef[] Levels = NewLevels();

    public static ListLevelDef[] NewLevels()
    {
        var levels = new ListLevelDef[RtfTables.ListLevels];
        for (int i = 0; i < levels.Length; i++) levels[i] = new ListLevelDef();
        return levels;
    }

    public ListDef Clone()
    {
        var copy = new ListDef();
        for (int i = 0; i < Levels.Length; i++) copy.Levels[i] = Levels[i].Clone();
        return copy;
    }
}

internal readonly record struct StyleDef(byte? Outline = null, StyleDelta Delta = default, BlockStyle? Block = null);

internal sealed class Prelude
{
    public Dictionary<int, Encoding> Fonts = [];
    public Dictionary<int, StyleDef> Styles = [];
    public Dictionary<int, ListDef> Lists = [];
}

/// RTF prelude tables parsed into typed definitions: the font table (with
/// per-font charsets), the style sheet, and the list/list-override tables.
internal static class RtfTables
{
    public const int ListLevels = 9;

    /// The null style id: `\sbasedon222` means "based on nothing".
    private const int NullStyle = 222;

    public static Prelude ParsePrelude(byte[] bytes, Encoding defaultEncoding)
    {
        var prelude = new Prelude();
        foreach (var group in Lexer.DestinationGroups(bytes, "fonttbl"))
            ParseFonttbl(group, prelude.Fonts, defaultEncoding);
        foreach (var group in Lexer.DestinationGroups(bytes, "stylesheet"))
            ParseStylesheet(group, prelude.Styles, defaultEncoding);
        var byListId = new Dictionary<int, ListDef>();
        foreach (var group in Lexer.DestinationGroups(bytes, "listtable"))
            ParseListtable(group, byListId, defaultEncoding);
        foreach (var group in Lexer.DestinationGroups(bytes, "listoverridetable"))
            ParseOverrides(group, byListId, prelude.Lists, defaultEncoding);
        return prelude;
    }

    /// Build a number pattern from a `\leveltext` payload (first byte = length,
    /// then the characters) and the 1-based placeholder positions listed in
    /// `\levelnumbers` (each placeholder byte is a zero-based level index).
    internal static List<NumberText> BuildPattern(byte[] text, byte[] positions, Encoding enc)
    {
        var output = new List<NumberText>();
        if (text.Length == 0) return output;
        int count = text[0];
        int chars = Math.Min(text.Length - 1, count);
        var literal = new List<byte>();

        void Flush()
        {
            if (literal.Count == 0) return;
            output.Add(new NumberText.Literal(enc.GetString([.. literal])));
            literal.Clear();
        }

        for (int i = 0; i < chars; i++)
        {
            byte b = text[i + 1];
            if (b <= 8 && Array.IndexOf(positions, (byte)(i + 1)) >= 0)
            {
                Flush();
                output.Add(new NumberText.Level(b));
            }
            else literal.Add(b);
        }
        Flush();
        return output;
    }

    /// Collector for the byte payloads of `\leveltext` / `\levelnumbers`
    /// destinations inside one level group.
    private sealed class LevelTextCollector
    {
        /// true = leveltext, false = levelnumbers, null = neither.
        public bool? Active;
        public List<byte> Text = [];
        public List<byte> Numbers = [];
        public bool Legal;

        public void Byte(byte b)
        {
            if (Active == true) Text.Add(b);
            else if (Active == false) Numbers.Add(b);
        }

        /// The finished pattern for an ordered level; bullets carry glyph text,
        /// not a pattern.
        public NumberPattern Finish(MarkerKind? marker, Encoding enc)
        {
            var pattern = marker is { } m && m.Ordered()
                ? new NumberPattern { Text = BuildPattern([.. Text], [.. Numbers], enc), Legal = Legal }
                : new NumberPattern();
            Active = null;
            Text = [];
            Numbers = [];
            Legal = false;
            return pattern;
        }
    }

    private static void ParseFonttbl(byte[] group, Dictionary<int, Encoding> fonts, Encoding defaultEncoding)
    {
        var lexer = new Lexer(group);
        int? current = null;
        while (lexer.NextToken() is { } token)
        {
            if (token is not Token.Word { } w) continue;
            switch (w.Name)
            {
                case "f":
                    current = w.Param;
                    break;
                case "fcharset":
                    if (current is { } f && w.Param is { } cs)
                        fonts[f] = CharsetDescription(cs, defaultEncoding);
                    break;
            }
        }
    }

    private static void ParseStylesheet(byte[] group, Dictionary<int, StyleDef> styles, Encoding enc)
    {
        var lexer = new Lexer(group);
        int depth = 0;
        int? currentId = null;
        StyleDef currentDef = default;
        int? currentBase = null;
        var raw = new Dictionary<int, (StyleDef Def, int? Base)>();
        // A style's name is the text at the end of its group, before the `;`.
        var name = new List<byte>();
        while (lexer.NextToken() is { } token)
        {
            switch (token)
            {
                case Token.Open:
                    depth++;
                    break;
                case Token.Close:
                    if (depth == 1 && currentId is { } id)
                    {
                        string text = enc.GetString([.. name]);
                        currentDef = currentDef with { Block = BlockStyles.FromStyleName(text.TrimEnd(';')) };
                        raw[id] = (currentDef, currentBase);
                        currentId = null;
                    }
                    name.Clear();
                    depth = Math.Max(depth - 1, 0);
                    break;
                case Token.Hex h when depth == 1 && currentId is not null:
                    name.Add(h.Value);
                    break;
                case Token.RawByte rb when depth == 1 && currentId is not null:
                    name.Add(rb.Value);
                    break;
                case Token.Word w:
                    switch (w.Name)
                    {
                        case "s":
                            currentId = w.Param ?? 0;
                            currentDef = default;
                            currentBase = null;
                            name.Clear();
                            break;
                        case "sbasedon":
                            if (currentId is not null)
                                currentBase = w.Param is { } b && b != NullStyle ? b : null;
                            break;
                        case "outlinelevel":
                            if (currentId is not null && w.Param is { } n && n >= 0 && n < 9)
                                currentDef = currentDef with { Outline = (byte)(n + 1) };
                            break;
                        case "b":
                            if (currentId is not null)
                                currentDef = currentDef with { Delta = currentDef.Delta with { Bold = w.Param != 0 } };
                            break;
                        case "i":
                            if (currentId is not null)
                                currentDef = currentDef with { Delta = currentDef.Delta with { Italic = w.Param != 0 } };
                            break;
                    }
                    break;
            }
        }

        // Resolve every \sbasedon chain root-to-leaf: the child's own settings
        // win over inherited ones. A cycle is bounded by the visited set and
        // resolves from the acyclic prefix.
        foreach (int id in raw.Keys)
        {
            var chain = new List<StyleDef>();
            var seen = new HashSet<int>();
            int? cursor = id;
            while (cursor is { } cur)
            {
                if (!seen.Add(cur))
                {
                    Log.Warn($"style inheritance cycle at rtf style {cur}");
                    break;
                }
                if (!raw.TryGetValue(cur, out var entry)) break;
                chain.Add(entry.Def);
                cursor = entry.Base;
            }
            var resolved = new StyleDef();
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                var def = chain[i];
                resolved = resolved with
                {
                    Delta = resolved.Delta.Merge(def.Delta),
                    Outline = def.Outline ?? resolved.Outline,
                    Block = def.Block ?? resolved.Block,
                };
            }
            styles[id] = resolved;
        }
    }

    private static void ParseListtable(byte[] group, Dictionary<int, ListDef> byListId, Encoding enc)
    {
        var lexer = new Lexer(group);
        int depth = 0;
        int? listDepth = null;
        var levels = ListDef.NewLevels();
        int levelIndex = 0;
        bool inLevel = false;
        int? listId = null;
        var collector = new LevelTextCollector();
        while (lexer.NextToken() is { } token)
        {
            switch (token)
            {
                case Token.Open:
                    depth++;
                    break;
                case Token.Close:
                    // A leveltext/levelnumbers destination ends at its group.
                    collector.Active = null;
                    if (inLevel && listDepth is { } ld && depth == ld + 1)
                    {
                        inLevel = false;
                        if (levelIndex < ListLevels)
                            levels[levelIndex].Pattern = collector.Finish(levels[levelIndex].Marker, enc);
                        levelIndex++;
                    }
                    if (listDepth == depth)
                    {
                        if (listId is { } id)
                            byListId[id] = new ListDef { Levels = [.. levels.Select(l => l.Clone())] };
                        levels = ListDef.NewLevels();
                        levelIndex = 0;
                        listDepth = null;
                        listId = null;
                    }
                    depth = Math.Max(depth - 1, 0);
                    break;
                case Token.Word w:
                    switch (w.Name)
                    {
                        case "list":
                            listDepth = depth;
                            listId = null;
                            levels = ListDef.NewLevels();
                            levelIndex = 0;
                            break;
                        case "listid":
                            if (listDepth is not null) listId = w.Param;
                            break;
                        case "listlevel":
                            inLevel = true;
                            collector = new LevelTextCollector();
                            break;
                        case "levelnfc" or "levelnfcn":
                            if (inLevel && levelIndex < ListLevels)
                                levels[levelIndex].Marker = MarkerForNfc(w.Param ?? 0);
                            break;
                        case "levelstartat":
                            if (inLevel && levelIndex < ListLevels && w.Param is { } start)
                                levels[levelIndex].Start = (ulong)Math.Max(start, 0);
                            break;
                        case "leveltext" when inLevel:
                            collector.Active = true;
                            break;
                        case "levelnumbers" when inLevel:
                            collector.Active = false;
                            break;
                        case "levellegal" when inLevel:
                            collector.Legal = w.Param != 0;
                            break;
                    }
                    break;
                case Token.Hex h:
                    collector.Byte(h.Value);
                    break;
                case Token.RawByte rb:
                    collector.Byte(rb.Value);
                    break;
            }
        }
    }

    private static void ParseOverrides(byte[] group, Dictionary<int, ListDef> byListId, Dictionary<int, ListDef> lists, Encoding enc)
    {
        var lexer = new Lexer(group);
        int depth = 0;
        int? overDepth = null;
        int? lfoDepth = null;
        int? listId = null;
        int? ls = null;
        // Per-level override records (`\lfolevel` groups in level order): an
        // overridden start and/or an overriding format (embedded `\listlevel`
        // with its own number text).
        int levelIndex = 0;
        var starts = new ulong?[ListLevels];
        var markers = new (bool Present, MarkerKind? Marker)[ListLevels];
        var texts = new (byte[] Text, byte[] Numbers, bool Legal)?[ListLevels];
        var collector = new LevelTextCollector();

        void Flush()
        {
            int? lsN = ls;
            int? idN = listId;
            ls = null;
            listId = null;
            if (lsN is { } lsValue && idN is { } id)
            {
                var def = byListId.TryGetValue(id, out var found) ? found.Clone() : new ListDef();
                for (int level = 0; level < ListLevels; level++)
                {
                    if (markers[level].Present) def.Levels[level].Marker = markers[level].Marker;
                    if (starts[level] is { } s) def.Levels[level].Start = s;
                    if (texts[level] is { } t && def.Levels[level].Marker is { } m && m.Ordered())
                        def.Levels[level].Pattern = new NumberPattern { Text = BuildPattern(t.Text, t.Numbers, enc), Legal = t.Legal };
                }
                lists[lsValue] = def;
            }
            Array.Clear(starts);
            Array.Clear(markers);
            Array.Clear(texts);
        }

        while (lexer.NextToken() is { } token)
        {
            switch (token)
            {
                case Token.Open:
                    depth++;
                    break;
                case Token.Close:
                    collector.Active = null;
                    if (lfoDepth == depth)
                    {
                        lfoDepth = null;
                        if (levelIndex < ListLevels && collector.Text.Count > 0)
                            texts[levelIndex] = ([.. collector.Text], [.. collector.Numbers], collector.Legal);
                        collector = new LevelTextCollector();
                        levelIndex++;
                    }
                    if (overDepth == depth)
                    {
                        Flush();
                        levelIndex = 0;
                        overDepth = null;
                    }
                    depth = Math.Max(depth - 1, 0);
                    break;
                case Token.Word w:
                    switch (w.Name)
                    {
                        case "listoverride":
                            // A previous override group left unclosed still counts.
                            Flush();
                            overDepth = depth;
                            levelIndex = 0;
                            break;
                        case "listid" when overDepth is not null:
                            listId = w.Param;
                            break;
                        case "ls" when overDepth is not null:
                            ls = w.Param;
                            break;
                        case "lfolevel":
                            lfoDepth = depth;
                            collector = new LevelTextCollector();
                            break;
                        case "levelstartat" when lfoDepth is not null:
                            if (levelIndex < ListLevels && w.Param is { } start)
                                starts[levelIndex] = (ulong)Math.Max(start, 0);
                            break;
                        case "levelnfc" or "levelnfcn" when lfoDepth is not null:
                            if (levelIndex < ListLevels)
                                markers[levelIndex] = (true, MarkerForNfc(w.Param ?? 0));
                            break;
                        case "leveltext" when lfoDepth is not null:
                            collector.Active = true;
                            break;
                        case "levelnumbers" when lfoDepth is not null:
                            collector.Active = false;
                            break;
                        case "levellegal" when lfoDepth is not null:
                            collector.Legal = w.Param != 0;
                            break;
                    }
                    break;
                case Token.Hex h:
                    collector.Byte(h.Value);
                    break;
                case Token.RawByte rb:
                    collector.Byte(rb.Value);
                    break;
            }
        }
        Flush();
    }

    /// MS-OSHARED numbering formats -> marker kinds. null = no number.
    internal static MarkerKind? MarkerForNfc(int nfc) => nfc switch
    {
        0 => MarkerKind.Decimal,
        1 => MarkerKind.UpperRoman,
        2 => MarkerKind.LowerRoman,
        3 => MarkerKind.UpperAlpha,
        4 => MarkerKind.LowerAlpha,
        23 => MarkerKind.Bullet,
        255 => null,
        _ => MarkerKind.Decimal,
    };

    /// `\fcharsetN` -> encoding.
    internal static Encoding CharsetDescription(int charset, Encoding defaultEncoding) => charset switch
    {
        0 or 1 => defaultEncoding,
        128 => CodePages.Get(932),
        129 => CodePages.Get(949),
        134 => CodePages.Get(936),
        136 => CodePages.Get(950),
        161 => CodePages.Get(1253),
        162 => CodePages.Get(1254),
        163 => CodePages.Get(1258),
        177 => CodePages.Get(1255),
        >= 178 and <= 180 => CodePages.Get(1256),
        186 => CodePages.Get(1257),
        204 => CodePages.Get(1251),
        222 => CodePages.Get(874),
        238 => CodePages.Get(1250),
        _ => defaultEncoding,
    };

    public static Encoding CodepageEncoding(int cp) => CodePages.CodepageEncoding(cp);
}

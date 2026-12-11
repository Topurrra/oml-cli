using System.Runtime.InteropServices;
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

    public static Prelude ParsePrelude(PreludeScan scan, Encoding defaultEncoding)
    {
        var prelude = new Prelude();
        foreach (var group in scan.Fonttbl)
            ParseFonttbl(group, prelude.Fonts, defaultEncoding);
        foreach (var group in scan.Stylesheet)
            ParseStylesheet(group, prelude.Styles, defaultEncoding);
        var byListId = new Dictionary<int, ListDef>();
        foreach (var group in scan.Listtable)
            ParseListtable(group, byListId, defaultEncoding);
        foreach (var group in scan.Listoverridetable)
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
        while (lexer.NextFast(out var tok))
        {
            if (tok.Kind != RtfTokKind.Word) continue;
            switch (tok.WordName)
            {
                case "f":
                    current = tok.HasParam ? tok.Param : null;
                    break;
                case "fcharset":
                    if (current is { } f && tok.HasParam)
                        fonts[f] = CharsetDescription(tok.Param, defaultEncoding);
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
        while (lexer.NextFast(out var tok))
        {
            switch (tok.Kind)
            {
                case RtfTokKind.Open:
                    depth++;
                    break;
                case RtfTokKind.Close:
                    if (depth == 1 && currentId is { } id)
                    {
                        string text = enc.GetString(CollectionsMarshal.AsSpan(name));
                        currentDef = currentDef with { Block = BlockStyles.FromStyleName(text.TrimEnd(';')) };
                        raw[id] = (currentDef, currentBase);
                        currentId = null;
                    }
                    name.Clear();
                    depth = Math.Max(depth - 1, 0);
                    break;
                case RtfTokKind.Hex when depth == 1 && currentId is not null:
                case RtfTokKind.RawByte when depth == 1 && currentId is not null:
                    name.Add(tok.ByteVal);
                    break;
                case RtfTokKind.Word:
                    switch (tok.WordName)
                    {
                        case "s":
                            currentId = tok.HasParam ? tok.Param : 0;
                            currentDef = default;
                            currentBase = null;
                            name.Clear();
                            break;
                        case "sbasedon":
                            if (currentId is not null)
                                currentBase = tok.HasParam && tok.Param != NullStyle ? tok.Param : null;
                            break;
                        case "outlinelevel":
                            if (currentId is not null && tok.HasParam && tok.Param >= 0 && tok.Param < 9)
                                currentDef = currentDef with { Outline = (byte)(tok.Param + 1) };
                            break;
                        case "b":
                            if (currentId is not null)
                                currentDef = currentDef with
                                {
                                    Delta = currentDef.Delta with { Bold = !tok.HasParam || tok.Param != 0 }
                                };
                            break;
                        case "i":
                            if (currentId is not null)
                                currentDef = currentDef with
                                {
                                    Delta = currentDef.Delta with { Italic = !tok.HasParam || tok.Param != 0 }
                                };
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
        while (lexer.NextFast(out var tok))
        {
            switch (tok.Kind)
            {
                case RtfTokKind.Open:
                    depth++;
                    break;
                case RtfTokKind.Close:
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
                case RtfTokKind.Word:
                    switch (tok.WordName)
                    {
                        case "list":
                            listDepth = depth;
                            listId = null;
                            levels = ListDef.NewLevels();
                            levelIndex = 0;
                            break;
                        case "listid":
                            if (listDepth is not null) listId = tok.HasParam ? tok.Param : null;
                            break;
                        case "listlevel":
                            inLevel = true;
                            collector = new LevelTextCollector();
                            break;
                        case "levelnfc" or "levelnfcn":
                            if (inLevel && levelIndex < ListLevels)
                                levels[levelIndex].Marker = MarkerForNfc(tok.HasParam ? tok.Param : 0);
                            break;
                        case "levelstartat":
                            if (inLevel && levelIndex < ListLevels && tok.HasParam)
                                levels[levelIndex].Start = (ulong)Math.Max(tok.Param, 0);
                            break;
                        case "leveltext" when inLevel:
                            collector.Active = true;
                            break;
                        case "levelnumbers" when inLevel:
                            collector.Active = false;
                            break;
                        case "levellegal" when inLevel:
                            collector.Legal = !tok.HasParam || tok.Param != 0;
                            break;
                    }
                    break;
                case RtfTokKind.Hex:
                case RtfTokKind.RawByte:
                    collector.Byte(tok.ByteVal);
                    break;
            }
        }
    }

    private static void ParseOverrides(
        byte[] group, Dictionary<int, ListDef> byListId, Dictionary<int, ListDef> lists, Encoding enc)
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
                        def.Levels[level].Pattern = new NumberPattern
                        {
                            Text = BuildPattern(t.Text, t.Numbers, enc),
                            Legal = t.Legal
                        };
                }
                lists[lsValue] = def;
            }
            Array.Clear(starts);
            Array.Clear(markers);
            Array.Clear(texts);
        }

        while (lexer.NextFast(out var tok))
        {
            switch (tok.Kind)
            {
                case RtfTokKind.Open:
                    depth++;
                    break;
                case RtfTokKind.Close:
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
                case RtfTokKind.Word:
                    switch (tok.WordName)
                    {
                        case "listoverride":
                            // A previous override group left unclosed still counts.
                            Flush();
                            overDepth = depth;
                            levelIndex = 0;
                            break;
                        case "listid" when overDepth is not null:
                            listId = tok.HasParam ? tok.Param : null;
                            break;
                        case "ls" when overDepth is not null:
                            ls = tok.HasParam ? tok.Param : null;
                            break;
                        case "lfolevel":
                            lfoDepth = depth;
                            collector = new LevelTextCollector();
                            break;
                        case "levelstartat" when lfoDepth is not null:
                            if (levelIndex < ListLevels && tok.HasParam)
                                starts[levelIndex] = (ulong)Math.Max(tok.Param, 0);
                            break;
                        case "levelnfc" or "levelnfcn" when lfoDepth is not null:
                            if (levelIndex < ListLevels)
                                markers[levelIndex] = (true, MarkerForNfc(tok.HasParam ? tok.Param : 0));
                            break;
                        case "leveltext" when lfoDepth is not null:
                            collector.Active = true;
                            break;
                        case "levelnumbers" when lfoDepth is not null:
                            collector.Active = false;
                            break;
                        case "levellegal" when lfoDepth is not null:
                            collector.Legal = !tok.HasParam || tok.Param != 0;
                            break;
                    }
                    break;
                case RtfTokKind.Hex:
                case RtfTokKind.RawByte:
                    collector.Byte(tok.ByteVal);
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

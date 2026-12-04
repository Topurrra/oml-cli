using OmlDoc.Shared;

namespace OmlDoc.Formats.Ppt;

internal readonly record struct ParaProps(int Count, ushort Depth, bool? Bullet);

/// Character-run exception: each property is tri-state - null inherits the
/// master's per-level default.
internal readonly record struct CharProps(int Count, bool? Bold, bool? Italic);

/// One indent level's defaults from a TxMasterStyleAtom, tri-state.
internal readonly record struct MasterLevel(bool? Bullet, bool? Bold, bool? Italic);

internal sealed class StyleRuns
{
    public readonly List<ParaProps> Paragraphs = [];
    public readonly List<CharProps> Chars = [];
}

/// StyleTextPropAtom and TxMasterStyleAtom parsing: paragraph and character
/// formatting runs keyed by text range, per MS-PPT's TextPFException /
/// TextCFException layouts. Parsing is defensive - a malformed exception
/// aborts styling for that atom (logged), never the text.
internal static class StyleText
{
    public static StyleRuns ParseStyleText(byte[] data, int offset, int length, int textUtf16Len)
    {
        var runs = new StyleRuns();
        int end = offset + length;
        int pos = offset;

        // Paragraph runs cover textUtf16Len + 1 (the implicit final paragraph mark).
        int covered = 0;
        while (covered <= textUtf16Len)
        {
            if (pos + 6 > end) break;
            uint rawCount = BitConverter.ToUInt32(data, pos);
            ushort depth = BitConverter.ToUInt16(data, pos + 4);
            pos += 6;
            if (!TryParsePfException(data, pos, end, out bool? bullet, out int next))
            {
                Log.Debug("unparseable paragraph style run; keeping styling parsed so far");
                return runs;
            }
            pos = next;
            int count = rawCount > int.MaxValue ? int.MaxValue : (int)rawCount;
            runs.Paragraphs.Add(new ParaProps(count, depth, bullet));
            covered = covered > int.MaxValue - count ? int.MaxValue : covered + count;
            if (count == 0) break;
        }

        covered = 0;
        while (covered <= textUtf16Len)
        {
            if (pos + 4 > end) break;
            uint rawCount = BitConverter.ToUInt32(data, pos);
            pos += 4;
            if (!TryParseCfException(data, pos, end, out bool? bold, out bool? italic, out int next))
            {
                Log.Debug("unparseable character style run; dropping remaining styling");
                break;
            }
            pos = next;
            int count = rawCount > int.MaxValue ? int.MaxValue : (int)rawCount;
            runs.Chars.Add(new CharProps(count, bold, italic));
            covered = covered > int.MaxValue - count ? int.MaxValue : covered + count;
            if (count == 0) break;
        }

        return runs;
    }

    public static List<MasterLevel> ParseMasterStyle(byte[] data, int offset, int length, ushort instance)
    {
        var output = new List<MasterLevel>();
        if (length < 2) return output;
        int end = offset + length;
        int levels = Math.Min((int)BitConverter.ToUInt16(data, offset), 10);
        int pos = offset + 2;

        for (int i = 0; i < levels; i++)
        {
            // Levels for body-family text types carry a leading depth field in
            // format version >= 9 atoms; instances >= 5 always do.
            if (instance >= 5) pos += 2;
            if (!TryParsePfException(data, pos, end, out bool? bullet, out int nextPf)) break;
            pos = nextPf;
            if (!TryParseCfException(data, pos, end, out bool? bold, out bool? italic, out int nextCf)) break;
            pos = nextCf;
            output.Add(new MasterLevel(bullet, bold, italic));
        }
        return output;
    }

    private static bool TryParsePfException(byte[] data, int pos, int end, out bool? bullet, out int next)
    {
        bullet = null;
        next = pos;
        if (pos + 4 > end) return false;
        uint mask = BitConverter.ToUInt32(data, pos);
        pos += 4;

        // masks.bulletFlags: any of hasBullet/bulletHasFont/bulletHasColor/
        // bulletHasSize present -> a 16-bit bulletFlags field. The fHasBullet
        // value is specified only when masks.hasBullet itself is set.
        if ((mask & 0x000F) != 0)
        {
            if (pos + 2 > end) return false;
            ushort flags = BitConverter.ToUInt16(data, pos);
            if ((mask & 0x0001) != 0) bullet = (flags & 0x0001) != 0;
            pos += 2;
        }
        if ((mask & 0x0080) != 0) pos += 2; // bulletChar
        if ((mask & 0x0010) != 0) pos += 2; // bulletFontRef
        if ((mask & 0x0040) != 0) pos += 2; // bulletSize
        if ((mask & 0x0020) != 0) pos += 4; // bulletColor
        if ((mask & 0x0800) != 0) pos += 2; // textAlignment
        if ((mask & 0x1000) != 0) pos += 2; // lineSpacing
        if ((mask & 0x2000) != 0) pos += 2; // spaceBefore
        if ((mask & 0x4000) != 0) pos += 2; // spaceAfter
        if ((mask & 0x0100) != 0) pos += 2; // leftMargin
        if ((mask & 0x0400) != 0) pos += 2; // indent
        if ((mask & 0x8000) != 0) pos += 2; // defaultTabSize
        if ((mask & 0x0010_0000) != 0)
        {
            if (pos + 2 > end) return false;
            int count = BitConverter.ToUInt16(data, pos);
            pos += 2 + count * 4;
        }
        if ((mask & 0x0001_0000) != 0) pos += 2; // fontAlign
        if ((mask & 0x000E_0000) != 0) pos += 2; // wrapFlags
        if ((mask & 0x0020_0000) != 0) pos += 2; // textDirection

        if (pos > end) return false;
        next = pos;
        return true;
    }

    private static bool TryParseCfException(
        byte[] data, int pos, int end, out bool? bold, out bool? italic, out int next)
    {
        bold = null;
        italic = null;
        next = pos;
        if (pos + 4 > end) return false;
        uint mask = BitConverter.ToUInt32(data, pos);
        pos += 4;

        if ((mask & 0xFFFF) != 0)
        {
            if (pos + 2 > end) return false;
            ushort style = BitConverter.ToUInt16(data, pos);
            if ((mask & 0x0001) != 0) bold = (style & 0x0001) != 0;
            if ((mask & 0x0002) != 0) italic = (style & 0x0002) != 0;
            pos += 2;
        }
        if ((mask & 0x0001_0000) != 0) pos += 2; // fontRef
        if ((mask & 0x0020_0000) != 0) pos += 2; // oldEAFontRef
        if ((mask & 0x0040_0000) != 0) pos += 2; // ansiFontRef
        if ((mask & 0x0080_0000) != 0) pos += 2; // symbolFontRef
        if ((mask & 0x0002_0000) != 0) pos += 2; // size
        if ((mask & 0x0004_0000) != 0) pos += 4; // color
        if ((mask & 0x0008_0000) != 0) pos += 2; // position

        if (pos > end) return false;
        next = pos;
        return true;
    }
}

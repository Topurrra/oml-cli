using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Doc;

/// Word binary list tables: `PlfLst` (list definitions with per-level
/// formats) and `PlfLfo` (list format overrides referenced by `sprmPIlfo`),
/// resolved per [MS-DOC]: each list keeps its identity (`lsid`) so numbering
/// state is shared by every LFO referencing the same list, levels keep their
/// restart limits (`fNoRestart`/`ilvlRestartLim`), LFOLVL start-at overrides
/// apply when their LFO is first used, and the number text (`xst` with
/// `rgbxchNums` placeholders) is preserved for composite markers.
internal sealed class LevelDef
{
    public MarkerKind? Marker = MarkerKind.Bullet;
    public ulong Start = 1;
    /// Restart rule, as in WordprocessingML `lvlRestart`: null = restart
    /// after any more significant level (`fNoRestart` clear), 0 = never
    /// restart, n = restart when a level with ilvl &lt; n is used.
    public uint? Restart;
    /// The level's number text (`xst` with `rgbxchNums` placeholders and
    /// LVLF `fLegal`); empty for bullets and malformed levels.
    public NumberPattern Pattern = new();

    public LevelDef Clone() => new() { Marker = Marker, Start = Start, Restart = Restart, Pattern = Pattern };
}

internal sealed class ListDef
{
    /// List identity: numbering state is keyed by this, not the ilfo, so
    /// every override referencing the same list continues its sequence.
    public uint Lsid;
    public LevelDef[] Levels = NewLevels();
    /// LFOLVL start-at overrides; each restarts the shared sequence at its
    /// value when this LFO is first used at that level.
    public ulong?[] StartOverride = new ulong?[Lists.Levels];

    public static LevelDef[] NewLevels()
    {
        var levels = new LevelDef[Lists.Levels];
        for (int i = 0; i < levels.Length; i++) levels[i] = new LevelDef();
        return levels;
    }

    /// Fallback definition for an ilfo with no parsed list behind it; the
    /// synthetic identity keeps it distinct from every real `lsid`.
    public static ListDef Unknown(ushort ilfo) => new() { Lsid = uint.MaxValue ^ ilfo };

    /// A definition for one LFO: the shared levels are copied so a start-at
    /// override on one override never leaks into another referencing the same list.
    public static ListDef FromLevels(uint lsid, LevelDef[] levels)
    {
        var copy = new LevelDef[levels.Length];
        for (int i = 0; i < levels.Length; i++) copy[i] = levels[i].Clone();
        return new ListDef { Lsid = lsid, Levels = copy };
    }
}

internal sealed class Lists
{
    public const int Levels = 9;

    /// 1-based ilfo -> resolved definition.
    private readonly Dictionary<ushort, ListDef> _byIlfo = [];

    public ListDef? Get(ushort ilfo) => _byIlfo.TryGetValue(ilfo, out var def) ? def : null;

    /// FIB offsets (Word 97+): fcPlfLst/lcbPlfLst at 0x2E2, fcPlfLfo at 0x2EA.
    public static Lists Parse(byte[] wordDoc, byte[] table)
    {
        long lstFc = Binary.GetU32(wordDoc, 0x2E2) ?? 0;
        long lstLcb = Binary.GetU32(wordDoc, 0x2E6) ?? 0;
        long lfoFc = Binary.GetU32(wordDoc, 0x2EA) ?? 0;
        long lfoLcb = Binary.GetU32(wordDoc, 0x2EE) ?? 0;

        var lists = new Lists();
        if (lstLcb == 0) return lists;
        // lcbPlfLst covers only the LSTF array; each list's LVL structures
        // follow it in the table stream, uncounted.
        var byLsid = ParsePlfLst(table, lstFc, lstLcb);
        if (lfoFc > table.Length || lfoLcb > table.Length - lfoFc) return lists;
        byte[] plfLfo = table[(int)lfoFc..(int)(lfoFc + lfoLcb)];
        ParsePlfLfo(plfLfo, byLsid, lists);
        return lists;
    }

    private const int LstfSize = 28;

    private static Dictionary<uint, LevelDef[]> ParsePlfLst(byte[] table, long fc, long lcb)
    {
        var output = new Dictionary<uint, LevelDef[]>();
        if (fc > table.Length) return output;
        byte[] plf = table[(int)fc..];
        if (Binary.GetU16(plf, 0) is not { } count16) return output;
        int count = count16;
        var lstfs = new List<(uint Lsid, bool Simple)>(count);
        int pos = 2;
        for (int i = 0; i < count; i++)
        {
            if (pos > plf.Length || LstfSize > plf.Length - pos) return output;
            byte[] record = plf[pos..(pos + LstfSize)];
            if (Binary.GetU32(record, 0) is not { } lsid) return output;
            bool simple = (record[26] & 0x01) != 0;
            lstfs.Add((lsid, simple));
            pos += LstfSize;
        }
        // The LVL array begins where lcbPlfLst ends, still relative to `plf`.
        if (lcb > plf.Length) return output;
        pos = (int)lcb;
        foreach (var (lsid, simple) in lstfs)
        {
            int nLevels = simple ? 1 : Levels;
            var levels = ListDef.NewLevels();
            for (int slot = 0; slot < nLevels; slot++)
            {
                if (ParseLvl(plf, pos) is not { } parsed) return output;
                levels[slot] = parsed.Def;
                pos = parsed.Next;
            }
            if (simple)
            {
                // A simple list applies its single level everywhere.
                var def = levels[0];
                for (int i = 0; i < Levels; i++) levels[i] = def.Clone();
            }
            output[lsid] = levels;
        }
        return output;
    }

    /// One LVL: an LVLF header, then PAPX and CHPX grpprls, then the number text.
    internal static (LevelDef Def, int Next)? ParseLvl(byte[] plf, int pos)
    {
        const int lvlfSize = 28;
        if (pos > plf.Length || lvlfSize > plf.Length - pos) return null;
        byte[] record = plf[pos..];
        byte[] header = record[..lvlfSize];
        if (Binary.GetU32(header, 0) is not { } start32) return null;
        byte nfc = header[4];
        byte flags = header[5];
        bool legal = (flags & 0x04) != 0;
        bool noRestart = (flags & 0x08) != 0;
        // rgbxchNums: one-based offsets of number placeholders within xst,
        // zero-terminated unless full.
        var placeholderOffsets = new List<byte>();
        for (int i = 6; i < 15 && header[i] != 0; i++) placeholderOffsets.Add(header[i]);
        byte restartLim = header[26];
        int cbPapx = header[25];
        int cbChpx = header[24];
        int next = lvlfSize + cbPapx + cbChpx;
        if (Binary.GetU16(record, next) is not { } xchCount16) return null;
        int xchCount = xchCount16;
        next += 2;
        var marker = MarkerForNfc(nfc);
        var text = new List<NumberText>();
        if (marker is { } kind && kind.Ordered())
        {
            for (int i = 0; i < xchCount; i++)
            {
                if (Binary.GetU16(record, i * 2 + next) is not { } ch) return null;
                if (ch <= 0x08 && placeholderOffsets.Contains(unchecked((byte)(i + 1))))
                {
                    text.Add(new NumberText.Level((byte)ch));
                }
                else if (!char.IsSurrogate((char)ch) && !char.IsControl((char)ch))
                {
                    char c = (char)ch;
                    if (text.Count > 0 && text[^1] is NumberText.Literal lit)
                        text[^1] = new NumberText.Literal(lit.Text + c);
                    else
                        text.Add(new NumberText.Literal(c.ToString()));
                }
            }
        }
        next += xchCount * 2;
        uint? restart = noRestart ? restartLim : null;
        var def = new LevelDef
        {
            Marker = marker,
            Start = start32,
            Restart = restart,
            Pattern = new NumberPattern { Text = text, Legal = legal },
        };
        return (def, pos + next);
    }

    private const int LfoSize = 16;

    private static void ParsePlfLfo(byte[] plf, Dictionary<uint, LevelDef[]> byLsid, Lists lists)
    {
        if (Binary.GetU32(plf, 0) is not { } count32) return;
        long count = count32;
        var lfos = new List<(uint Lsid, int Clfolvl)>();
        int pos = 4;
        for (long i = 0; i < count; i++)
        {
            if (pos > plf.Length || LfoSize > plf.Length - pos) return;
            byte[] record = plf[pos..(pos + LfoSize)];
            if (Binary.GetU32(record, 0) is not { } lsid) return;
            lfos.Add((lsid, record[12]));
            pos += LfoSize;
        }
        for (int i = 0; i < lfos.Count; i++)
        {
            var (lsid, clfolvl) = lfos[i];
            ushort ilfo = (ushort)(i + 1);
            var def = byLsid.TryGetValue(lsid, out var levels)
                ? ListDef.FromLevels(lsid, levels)
                : ListDef.Unknown(ilfo);
            for (int k = 0; k < clfolvl; k++)
            {
                if (pos > plf.Length || 8 > plf.Length - pos) break;
                byte[] overrideRecord = plf[pos..(pos + 8)];
                if (Binary.GetU32(overrideRecord, 0) is not { } startAt) break;
                byte bits = overrideRecord[4];
                int ilvl = bits & 0x0F;
                bool fStartAt = (bits & 0x10) != 0;
                bool fFormatting = (bits & 0x20) != 0;
                pos += 8;
                if (fFormatting)
                {
                    // The override embeds a full LVL; its own start wins.
                    if (ParseLvl(plf, pos) is not { } parsed) break;
                    if (ilvl < Levels)
                    {
                        if (fStartAt) def.StartOverride[ilvl] = parsed.Def.Start;
                        def.Levels[ilvl] = parsed.Def;
                    }
                    pos = parsed.Next;
                }
                else if (fStartAt && ilvl < Levels)
                {
                    def.Levels[ilvl].Start = startAt;
                    def.StartOverride[ilvl] = startAt;
                }
            }
            lists._byIlfo[ilfo] = def;
        }
    }

    /// MS-OSHARED numbering format codes.
    private static MarkerKind? MarkerForNfc(byte nfc) => nfc switch
    {
        0 => (MarkerKind?)MarkerKind.Decimal,
        1 => MarkerKind.UpperRoman,
        2 => MarkerKind.LowerRoman,
        3 => MarkerKind.UpperAlpha,
        4 => MarkerKind.LowerAlpha,
        23 => MarkerKind.Bullet,
        0xFF => null,
        _ => MarkerKind.Decimal,
    };
}

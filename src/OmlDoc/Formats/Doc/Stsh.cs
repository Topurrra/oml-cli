using System.Text;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Doc;

/// Full STSH (style sheet) parsing per MS-DOC: STD records with their
/// `istdBase` inheritance chains and UPX formatting payloads, resolved into
/// effective per-style character formatting and paragraph properties.
internal static class Stsh
{
    internal const ushort IstdNil = 0x0FFF;

    public static Stylesheet Parse(byte[] wordDoc, byte[] table)
    {
        var sheet = new Stylesheet();
        if (Binary.GetU32(wordDoc, 0xA2) is not { } fcRaw) return sheet;
        if (Binary.GetU32(wordDoc, 0xA6) is not { } lcbRaw) return sheet;
        long fc = fcRaw, lcb = lcbRaw;
        if (fc > table.Length || lcb > table.Length - fc) return sheet;
        byte[] stsh = table[(int)fc..(int)(fc + lcb)];
        if (Binary.GetU16(stsh, 0) is not { } cbStshi) return sheet;
        if (Binary.GetU16(stsh, 2) is not { } cstd) return sheet;
        if (Binary.GetU16(stsh, 4) is not { } cbStdBase) return sheet;

        var stds = new Dictionary<ushort, Std>();
        int pos = 2 + cbStshi;
        for (int istd = 0; istd < cstd; istd++)
        {
            if (Binary.GetU16(stsh, pos) is not { } cbStd) break;
            pos += 2;
            if (cbStd == 0) continue;
            if (cbStd > stsh.Length - pos) break;
            byte[] record = stsh[pos..(pos + cbStd)];
            pos += cbStd;
            if (ParseStd(record, cbStdBase) is { } std) stds[(ushort)istd] = std;
        }

        var memo = new Dictionary<ushort, ResolvedStyle>();
        foreach (ushort istd in stds.Keys) sheet.Set(istd, Resolve(istd, stds, memo));
        return sheet;
    }

    private static Std? ParseStd(byte[] record, int cbStdBase)
    {
        if (Binary.GetU16(record, 0) is not { } first) return null;
        ushort sti = (ushort)(first & 0x0FFF);
        if (Binary.GetU16(record, 2) is not { } second) return null;
        int sgc = second & 0x000F; // 1 = paragraph, 2 = character
        ushort istdBase = (ushort)((second >> 4) & 0x0FFF);
        int cupx = Binary.GetU16(record, 4) is { } c ? c & 0x000F : 0;

        // The name (Xstz) follows the fixed STDF area; UPX payloads follow the
        // name, each 2-byte aligned relative to the record start.
        int nameOff = System.Math.Max(cbStdBase, 10);
        if (Binary.GetU16(record, nameOff) is not { } nameLen) return null;
        // Unicode name: length prefix + UTF-16 chars + terminator.
        int nameBytes = nameLen * 2;
        byte[] nameRaw = nameOff + 2 <= record.Length && nameBytes <= record.Length - nameOff - 2
            ? record[(nameOff + 2)..(nameOff + 2 + nameBytes)]
            : [];
        string name = Encoding.Unicode.GetString(nameRaw);
        int upxPos = nameOff + 4 + nameBytes;

        var upx = new List<byte[]>();
        for (int i = 0; i < cupx; i++)
        {
            if (upxPos % 2 == 1) upxPos++;
            if (Binary.GetU16(record, upxPos) is not { } cb) return null;
            int start = upxPos + 2;
            if (cb > record.Length - start) return null;
            upx.Add(record[start..(start + cb)]);
            upxPos = start + cb;
        }

        bool isParagraph = sgc == 1;
        byte[] upxPapx = [];
        byte[] upxChpx = [];
        if (isParagraph)
        {
            if (upx.Count > 0) upxPapx = upx[0];
            if (upx.Count > 1) upxChpx = upx[1];
        }
        else if (upx.Count > 0)
        {
            upxChpx = upx[0];
        }
        return new Std
        {
            Sti = sti,
            IstdBase = istdBase,
            Block = BlockStyles.FromStyleName(name),
            UpxPapx = upxPapx,
            UpxChpx = upxChpx,
            IsParagraph = isParagraph,
        };
    }

    /// Resolve one style's `istdBase` chain, memoized across styles. Cycles
    /// (self-referencing bases exist in corrupt files) are cut by a visited set
    /// and resolve from their acyclic prefix; valid chains of any depth resolve
    /// fully.
    internal static ResolvedStyle Resolve(
        ushort istd, Dictionary<ushort, Std> stds, Dictionary<ushort, ResolvedStyle> memo)
    {
        if (memo.TryGetValue(istd, out var hit)) return hit.Clone();
        // Walk root-ward collecting the unresolved suffix of the chain.
        var chain = new List<ushort>();
        var visiting = new HashSet<ushort>();
        var resolved = new ResolvedStyle();
        ushort? cursor = istd;
        while (cursor is { } cur)
        {
            if (memo.TryGetValue(cur, out var cached))
            {
                resolved = cached.Clone();
                break;
            }
            if (!visiting.Add(cur))
            {
                Log.Warn($"style istdBase cycle at istd {cur}");
                break;
            }
            if (!stds.TryGetValue(cur, out var std)) break;
            chain.Add(cur);
            cursor = std.IstdBase != IstdNil && std.IstdBase != cur ? std.IstdBase : null;
        }
        // Apply the chain root-to-leaf over the resolved base.
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            ushort cur = chain[i];
            var std = stds[cur];
            if (std.IsParagraph && std.UpxPapx.Length >= 2)
            {
                // The paragraph UPX starts with the style's own istd.
                var delta = new PapDelta();
                Sprm.ApplyPapSprms(std.UpxPapx[2..], [], delta);
                resolved.Pap = resolved.Pap.Merge(delta);
            }
            resolved.Chp = Sprm.ApplyStyleChpx(std.UpxChpx, resolved.Chp);
            if (std.Sti is >= 1 and <= 9) resolved.Heading = (byte)std.Sti;
            resolved.Block = std.Block ?? resolved.Block;
            memo[cur] = resolved.Clone();
        }
        return resolved;
    }

    internal sealed class Std
    {
        public ushort Sti;
        public ushort IstdBase;
        /// The block container this style's name designates.
        public BlockStyle? Block;
        /// Paragraph style: (papx grpprl incl. leading istd, chpx grpprl);
        /// character style: (empty, chpx grpprl).
        public byte[] UpxPapx = [];
        public byte[] UpxChpx = [];
        public bool IsParagraph;
    }
}

internal sealed class ResolvedStyle
{
    /// Effective character formatting of the chain.
    public Style Chp;
    /// Effective paragraph properties of the chain.
    public PapDelta Pap = new();
    /// Heading level for built-in `heading N` styles.
    public byte? Heading;
    /// The block container the style's name designates.
    public BlockStyle? Block;

    public ResolvedStyle Clone() => new() { Chp = Chp, Pap = Pap.Clone(), Heading = Heading, Block = Block };
}

internal sealed class Stylesheet
{
    private readonly Dictionary<ushort, ResolvedStyle> _resolved = [];
    /// Returned for unknown istds so `Get` never allocates.
    private readonly ResolvedStyle _default = new();

    public ResolvedStyle Get(ushort istd) => _resolved.TryGetValue(istd, out var s) ? s : _default;

    public void Set(ushort istd, ResolvedStyle style) => _resolved[istd] = style;
}

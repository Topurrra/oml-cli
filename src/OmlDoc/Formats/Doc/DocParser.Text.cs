using System.Text;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Doc;

internal static partial class DocParser
{
    private static TextStream ExtractText(byte[] wordDoc, List<Piece> pieces, long totalCp, Encoding encoding)
    {
        var text = new TextStream();
        long cp = 0;
        for (int pieceIdx = 0; pieceIdx < pieces.Count; pieceIdx++)
        {
            var piece = pieces[pieceIdx];
            if (cp >= totalCp) break;
            long len = System.Math.Max(0, (long)piece.CpEnd - piece.CpStart);
            len = System.Math.Min(len, totalCp - cp);
            if (piece.Compressed)
            {
                if (piece.Fc > wordDoc.Length || len > wordDoc.Length - piece.Fc) continue;
                byte[] bytes = wordDoc[(int)piece.Fc..(int)(piece.Fc + len)];
                // Byte-accurate accounting: in a compressed piece each CP is one
                // byte, so a double-byte character occupies two CPs and its FC is
                // the lead byte's. Each sequence decodes in isolation so a bad
                // one cannot desynchronize the char/CP/FC arrays.
                int i = 0;
                while (i < bytes.Length)
                {
                    int seq = IsLeadByte(encoding, bytes[i]) && i + 1 < bytes.Length ? 2 : 1;
                    string s = encoding.GetString(bytes, i, seq);
                    foreach (var rune in s.EnumerateRunes())
                    {
                        text.Chars.Add(rune);
                        text.Fcs.Add(unchecked((uint)(piece.Fc + i)));
                        text.Cps.Add(unchecked((uint)cp));
                        text.PieceOf.Add(unchecked((uint)pieceIdx));
                    }
                    cp += seq;
                    i += seq;
                }
            }
            else
            {
                long byteLen = len * 2;
                if (piece.Fc > wordDoc.Length || byteLen > wordDoc.Length - piece.Fc) continue;
                byte[] bytes = wordDoc[(int)piece.Fc..(int)(piece.Fc + byteLen)];
                var units = Binary.Utf16leUnits(bytes).ToList();
                int unitIdx = 0;
                while (unitIdx < units.Count)
                {
                    char u = (char)units[unitIdx];
                    int width = 1;
                    Rune rune;
                    if (char.IsHighSurrogate(u) && unitIdx + 1 < units.Count
                        && char.IsLowSurrogate((char)units[unitIdx + 1]))
                    {
                        rune = new Rune(char.ConvertToUtf32(u, (char)units[unitIdx + 1]));
                        width = 2;
                    }
                    else
                    {
                        rune = char.IsSurrogate(u) ? new Rune(0xFFFD) : new Rune(u);
                    }
                    text.Chars.Add(rune);
                    text.Fcs.Add(unchecked((uint)(piece.Fc + unitIdx * 2)));
                    text.Cps.Add(unchecked((uint)cp));
                    text.PieceOf.Add(unchecked((uint)pieceIdx));
                    unitIdx += width;
                    cp += width;
                }
            }
        }
        return text;
    }

    private enum FkpKind
    {
        Chpx,
        Papx,
    }

    private sealed class RunProps
    {
        /// Raw CHPX grpprl (application depends on the style base).
        public byte[] Chpx = [];
        public ushort Istd;
        public PapDelta Pap = new();
    }

    private sealed class Run
    {
        public uint FcStart;
        public uint FcEnd;
        public RunProps Props = new();
    }

    private sealed class Runs
    {
        private readonly List<Run> _runs;

        public Runs(List<Run> runs) => _runs = runs.OrderBy(r => r.FcStart).ToList();

        public RunProps? Lookup(uint fc)
        {
            int lo = 0, hi = _runs.Count;
            while (lo < hi)
            {
                int mid = (int)(((long)lo + hi) / 2);
                if (_runs[mid].FcStart <= fc) lo = mid + 1;
                else hi = mid;
            }
            if (lo == 0) return null;
            var run = _runs[lo - 1];
            return fc < run.FcEnd ? run.Props : null;
        }
    }

    private static List<Run> ParseFkps(byte[] wordDoc, byte[] table, int fibOff, FkpKind kind, byte[] data)
    {
        var runs = new List<Run>();
        long fc = Binary.GetU32(wordDoc, fibOff) ?? 0;
        long lcb = Binary.GetU32(wordDoc, fibOff + 4) ?? 0;
        if (fc > table.Length || lcb > table.Length - fc) return runs;
        byte[] plc = table[(int)fc..(int)(fc + lcb)];
        if (plc.Length < 8) return runs;
        int n = (plc.Length - 4) / 8;
        for (int i = 0; i < n; i++)
        {
            if (Binary.GetU32(plc, (n + 1) * 4 + i * 4) is not { } pnRaw) continue;
            long pageOff = (pnRaw & 0x3F_FFFF) * 512;
            if (pageOff > wordDoc.Length - 512) continue;
            byte[] page = wordDoc[(int)pageOff..((int)pageOff + 512)];
            ParseFkpPage(page, kind, data, runs);
        }
        return runs;
    }

    private static void ParseFkpPage(byte[] page, FkpKind kind, byte[] data, List<Run> runs)
    {
        int count = page[511];
        if (count == 0) return;
        int entrySize = kind == FkpKind.Papx ? 13 : 1;
        for (int k = 0; k < count; k++)
        {
            if (Binary.GetU32(page, k * 4) is not { } fcStart) continue;
            if (Binary.GetU32(page, (k + 1) * 4) is not { } fcEnd) continue;
            int bOffsetPos = (count + 1) * 4 + k * entrySize;
            if (bOffsetPos >= page.Length) continue;
            byte bOffset = page[bOffsetPos];
            var props = new RunProps();
            if (bOffset != 0 && bOffset * 2 < page.Length)
            {
                int off = bOffset * 2;
                if (kind == FkpKind.Chpx)
                {
                    int cb = page[off];
                    if (cb <= page.Length - off - 1) props.Chpx = page[(off + 1)..(off + 1 + cb)];
                }
                else
                {
                    int cb = page[off];
                    // A zero first byte means the count is the *next* byte and
                    // counts words, not the usual odd byte count.
                    int start = cb == 0 ? off + 2 : off + 1;
                    int len = cb == 0 ? (off + 1 < page.Length ? page[off + 1] : 0) * 2 : cb * 2 - 1;
                    if (start <= page.Length && len <= page.Length - start)
                    {
                        byte[] grpprl = page[start..(start + len)];
                        if (grpprl.Length >= 2)
                        {
                            props.Istd = BitConverter.ToUInt16(grpprl, 0);
                            Sprm.ApplyPapSprms(grpprl[2..], data, props.Pap);
                        }
                    }
                }
            }
            runs.Add(new Run { FcStart = fcStart, FcEnd = fcEnd, Props = props });
        }
    }
}

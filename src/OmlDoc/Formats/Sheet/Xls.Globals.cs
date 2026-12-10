using System.Text;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Sheet;

internal static partial class Xls
{
    private sealed record BoundSheet(string Name, int Offset, bool Visible);

    private sealed class Globals
    {
        public bool Biff8;
        public bool Date1904;
        public Encoding Enc = CodePages.Get(1252);
        public List<string> Sst = [];
        public List<NumberFormat?> Xfs = [];
        public List<BoundSheet> Sheets = [];

        public NumberFormat? FormatAt(ushort ixfe) => ixfe < Xfs.Count ? Xfs[ixfe] : null;

        public string? ReadString(SegReader r, bool shortLen) =>
            Biff8 ? ReadBiff8String(r, shortLen, false) : ReadByteString(r, shortLen, Enc);
    }

    private static Globals ReadGlobals(byte[] data, ref ulong records)
    {
        if (RecordAt(data, 0) is not { } first)
        {
            throw ConvertException.Malformed("empty workbook stream");
        }
        if (first.Type != Bof)
        {
            throw ConvertException.Malformed("workbook stream does not start with a BOF record");
        }
        var globals = new Globals { Biff8 = Binary.GetU16(first.Body, 0) == 0x0600 };
        var formats = new Dictionary<uint, string>();
        var xfIfmts = new List<ushort>();
        int depth = 1;
        int pos = first.Next;
        while (NextRecord(data, pos, ref records) is { } rec)
        {
            pos = rec.Next;
            byte[] body = rec.Body;
            if (rec.Type == Bof)
            {
                depth++;
                continue;
            }
            if (rec.Type == EofRec)
            {
                if (depth == 1) break;
                depth--;
                continue;
            }
            // Chart and macro substreams nested in the globals are not read.
            if (depth > 1) continue;
            switch (rec.Type)
            {
                case Filepass:
                    throw ConvertException.Encrypted();
                case Codepage:
                {
                    if (Binary.GetU16(body, 0) is ushort cp) globals.Enc = CodePages.CodepageEncoding(cp);
                    break;
                }
                case Datemode:
                    globals.Date1904 = Binary.GetU16(body, 0) == 1;
                    break;
                case Boundsheet:
                {
                    if (ReadBoundsheet(body, globals) is { } sheet) globals.Sheets.Add(sheet);
                    break;
                }
                case FormatRec:
                {
                    if (Binary.GetU16(body, 0) is not ushort ifmt) continue;
                    var r = new SegReader([body[2..]]);
                    if (globals.ReadString(r, !globals.Biff8) is { } code) formats[ifmt] = code;
                    break;
                }
                case Xf:
                {
                    if (xfIfmts.Count <= ushort.MaxValue && Binary.GetU16(body, 2) is ushort ifmt)
                    {
                        xfIfmts.Add(ifmt);
                    }
                    break;
                }
                case Sst when globals.Biff8:
                {
                    var (segs, after) = Continued(data, body, pos, ref records);
                    globals.Sst = ReadSst(segs);
                    pos = after;
                    break;
                }
            }
        }
        var cache = new Dictionary<ushort, NumberFormat?>();
        foreach (ushort ifmt in xfIfmts)
        {
            if (!cache.TryGetValue(ifmt, out NumberFormat? fmt))
            {
                fmt = Xlsx.ResolveFormat(ifmt, formats);
                cache[ifmt] = fmt;
            }
            globals.Xfs.Add(fmt);
        }
        return globals;
    }

    private static BoundSheet? ReadBoundsheet(byte[] body, Globals globals)
    {
        if (Binary.GetU32(body, 0) is not uint offset) return null;
        if (body.Length < 6) return null;
        byte state = (byte)(body[4] & 0x03);
        // 0x06 is a VBA module, which has no worksheet substream to read.
        if (body[5] == 0x06) return null;
        var r = new SegReader([body[6..]]);
        if (globals.ReadString(r, true) is not { } name) return null;
        return new BoundSheet(Text.CleanText(name), unchecked((int)offset), state == 0);
    }

    private static List<string> ReadSst(List<byte[]> segs)
    {
        var r = new SegReader(segs);
        if (r.U32() is null) return [];
        if (r.U32() is not uint unique) return [];
        var outp = new List<string>();
        while (outp.Count < (long)unique)
        {
            if (ReadBiff8String(r, false, true) is not { } text)
            {
                Log.Debug($"shared string table truncated at entry {outp.Count}");
                break;
            }
            outp.Add(Text.CleanText(text));
        }
        return outp;
    }

    private static (uint Row, uint Col, ushort Ixfe)? CellRef(byte[] body)
    {
        if (Binary.GetU16(body, 0) is not ushort row) return null;
        if (Binary.GetU16(body, 2) is not ushort col) return null;
        if (Binary.GetU16(body, 4) is not ushort ixfe) return null;
        return col < MaxCols ? (row, col, ixfe) : null;
    }

    private static double? GetF64(byte[] body, int off) =>
        off >= 0 && off <= body.Length - 8 ? BitConverter.ToDouble(body, off) : null;

    private static void Put(Xlsx.SheetContent outp, uint row, uint col, string text)
    {
        if (text.Length != 0) outp.Cells[(row, col)] = text;
    }

    /// A string record's payload starts partway into the first segment; every
    /// CONTINUE after it is already pure string data.
    private static SegReader? StringReader(List<byte[]> segs, int skip)
    {
        if (segs.Count == 0) return null;
        byte[] head = segs[0];
        if (skip > head.Length) return null;
        var parts = new List<byte[]>(segs.Count) { head[skip..] };
        for (int i = 1; i < segs.Count; i++) parts.Add(segs[i]);
        return new SegReader(parts);
    }
}

// Legacy Excel (.xls): an OLE2 compound file carrying a BIFF record stream
// (MS-XLS). BIFF8 is the target; BIFF5/BIFF7 streams fall back to their
// byte-string record layouts rather than erroring. Number formats, grid
// materialization and date rendering are shared with the xlsx reader so all
// three containers convert identically.

using System.Text;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Sheet;

internal static class Xls
{
    private const ushort Bof = 0x0809;
    private const ushort EofRec = 0x000A;
    private const ushort Filepass = 0x002F;
    private const ushort Codepage = 0x0042;
    private const ushort Datemode = 0x0022;
    private const ushort Boundsheet = 0x0085;
    private const ushort Sst = 0x00FC;
    private const ushort ContinueRec = 0x003C;
    private const ushort FormatRec = 0x041E;
    private const ushort Xf = 0x00E0;
    private const ushort RowRec = 0x0208;
    private const ushort ColInfo = 0x007D;
    private const ushort MergedCells = 0x00E5;
    private const ushort LabelSst = 0x00FD;
    private const ushort LabelRec = 0x0204;
    private const ushort Rstring = 0x00D6;
    private const ushort NumberRec = 0x0203;
    private const ushort Rk = 0x027E;
    private const ushort MulRk = 0x00BD;
    private const ushort BoolErr = 0x0205;
    private const ushort Formula = 0x0006;
    private const ushort StringRec = 0x0207;
    private const ushort Msodrawing = 0x00EC;
    private const ushort ObjRec = 0x005D;
    private const ushort Txo = 0x01B6;

    private const ushort WorksheetSubstream = 0x0010;

    /// BIFF8 tops out at 256 columns, not the 16384 of the XML containers.
    private const uint MaxCols = 256;

    public static Document Parse(byte[] bytes, ConvertOptions? options = null)
    {
        var opts = options ?? ConvertOptions.Default;
        OpenMcdf.RootStorage ole;
        try
        {
            // A writable backing stream makes OpenMcdf flush on dispose, which
            // throws on a corrupt FAT; the container is only ever read here.
            ole = OpenMcdf.RootStorage.Open(new MemoryStream(bytes, writable: false));
        }
        catch (Exception e)
        {
            throw ConvertException.Malformed($"not an OLE2 compound file: {Binary.CfbFatError(bytes) ?? e.Message}");
        }
        using (ole)
        {
            byte[] data = WorkbookStream(ole, bytes);
            ulong records = 0;
            Globals globals = ReadGlobals(data, ref records);
            var selected = new List<BoundSheet>(globals.Sheets.Count);
            var hiddenSheetNames = new List<string>();
            foreach (BoundSheet s in globals.Sheets)
            {
                if (!s.Visible && !opts.IncludeHidden)
                {
                    hiddenSheetNames.Add(s.Name);
                    continue;
                }
                selected.Add(s);
            }
            bool multiSheet = selected.Count > 1;
            var doc = new Document();
            int failed = 0;
            int totalHiddenRows = 0;
            int totalHiddenCols = 0;
            // One budget for the workbook, so sheets cannot multiply the cap.
            ulong slots = 0;
            for (int i = 0; i < selected.Count; i++)
            {
                BoundSheet sheet = selected[i];
                if (ReadSheet(data, globals, sheet.Offset, ref records) is not { } content)
                {
                    Log.Warn($"skipping unreadable sheet {PathResolver.DebugQuote(sheet.Name)}");
                    failed++;
                    continue;
                }
                if (Xlsx.BuildTable(content, opts, i, doc.Notes, ref slots, out int hr, out int hc) is not { } table)
                {
                    totalHiddenRows += hr;
                    totalHiddenCols += hc;
                    continue;
                }
                totalHiddenRows += hr;
                totalHiddenCols += hc;
                int sheetFirstBlock = doc.Blocks.Count;
                if (multiSheet || !sheet.Visible)
                {
                    string heading = sheet.Visible ? sheet.Name : $"{sheet.Name} (hidden)";
                    doc.Blocks.Add(Block.HeadingBlock(2, [Inline.Plain(heading)]));
                }
                doc.Blocks.Add(new Block.TableBlock(table));
                if (opts.Provenance) ProvenanceFill.Sheet(doc.Blocks, sheetFirstBlock, null, i + 1);
            }
            if (selected.Count != 0 && failed == selected.Count)
            {
                throw ConvertException.Malformed("no sheet in the workbook could be read");
            }
            doc.Notices.AddRange(Xlsx.BuildHiddenNotices(hiddenSheetNames, totalHiddenRows, totalHiddenCols, opts));
            return doc;
        }
    }

    private static byte[] WorkbookStream(OpenMcdf.RootStorage ole, byte[] bytes)
    {
        string? name = null;
        try
        {
            // OpenMcdf walks the directory lazily where cfb validates it at open,
            // so the whole tree is forced here and a corrupt one fails as a container.
            foreach (var entry in ole.EnumerateEntries())
            {
                if (name is null && entry.Type == OpenMcdf.EntryType.Stream &&
                    (entry.Name.Equals("Workbook", StringComparison.OrdinalIgnoreCase) ||
                     entry.Name.Equals("Book", StringComparison.OrdinalIgnoreCase)))
                {
                    name = entry.Name;
                }
            }
        }
        catch (Exception e)
        {
            throw ConvertException.Malformed($"not an OLE2 compound file: {Binary.CfbFatError(bytes) ?? e.Message}");
        }
        if (name is null) throw ConvertException.MissingPart("Workbook");
        return Binary.ReadOleStream(ole, name);
    }

    private static (ushort Type, byte[] Body, int Next)? RecordAt(byte[] data, int pos)
    {
        if (Binary.GetU16(data, pos) is not ushort type) return null;
        if (Binary.GetU16(data, pos + 2) is not ushort len) return null;
        int bodyAt = pos + 4;
        if (bodyAt > data.Length - len) return null;
        return (type, data[bodyAt..(bodyAt + len)], bodyAt + len);
    }

    private static (ushort Type, byte[] Body, int Next)? NextRecord(byte[] data, int pos, ref ulong records)
    {
        if (RecordAt(data, pos) is not { } rec)
        {
            if (pos >= 0 && pos < data.Length)
            {
                Log.Warn($"workbook stream ends mid-record at byte {pos}; output may be partial");
            }
            return null;
        }
        records++;
        if (records > Limits.MaxRecords)
        {
            throw ConvertException.ResourceLimit(
                "max_records", $"workbook stream exceeds {Limits.MaxRecords} records");
        }
        return rec;
    }

    /// A record body plus every CONTINUE that follows it. The peeked record is
    /// refunded when it is not a CONTINUE, so it is charged once by its caller.
    private static (List<byte[]> Segs, int After) Continued(
        byte[] data, byte[] body, int pos, ref ulong records)
    {
        var segs = new List<byte[]> { body };
        while (NextRecord(data, pos, ref records) is { } rec)
        {
            if (rec.Type != ContinueRec)
            {
                records--;
                break;
            }
            segs.Add(rec.Body);
            pos = rec.Next;
        }
        return (segs, pos);
    }

    private static byte[] Concat(List<byte[]> segs)
    {
        int total = 0;
        foreach (byte[] s in segs) total += s.Length;
        var outp = new byte[total];
        int at = 0;
        foreach (byte[] s in segs)
        {
            s.CopyTo(outp, at);
            at += s.Length;
        }
        return outp;
    }

    private static string Utf16String(List<ushort> units)
    {
        var bytes = new byte[units.Count * 2];
        for (int i = 0; i < units.Count; i++)
        {
            bytes[i * 2] = (byte)units[i];
            bytes[i * 2 + 1] = (byte)(units[i] >> 8);
        }
        return Encoding.Unicode.GetString(bytes);
    }

    /// Reads across a record and its CONTINUEs. A string may switch between
    /// 8- and 16-bit units at every boundary, where the flags byte is repeated.
    private sealed class SegReader(List<byte[]> segs)
    {
        private int _seg;
        private int _off;

        public int InSeg => _seg < segs.Count ? segs[_seg].Length - _off : 0;

        public void Normalize()
        {
            while (_seg < segs.Count && InSeg == 0)
            {
                _seg++;
                _off = 0;
            }
        }

        public bool NextSeg()
        {
            if (_seg + 1 >= segs.Count) return false;
            _seg++;
            _off = 0;
            return true;
        }

        public byte[]? Bytes(int n)
        {
            Normalize();
            if (_seg >= segs.Count) return null;
            byte[] seg = segs[_seg];
            if (n < 0 || _off > seg.Length - n) return null;
            byte[] outp = seg[_off..(_off + n)];
            _off += n;
            return outp;
        }

        public byte? U8() => Bytes(1) is { } b ? b[0] : null;

        public ushort? U16() => Bytes(2) is { } b ? BitConverter.ToUInt16(b, 0) : null;

        public uint? U32() => Bytes(4) is { } b ? BitConverter.ToUInt32(b, 0) : null;

        /// Unlike Bytes, a skip may cross segment boundaries.
        public bool Skip(long n)
        {
            while (n > 0)
            {
                Normalize();
                long step = Math.Min(InSeg, n);
                if (step == 0) return false;
                _off += (int)step;
                n -= step;
            }
            return true;
        }
    }

    private static string? ReadBiff8String(SegReader r, bool shortLen, bool rich)
    {
        int cch;
        if (shortLen)
        {
            if (r.U8() is not byte n) return null;
            cch = n;
        }
        else
        {
            if (r.U16() is not ushort n) return null;
            cch = n;
        }
        if (r.U8() is not byte flags) return null;
        bool wide = (flags & 0x01) != 0;
        int runs = 0;
        if (rich && (flags & 0x08) != 0)
        {
            if (r.U16() is not ushort n) return null;
            runs = n;
        }
        long ext = 0;
        if (rich && (flags & 0x04) != 0)
        {
            if (r.U32() is not uint n) return null;
            ext = n;
        }
        var units = new List<ushort>();
        int remaining = cch;
        while (remaining > 0)
        {
            if (r.InSeg == 0)
            {
                if (!r.NextSeg()) return null;
                if (r.U8() is not byte f) return null;
                wide = (f & 0x01) != 0;
            }
            int unit = wide ? 2 : 1;
            int take = Math.Min(r.InSeg / unit, remaining);
            if (take == 0) return null;
            if (r.Bytes(take * unit) is not { } bytes) return null;
            if (wide) units.AddRange(Binary.Utf16leUnits(bytes));
            else foreach (byte b in bytes) units.Add(b);
            remaining -= take;
        }
        // A truncated rich-run or phonetic trailer still leaves a usable string.
        if (r.Skip((long)runs * 4)) r.Skip(ext);
        return Utf16String(units);
    }

    private static string? ReadByteString(SegReader r, bool shortLen, Encoding encoding)
    {
        int cch;
        if (shortLen)
        {
            if (r.U8() is not byte n) return null;
            cch = n;
        }
        else
        {
            if (r.U16() is not ushort n) return null;
            cch = n;
        }
        var bytes = new List<byte>(cch);
        int remaining = cch;
        while (remaining > 0)
        {
            r.Normalize();
            int take = Math.Min(r.InSeg, remaining);
            if (take == 0) return null;
            if (r.Bytes(take) is not { } b) return null;
            bytes.AddRange(b);
            remaining -= take;
        }
        return encoding.GetString(bytes.ToArray());
    }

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

    private sealed record Shape(uint Row, uint Col, bool Hidden);

    /// The last anchored shape in an MSODRAWING group, with its group-shape
    /// hidden flag. Containers are walked into, not skipped over.
    private static Shape? LastShape(byte[] data)
    {
        const ushort SpContainer = 0xF004;
        const ushort Opt = 0xF00B;
        const ushort ClientAnchor = 0xF010;
        const ushort PidGroupShape = 0x03BF;
        const uint FHidden = 0x0000_0002;
        const uint FUseHidden = 0x0002_0000;

        (uint Row, uint Col)? anchor = null;
        bool hidden = false;
        int off = 0;
        while (OfficeArt.RecordAt(data, off, data.Length) is { } rec)
        {
            if ((rec.VerInst & 0x000F) == 0x000F)
            {
                if (rec.RecType == SpContainer)
                {
                    anchor = null;
                    hidden = false;
                }
                off += 8;
                continue;
            }
            switch (rec.RecType)
            {
                case ClientAnchor:
                    if (Binary.GetU16(rec.Body, 2) is ushort col &&
                        Binary.GetU16(rec.Body, 6) is ushort row)
                    {
                        anchor = (row, col);
                    }
                    break;
                case Opt:
                    for (int i = 0; i < (rec.VerInst >> 4); i++)
                    {
                        if (Binary.GetU16(rec.Body, i * 6) is not ushort pid) break;
                        if (Binary.GetU32(rec.Body, i * 6 + 2) is not uint op) break;
                        if ((pid & 0x3FFF) == PidGroupShape && (op & FUseHidden) != 0)
                        {
                            hidden = (op & FHidden) != 0;
                        }
                    }
                    break;
            }
            off += 8 + rec.Body.Length;
        }
        return anchor is { } a ? new Shape(a.Row, a.Col, hidden) : null;
    }

    /// An OBJ record's form-control subrecords: a checkbox object type plus its
    /// checked state. State 2 (mixed) has no token.
    private static bool? ObjCheckbox(byte[] body)
    {
        const ushort FtEnd = 0x0000;
        const ushort FtCmo = 0x0015;
        const ushort FtCblsData = 0x0012;
        const ushort OtCheckbox = 0x000B;

        int off = 0;
        bool isCheckbox = false;
        ushort? state = null;
        while (Binary.GetU16(body, off) is ushort ft && Binary.GetU16(body, off + 2) is ushort cb)
        {
            if (ft == FtEnd) break;
            if (off + 4 > body.Length - cb) return null;
            byte[] data = body[(off + 4)..(off + 4 + cb)];
            if (ft == FtCmo) isCheckbox = Binary.GetU16(data, 0) == OtCheckbox;
            else if (ft == FtCblsData) state = Binary.GetU16(data, 0);
            off += 4 + cb;
        }
        if (state is not ushort s) return null;
        return (isCheckbox, s) switch
        {
            (true, 0) => (bool?)false,
            (true, 1) => true,
            _ => null,
        };
    }

    /// A TXO's text lives in its CONTINUEs; the first 16 bytes are the header.
    private static string? TxoText(List<byte[]> segs)
    {
        if (segs.Count == 0) return null;
        if (Binary.GetU16(segs[0], 10) is not ushort cch) return null;
        int remaining = cch;
        var units = new List<ushort>();
        for (int i = 1; i < segs.Count; i++)
        {
            if (remaining == 0) break;
            byte[] seg = segs[i];
            if (seg.Length == 0) return null;
            byte flags = seg[0];
            byte[] chars = seg[1..];
            if ((flags & 0x01) != 0)
            {
                int take = Math.Min(chars.Length / 2, remaining);
                units.AddRange(Binary.Utf16leUnits(chars[..(take * 2)]));
                remaining -= take;
            }
            else
            {
                int take = Math.Min(chars.Length, remaining);
                for (int j = 0; j < take; j++) units.Add(chars[j]);
                remaining -= take;
            }
        }
        return Utf16String(units);
    }

    private static Xlsx.SheetContent? ReadSheet(
        byte[] data, Globals globals, int offset, ref ulong records)
    {
        if (RecordAt(data, offset) is not { } first) return null;
        if (first.Type != Bof || Binary.GetU16(first.Body, 2) != WorksheetSubstream) return null;
        var outp = new Xlsx.SheetContent();
        int depth = 1;
        (uint Row, uint Col, ushort Ixfe)? pending = null;
        Shape? shape = null;
        (uint Row, uint Col)? lastCheckbox = null;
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
            if (depth > 1) continue;
            switch (rec.Type)
            {
                case RowRec:
                {
                    if (body.Length > 12 && (body[12] & 0x20) != 0 &&
                        Binary.GetU16(body, 0) is ushort hiddenRow)
                    {
                        outp.HiddenRows.Add(hiddenRow);
                    }
                    break;
                }
                case ColInfo:
                {
                    if (Binary.GetU16(body, 0) is ushort firstCol &&
                        Binary.GetU16(body, 2) is ushort lastCol &&
                        Binary.GetU16(body, 8) is ushort colFlags &&
                        (colFlags & 0x01) != 0 && firstCol <= lastCol)
                    {
                        outp.HiddenCols.Add((firstCol, Math.Min(lastCol, MaxCols - 1)));
                    }
                    break;
                }
                case MergedCells:
                {
                    int count = Math.Min(Binary.GetU16(body, 0) ?? 0, Math.Max(body.Length - 2, 0) / 8);
                    for (int i = 0; i < count; i++)
                    {
                        int at = 2 + i * 8;
                        if (Binary.GetU16(body, at) is not ushort r1) break;
                        if (Binary.GetU16(body, at + 2) is not ushort r2) break;
                        if (Binary.GetU16(body, at + 4) is not ushort c1) break;
                        if (Binary.GetU16(body, at + 6) is not ushort c2) break;
                        uint rowLo = Math.Min(r1, r2), rowHi = Math.Max(r1, r2);
                        uint colLo = Math.Min(c1, c2), colHi = Math.Max(c1, c2);
                        if (colLo >= MaxCols || (rowLo == rowHi && colLo == colHi)) continue;
                        outp.Merges.Add((rowLo, colLo, rowHi, Math.Min(colHi, MaxCols - 1)));
                    }
                    break;
                }
                case LabelSst:
                {
                    if (CellRef(body) is { } ls && Binary.GetU32(body, 6) is uint isst)
                    {
                        if (isst < (uint)globals.Sst.Count)
                        {
                            Put(outp, ls.Row, ls.Col,
                                Xlsx.FormatAsText(globals.FormatAt(ls.Ixfe), globals.Sst[(int)isst]));
                        }
                        else
                        {
                            Log.Debug($"shared string index {isst} out of range");
                        }
                    }
                    break;
                }
                case LabelRec:
                case Rstring:
                {
                    var (segs, after) = Continued(data, body, pos, ref records);
                    pos = after;
                    if (CellRef(body) is { } c && StringReader(segs, 6) is { } r &&
                        globals.ReadString(r, false) is { } text)
                    {
                        Put(outp, c.Row, c.Col,
                            Xlsx.FormatAsText(globals.FormatAt(c.Ixfe), Text.CleanText(text)));
                    }
                    break;
                }
                case NumberRec:
                {
                    if (CellRef(body) is { } c && GetF64(body, 6) is double n)
                    {
                        Put(outp, c.Row, c.Col,
                            Xlsx.RenderNumber(globals.FormatAt(c.Ixfe), n, globals.Date1904));
                    }
                    break;
                }
                case Rk:
                {
                    if (CellRef(body) is { } c && Binary.GetU32(body, 6) is uint rk)
                    {
                        Put(outp, c.Row, c.Col,
                            Xlsx.RenderNumber(globals.FormatAt(c.Ixfe), SheetParser.RkNumber(rk), globals.Date1904));
                    }
                    break;
                }
                case MulRk:
                {
                    if (Binary.GetU16(body, 0) is ushort mrow &&
                        Binary.GetU16(body, 2) is ushort colFirst)
                    {
                        for (int i = 0; i < Math.Max(body.Length - 6, 0) / 6; i++)
                        {
                            if (Binary.GetU16(body, 4 + i * 6) is not ushort ixfe) break;
                            if (Binary.GetU32(body, 6 + i * 6) is not uint rk) break;
                            uint col = (uint)colFirst + (uint)i;
                            if (col >= MaxCols) break;
                            Put(outp, mrow, col,
                                Xlsx.RenderNumber(globals.FormatAt(ixfe), SheetParser.RkNumber(rk), globals.Date1904));
                        }
                    }
                    break;
                }
                case BoolErr:
                {
                    if (CellRef(body) is { } c && body.Length > 7)
                    {
                        byte value = body[6], isErr = body[7];
                        string? text = (isErr, value) switch
                        {
                            (0, 0) => "FALSE",
                            (0, _) => "TRUE",
                            (1, var code) => SheetParser.ErrorLiteral(code),
                            _ => null,
                        };
                        if (text is not null) Put(outp, c.Row, c.Col, text);
                    }
                    break;
                }
                case Formula:
                {
                    if (CellRef(body) is { } c && body.Length >= 14)
                    {
                        // 0xFFFF in the last two value bytes marks a non-numeric
                        // cached result; a string result arrives in a later STRING.
                        if (body[12] == 0xFF && body[13] == 0xFF)
                        {
                            switch (body[6])
                            {
                                case 0x00:
                                    pending = (c.Row, c.Col, c.Ixfe);
                                    break;
                                case 0x01:
                                    Put(outp, c.Row, c.Col, body[8] == 0 ? "FALSE" : "TRUE");
                                    break;
                                case 0x02:
                                    if (SheetParser.ErrorLiteral(body[8]) is { } err)
                                    {
                                        Put(outp, c.Row, c.Col, err);
                                    }
                                    break;
                            }
                        }
                        else if (GetF64(body, 6) is double n)
                        {
                            Put(outp, c.Row, c.Col,
                                Xlsx.RenderNumber(globals.FormatAt(c.Ixfe), n, globals.Date1904));
                        }
                    }
                    break;
                }
                case Msodrawing when globals.Biff8:
                {
                    var (segs, after) = Continued(data, body, pos, ref records);
                    pos = after;
                    shape = LastShape(segs.Count == 1 ? body : Concat(segs));
                    lastCheckbox = null;
                    break;
                }
                case ObjRec when globals.Biff8:
                {
                    lastCheckbox = null;
                    if (ObjCheckbox(body) is bool checkedState)
                    {
                        Shape? taken = shape;
                        shape = null;
                        if (taken is { Hidden: false } s && s.Col < MaxCols)
                        {
                            var at = (s.Row, s.Col);
                            if (!outp.Checkboxes.TryGetValue(at, out List<Checkbox>? boxes))
                            {
                                boxes = [];
                                outp.Checkboxes[at] = boxes;
                            }
                            boxes.Add(new Checkbox(checkedState, ""));
                            lastCheckbox = at;
                        }
                    }
                    break;
                }
                case Txo:
                {
                    var (segs, after) = Continued(data, body, pos, ref records);
                    pos = after;
                    if (lastCheckbox is { } at)
                    {
                        lastCheckbox = null;
                        if (TxoText(segs) is { } caption &&
                            outp.Checkboxes.TryGetValue(at, out List<Checkbox>? boxes) && boxes.Count > 0)
                        {
                            boxes[^1] = boxes[^1] with { Caption = Text.CleanText(caption) };
                        }
                    }
                    break;
                }
                case StringRec:
                {
                    var (segs, after) = Continued(data, body, pos, ref records);
                    pos = after;
                    if (pending is { } p)
                    {
                        pending = null;
                        if (StringReader(segs, 0) is { } r && globals.ReadString(r, false) is { } text)
                        {
                            Put(outp, p.Row, p.Col,
                                Xlsx.FormatAsText(globals.FormatAt(p.Ixfe), Text.CleanText(text)));
                        }
                    }
                    break;
                }
            }
        }
        return outp;
    }
}

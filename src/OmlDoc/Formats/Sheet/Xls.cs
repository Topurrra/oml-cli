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

internal static partial class Xls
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
                if (opts.Provenance) table.SheetName = sheet.Name;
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
}

// Binary SpreadsheetML (.xlsb): the same OPC package as xlsx with binary
// record streams (MS-XLSB) in place of XML parts. Cell values, number formats,
// visibility and merges are decoded here; grid materialization, format
// resolution and date rendering are shared with the xlsx reader so both
// containers convert identically.

using System.Text;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Sheet;

internal static class Xlsb
{
    // MS-XLSB record type values (section 2.3, "By Number").
    private const ushort BrtRowHdr = 0;
    private const ushort BrtCellRk = 2;
    private const ushort BrtCellError = 3;
    private const ushort BrtCellBool = 4;
    private const ushort BrtCellReal = 5;
    private const ushort BrtCellSt = 6;
    private const ushort BrtCellIsst = 7;
    private const ushort BrtFmlaString = 8;
    private const ushort BrtFmlaNum = 9;
    private const ushort BrtFmlaBool = 10;
    private const ushort BrtFmlaError = 11;
    private const ushort BrtSstItem = 19;
    private const ushort BrtFmt = 44;
    private const ushort BrtXf = 47;
    private const ushort BrtColInfo = 60;
    private const ushort BrtCellRString = 62;
    private const ushort BrtWbProp = 153;
    private const ushort BrtBundleSh = 156;
    private const ushort BrtMergeCell = 176;
    private const ushort BrtBeginCellXFs = 617;
    private const ushort BrtEndCellXFs = 618;

    public static Document Parse(Package.Package pkg, string wbPart, ConvertOptions? options = null)
    {
        var opts = options ?? ConvertOptions.Default;
        var meta = Metadata.ReadOoxmlCore(pkg);
        byte[] workbook = pkg.RequiredPart(wbPart);
        var (date1904, bundles, hiddenSheetNames) = ReadWorkbook(workbook, opts);
        var wbRels = Relationships.ReadRels(pkg, Relationships.RelsPartFor(wbPart));

        List<string> shared = ReadOptional(pkg,
            Xlsx.SiblingPartName(wbRels, wbPart, Xlsx.SharedStringsRel, "sharedStrings.bin"), ReadSharedStrings);
        List<NumberFormat?> xfs = ReadOptional(pkg,
            Xlsx.SiblingPartName(wbRels, wbPart, RelType.Styles, "styles.bin"), ReadStyles);

        // Visible sheets (plus hidden when requested) in workbook order.
        var sheets = new List<(string Name, string Part, bool IsHidden)>();
        foreach (var (name, rid, isHidden) in bundles)
        {
            if (wbRels.InternalTarget(rid) is not { } target)
            {
                Log.Warn($"skipping sheet {PathResolver.DebugQuote(name)} with no worksheet relationship");
                continue;
            }
            try
            {
                sheets.Add((name, PathResolver.Resolve(wbPart, target).Path, isHidden));
            }
            catch (ConvertException e)
            {
                Log.Warn($"skipping sheet {PathResolver.DebugQuote(name)} with unresolvable target: {e.Message}");
            }
        }

        bool multiSheet = sheets.Count > 1;
        var doc = new Document { Metadata = meta };
        int failed = 0;
        int totalHiddenRows = 0;
        int totalHiddenCols = 0;
        // One budget for the workbook, so sheets cannot multiply the cap.
        ulong slots = 0;
        for (int i = 0; i < sheets.Count; i++)
        {
            var (name, part, isHidden) = sheets[i];
            Xlsx.SheetContent? content = null;
            if (pkg.OptionalPart(part) is { } bytes)
            {
                try
                {
                    content = ReadSheet(bytes, shared, xfs, date1904);
                }
                catch (ConvertException e) when (!e.IsFatal)
                {
                    Log.Warn($"skipping unreadable sheet {PathResolver.DebugQuote(name)}: {e.Message}");
                }
            }
            else
            {
                Log.Warn($"skipping unreadable sheet {PathResolver.DebugQuote(name)}");
            }
            if (content is null)
            {
                failed++;
                continue;
            }
            content.Checkboxes = Controls.ReadVmlCheckboxes(pkg, part);
            if (Xlsx.BuildTable(content, opts, i, doc.Notes, ref slots, out int hr, out int hc) is not { } table)
            {
                totalHiddenRows += hr;
                totalHiddenCols += hc;
                continue;
            }
            totalHiddenRows += hr;
            totalHiddenCols += hc;
            int sheetFirstBlock = doc.Blocks.Count;
            if (multiSheet || isHidden)
            {
                string heading = isHidden ? $"{name} (hidden)" : name;
                doc.Blocks.Add(Block.HeadingBlock(2, [Inline.Plain(heading)]));
            }
            if (opts.Provenance) table.SheetName = name;
            doc.Blocks.Add(new Block.TableBlock(table));
            if (opts.Provenance) ProvenanceFill.Sheet(doc.Blocks, sheetFirstBlock, part, i + 1);
        }
        if (sheets.Count != 0 && failed == sheets.Count)
        {
            throw ConvertException.Malformed("no sheet in the workbook could be read");
        }
        doc.Notices.AddRange(Xlsx.BuildHiddenNotices(hiddenSheetNames, totalHiddenRows, totalHiddenCols, opts));
        return doc;
    }

    /// Read an optional binary part under the unified recovery policy: absent
    /// or corrupt yields the default with a log; fatal resource-limit errors
    /// always propagate.
    private static T ReadOptional<T>(Package.Package pkg, string part, Func<byte[], T> read)
        where T : new()
    {
        if (pkg.OptionalPart(part) is not { } bytes) return new T();
        try
        {
            return read(bytes);
        }
        catch (ConvertException e) when (!e.IsFatal)
        {
            Log.Warn($"skipping corrupt part {part}: {e.Message}");
            return new T();
        }
    }

    /// `xl/workbook.bin`: the 1904 date flag from BrtWbProp, and each
    /// sheet's name, relationship id, and visibility from its BrtBundleSh.
    private static (bool Date1904, List<(string Name, string Rid, bool IsHidden)> Bundles, List<string> HiddenNames)
        ReadWorkbook(byte[] data, ConvertOptions opts)
    {
        bool date1904 = false;
        var sheets = new List<(string, string, bool)>();
        var hiddenNames = new List<string>();
        var records = new Records(data);
        while (records.Next() is { } rec)
        {
            var (id, start, end) = rec;
            switch (id)
            {
                case BrtWbProp:
                    date1904 = (new BiffFields(data, start, end).U32() & 1) != 0;
                    break;
                case BrtBundleSh:
                {
                    var f = new BiffFields(data, start, end);
                    uint state = f.U32();
                    f.U32(); // iTabID
                    string? rid = f.NullableWideString();
                    string name = Text.CleanText(f.WideString());
                    bool isHidden = state is 1 or 2;
                    if (isHidden && !opts.IncludeHidden)
                    {
                        hiddenNames.Add(name);
                        continue;
                    }
                    if (rid is null)
                    {
                        Log.Warn($"skipping sheet {PathResolver.DebugQuote(name)} with no worksheet relationship");
                    }
                    else
                    {
                        sheets.Add((name, rid, isHidden));
                    }
                    break;
                }
            }
        }
        return (date1904, sheets, hiddenNames);
    }

    /// `styles.bin` reduced to the ordered cellXfs list, each entry's format id
    /// resolved to a parsed format. Only BrtXF records between BrtBeginCellXFs
    /// and BrtEndCellXFs are cell XFs; the cell-style XF collection also holds
    /// BrtXF records and must not shift the indices.
    private static List<NumberFormat?> ReadStyles(byte[] data)
    {
        var codes = new Dictionary<uint, string>();
        var fmtIds = new List<uint>();
        bool inCellXfs = false;
        var records = new Records(data);
        while (records.Next() is { } rec)
        {
            var (id, start, end) = rec;
            switch (id)
            {
                case BrtBeginCellXFs:
                    inCellXfs = true;
                    break;
                case BrtEndCellXFs:
                    inCellXfs = false;
                    break;
                case BrtFmt:
                {
                    var f = new BiffFields(data, start, end);
                    uint ifmt = f.U16();
                    codes[ifmt] = f.WideString();
                    break;
                }
                case BrtXf when inCellXfs:
                {
                    var f = new BiffFields(data, start, end);
                    f.U16(); // ixfeParent
                    fmtIds.Add(f.U16());
                    break;
                }
            }
        }
        var cache = new Dictionary<uint, NumberFormat?>();
        var outp = new List<NumberFormat?>(fmtIds.Count);
        foreach (uint id in fmtIds)
        {
            if (!cache.TryGetValue(id, out NumberFormat? fmt))
            {
                fmt = Xlsx.ResolveFormat(id, codes);
                cache[id] = fmt;
            }
            outp.Add(fmt);
        }
        return outp;
    }

    /// `sharedStrings.bin`: one cleaned entry per BrtSSTItem in order. The item
    /// is a RichStr; formatting runs and phonetic data trail the string and are
    /// not content.
    private static List<string> ReadSharedStrings(byte[] data)
    {
        var outp = new List<string>();
        var records = new Records(data);
        while (records.Next() is { } rec)
        {
            var (id, start, end) = rec;
            if (id != BrtSstItem) continue;
            var f = new BiffFields(data, start, end);
            f.U8(); // fRichStr / fExtStr flags
            outp.Add(Text.CleanText(f.WideString()));
        }
        return outp;
    }

    /// One worksheet part. Rows come from the preceding BrtRowHdr; every cell
    /// record carries only its column and cellXfs index in the common cell
    /// header (MS-XLSB 2.5.10).
    private static Xlsx.SheetContent ReadSheet(
        byte[] data, List<string> shared, List<NumberFormat?> xfs, bool date1904)
    {
        var outp = new Xlsx.SheetContent();
        uint? row = null;
        var records = new Records(data);
        while (records.Next() is { } rec)
        {
            var (id, start, end) = rec;
            var f = new BiffFields(data, start, end);
            switch (id)
            {
                case BrtRowHdr:
                {
                    uint rw = f.U32();
                    if (rw >= Xlsx.MaxRows)
                    {
                        row = null;
                        continue;
                    }
                    row = rw;
                    f.Skip(7); // ixfe, miyRw, fExtraAsc/fExtraDsc byte
                    if ((f.U8() & 0x10) != 0)
                    {
                        // fDyZero: the row is hidden.
                        outp.HiddenRows.Add(rw);
                    }
                    break;
                }
                case BrtColInfo:
                {
                    uint first = f.U32();
                    uint last = f.U32();
                    f.Skip(8); // coldx, ixfe
                    bool hidden = (f.U16() & 1) != 0;
                    if (hidden && first <= last && first < Xlsx.MaxCols)
                    {
                        outp.HiddenCols.Add((first, Math.Min(last, Xlsx.MaxCols - 1)));
                    }
                    break;
                }
                case BrtMergeCell:
                {
                    uint r1 = f.U32(), r2 = f.U32(), c1 = f.U32(), c2 = f.U32();
                    if (Math.Max(r1, r2) >= Xlsx.MaxRows || Math.Max(c1, c2) >= Xlsx.MaxCols)
                    {
                        Log.Debug("skipping out-of-bounds merge region");
                        continue;
                    }
                    if (r1 != r2 || c1 != c2)
                    {
                        outp.Merges.Add((Math.Min(r1, r2), Math.Min(c1, c2), Math.Max(r1, r2), Math.Max(c1, c2)));
                    }
                    break;
                }
                case BrtCellRk or BrtCellError or BrtCellBool or BrtCellReal or BrtCellSt
                    or BrtCellIsst or BrtCellRString or BrtFmlaString or BrtFmlaNum or BrtFmlaBool
                    or BrtFmlaError:
                {
                    uint col = f.U32();
                    uint style = f.U32() & 0x00FF_FFFF;
                    if (row is not { } r)
                    {
                        Log.Debug("skipping cell record before any row header");
                        continue;
                    }
                    if (col >= Xlsx.MaxCols) continue;
                    NumberFormat? fmt = style < (uint)xfs.Count ? xfs[(int)style] : null;
                    string text = CellText(id, f, fmt, shared, date1904);
                    if (text.Length != 0) outp.Cells[(r, col)] = text;
                    break;
                }
            }
        }
        return outp;
    }

    /// A cell's rendered text from the record body after the common header.
    /// Formula records carry their cached result first; the parsed formula
    /// trails it and is never read.
    private static string CellText(
        ushort id, BiffFields f, NumberFormat? fmt, List<string> shared, bool date1904)
    {
        switch (id)
        {
            case BrtCellRk:
                return Xlsx.RenderNumber(fmt, SheetParser.RkNumber(f.U32()), date1904);
            case BrtCellReal or BrtFmlaNum:
                return Xlsx.RenderNumber(fmt, f.F64(), date1904);
            case BrtCellSt or BrtFmlaString:
                return Xlsx.FormatAsText(fmt, Text.CleanText(f.WideString()));
            case BrtCellRString:
                f.U8(); // RichStr flags; runs and phonetic data trail the string
                return Xlsx.FormatAsText(fmt, Text.CleanText(f.WideString()));
            case BrtCellIsst:
            {
                uint isst = f.U32();
                if (isst < (uint)shared.Count) return Xlsx.FormatAsText(fmt, shared[(int)isst]);
                Log.Debug($"shared string index {isst} out of range");
                return "";
            }
            case BrtCellBool or BrtFmlaBool:
                return f.U8() switch { 1 => "TRUE", 0 => "FALSE", _ => "" };
            case BrtCellError or BrtFmlaError:
            {
                byte code = f.U8();
                if (SheetParser.ErrorLiteral(code) is { } text) return text;
                Log.Debug($"unknown error cell code 0x{code:x2}");
                return "";
            }
            default:
                return "";
        }
    }

    /// Iterator over one part's record stream: a 1-2 byte record type and a 1-4
    /// byte payload size, both 7 bits per byte with the high bit as the
    /// continuation flag (MS-XLSB 2.1.4).
    internal sealed class Records(byte[] data)
    {
        private int _pos;
        private ulong _seen;

        public (ushort Id, int Start, int End)? Next()
        {
            if (_pos >= data.Length) return null;
            _seen++;
            if (_seen > Limits.MaxRecords)
            {
                throw ConvertException.ResourceLimit("max_records", "record stream exceeds the record budget");
            }
            byte b0 = Byte();
            ushort id = (b0 & 0x80) != 0
                ? (ushort)((b0 & 0x7F) | ((Byte() & 0x7F) << 7))
                : b0;
            int size = 0;
            for (int i = 0; i < 4; i++)
            {
                byte b = Byte();
                size |= (b & 0x7F) << (7 * i);
                if ((b & 0x80) == 0) break;
                if (i == 3) throw ConvertException.Malformed("record size runs past four bytes");
            }
            if ((long)_pos + size > data.Length)
            {
                throw ConvertException.Malformed("record payload runs past the part");
            }
            int start = _pos;
            _pos += size;
            return (id, start, _pos);
        }

        private byte Byte()
        {
            if (_pos >= data.Length) throw ConvertException.Malformed("truncated record header");
            return data[_pos++];
        }
    }

    /// Bounds-checked field reads within one record payload. Every length here
    /// is attacker-controlled, so nothing is read without a check.
    private sealed class BiffFields(byte[] data, int start, int end)
    {
        private int _pos = start;

        private int Take(long n)
        {
            if (n < 0 || _pos + n > end) throw ConvertException.Malformed("truncated record payload");
            int at = _pos;
            _pos += (int)n;
            return at;
        }

        public void Skip(long n) => Take(n);

        public byte U8() => data[Take(1)];

        public ushort U16() => BitConverter.ToUInt16(data, Take(2));

        public uint U32() => BitConverter.ToUInt32(data, Take(4));

        public double F64() => BitConverter.ToDouble(data, Take(8));

        /// XLWideString (MS-XLSB 2.5.169): a u32 character count, then that many
        /// UTF-16LE code units. Unpaired surrogates decode to U+FFFD.
        public string WideString()
        {
            long cch = U32();
            int at = Take(cch * 2);
            return Encoding.Unicode.GetString(data, at, (int)(cch * 2));
        }

        /// XLNullableWideString: the reserved count 0xFFFFFFFF is the null
        /// string.
        public string? NullableWideString()
        {
            if (end - _pos >= 4 && data[_pos] == 0xFF && data[_pos + 1] == 0xFF
                && data[_pos + 2] == 0xFF && data[_pos + 3] == 0xFF)
            {
                _pos += 4;
                return null;
            }
            return WideString();
        }
    }
}

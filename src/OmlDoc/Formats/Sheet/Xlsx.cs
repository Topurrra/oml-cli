using System.Globalization;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Sheet;

/// SpreadsheetML reader (.xlsx / .xlsm): visible sheets, shared strings, cell
/// number formats from xl/styles.xml, and merge regions remapped onto the
/// surviving grid.
internal static class Xlsx
{
    internal const string SharedStringsRel =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/sharedStrings";

    internal const uint MaxRows = 1_048_576;
    internal const uint MaxCols = 16_384;

    public static Document Parse(Package.Package pkg, string wbPart)
    {
        var workbook = pkg.RequiredXmlPart(wbPart);
        if (workbook.ChildElems().FirstOrDefault()?.Is(Ns.Sml, "workbook") != true)
        {
            throw ConvertException.Malformed("main part is not a workbook");
        }
        var wbRels = Relationships.ReadRels(pkg, Relationships.RelsPartFor(wbPart));
        bool date1904 = BoolAttr(workbook.FirstDescendant(Ns.Sml, "workbookPr")?.AttrUnqualified("date1904"));

        var sharedRoot = SiblingPart(pkg, wbRels, wbPart, SharedStringsRel, "sharedStrings.xml");
        List<string> shared = sharedRoot is null ? [] : SharedStrings(sharedRoot);
        var styles = Styles.Read(SiblingPart(pkg, wbRels, wbPart, RelType.Styles, "styles.xml"));

        var sheets = new List<(string Name, string Part)>();
        if (workbook.FirstDescendant(Ns.Sml, "sheets") is { } sheetList)
        {
            foreach (var sheet in sheetList.FindAll(Ns.Sml, "sheet"))
            {
                if (sheet.AttrUnqualified("state") is "hidden" or "veryHidden") continue;
                string name = sheet.AttrUnqualified("name") ?? "";
                string? target = sheet.AttrQualified(Ns.R, "id") is { } rid ? wbRels.InternalTarget(rid) : null;
                if (target is null)
                {
                    Log.Warn($"skipping sheet {PathResolver.DebugQuote(name)} with no worksheet relationship");
                    continue;
                }
                try
                {
                    sheets.Add((name, PathResolver.Resolve(wbPart, target).Path));
                }
                catch (ConvertException e)
                {
                    Log.Warn($"skipping sheet {PathResolver.DebugQuote(name)} with unresolvable target: {e.Message}");
                }
            }
        }

        bool multiSheet = sheets.Count > 1;
        var doc = new Document();
        int failed = 0;
        ulong slots = 0;
        foreach (var (name, part) in sheets)
        {
            var worksheet = pkg.OptionalXmlPart(part)?.Find(Ns.Sml, "worksheet");
            if (worksheet is null)
            {
                Log.Warn($"skipping unreadable sheet {PathResolver.DebugQuote(name)}");
                failed++;
                continue;
            }
            var content = ReadSheet(worksheet, shared, styles, date1904);
            content.Checkboxes = Controls.ReadVmlCheckboxes(pkg, part);
            if (BuildTable(content, ref slots) is not { } table) continue;
            if (multiSheet) doc.Blocks.Add(Block.HeadingBlock(2, [Inline.Plain(name)]));
            doc.Blocks.Add(new Block.TableBlock(table));
        }
        if (sheets.Count != 0 && failed == sheets.Count)
        {
            throw ConvertException.Malformed("no sheet in the workbook could be read");
        }
        return doc;
    }

    /// Part name for a workbook-level sibling: the relationship of the given
    /// type when present, else the conventional name next to the workbook part.
    internal static string SiblingPartName(Relationships rels, string basePart, string rel, string conventional)
    {
        if (rels.FirstOfType(rel) is { } r && SheetParser.TryResolve(basePart, r.Target) is { } path) return path;
        int slash = basePart.LastIndexOf('/');
        return slash >= 0 ? $"{basePart[..slash]}/{conventional}" : conventional;
    }

    private static XmlElement? SiblingPart(
        Package.Package pkg, Relationships rels, string basePart, string rel, string conventional) =>
        pkg.OptionalXmlPart(SiblingPartName(rels, basePart, rel, conventional));

    private static List<string> SharedStrings(XmlElement root)
    {
        var outp = new List<string>();
        if (root.Find(Ns.Sml, "sst") is not { } sst) return outp;
        foreach (var si in sst.FindAll(Ns.Sml, "si")) outp.Add(Text.CleanText(RichText(si)));
        return outp;
    }

    /// Text of an `si` or `is`: a single `t`, or rich-text `r` runs
    /// concatenated. Phonetic guides (`rPh`) are not content.
    private static string RichText(XmlElement item)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var child in item.ChildElems())
        {
            if (child.Is(Ns.Sml, "t")) sb.Append(child.Text());
            else if (child.Is(Ns.Sml, "r") && child.Find(Ns.Sml, "t") is { } t) sb.Append(t.Text());
        }
        return sb.ToString();
    }

    /// xl/styles.xml reduced to the ordered cellXfs list, each entry's
    /// numFmtId resolved to a parsed format (null means General).
    private sealed class Styles
    {
        private readonly List<NumberFormat?> _xfs;

        private Styles(List<NumberFormat?> xfs) => _xfs = xfs;

        public static Styles Read(XmlElement? root)
        {
            if (root is null) return new Styles([]);
            var custom = new Dictionary<uint, string>();
            foreach (var fmts in root.Descendants(Ns.Sml, "numFmts"))
            {
                foreach (var nf in fmts.FindAll(Ns.Sml, "numFmt"))
                {
                    if (ParseU32(nf.AttrUnqualified("numFmtId")) is { } id &&
                        nf.AttrUnqualified("formatCode") is { } code)
                    {
                        custom[id] = code;
                    }
                }
            }
            var cache = new Dictionary<uint, NumberFormat?>();
            var xfs = new List<NumberFormat?>();
            if (root.FirstDescendant(Ns.Sml, "cellXfs") is { } cellXfs)
            {
                foreach (var xf in cellXfs.FindAll(Ns.Sml, "xf"))
                {
                    uint id = ParseU32(xf.AttrUnqualified("numFmtId")) ?? 0;
                    if (!cache.TryGetValue(id, out var fmt)) cache[id] = fmt = ResolveFormat(id, custom);
                    xfs.Add(fmt);
                }
            }
            return new Styles(xfs);
        }

        public NumberFormat? ForCell(string? s)
        {
            ulong i = ParseIndex(s) ?? 0;
            return i < (ulong)_xfs.Count ? _xfs[(int)i] : null;
        }
    }

    /// A numFmtId's format: the file's own numFmt entries first, then the
    /// built-in table. Unknown ids and unsupported codes fall back to General.
    internal static NumberFormat? ResolveFormat(uint id, Dictionary<uint, string> custom)
    {
        string? code = custom.GetValueOrDefault(id) ?? NumberFormat.BuiltinCode(id);
        if (code is null)
        {
            if (id != 0) Log.Debug($"numFmtId {id} has no resolvable code, rendering as General");
            return null;
        }
        if (NumberFormat.Parse(code) is { } f) return f;
        Log.Debug($"unsupported number format {PathResolver.DebugQuote(code)}, rendering as General");
        return null;
    }

    /// One worksheet, parsed but not yet filtered or gridded.
    internal sealed class SheetContent
    {
        public Dictionary<(uint Row, uint Col), string> Cells = [];
        public Dictionary<(uint Row, uint Col), List<Checkbox>> Checkboxes = [];
        public HashSet<uint> HiddenRows = [];
        public List<(uint Min, uint Max)> HiddenCols = [];
        public List<(uint R1, uint C1, uint R2, uint C2)> Merges = [];
    }

    private static SheetContent ReadSheet(XmlElement worksheet, List<string> shared, Styles styles, bool date1904)
    {
        var outp = new SheetContent();
        foreach (var cols in worksheet.FindAll(Ns.Sml, "cols"))
        {
            foreach (var col in cols.FindAll(Ns.Sml, "col"))
            {
                if (!BoolAttr(col.AttrUnqualified("hidden"))) continue;
                uint? min = Bound(col, "min"), max = Bound(col, "max");
                if (min is { } lo && max is { } hi && lo <= hi)
                {
                    outp.HiddenCols.Add((lo, Math.Min(hi, MaxCols - 1)));
                }
            }
        }
        uint nextRow = 0;
        foreach (var sd in worksheet.FindAll(Ns.Sml, "sheetData"))
        {
            foreach (var row in sd.FindAll(Ns.Sml, "row"))
            {
                uint r = Bound(row, "r") ?? nextRow;
                if (r >= MaxRows) continue;
                nextRow = r + 1;
                if (BoolAttr(row.AttrUnqualified("hidden"))) outp.HiddenRows.Add(r);
                uint nextCol = 0;
                foreach (var c in row.FindAll(Ns.Sml, "c"))
                {
                    uint cr, cc;
                    if (c.AttrUnqualified("r") is { } reference)
                    {
                        if (ParseRef(reference) is not { } rc) continue;
                        (cr, cc) = rc;
                    }
                    else
                    {
                        (cr, cc) = (r, nextCol);
                    }
                    nextCol = cc + 1;
                    if (cr >= MaxRows || cc >= MaxCols) continue;
                    string text = CellText(c, shared, styles, date1904);
                    if (text.Length != 0) outp.Cells[(cr, cc)] = text;
                }
            }
        }
        foreach (var mc in worksheet.FindAll(Ns.Sml, "mergeCells"))
        {
            foreach (var merge in mc.FindAll(Ns.Sml, "mergeCell"))
            {
                if (merge.AttrUnqualified("ref") is not { } reference || ParseRegion(reference) is not { } region)
                {
                    Log.Debug("skipping unparseable merge reference");
                    continue;
                }
                if (region.R1 != region.R2 || region.C1 != region.C2) outp.Merges.Add(region);
            }
        }
        return outp;
    }

    private static uint? Bound(XmlElement e, string name)
    {
        uint? v = ParseU32(e.AttrUnqualified(name));
        return v is { } n && n > 0 ? n - 1 : null;
    }

    private static string CellText(XmlElement c, List<string> shared, Styles styles, bool date1904)
    {
        NumberFormat? fmt = styles.ForCell(c.AttrUnqualified("s"));
        string Value() => c.Find(Ns.Sml, "v")?.Text() ?? "";
        switch (c.AttrUnqualified("t") ?? "n")
        {
            case "s":
            {
                string v = Value();
                ulong? i = ParseIndex(v.Trim());
                if (i is { } index && index < (ulong)shared.Count) return FormatAsText(fmt, shared[(int)index]);
                Log.Debug($"shared string index {PathResolver.DebugQuote(v)} out of range");
                return "";
            }
            case "str":
                return FormatAsText(fmt, Text.CleanText(Value()));
            case "inlineStr":
            {
                string text = c.Find(Ns.Sml, "is") is { } item ? Text.CleanText(RichText(item)) : "";
                return FormatAsText(fmt, text);
            }
            case "b":
                return Value().Trim() switch
                {
                    "1" or "true" => "TRUE",
                    "0" or "false" => "FALSE",
                    _ => "",
                };
            case "e" or "d":
                return Text.CleanText(Value());
            default:
            {
                string v = Value().Trim();
                if (v.Length == 0) return "";
                if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double n))
                {
                    Log.Debug($"unparseable numeric cell value {PathResolver.DebugQuote(v)}");
                    return "";
                }
                return RenderNumber(fmt, n, date1904);
            }
        }
    }

    internal static string RenderNumber(NumberFormat? fmt, double n, bool date1904)
    {
        string text;
        if (fmt is null) text = SheetParser.FormatFloat(n);
        else
        {
            text = fmt.FormatNumber(n) switch
            {
                Rendered.General g => g.Prefix + SheetParser.FormatFloat(g.Value) + g.Suffix,
                Rendered.Text t => t.Value,
                Rendered.DateTime d => RenderSerial(n, d.Parts, date1904),
                _ => SheetParser.FormatFloat(n),
            };
        }
        return Text.CleanText(text);
    }

    internal static string FormatAsText(NumberFormat? fmt, string text) =>
        fmt?.FormatText(text) is { } s ? Text.CleanText(s) : text;

    /// Materialize a sheet's grid: visibility filtering, the populated extent
    /// widened to cover intersecting merge regions, and merges remapped onto
    /// the surviving rows and columns.
    internal static Table? BuildTable(SheetContent sheet, ref ulong slots)
    {
        var hiddenRows = sheet.HiddenRows.ToList();
        hiddenRows.Sort();
        var hiddenCols = ExpandRanges(sheet.HiddenCols);
        bool HiddenRow(uint r) => hiddenRows.BinarySearch(r) >= 0;
        bool HiddenCol(uint c) => hiddenCols.BinarySearch(c) >= 0;

        var cells = new Dictionary<(uint Row, uint Col), List<Inline>>();
        foreach (var (at, boxes) in sheet.Checkboxes)
        {
            if (at.Row < MaxRows && at.Col < MaxCols)
            {
                sheet.Cells.Remove(at, out string? text);
                cells[at] = Controls.CellInlines(text, boxes);
            }
        }
        foreach (var (at, text) in sheet.Cells) cells[at] = [Inline.Plain(text)];

        // A merge with no surviving row or column disappears with its content.
        // One whose origin is hidden keeps its content at the first surviving
        // position it covers.
        var merges = new List<(uint R1, uint C1, uint R2, uint C2)>();
        foreach (var (r1, c1, r2, c2) in sheet.Merges)
        {
            if (FirstVisible(hiddenRows, r1, r2) is not { } vr) continue;
            if (FirstVisible(hiddenCols, c1, c2) is not { } vc) continue;
            if ((vr, vc) != (r1, c1) && cells.Remove((r1, c1), out var moved)) cells[(vr, vc)] = moved;
            merges.Add((r1, c1, r2, c2));
        }

        uint br1 = 0, bc1 = 0, br2 = 0, bc2 = 0;
        bool any = false;
        foreach (var (r, c) in cells.Keys)
        {
            if (HiddenRow(r) || HiddenCol(c)) continue;
            if (!any) { br1 = br2 = r; bc1 = bc2 = c; any = true; }
            else
            {
                br1 = Math.Min(br1, r); bc1 = Math.Min(bc1, c);
                br2 = Math.Max(br2, r); bc2 = Math.Max(bc2, c);
            }
        }
        if (!any) return null;

        merges = merges.FindAll(m => m.R1 <= br2 && m.R2 >= br1 && m.C1 <= bc2 && m.C2 >= bc1);
        foreach (var (mr1, mc1, mr2, mc2) in merges)
        {
            br1 = Math.Min(br1, mr1); bc1 = Math.Min(bc1, mc1);
            br2 = Math.Max(br2, mr2); bc2 = Math.Max(bc2, mc2);
        }

        var rowMap = new List<uint>();
        for (uint r = br1; r <= br2; r++) if (!HiddenRow(r)) rowMap.Add(r);
        var colMap = new List<uint>();
        for (uint c = bc1; c <= bc2; c++) if (!HiddenCol(c)) colMap.Add(c);
        if (rowMap.Count == 0 || colMap.Count == 0) return null;

        slots = SaturatingAdd(slots, (ulong)rowMap.Count * (ulong)colMap.Count);
        if (slots > Limits.MaxGridSlots)
        {
            throw ConvertException.ResourceLimit("max_grid_slots", $"workbook extent covers {slots} grid positions");
        }

        var origins = new Dictionary<(int Row, int Col), (uint ColSpan, uint RowSpan)>();
        var covered = new HashSet<(int Row, int Col)>();
        ulong expansion = 0;
        foreach (var (mr1, mc1, mr2, mc2) in merges)
        {
            (int r0, int rn) = VisibleSpan(rowMap, mr1, mr2);
            (int c0, int cn) = VisibleSpan(colMap, mc1, mc2);
            if (rn * cn <= 1) continue;
            expansion = SaturatingAdd(expansion, (ulong)rn * (ulong)cn - 1);
            if (expansion > Limits.MaxExpansion)
            {
                throw ConvertException.ResourceLimit("max_expansion", "merge region expansion exceeds the content budget");
            }
            origins[(r0, c0)] = ((uint)cn, (uint)rn);
            for (int r = r0; r < r0 + rn; r++)
            {
                for (int c = c0; c < c0 + cn; c++)
                {
                    if ((r, c) != (r0, c0)) covered.Add((r, c));
                }
            }
        }

        var builder = new GridBuilder();
        builder.KeepCoveredTail();
        for (int ri = 0; ri < rowMap.Count; ri++)
        {
            builder.NextRow();
            for (int ci = 0; ci < colMap.Count; ci++)
            {
                if (covered.Contains((ri, ci))) { builder.Covered(); continue; }
                var cell = cells.Remove((rowMap[ri], colMap[ci]), out var inlines)
                    ? Cell.FromInlines(inlines)
                    : new Cell([]);
                if (origins.TryGetValue((ri, ci), out var span))
                {
                    builder.Place(Cell.Spanning(cell.Blocks, span.ColSpan, span.RowSpan));
                }
                else builder.Place(cell);
            }
        }
        var table = builder.Finish(TableKind.Data);
        if (table.Grid.Count == 0) return null;
        table.HeaderRows = Header.ResolveHeaderRows(table, 0);
        return table;
    }

    private static ulong SaturatingAdd(ulong a, ulong b) =>
        a > ulong.MaxValue - b ? ulong.MaxValue : a + b;

    private static (int Start, int Count) VisibleSpan(List<uint> map, uint lo, uint hi)
    {
        int a = PartitionPoint(map, x => x < lo);
        int b = PartitionPoint(map, x => x <= hi);
        return (a, b - a);
    }

    private static int PartitionPoint(List<uint> list, Func<uint, bool> pred)
    {
        int a = 0, b = list.Count;
        while (a < b)
        {
            int mid = (a + b) / 2;
            if (pred(list[mid])) a = mid + 1;
            else b = mid;
        }
        return a;
    }

    /// Flatten inclusive ranges into a sorted, deduplicated coordinate list.
    private static List<uint> ExpandRanges(List<(uint Min, uint Max)> ranges)
    {
        ranges.Sort();
        var outp = new List<uint>();
        uint next = 0;
        foreach (var (a, b) in ranges)
        {
            for (uint v = Math.Max(a, next); v <= b; v++) outp.Add(v);
            next = Math.Max(next, b == uint.MaxValue ? uint.MaxValue : b + 1);
        }
        return outp;
    }

    /// First coordinate in lo..=hi absent from the sorted hidden list.
    private static uint? FirstVisible(List<uint> hidden, uint lo, uint hi)
    {
        int start = PartitionPoint(hidden, h => h < lo);
        int a = 0, b = hidden.Count - start;
        while (a < b)
        {
            int mid = (a + b) / 2;
            if (hidden[start + mid] == lo + (uint)mid) a = mid + 1;
            else b = mid;
        }
        ulong first = (ulong)lo + (uint)a;
        return first <= hi ? (uint)first : null;
    }

    /// Elapsed formats render as a duration, sub-day serials as a time of day,
    /// everything else as an ISO-like date with the midnight time omitted.
    internal static string RenderSerial(double serial, DateParts parts, bool date1904)
    {
        if (!double.IsFinite(serial)) return SheetParser.FormatFloat(serial);
        if (parts.Elapsed) return SheetParser.FormatDurationDays(serial);
        if (!parts.Date) return SheetParser.FormatTimeOfDay(serial - Math.Truncate(serial));
        if (Math.Abs(serial) < 1.0)
        {
            return parts.Time ? SheetParser.FormatTimeOfDay(serial) : SheetParser.FormatFloat(serial);
        }
        if (serial < 0.0 || serial >= 2_958_466.0) return SheetParser.FormatFloat(serial);
        long days = (long)Math.Truncate(serial);
        // The fictitious 1900-02-29 has no date to render; tested before the
        // seconds carry so a value late on serial 59 keeps its own date.
        if (!date1904 && days == 60) return SheetParser.FormatFloat(serial);
        long secs = (long)Math.Round((serial - Math.Truncate(serial)) * 86_400.0, MidpointRounding.AwayFromZero);
        if (secs >= 86_400) { secs = 0; days++; }
        long civilDays = date1904
            ? days + DaysFromCivil(1904, 1, 1)
            : days - (days >= 60 ? 1 : 0) + DaysFromCivil(1899, 12, 31);
        (long y, uint m, uint d) = CivilFromDays(civilDays);
        if (y is < 1 or > 9999) return SheetParser.FormatFloat(serial);
        string outp = $"{y:D4}-{m:D2}-{d:D2}";
        if (parts.Time && secs != 0) outp += $" {secs / 3600:D2}:{secs % 3600 / 60:D2}:{secs % 60:D2}";
        return outp;
    }

    private static long DaysFromCivil(long y, uint m, uint d)
    {
        y -= m <= 2 ? 1 : 0;
        long era = NumberFormat.DivEuclid(y, 400);
        long yoe = y - era * 400;
        long mp = (m + 9) % 12;
        long doy = (153 * mp + 2) / 5 + d - 1;
        long doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
        return era * 146_097 + doe - 719_468;
    }

    private static (long Y, uint M, uint D) CivilFromDays(long z)
    {
        z += 719_468;
        long era = NumberFormat.DivEuclid(z, 146_097);
        long doe = z - era * 146_097;
        long yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
        long y = yoe + era * 400;
        long doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
        long mp = (5 * doy + 2) / 153;
        uint d = (uint)(doy - (153 * mp + 2) / 5 + 1);
        uint m = (uint)(mp < 10 ? mp + 3 : mp - 9);
        return (y + (m <= 2 ? 1 : 0), m, d);
    }

    /// A cell reference (C3) as zero-based (row, column); bijective base-26.
    internal static (uint Row, uint Col)? ParseRef(string r)
    {
        int digitsAt = -1;
        for (int i = 0; i < r.Length; i++)
        {
            if (r[i] is >= '0' and <= '9') { digitsAt = i; break; }
        }
        if (digitsAt < 0) return null;
        string letters = r[..digitsAt], digits = r[digitsAt..];
        if (letters.Length == 0) return null;
        uint col = 0;
        foreach (char ch in letters)
        {
            if (!char.IsAsciiLetter(ch)) return null;
            col = col * 26u + (uint)(char.ToUpperInvariant(ch) - 'A' + 1);
            if (col > MaxCols) return null;
        }
        if (ParseU32(digits) is not { } row || row is < 1 or > MaxRows) return null;
        return (row - 1, col - 1);
    }

    private static (uint R1, uint C1, uint R2, uint C2)? ParseRegion(string r)
    {
        int colon = r.IndexOf(':');
        string a = colon < 0 ? r : r[..colon];
        string b = colon < 0 ? r : r[(colon + 1)..];
        if (ParseRef(a.Trim()) is not { } first || ParseRef(b.Trim()) is not { } second) return null;
        return (Math.Min(first.Row, second.Row), Math.Min(first.Col, second.Col),
                Math.Max(first.Row, second.Row), Math.Max(first.Col, second.Col));
    }

    private static bool BoolAttr(string? v) => v?.Trim() is "1" or "true";

    private static uint? ParseU32(string? s) => ParseIndex(s) is { } v && v <= uint.MaxValue ? (uint)v : null;

    /// Rust's unsigned from_str: optional '+', then ASCII digits only.
    private static ulong? ParseIndex(string? s)
    {
        if (s is null) return null;
        ReadOnlySpan<char> t = s;
        if (t.Length > 0 && t[0] == '+') t = t[1..];
        return ulong.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out ulong v) ? v : null;
    }
}

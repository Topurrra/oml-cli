using System.Globalization;
using System.Text;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Render.Markdown;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Sheet;

/// SpreadsheetML reader (.xlsx / .xlsm): visible sheets, shared strings, cell
/// number formats from xl/styles.xml, and merge regions remapped onto the
/// surviving grid.
internal static class Xlsx
{
    internal const string SharedStringsRel =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/sharedStrings";
    internal const string CommentsRel =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/comments";

    internal const uint MaxRows = 1_048_576;
    internal const uint MaxCols = 16_384;

    internal readonly record struct CellComment(uint Row, uint Col, string CellRef, string Author, string Text);

    /// A cell hyperlink (`hyperlinks/hyperlink`): the region it covers and where it points.
    internal readonly record struct CellLink(uint R1, uint C1, uint R2, uint C2, LinkTarget Target);

    private readonly record struct LoadedSheet(
        string Name,
        string Part,
        bool IsHidden,
        byte[]? XmlBytes,
        Dictionary<(uint Row, uint Col), List<Checkbox>> Checkboxes,
        List<CellComment> Comments,
        List<CellLink> Links);

    private readonly record struct ProcessedSheet(
        string Name,
        bool IsHidden,
        bool Failed,
        ulong SlotsUsed,
        Table? Table,
        StringBuilder? Markdown,
        int HiddenRowsOmitted,
        int HiddenColsOmitted,
        List<Note> Notes,
        List<List<Block>> HeaderFooterSections);

    public static Document Parse(Package.Package pkg, string wbPart, ConvertOptions? options = null)
    {
        var opts = options ?? ConvertOptions.Default;
        var (sheets, hiddenSheetNames, shared, styles, date1904, meta) = LoadWorkbookMeta(pkg, wbPart, opts);
        bool multiSheet = sheets.Count > 1;
        var results = ProcessSheets(sheets, shared, styles, date1904, directMarkdown: false, opts);

        var doc = new Document { Metadata = meta };
        var assets = new AssetSink();
        var drawings = SheetDrawingBlocks(pkg, sheets, opts, assets, out int hiddenShapes);
        AssembleDocument(doc, sheets.Count, hiddenSheetNames, multiSheet, results, opts, SheetCharts(pkg, sheets, opts),
            opts.Provenance ? sheets.ConvertAll(s => s.Part) : null, drawings, hiddenShapes);
        doc.Assets = assets.Assets;
        return doc;
    }

    /// Per-sheet blocks for pictures (alt text) and text boxes drawn on the sheet, null when no sheet has any.
    /// `hiddenShapes` counts hidden objects left out.
    private static List<Block>?[]? SheetDrawingBlocks(
        Package.Package pkg, List<LoadedSheet> sheets, ConvertOptions opts, AssetSink assets, out int hiddenShapes)
    {
        hiddenShapes = 0;
        bool omitHidden = !opts.IncludeHidden && opts.EmitHiddenNotice;
        List<Block>?[]? all = null;
        for (int i = 0; i < sheets.Count; i++)
        {
            if (sheets[i].XmlBytes is null) continue;
            var blocks = SheetDrawings.Blocks(pkg, sheets[i].Part, assets, omitHidden, ref hiddenShapes);
            if (blocks is null) continue;
            (all ??= new List<Block>?[sheets.Count])[i] = blocks;
        }
        return all;
    }

    public static string ToMarkdown(Package.Package pkg, string wbPart, ConvertOptions? options = null)
    {
        var opts = options ?? ConvertOptions.Default;
        var (sheets, hiddenSheetNames, shared, styles, date1904, meta) = LoadWorkbookMeta(pkg, wbPart, opts);
        bool hasCommentsOrHeaders = false;
        {
            for (int i = 0; i < sheets.Count; i++)
            {
                if (sheets[i].Links.Count > 0 ||
                    (opts.IncludeComments && sheets[i].Comments.Count > 0) ||
                    (opts.IncludeHeadersAndFooters && sheets[i].XmlBytes is { } b && b.AsSpan().IndexOf("headerFooter"u8) >= 0))
                {
                    hasCommentsOrHeaders = true;
                    break;
                }
            }
        }
        bool multiSheet = sheets.Count > 1;
        var charts = SheetCharts(pkg, sheets, opts);
        var drawings = SheetDrawingBlocks(pkg, sheets, opts, new AssetSink(), out int hiddenShapes);
        bool directMarkdown = !hasCommentsOrHeaders && charts is null && drawings is null && hiddenShapes == 0;
        var results = ProcessSheets(sheets, shared, styles, date1904, directMarkdown, opts);

        if (!directMarkdown)
        {
            var doc = new Document { Metadata = meta };
            AssembleDocument(doc, sheets.Count, hiddenSheetNames, multiSheet, results, opts, charts, null, drawings, hiddenShapes);
            return MarkdownRenderer.Render(doc, opts);
        }

        int failed = 0;
        ulong slots = 0;
        int totalCap = 0;
        int totalHiddenRows = 0;
        int totalHiddenCols = 0;
        for (int i = 0; i < results.Length; i++)
        {
            ref readonly var res = ref results[i];
            if (res.Failed) { failed++; continue; }
            slots = SaturatingAdd(slots, res.SlotsUsed);
            if (slots > Limits.MaxGridSlots)
                throw ConvertException.ResourceLimit("max_grid_slots", $"workbook extent covers {slots} grid positions");
            totalHiddenRows += res.HiddenRowsOmitted;
            totalHiddenCols += res.HiddenColsOmitted;
            if (res.Markdown is { } sb) totalCap += sb.Length + 128;
        }
        if (sheets.Count != 0 && failed == sheets.Count)
        {
            throw ConvertException.Malformed("no sheet in the workbook could be read");
        }

        var notices = BuildHiddenNotices(hiddenSheetNames, totalHiddenRows, totalHiddenCols, opts);
        bool hasFrontMatter = opts.IncludeFrontMatter && meta is { IsEmpty: false };
        if (totalCap == 0 && !hasFrontMatter && notices.Count == 0) return "";

        var outSb = new StringBuilder(totalCap + 256);
        var rc = new Ctx([], AnchorMap.Empty, opts);
        bool any = false;
        if (hasFrontMatter && meta is not null)
        {
            MarkdownRenderer.AppendFrontMatter(outSb, meta);
            any = true;
        }

        for (int i = 0; i < results.Length; i++)
        {
            ref readonly var res = ref results[i];
            if (res.Failed || res.Markdown is null || res.Markdown.Length == 0) continue;
            if (multiSheet || res.IsHidden)
            {
                string headingRaw = res.IsHidden ? $"{res.Name} (hidden)" : res.Name;
                string headingText = InlineRenderer.RenderInlines([Inline.Plain(headingRaw)], InlineContext.Heading, rc).Trim();
                if (headingText.Length != 0)
                {
                    if (any) outSb.Append("\n\n");
                    outSb.Append("## ").Append(headingText);
                    any = true;
                }
            }
            if (any) outSb.Append("\n\n");
            outSb.Append(res.Markdown);
            any = true;
        }
        foreach (string notice in notices)
        {
            if (any) outSb.Append("\n\n");
            any = true;
            outSb.Append('*').Append(notice).Append('*');
        }
        if (!any) return "";
        outSb.Append('\n');
        return outSb.ToString();
    }

    private static void AssembleDocument(
        Document doc,
        int sheetCount,
        List<string> hiddenSheetNames,
        bool multiSheet,
        ProcessedSheet[] results,
        ConvertOptions opts,
        List<Block>?[]? charts = null,
        List<string>? sheetParts = null,
        List<Block>?[]? drawings = null,
        int hiddenShapes = 0)
    {
        int failed = 0;
        ulong slots = 0;
        int totalHiddenRows = 0;
        int totalHiddenCols = 0;
        var allHeaderSections = new List<IReadOnlyList<Block>>();
        bool anyLinks = false;
        foreach (var r in results) anyLinks |= r.Table is { HasLinks: true };

        for (int i = 0; i < results.Length; i++)
        {
            ref readonly var res = ref results[i];
            if (res.Failed) { failed++; continue; }
            totalHiddenRows += res.HiddenRowsOmitted;
            totalHiddenCols += res.HiddenColsOmitted;
            if (res.HeaderFooterSections.Count > 0)
            {
                foreach (var sec in res.HeaderFooterSections) allHeaderSections.Add(sec);
            }
            if (res.Table is null && charts?[i] is not { Count: > 0 } && drawings?[i] is not { Count: > 0 }) continue;
            if (res.Table is not null)
            {
                slots = SaturatingAdd(slots, res.SlotsUsed);
                if (slots > Limits.MaxGridSlots)
                    throw ConvertException.ResourceLimit("max_grid_slots", $"workbook extent covers {slots} grid positions");
            }
            int sheetFirstBlock = doc.Blocks.Count;
            if (multiSheet || res.IsHidden)
            {
                string heading = res.IsHidden ? $"{res.Name} (hidden)" : res.Name;
                // With internal cell links the heading is their target (`location="Sheet2!A1"`).
                doc.Blocks.Add(anyLinks
                    ? new Block.Heading(2, res.Name, [Inline.Plain(heading)])
                    : Block.HeadingBlock(2, [Inline.Plain(heading)]));
            }
            if (res.Table is not null) doc.Blocks.Add(new Block.TableBlock(res.Table));
            if (charts?[i] is { } sheetCharts) doc.Blocks.AddRange(sheetCharts);
            if (drawings?[i] is { } sheetDrawings) doc.Blocks.AddRange(sheetDrawings);
            if (opts.Provenance)
                ProvenanceFill.Sheet(doc.Blocks, sheetFirstBlock, sheetParts?[i], i + 1);
            if (res.Table is null) continue;
            if (res.Notes.Count > 0) doc.Notes.AddRange(res.Notes);
        }
        if (sheetCount != 0 && failed == sheetCount)
        {
            throw ConvertException.Malformed("no sheet in the workbook could be read");
        }
        if (opts.IncludeHeadersAndFooters && allHeaderSections.Count > 0)
        {
            doc.HeadersAndFooters = HeadersFooters.Deduplicate(allHeaderSections, opts);
        }
        doc.Notices.AddRange(BuildHiddenNotices(hiddenSheetNames, totalHiddenRows, totalHiddenCols, opts));
        if (hiddenShapes > 0) doc.Notices.Add($"{hiddenShapes} hidden shape(s) omitted; pass --hidden to include.");
    }

    internal static List<string> BuildHiddenNotices(
        List<string> hiddenSheetNames, int hiddenRows, int hiddenCols, ConvertOptions opts)
    {
        var notices = new List<string>();
        if (opts.IncludeHidden || !opts.EmitHiddenNotice) return notices;
        if (hiddenSheetNames.Count > 0)
        {
            notices.Add(
                $"{hiddenSheetNames.Count} hidden sheet(s) omitted ({string.Join(", ", hiddenSheetNames)}); pass --hidden to include.");
        }
        if (hiddenRows > 0 || hiddenCols > 0)
        {
            if (hiddenRows > 0 && hiddenCols > 0)
                notices.Add($"{hiddenRows} hidden row(s) and {hiddenCols} hidden column(s) omitted; pass --hidden to include.");
            else if (hiddenRows > 0)
                notices.Add($"{hiddenRows} hidden row(s) omitted; pass --hidden to include.");
            else
                notices.Add($"{hiddenCols} hidden column(s) omitted; pass --hidden to include.");
        }
        return notices;
    }

    private static (
        List<LoadedSheet> Sheets,
        List<string> HiddenSheetNames,
        List<string> Shared,
        Styles Styles,
        bool Date1904,
        DocumentMetadata? Metadata)
        LoadWorkbookMeta(Package.Package pkg, string wbPart, ConvertOptions opts)
    {
        var meta = Metadata.ReadOoxmlCore(pkg);
        var workbook = pkg.RequiredXmlPart(wbPart);
        if (workbook.ChildElems().FirstOrDefault()?.Is(Ns.Sml, "workbook") != true)
        {
            throw ConvertException.Malformed("main part is not a workbook");
        }
        var wbRels = Relationships.ReadRels(pkg, Relationships.RelsPartFor(wbPart));
        bool date1904 = BoolAttr(workbook.FirstDescendant(Ns.Sml, "workbookPr")?.AttrUnqualified("date1904"));

        var ssPartName = SiblingPartName(wbRels, wbPart, SharedStringsRel, "sharedStrings.xml");
        byte[]? ssBytes = pkg.OptionalPart(ssPartName);
        pkg.ReleasePart(ssPartName);
        List<string> shared = [];
        if (ssBytes is not null)
        {
            if (!XlsxFast.TryReadSharedStrings(ssBytes, out shared))
            {
                try { shared = SharedStrings(XmlParser.ParseXml(ssBytes)); }
                catch (ConvertException e) when (!e.IsFatal) { Log.Warn($"skipping corrupt part {ssPartName}: {e.Message}"); }
            }
        }
        var styles = Styles.Read(SiblingPart(pkg, wbRels, wbPart, RelType.Styles, "styles.xml"));

        var loaded = new List<LoadedSheet>();
        var hiddenSheetNames = new List<string>();
        if (workbook.FirstDescendant(Ns.Sml, "sheets") is { } sheetList)
        {
            foreach (var sheet in sheetList.FindAll(Ns.Sml, "sheet"))
            {
                string name = sheet.AttrUnqualified("name") ?? "";
                bool isHidden = sheet.AttrUnqualified("state") is "hidden" or "veryHidden";
                if (isHidden && !opts.IncludeHidden)
                {
                    hiddenSheetNames.Add(name);
                    continue;
                }
                string? target = sheet.AttrQualified(Ns.R, "id") is { } rid ? wbRels.InternalTarget(rid) : null;
                if (target is null)
                {
                    Log.Warn($"skipping sheet {PathResolver.DebugQuote(name)} with no worksheet relationship");
                    continue;
                }
                try
                {
                    string part = PathResolver.Resolve(wbPart, target).Path;
                    byte[]? wsBytes = pkg.OptionalPart(part);
                    pkg.ReleasePart(part);
                    var checkboxes = Controls.ReadVmlCheckboxes(pkg, part);
                    var comments = opts.IncludeComments ? ReadCommentsForSheet(pkg, part) : [];
                    var links = ReadLinks(pkg, part, wsBytes);
                    loaded.Add(new LoadedSheet(name, part, isHidden, wsBytes, checkboxes, comments, links));
                }
                catch (ConvertException e) when (!e.IsFatal)
                {
                    Log.Warn($"skipping sheet {PathResolver.DebugQuote(name)} with unresolvable target: {e.Message}");
                }
            }
        }
        return (loaded, hiddenSheetNames, shared, styles, date1904, meta);
    }

    /// Opt-in (Charts) per-sheet chart blocks, null when off or when no sheet has a chart.
    private static List<Block>?[]? SheetCharts(Package.Package pkg, List<LoadedSheet> sheets, ConvertOptions opts)
    {
        if (!opts.Charts) return null;
        List<Block>?[]? charts = null;
        for (int i = 0; i < sheets.Count; i++)
        {
            if (sheets[i].XmlBytes is null) continue;
            var blocks = ChartExtractor.SheetBlocks(pkg, sheets[i].Part);
            if (blocks.Count == 0) continue;
            (charts ??= new List<Block>?[sheets.Count])[i] = blocks;
        }
        return charts;
    }

    private static ProcessedSheet[] ProcessSheets(
        List<LoadedSheet> sheets,
        List<string> shared,
        Styles styles,
        bool date1904,
        bool directMarkdown,
        ConvertOptions opts)
    {
        var results = new ProcessedSheet[sheets.Count];
        if (sheets.Count == 0) return results;

        if (sheets.Count > 1 && ParallelContext.Depth == 0)
        {
            Parallel.For(0, sheets.Count, i =>
            {
                ParallelContext.Depth++;
                try
                {
                    results[i] = ProcessSingleSheet(i, sheets[i], shared, styles, date1904, directMarkdown, opts);
                }
                finally
                {
                    ParallelContext.Depth--;
                }
            });
        }
        else
        {
            for (int i = 0; i < sheets.Count; i++)
            {
                results[i] = ProcessSingleSheet(i, sheets[i], shared, styles, date1904, directMarkdown, opts);
            }
        }
        return results;
    }

    private static ProcessedSheet ProcessSingleSheet(
        int sheetIdx,
        LoadedSheet sheet,
        List<string> shared,
        Styles styles,
        bool date1904,
        bool directMarkdown,
        ConvertOptions opts)
    {
        if (sheet.XmlBytes is null)
        {
            Log.Warn($"skipping unreadable sheet {PathResolver.DebugQuote(sheet.Name)}");
            return new ProcessedSheet(sheet.Name, sheet.IsHidden, Failed: true, 0, null, null, 0, 0, [], []);
        }

        ulong localSlots = 0;
        bool needDomForFormulas = opts.IncludeFormulas && sheet.XmlBytes.AsSpan().IndexOf("<f"u8) >= 0;
        bool needDomForHeaders = opts.IncludeHeadersAndFooters && sheet.XmlBytes.AsSpan().IndexOf("headerFooter"u8) >= 0;
        if (!needDomForFormulas && !needDomForHeaders &&
            XlsxFast.TryReadWorksheet(sheet.XmlBytes, shared, styles, date1904, out var fast))
        {
            if (directMarkdown &&
                sheet.Comments.Count == 0 &&
                sheet.Links.Count == 0 &&
                (!opts.EmitSpanMarkers || fast.Merges.Count == 0) &&
                XlsxFast.TryRenderSheetMarkdownDirect(fast, sheet.Checkboxes, ref localSlots, out var mdSb))
            {
                return new ProcessedSheet(sheet.Name, sheet.IsHidden, Failed: false, localSlots, null, mdSb, 0, 0, [], []);
            }
            var contentFast = XlsxFast.ToSheetContent(fast, sheet.Checkboxes);
            contentFast.Comments = sheet.Comments;
            contentFast.Links = sheet.Links;
            var sheetNotes = new List<Note>();
            var tableFast = BuildTable(contentFast, opts, sheetIdx, sheetNotes, ref localSlots, out int hrFast, out int hcFast);
            return ToProcessed(sheet.Name, sheet.IsHidden, localSlots, tableFast, directMarkdown, opts, hrFast, hcFast, sheetNotes, []);
        }

        XmlElement? wsElem;
        try
        {
            wsElem = XmlParser.ParseXml(sheet.XmlBytes).Find(Ns.Sml, "worksheet");
        }
        catch (ConvertException e) when (!e.IsFatal)
        {
            Log.Warn($"skipping corrupt part {sheet.Part}: {e.Message}");
            wsElem = null;
        }
        if (wsElem is null)
        {
            Log.Warn($"skipping unreadable sheet {PathResolver.DebugQuote(sheet.Name)}");
            return new ProcessedSheet(sheet.Name, sheet.IsHidden, Failed: true, 0, null, null, 0, 0, [], []);
        }

        var content = ReadSheet(wsElem, shared, styles, date1904, opts.IncludeFormulas);
        content.Checkboxes = sheet.Checkboxes;
        content.Comments = sheet.Comments;
        content.Links = sheet.Links;
        var hfSections = opts.IncludeHeadersAndFooters ? ReadHeaderFooterSections(wsElem) : [];
        var notes = new List<Note>();
        var table = BuildTable(content, opts, sheetIdx, notes, ref localSlots, out int hr, out int hc);
        return ToProcessed(sheet.Name, sheet.IsHidden, localSlots, table, directMarkdown, opts, hr, hc, notes, hfSections);
    }

    private static ProcessedSheet ToProcessed(
        string name,
        bool isHidden,
        ulong localSlots,
        Table? table,
        bool directMarkdown,
        ConvertOptions opts,
        int hiddenRowsOmitted,
        int hiddenColsOmitted,
        List<Note> notes,
        List<List<Block>> hfSections)
    {
        if (table is null)
            return new ProcessedSheet(name, isHidden, Failed: false, localSlots, null, null, hiddenRowsOmitted, hiddenColsOmitted, [], hfSections);
        if (!directMarkdown)
            return new ProcessedSheet(name, isHidden, Failed: false, localSlots, table, null, hiddenRowsOmitted, hiddenColsOmitted, notes, hfSections);
        var sb = new StringBuilder();
        bool ok = TableRenderer.AppendTable(table, new Ctx([], AnchorMap.Empty, opts), sb);
        return new ProcessedSheet(name, isHidden, Failed: false, localSlots, null, ok ? sb : null, hiddenRowsOmitted, hiddenColsOmitted, notes, hfSections);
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
    internal sealed class Styles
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

        public NumberFormat? ForCellIndex(ulong? idx)
        {
            ulong i = idx ?? 0;
            return i < (ulong)_xfs.Count ? _xfs[(int)i] : null;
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
        public List<CellComment> Comments = [];
        public List<CellLink> Links = [];
        public HashSet<uint> HiddenRows = [];
        public List<(uint Min, uint Max)> HiddenCols = [];
        public List<(uint R1, uint C1, uint R2, uint C2)> Merges = [];
    }

    private static SheetContent ReadSheet(
        XmlElement worksheet, List<string> shared, Styles styles, bool date1904, bool includeFormulas = false)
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
                    string text = CellText(c, shared, styles, date1904, includeFormulas);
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

    /// The sheet's `hyperlinks` block, read without parsing the sheet data: the element is cut out of the part
    /// bytes and parsed under the worksheet root's start tag (which carries the namespace declarations).
    private static List<CellLink> ReadLinks(Package.Package pkg, string sheetPart, byte[]? xml)
    {
        if (xml is null) return [];
        var span = xml.AsSpan();
        int from = 0, open = -1, nameAt = -1;
        while (open < 0)
        {
            int hit = span[from..].IndexOf("hyperlinks"u8);
            if (hit < 0) return [];
            hit += from;
            from = hit + 10;
            int lt = hit - 1;
            while (lt >= 0 && span[lt] != '<' && span[lt] != '>' && span[lt] != ' ') lt--;
            if (lt < 0 || span[lt] != '<' || from >= span.Length || span[from] is not ((byte)'>' or (byte)' ' or (byte)'/')) continue;
            open = lt;
            nameAt = hit;
        }
        // Root start tag: the first element that is not a declaration or comment.
        int root = 0;
        while (true)
        {
            int lt = span[root..].IndexOf((byte)'<');
            if (lt < 0) return [];
            root += lt;
            if (root + 1 < span.Length && span[root + 1] is (byte)'?' or (byte)'!') { root++; continue; }
            break;
        }
        int rootEnd = span[root..].IndexOf((byte)'>');
        if (rootEnd < 0 || root + rootEnd >= open) return [];
        rootEnd += root;
        if (span[rootEnd - 1] == '/') return [];
        int nameEnd = root + 1;
        while (nameEnd < rootEnd && span[nameEnd] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')) nameEnd++;
        var rootName = span[(root + 1)..nameEnd];
        string prefix = Encoding.UTF8.GetString(span[(open + 1)..nameAt]);
        var closeTag = Encoding.UTF8.GetBytes($"</{prefix}hyperlinks>");
        int close = span[open..].IndexOf(closeTag);
        if (close < 0) return [];
        close += open + closeTag.Length;
        var wrapped = new List<byte>(rootEnd - root + 1 + close - open + rootName.Length + 3);
        wrapped.AddRange(span[root..(rootEnd + 1)].ToArray());
        wrapped.AddRange(span[open..close].ToArray());
        wrapped.AddRange("</"u8.ToArray());
        wrapped.AddRange(rootName.ToArray());
        wrapped.Add((byte)'>');

        var links = new List<CellLink>();
        try
        {
            var tree = XmlParser.ParseXml(wrapped.ToArray());
            var block = tree.Find(Ns.Sml, "worksheet")?.Find(Ns.Sml, "hyperlinks");
            if (block is null) return [];
            string relsPart = Relationships.RelsPartFor(sheetPart);
            var rels = pkg.HasPart(relsPart) ? Relationships.ReadRels(pkg, relsPart) : null;
            foreach (var h in block.FindAll(Ns.Sml, "hyperlink"))
            {
                if (h.AttrUnqualified("ref") is not { } reference || ParseRegion(reference) is not { } region) continue;
                LinkTarget? target = null;
                if (h.AttrQualified(Ns.R, "id") is { } rid && rels?.Get(rid) is { } rel)
                {
                    target = Fields.ClassifyRelTarget(rel.Mode == TargetMode.External, rel.Target);
                    if (h.AttrUnqualified("location") is { Length: > 0 } frag && target is LinkTarget.External ext && !ext.Url.Contains('#'))
                        target = new LinkTarget.External($"{ext.Url}#{frag}");
                }
                else if (h.AttrUnqualified("location") is { Length: > 0 } location)
                {
                    // "Sheet2!A1" or "'My Sheet'!A1": the target is the sheet (its heading); a defined name has no target here.
                    int bang = location.LastIndexOf('!');
                    if (bang > 0)
                    {
                        string sheetName = location[..bang];
                        if (sheetName.Length > 1 && sheetName[0] == '\'' && sheetName[^1] == '\'')
                            sheetName = sheetName[1..^1].Replace("''", "'");
                        target = new LinkTarget.Anchor(sheetName);
                    }
                }
                if (target is null or { IsEmpty: true }) continue;
                links.Add(new CellLink(region.R1, region.C1, region.R2, region.C2, target));
            }
        }
        catch (ConvertException e) when (!e.IsFatal)
        {
            Log.Warn($"skipping hyperlinks of {sheetPart}: {e.Message}");
            return [];
        }
        return links;
    }

    private static List<CellComment> ReadCommentsForSheet(Package.Package pkg, string sheetPart)
    {
        string relsPart = Relationships.RelsPartFor(sheetPart);
        if (!pkg.HasPart(relsPart)) return [];
        var rels = Relationships.ReadRels(pkg, relsPart);
        string? commentTarget = null;
        foreach (var (_, rel) in rels.Iter())
        {
            if (rel.RelType == CommentsRel && rel.Mode == TargetMode.Internal)
            {
                commentTarget = rel.Target;
                break;
            }
        }
        if (commentTarget is null) return [];
        string commentPart;
        try { commentPart = PathResolver.Resolve(sheetPart, commentTarget).Path; }
        catch (ConvertException) { return []; }

        var root = pkg.OptionalXmlPart(commentPart);
        if (root is null) return [];

        var authors = new List<string>();
        if (root.FirstDescendant(Ns.Sml, "authors") is { } authorsEl)
        {
            foreach (var a in authorsEl.FindAll(Ns.Sml, "author"))
                authors.Add(Text.CleanText(a.Text()).Trim());
        }

        var result = new List<CellComment>();
        if (root.FirstDescendant(Ns.Sml, "commentList") is { } listEl)
        {
            foreach (var cm in listEl.FindAll(Ns.Sml, "comment"))
            {
                string cellRef = cm.AttrUnqualified("ref") ?? "";
                if (ParseRef(cellRef) is not { } rc) continue;
                int authorIdx = int.TryParse(cm.AttrUnqualified("authorId"), NumberStyles.None, CultureInfo.InvariantCulture, out int ai)
                    ? ai : -1;
                string author = authorIdx >= 0 && authorIdx < authors.Count ? authors[authorIdx] : "";
                string text = cm.Find(Ns.Sml, "text") is { } textEl ? Text.CleanText(RichText(textEl)).Trim() : "";
                if (text.Length == 0) continue;
                result.Add(new CellComment(rc.Row, rc.Col, cellRef, author, text));
            }
        }
        return result;
    }

    private static List<List<Block>> ReadHeaderFooterSections(XmlElement worksheet)
    {
        var sections = new List<List<Block>>();
        foreach (var hf in worksheet.FindAll(Ns.Sml, "headerFooter"))
        {
            foreach (var child in hf.ChildElems())
            {
                string raw = child.Text();
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string cleaned = CleanHeaderFooterText(raw);
                if (cleaned.Length == 0) continue;
                sections.Add([new Block.Paragraph([Inline.Plain(cleaned)])]);
            }
        }
        return sections;
    }

    private static string CleanHeaderFooterText(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char ch = raw[i];
            if (ch != '&')
            {
                sb.Append(ch);
                continue;
            }
            if (i + 1 >= raw.Length) break;
            char next = raw[i + 1];
            if (next == '&')
            {
                sb.Append('&');
                i++;
                continue;
            }
            if (next == '"')
            {
                int close = raw.IndexOf('"', i + 2);
                i = close >= 0 ? close : i + 1;
                continue;
            }
            if (next is 'K' or 'k' && i + 7 < raw.Length)
            {
                i += 7;
                continue;
            }
            if (next is >= '0' and <= '9')
            {
                i++;
                while (i + 1 < raw.Length && raw[i + 1] is >= '0' and <= '9') i++;
                continue;
            }
            if (next is 'L' or 'C' or 'R')
            {
                if (sb.Length > 0 && sb[^1] is not (' ' or '\n')) sb.Append(' ');
                i++;
                continue;
            }
            if (next is 'B' or 'I' or 'U' or 'S' or 'E' or 'X' or 'Y' or 'O' or 'H')
            {
                i++;
                continue;
            }
            if (next is 'P' or 'N' or 'D' or 'T' or 'G' or 'F' or 'A' or 'Z')
            {
                if (next == 'P') sb.Append("[page]");
                else if (next == 'N') sb.Append("[pages]");
                else if (next == 'D') sb.Append("[date]");
                else if (next == 'T') sb.Append("[time]");
                else if (next == 'F') sb.Append("[file]");
                else if (next == 'A') sb.Append("[sheet]");
                i++;
                continue;
            }
        }
        return Text.CleanText(sb.ToString()).Trim();
    }

    private static uint? Bound(XmlElement e, string name)
    {
        uint? v = ParseU32(e.AttrUnqualified(name));
        return v is { } n && n > 0 ? n - 1 : null;
    }

    private static string CellText(
        XmlElement c, List<string> shared, Styles styles, bool date1904, bool includeFormulas = false)
    {
        string cached;
        NumberFormat? fmt = styles.ForCell(c.AttrUnqualified("s"));
        string Value() => c.Find(Ns.Sml, "v")?.Text() ?? "";
        switch (c.AttrUnqualified("t") ?? "n")
        {
            case "s":
            {
                string v = Value();
                ulong? i = ParseIndex(v.Trim());
                if (i is { } index && index < (ulong)shared.Count)
                {
                    cached = FormatAsText(fmt, shared[(int)index]);
                }
                else
                {
                    Log.Debug($"shared string index {PathResolver.DebugQuote(v)} out of range");
                    cached = "";
                }
                break;
            }
            case "str":
                cached = FormatAsText(fmt, Text.CleanText(Value()));
                break;
            case "inlineStr":
            {
                string text = c.Find(Ns.Sml, "is") is { } item ? Text.CleanText(RichText(item)) : "";
                cached = FormatAsText(fmt, text);
                break;
            }
            case "b":
                cached = Value().Trim() switch
                {
                    "1" or "true" => "TRUE",
                    "0" or "false" => "FALSE",
                    _ => "",
                };
                break;
            case "e" or "d":
                cached = Text.CleanText(Value());
                break;
            default:
            {
                string v = Value().Trim();
                if (v.Length == 0)
                {
                    cached = "";
                }
                else if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double n))
                {
                    Log.Debug($"unparseable numeric cell value {PathResolver.DebugQuote(v)}");
                    cached = "";
                }
                else
                {
                    cached = RenderNumber(fmt, n, date1904);
                }
                break;
            }
        }
        if (includeFormulas && c.Find(Ns.Sml, "f") is { } fEl)
        {
            string formula = Text.CleanText(fEl.Text()).Trim();
            if (formula.Length > 0)
            {
                string expr = formula.StartsWith('=') ? formula : "=" + formula;
                return cached.Length == 0 ? expr : $"{cached} (formula: {expr})";
            }
        }
        return cached;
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
    internal static Table? BuildTable(
        SheetContent sheet,
        ConvertOptions opts,
        int sheetIdx,
        List<Note> notesOut,
        ref ulong slots,
        out int hiddenRowCount,
        out int hiddenColCount)
    {
        hiddenRowCount = 0;
        hiddenColCount = 0;

        var hiddenRows = sheet.HiddenRows.ToList();
        hiddenRows.Sort();
        var hiddenCols = ExpandRanges(sheet.HiddenCols);
        bool HiddenRow(uint r) => !opts.IncludeHidden && hiddenRows.BinarySearch(r) >= 0;
        bool HiddenCol(uint c) => !opts.IncludeHidden && hiddenCols.BinarySearch(c) >= 0;

        if (!opts.IncludeHidden && opts.EmitHiddenNotice && (hiddenRows.Count > 0 || hiddenCols.Count > 0))
        {
            uint dataR1 = uint.MaxValue, dataR2 = 0, dataC1 = uint.MaxValue, dataC2 = 0;
            var popRows = new HashSet<uint>();
            var popCols = new HashSet<uint>();
            foreach (var (r, c) in sheet.Cells.Keys)
            {
                dataR1 = Math.Min(dataR1, r); dataR2 = Math.Max(dataR2, r);
                dataC1 = Math.Min(dataC1, c); dataC2 = Math.Max(dataC2, c);
                popRows.Add(r);
                popCols.Add(c);
            }
            if (dataR1 <= dataR2)
            {
                foreach (uint r in hiddenRows)
                {
                    if (popRows.Contains(r) || (r >= dataR1 && r <= dataR2)) hiddenRowCount++;
                }
                foreach (uint c in hiddenCols)
                {
                    if (popCols.Contains(c) || (c >= dataC1 && c <= dataC2)) hiddenColCount++;
                }
            }
        }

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

        // Cell hyperlinks wrap the cell's content; a comment marker added below stays outside the link.
        bool linked = false;
        foreach (var link in sheet.Links)
        {
            if (link.R1 == link.R2 && link.C1 == link.C2)
            {
                if (cells.TryGetValue((link.R1, link.C1), out var one) && !Inline.AreEmpty(one))
                {
                    cells[(link.R1, link.C1)] = [new Inline.Link(one, link.Target)];
                    linked = true;
                }
                continue;
            }
            foreach (var at in cells.Keys.ToList())
            {
                if (at.Row < link.R1 || at.Row > link.R2 || at.Col < link.C1 || at.Col > link.C2) continue;
                if (cells[at] is { } inl && !Inline.AreEmpty(inl) && !(inl.Count == 1 && inl[0] is Inline.Link))
                {
                    cells[at] = [new Inline.Link(inl, link.Target)];
                    linked = true;
                }
            }
        }

        if (opts.IncludeComments && sheet.Comments.Count > 0)
        {
            for (int ci = 0; ci < sheet.Comments.Count; ci++)
            {
                var cm = sheet.Comments[ci];
                if (HiddenRow(cm.Row) || HiddenCol(cm.Col)) continue;
                string noteId = $"comment:{sheetIdx}:{ci}";
                string prefix = string.IsNullOrEmpty(cm.Author) ? cm.CellRef : $"{cm.CellRef} ({cm.Author})";
                notesOut.Add(new Note
                {
                    Id = noteId,
                    Kind = NoteKind.Comment,
                    Blocks = [new Block.Paragraph([Inline.Plain($"{prefix}: {cm.Text}")])],
                });
                if (cells.TryGetValue((cm.Row, cm.Col), out var existing))
                {
                    existing.Add(new Inline.NoteRef(noteId));
                }
                else
                {
                    cells[(cm.Row, cm.Col)] = [new Inline.NoteRef(noteId)];
                }
            }
        }

        // A merge with no surviving row or column disappears with its content.
        // One whose origin is hidden keeps its content at the first surviving
        // position it covers.
        var merges = new List<(uint R1, uint C1, uint R2, uint C2)>();
        foreach (var (r1, c1, r2, c2) in sheet.Merges)
        {
            uint? vr = opts.IncludeHidden ? r1 : FirstVisible(hiddenRows, r1, r2);
            if (vr is null) continue;
            uint? vc = opts.IncludeHidden ? c1 : FirstVisible(hiddenCols, c1, c2);
            if (vc is null) continue;
            if ((vr.Value, vc.Value) != (r1, c1) && cells.Remove((r1, c1), out var moved))
                cells[(vr.Value, vc.Value)] = moved;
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
        table.IsPlainTextOnly = true;
        table.HasLinks = linked;
        if (opts.Provenance) table.SourceRange = ProvenanceFill.A1Range(br1, bc1, br2, bc2);
        table.HeaderRows = Header.ResolveHeaderRows(table, 0);
        return table;
    }

    internal static ulong SaturatingAdd(ulong a, ulong b) =>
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

    internal static (uint R1, uint C1, uint R2, uint C2)? ParseRegion(string r)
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

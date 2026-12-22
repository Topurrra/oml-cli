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
internal static partial class Xlsx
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

    public static Document Parse(
        Package.Package pkg, string wbPart, ConvertOptions? options = null, BlockSink? sink = null)
    {
        var opts = options ?? ConvertOptions.Default;
        var (sheets, hiddenSheetNames, shared, styles, date1904, meta) = LoadWorkbookMeta(pkg, wbPart, opts);
        bool multiSheet = sheets.Count > 1;
        // A sheet with cell links or comments makes blocks that need the rest of the workbook (link
        // targets, note numbers): such a workbook is assembled whole, like without a sink.
        if (sink is not null
            && sheets.TrueForAll(s => s.Links.Count == 0 && (!opts.IncludeComments || s.Comments.Count == 0)))
        {
            return ParseStreaming(pkg, sheets, hiddenSheetNames, shared, styles, date1904, meta, multiSheet, opts, sink);
        }
        var results = ProcessSheets(sheets, shared, styles, date1904, directMarkdown: false, opts);

        var doc = new Document { Metadata = meta };
        var assets = new AssetSink();
        var drawings = SheetDrawingBlocks(pkg, sheets, opts, assets, out int hiddenShapes);
        AssembleDocument(doc, sheets.Count, hiddenSheetNames, multiSheet, results, opts, SheetCharts(pkg, sheets, opts),
            opts.Provenance ? sheets.ConvertAll(s => s.Part) : null, drawings, hiddenShapes);
        doc.Assets = assets.Assets;
        return doc;
    }

    /// Parse for a workbook whose sheets render alone: each sheet is put into the document and handed
    /// to the sink as soon as it and the sheets before it are read, the sheets themselves read in
    /// parallel. The document is the one Parse builds without a sink.
    private static Document ParseStreaming(
        Package.Package pkg, List<LoadedSheet> sheets, List<string> hiddenSheetNames, List<string> shared,
        Styles styles, bool date1904, DocumentMetadata? meta, bool multiSheet, ConvertOptions opts, BlockSink sink)
    {
        var doc = new Document { Metadata = meta };
        var assets = new AssetSink();
        var drawings = SheetDrawingBlocks(pkg, sheets, opts, assets, out int hiddenShapes);
        var charts = SheetCharts(pkg, sheets, opts);
        var assembler = new SheetAssembler(doc, sheets.Count, multiSheet, opts, charts,
            opts.Provenance ? sheets.ConvertAll(s => s.Part) : null, drawings, anyLinks: false);
        sink.Begin(meta);

        int released = 0; // blocks the sink has written for good, dropped from the list
        bool Take(int i, ProcessedSheet res)
        {
            assembler.Add(i, res);
            sink.Commit(doc.Blocks, doc.Blocks.Count);
            released = sink.Release(doc.Blocks, released);
            return true;
        }

        if (sheets.Count > 1 && ParallelContext.Depth == 0)
        {
            OrderedParallel.Run(sheets.Count,
                i =>
                {
                    ParallelContext.Depth++;
                    try
                    {
                        return ProcessSingleSheet(i, sheets[i], shared, styles, date1904, directMarkdown: false, opts);
                    }
                    finally
                    {
                        ParallelContext.Depth--;
                    }
                },
                Take);
        }
        else
        {
            for (int i = 0; i < sheets.Count; i++)
                Take(i, ProcessSingleSheet(i, sheets[i], shared, styles, date1904, directMarkdown: false, opts));
        }
        assembler.Finish(hiddenSheetNames, hiddenShapes);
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
                    (opts.IncludeHeadersAndFooters && sheets[i].XmlBytes is { } b
                        && b.AsSpan().IndexOf("headerFooter"u8) >= 0))
                {
                    hasCommentsOrHeaders = true;
                    break;
                }
            }
        }
        bool multiSheet = sheets.Count > 1;
        var charts = SheetCharts(pkg, sheets, opts);
        // A named sink: when drawings force the model path below, their image bytes must reach
        // Document.Assets (asset-aware rendering, --image-meta, JSON and host consumers).
        var drawingAssets = new AssetSink();
        var drawings = SheetDrawingBlocks(pkg, sheets, opts, drawingAssets, out int hiddenShapes);
        bool directMarkdown = !hasCommentsOrHeaders && charts is null && drawings is null && hiddenShapes == 0;
        var results = ProcessSheets(sheets, shared, styles, date1904, directMarkdown, opts);

        if (!directMarkdown)
        {
            var doc = new Document { Metadata = meta, Assets = drawingAssets.Assets };
            AssembleDocument(
                doc, sheets.Count, hiddenSheetNames, multiSheet, results, opts, charts, null, drawings, hiddenShapes);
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
                throw ConvertException.ResourceLimit(
                    "max_grid_slots", $"workbook extent covers {slots} grid positions");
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
                string headingText = InlineRenderer.RenderInlines(
                    [Inline.Plain(headingRaw)], InlineContext.Heading, rc).Trim();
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
        bool anyLinks = false;
        foreach (var r in results) anyLinks |= r.Table is { HasLinks: true };

        var assembler = new SheetAssembler(doc, sheetCount, multiSheet, opts, charts, sheetParts, drawings, anyLinks);
        for (int i = 0; i < results.Length; i++) assembler.Add(i, results[i]);
        assembler.Finish(hiddenSheetNames, hiddenShapes);
    }

    /// Puts the processed sheets into the document one at a time, in sheet order, so a sink can be
    /// handed each sheet's blocks as soon as that sheet is done.
    private sealed class SheetAssembler(
        Document doc,
        int sheetCount,
        bool multiSheet,
        ConvertOptions opts,
        List<Block>?[]? charts,
        List<string>? sheetParts,
        List<Block>?[]? drawings,
        bool anyLinks)
    {
        private int _failed;
        private ulong _slots;
        private int _totalHiddenRows;
        private int _totalHiddenCols;
        private readonly List<IReadOnlyList<Block>> _allHeaderSections = [];

        public void Add(int i, in ProcessedSheet res)
        {
            if (res.Failed) { _failed++; return; }
            _totalHiddenRows += res.HiddenRowsOmitted;
            _totalHiddenCols += res.HiddenColsOmitted;
            if (res.HeaderFooterSections.Count > 0)
            {
                foreach (var sec in res.HeaderFooterSections) _allHeaderSections.Add(sec);
            }
            if (res.Table is null && charts?[i] is not { Count: > 0 } && drawings?[i] is not { Count: > 0 }) return;
            if (res.Table is not null)
            {
                _slots = SaturatingAdd(_slots, res.SlotsUsed);
                if (_slots > Limits.MaxGridSlots)
                    throw ConvertException.ResourceLimit(
                        "max_grid_slots", $"workbook extent covers {_slots} grid positions");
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
            if (res.Table is not null)
            {
                if (opts.Provenance) res.Table.SheetName = res.Name;
                doc.Blocks.Add(new Block.TableBlock(res.Table));
            }
            if (charts?[i] is { } sheetCharts) doc.Blocks.AddRange(sheetCharts);
            if (drawings?[i] is { } sheetDrawings) doc.Blocks.AddRange(sheetDrawings);
            if (opts.Provenance)
                ProvenanceFill.Sheet(doc.Blocks, sheetFirstBlock, sheetParts?[i], i + 1);
            if (res.Table is null) return;
            if (res.Notes.Count > 0) doc.Notes.AddRange(res.Notes);
        }

        public void Finish(List<string> hiddenSheetNames, int hiddenShapes)
        {
            if (sheetCount != 0 && _failed == sheetCount)
            {
                throw ConvertException.Malformed("no sheet in the workbook could be read");
            }
            if (opts.IncludeHeadersAndFooters && _allHeaderSections.Count > 0)
            {
                doc.HeadersAndFooters = HeadersFooters.Deduplicate(_allHeaderSections, opts);
            }
            doc.Notices.AddRange(BuildHiddenNotices(hiddenSheetNames, _totalHiddenRows, _totalHiddenCols, opts));
            if (hiddenShapes > 0) doc.Notices.Add($"{hiddenShapes} hidden shape(s) omitted; pass --hidden to include.");
        }
    }

    internal static List<string> BuildHiddenNotices(
        List<string> hiddenSheetNames, int hiddenRows, int hiddenCols, ConvertOptions opts)
    {
        var notices = new List<string>();
        if (opts.IncludeHidden || !opts.EmitHiddenNotice) return notices;
        if (hiddenSheetNames.Count > 0)
        {
            notices.Add(
                $"{hiddenSheetNames.Count} hidden sheet(s) omitted ({string.Join(", ", hiddenSheetNames)}); "
                + "pass --hidden to include.");
        }
        if (hiddenRows > 0 || hiddenCols > 0)
        {
            if (hiddenRows > 0 && hiddenCols > 0)
                notices.Add(
                    $"{hiddenRows} hidden row(s) and {hiddenCols} hidden column(s) omitted; pass --hidden to include.");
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
                catch (ConvertException e) when (!e.IsFatal)
                {
                    Log.Warn($"skipping corrupt part {ssPartName}: {e.Message}");
                }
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
        bool needDomForHeaders = opts.IncludeHeadersAndFooters
            && sheet.XmlBytes.AsSpan().IndexOf("headerFooter"u8) >= 0;
        if (!needDomForFormulas && !needDomForHeaders &&
            XlsxFast.TryReadWorksheet(sheet.XmlBytes, shared, styles, date1904, out var fast))
        {
            if (directMarkdown &&
                sheet.Comments.Count == 0 &&
                sheet.Links.Count == 0 &&
                (!opts.EmitSpanMarkers || fast.Merges.Count == 0) &&
                XlsxFast.TryRenderSheetMarkdownDirect(fast, sheet.Checkboxes, ref localSlots, out var mdSb))
            {
                return new ProcessedSheet(
                    sheet.Name, sheet.IsHidden, Failed: false, localSlots, null, mdSb, 0, 0, [], []);
            }
            var contentFast = XlsxFast.ToSheetContent(fast, sheet.Checkboxes);
            contentFast.Comments = sheet.Comments;
            contentFast.Links = sheet.Links;
            var sheetNotes = new List<Note>();
            var tableFast = BuildTable(
                contentFast, opts, sheetIdx, sheetNotes, ref localSlots, out int hrFast, out int hcFast);
            return ToProcessed(
                sheet.Name, sheet.IsHidden, localSlots, tableFast, directMarkdown, opts, hrFast, hcFast,
                sheetNotes, []);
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
        return ToProcessed(
            sheet.Name, sheet.IsHidden, localSlots, table, directMarkdown, opts, hr, hc, notes, hfSections);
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
            return new ProcessedSheet(
                name, isHidden, Failed: false, localSlots, null, null, hiddenRowsOmitted, hiddenColsOmitted, [],
                hfSections);
        if (!directMarkdown)
            return new ProcessedSheet(
                name, isHidden, Failed: false, localSlots, table, null, hiddenRowsOmitted, hiddenColsOmitted, notes,
                hfSections);
        var sb = new StringBuilder();
        bool ok = TableRenderer.AppendTable(table, new Ctx([], AnchorMap.Empty, opts), sb);
        return new ProcessedSheet(
            name, isHidden, Failed: false, localSlots, null, ok ? sb : null, hiddenRowsOmitted, hiddenColsOmitted,
            notes, hfSections);
    }
}

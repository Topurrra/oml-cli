using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Pdf;

/// Structural reconstruction from page text runs and link boxes into Model.Document:
/// duplicate/Type3 overlay dedup, 2-column reading order, table detection, headings,
/// bullet/ordered lists, links, and paragraph flow.
internal static partial class PdfLayout
{
    private readonly record struct LineSegment(
        double X0,
        double X1,
        string Text,
        List<Inline> Inlines);

    private sealed class VisualLine
    {
        public double Y;
        public double MinX;
        public double MaxX;
        public double FontSize;
        public double BaseY;
        public double BaseFontSize;
        public int Column;
        public readonly List<PdfTextRun> Runs = [];
        public readonly List<LineSegment> Segments = [];
        public readonly List<Inline> Inlines = [];
        public string PlainText = "";
        public bool AllBold;
        /// Set on a stand-in line that carries a table built from ruling lines.
        public Block? Table;
        /// Lower edge of a ruled table (the stand-in line sits at its upper edge).
        public double TableY0;
        /// Running header, footer or page number: dropped from the output.
        public bool Furniture;
        /// Runs already in reading order with stacked formula parts (see MergeStackedMath): do not re-sort by x.
        public bool StackOrdered;
        /// Ink intervals for the river scan, computed on first use (see PdfLayout.Rivers.cs).
        public List<(double A, double B)>? Ink;
    }

    private sealed record ListLevelState(double BaseX, MarkerKind Kind, char? BulletGlyph);

    /// The table and column analysis (rivers, rule chains, contents lists, wider gutter tolerance). Off for the
    /// AnydocCompat preset, which keeps the output of before it. Set per call; thread-static because documents
    /// convert in parallel.
    [ThreadStatic]
    private static bool t_legacyTables;

    private static bool TableAnalysis => !t_legacyTables;

    /// ConvertOptions.HtmlTables: ruled tables get merged cells (colspan, rowspan) from missing internal rules.
    [ThreadStatic]
    private static bool t_htmlTables;

    private static bool HtmlTables => t_htmlTables && !t_legacyTables;

    /// ConvertOptions.TableModel: the row model decides which lines of a table carry on the cell above.
    [ThreadStatic]
    private static bool t_tableModel;

    private static bool TableModelOn => t_tableModel && !t_legacyTables;

    public static Document Assemble(PdfPageExtract[] pages, bool provenance = false, bool stripPageHeaders = false,
        bool legacyTables = false, bool htmlTables = false, bool tableModel = false, BlockSink? sink = null)
    {
        bool previous = t_legacyTables, previousHtml = t_htmlTables, previousModel = t_tableModel;
        t_legacyTables = legacyTables;
        t_htmlTables = htmlTables;
        t_tableModel = tableModel;
        try
        {
            return AssembleCore(pages, provenance, stripPageHeaders, sink);
        }
        finally
        {
            t_legacyTables = previous;
            t_htmlTables = previousHtml;
            t_tableModel = previousModel;
        }
    }

    private static Document AssembleCore(PdfPageExtract[] pages, bool provenance, bool stripPageHeaders, BlockSink? sink)
    {
        var pageLines = new List<VisualLine>[pages.Length];
        for (int p = 0; p < pages.Length; p++)
            pageLines[p] = BuildPageLines(pages[p]);

        double bodySize = ComputeBodyFontSize(pageLines);

        // Pre-scan superscript note references + matching footnote/endnote definition lines
        var validNoteIds = DiscoverValidNoteIds(pageLines, bodySize);
        for (int p = 0; p < pageLines.Length; p++)
        {
            for (int i = 0; i < pageLines[p].Count; i++)
                FinalizeLine(pageLines[p][i], pages[p].Links, validNoteIds);
        }

        // Recompute bodySize from finalized base font sizes
        bodySize = ComputeBodyFontSize(pageLines);
        MarkPageFurniture(pageLines, pages, bodySize, stripPageHeaders);

        var blocks = new List<Block>();
        var notes = new List<Note>();
        var addedNoteIds = new HashSet<string>(StringComparer.Ordinal);
        var listRun = new List<ListEntry>();
        var listStack = new List<ListLevelState>();
        var paraInlines = new List<Inline>();
        double? lastParaBaseline = null;
        double lastParaFont = bodySize;
        int? lastColumn = null;
        double? lastLeftX = null;
        int lastHeading = -1;
        double lastHeadingY = 0, lastHeadingFont = 0;
        bool lastHeadingBold = false;
        var levels = HeadingLevels.Build(pageLines, bodySize);

        (int Page, VisualLine First, Table Table)? previousEnd = null;

        void AddTable(Block block, int page, int start, int end)
        {
            var lines = pageLines[page];
            if (TableAnalysis && block is Block.TableBlock current && (start == 0 || end == lines.Count))
            {
                var (bottom, top) = PageExtent(pages[page]);
                double margin = (top - bottom) * RepeatBand;
                var first = lines[start];
                if (start == 0 && previousEnd is { } prev && prev.Page == page - 1 &&
                    first.Y <= top && first.Y >= top - margin &&
                    Math.Abs(first.MinX - prev.First.MinX) <= 4 && Math.Abs(first.MaxX - prev.First.MaxX) <= 4 &&
                    SameTableHeader(prev.Table, current.Table))
                    current.ContinuesPrevious = true;

                var last = lines[end - 1];
                double low = last.Table is null ? last.Y : last.TableY0;
                if (end == lines.Count && low >= bottom && low <= bottom + margin)
                    previousEnd = (page, first, current.Table);
            }
            blocks.Add(block);
        }
        // Provenance state; untouched (default values, no allocation) unless `provenance` is on.
        BBox paraBox = default, headingBox = default;
        List<BBox>? listBoxes = provenance ? [] : null;

        void FlushParagraph()
        {
            if (paraInlines.Count == 0) return;
            var merged = MergeAdjacentSameStyle(paraInlines);
            paraInlines = [];
            if (!Inline.AreEmpty(merged))
            {
                var para = new Block.Paragraph(merged);
                if (provenance && paraBox.Has) para.Source = MakeSource(paraBox, blocks.Count);
                blocks.Add(para);
            }
            paraBox = default;
            lastParaBaseline = null;
        }

        void FlushListAll()
        {
            int before = blocks.Count;
            ListAssembler.FlushList(blocks, listRun);
            if (listBoxes is { Count: > 0 })
            {
                // Each list entry became one paragraph leaf; give every new list block the union of its entries' boxes.
                int k = 0;
                for (int bi = before; bi < blocks.Count; bi++)
                {
                    int n = CountListParagraphs(blocks[bi]);
                    var u = default(BBox);
                    for (int j = k; j < k + n && j < listBoxes.Count; j++) u.Add(listBoxes[j]);
                    k += n;
                    if (u.Has) blocks[bi].Source = MakeSource(u, bi);
                }
                listBoxes.Clear();
            }
            listStack.Clear();
        }

        for (int p = 0; p < pageLines.Length; p++)
        {
            // Flush across page breaks so separate pages stay distinct unless stitched cleanly.
            FlushParagraph();
            FlushListAll();
            lastParaBaseline = null;
            lastColumn = null;
            lastHeading = -1;
            // Nothing changes a block of an earlier page.
            sink?.Commit(blocks, blocks.Count);

            var lines = pageLines[p];
            int idx = 0;
            int noTableAt = -1; // a line that TryConsumeTable already refused (the header look-ahead tried it)
            while (idx < lines.Count)
            {
                // 0. A table found from ruling lines
                if (lines[idx].Table is { } ruled)
                {
                    FlushParagraph();
                    FlushListAll();
                    if (provenance) ruled.Source = MakeSource(LineBox(lines[idx], pages[p], p + 1), blocks.Count);
                    AddTable(ruled, p, idx, idx + 1);
                    lastParaBaseline = null;
                    idx++;
                    continue;
                }

                // 1. Check multi-column table span (>= 2 consecutive aligned multi-cell lines)
                int tableStart = idx;
                Block tblBlock = default!;
                if ((idx != noTableAt && TryConsumeTable(lines, ref idx, bodySize, out tblBlock)) ||
                    TryHeaderAboveTable(lines, ref idx, bodySize, out tblBlock, ref noTableAt))
                {
                    FlushParagraph();
                    FlushListAll();
                    if (provenance)
                    {
                        var tb = default(BBox);
                        for (int ti = tableStart; ti < idx; ti++) tb.Add(LineBox(lines[ti], pages[p], p + 1));
                        tblBlock.Source = MakeSource(tb, blocks.Count);
                    }
                    AddTable(tblBlock, p, tableStart, idx);
                    lastParaBaseline = null;
                    continue;
                }

                var line = lines[idx++];
                if (line.Furniture) continue;
                string trimmed = line.PlainText.Trim();
                if (trimmed.Length == 0) continue;

                // 1b. Check footnote / endnote body line matching a superscript NoteRef
                if (line.BaseFontSize <= bodySize * 0.92 &&
                    TryMatchNoteDefinition(trimmed, validNoteIds, out string noteId, out int noteStripLen) &&
                    addedNoteIds.Add(noteId))
                {
                    FlushParagraph();
                    FlushListAll();
                    var noteInlines = StripLeadingChars(MergeAdjacentSameStyle(line.Inlines), noteStripLen);
                    TrimEdgeSpaces(noteInlines);
                    var noteKind = char.IsAsciiDigit(noteId[0]) ? NoteKind.Footnote : NoteKind.Endnote;
                    notes.Add(new Note
                    {
                        Id = $"pdf:{noteId}",
                        Kind = noteKind,
                        Blocks = [new Block.Paragraph(noteInlines)],
                    });
                    lastParaBaseline = null;
                    continue;
                }

                // 2. Check heading: larger than body text, or a standalone bold or numbered title line
                byte? headingLevel = null;
                // A title wrapped onto a further line in the same font continues the heading just emitted.
                bool continues = lastHeading >= 0 && lastHeading == blocks.Count - 1 && paraInlines.Count == 0 &&
                    listRun.Count == 0 &&
                    blocks[lastHeading] is Block.Heading &&
                    lastHeadingY - line.BaseY > 0 && lastHeadingY - line.BaseY <= line.BaseFontSize * 1.7 &&
                    Math.Abs(lastHeadingFont - line.BaseFontSize) <= 0.6 && line.AllBold == lastHeadingBold &&
                    (line.AllBold || line.BaseFontSize >= bodySize * 1.07) && line.Segments.Count <= 2 &&
                    CountWords(trimmed) <= 14 && !IsCaption(trimmed);
                if (continues)
                    headingLevel = ((Block.Heading)blocks[lastHeading]).Level;
                else if (!IsTocEntry(line) && !IsCaption(trimmed))
                {
                    if (ClassifyHeading(line.BaseFontSize, bodySize, line.AllBold, trimmed) is not null &&
                        IsTitleLike(trimmed, 20) &&
                        BlockWords(lines, idx - 1) <= 22 && !char.IsLower(trimmed[0]))
                        headingLevel = levels.ForSize(line.BaseFontSize);
                    else if (line.BaseFontSize >= bodySize * 0.95 && IsTitleLike(trimmed, 14) &&
                             IsStandalone(lines, idx - 1, line.AllBold) &&
                             (line.AllBold || HasSectionNumber(trimmed)))
                        headingLevel = levels.BodyLevel;
                }
                if (headingLevel is { } hLevel)
                {
                    var content = MergeAdjacentSameStyle(line.Inlines);
                    TrimEdgeSpaces(content);
                    if (line.AllBold)
                        Delta.RebaseEmphasis(content, new Style(Bold: true, false, false, false));
                    if (Inline.AreEmpty(content)) continue;
                    if (continues && blocks[lastHeading] is Block.Heading prevH)
                    {
                        var joined = new List<Inline>(prevH.Content) { Inline.Plain(" ") };
                        joined.AddRange(content);
                        blocks[lastHeading] = prevH with { Content = MergeAdjacentSameStyle(joined) };
                        if (provenance)
                        {
                            headingBox.Add(LineBox(line, pages[p], p + 1));
                            blocks[lastHeading].Source = MakeSource(headingBox, lastHeading);
                        }
                    }
                    else
                    {
                        FlushParagraph();
                        FlushListAll();
                        var heading = new Block.Heading(hLevel, null, content);
                        if (provenance)
                        {
                            headingBox = LineBox(line, pages[p], p + 1);
                            heading.Source = MakeSource(headingBox, blocks.Count);
                        }
                        blocks.Add(heading);
                        lastHeading = blocks.Count - 1;
                    }
                    lastHeadingY = line.BaseY;
                    lastHeadingFont = line.BaseFontSize;
                    lastHeadingBold = line.AllBold;
                    lastParaBaseline = null;
                    lastLeftX = line.MinX;
                    continue;
                }

                // 3. Check bullet or ordered list item
                if (TryMatchListMarker(
                        trimmed, listStack, out var markerKind, out ulong itemNumber, out var bulletGlyph,
                        out var markerLabel, out int markerLen))
                {
                    FlushParagraph();
                    var itemInlines = StripLeadingChars(MergeAdjacentSameStyle(line.Inlines), markerLen);
                    TrimEdgeSpaces(itemInlines);
                    int depth = ResolveListDepth(listStack, line.MinX, bodySize, markerKind, itemNumber, bulletGlyph);
                    listRun.Add(new ListEntry
                    {
                        Level = depth,
                        Key = new ListKey((ulong)p + 1, markerKind),
                        Number = itemNumber,
                        Label = markerLabel,
                        Blocks = [new Block.Paragraph(itemInlines)],
                    });
                    listBoxes?.Add(LineBox(line, pages[p], p + 1));
                    lastParaBaseline = line.BaseY;
                    lastParaFont = line.BaseFontSize;
                    continue;
                }

                // 4. Paragraph flow merging
                bool startNewPara = paraInlines.Count == 0 ||
                    listRun.Count > 0 ||
                    lastColumn != line.Column ||
                    (lastParaBaseline is { } prevY &&
                        (prevY - line.BaseY > Math.Max(lastParaFont, line.BaseFontSize) * 1.55 ||
                         line.BaseY > prevY + line.BaseFontSize * 0.5));

                if (startNewPara)
                {
                    FlushParagraph();
                    FlushListAll();
                    paraInlines.AddRange(line.Inlines);
                }
                else
                {
                    if (paraInlines.Count > 0 && paraInlines[^1] is Inline.Text lastT &&
                        lastT.Value.EndsWith('-') && lastT.Value.Length >= 2 &&
                        char.IsLetter(lastT.Value[^2]) &&
                        trimmed.Length > 0 && char.IsLower(trimmed[0]))
                    {
                        // De-hyphenate wrapped line ending with soft word hyphen
                        paraInlines[^1] = lastT with { Value = lastT.Value[..^1] };
                    }
                    else
                    {
                        paraInlines.Add(Inline.Plain(" "));
                    }
                    paraInlines.AddRange(line.Inlines);
                }

                if (provenance)
                {
                    if (!paraBox.Has) paraBox.Page = p + 1;
                    paraBox.Add(LineBox(line, pages[p], p + 1));
                }
                lastParaBaseline = line.BaseY;
                lastParaFont = line.BaseFontSize;
                lastColumn = line.Column;
                lastLeftX ??= line.MinX;
            }
        }

        FlushParagraph();
        FlushListAll();

        return new Document { Blocks = blocks, Notes = notes, Assets = [] };
    }
}

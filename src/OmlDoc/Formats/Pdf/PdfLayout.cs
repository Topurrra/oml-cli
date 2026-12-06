using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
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
        /// Lower edge of a ruled table (the stand-in line sits at its upper edge); provenance only.
        public double TableY0;
        /// Running header, footer or page number: dropped from the output.
        public bool Furniture;
        /// Runs already in reading order with stacked formula parts (see MergeStackedMath): do not re-sort by x.
        public bool StackOrdered;
        /// Ink intervals for the river scan, computed on first use (see PdfLayout.Rivers.cs).
        public List<(double A, double B)>? Ink;
    }

    private sealed record ListLevelState(double BaseX, MarkerKind Kind, char? BulletGlyph);

    /// The table and column analysis of P6 (rivers, rule chains, contents lists, wider gutter tolerance). Off for the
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
        bool legacyTables = false, bool htmlTables = false, bool tableModel = false)
    {
        bool previous = t_legacyTables, previousHtml = t_htmlTables, previousModel = t_tableModel;
        t_legacyTables = legacyTables;
        t_htmlTables = htmlTables;
        t_tableModel = tableModel;
        try
        {
            return AssembleCore(pages, provenance, stripPageHeaders);
        }
        finally
        {
            t_legacyTables = previous;
            t_htmlTables = previousHtml;
            t_tableModel = previousModel;
        }
    }

    private static Document AssembleCore(PdfPageExtract[] pages, bool provenance, bool stripPageHeaders)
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
                    blocks.Add(ruled);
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
                    blocks.Add(tblBlock);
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
                bool continues = lastHeading >= 0 && lastHeading == blocks.Count - 1 && paraInlines.Count == 0 && listRun.Count == 0 &&
                    blocks[lastHeading] is Block.Heading &&
                    lastHeadingY - line.BaseY > 0 && lastHeadingY - line.BaseY <= line.BaseFontSize * 1.7 &&
                    Math.Abs(lastHeadingFont - line.BaseFontSize) <= 0.6 && line.AllBold == lastHeadingBold &&
                    (line.AllBold || line.BaseFontSize >= bodySize * 1.07) && line.Segments.Count <= 2 && CountWords(trimmed) <= 14 && !IsCaption(trimmed);
                if (continues)
                    headingLevel = ((Block.Heading)blocks[lastHeading]).Level;
                else if (!IsTocEntry(line) && !IsCaption(trimmed))
                {
                    if (ClassifyHeading(line.BaseFontSize, bodySize, line.AllBold, trimmed) is not null && IsTitleLike(trimmed, 20) &&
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
                if (TryMatchListMarker(trimmed, listStack, out var markerKind, out ulong itemNumber, out var bulletGlyph, out var markerLabel, out int markerLen))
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

    private static List<VisualLine> BuildPageLines(PdfPageExtract page)
    {
        if (page.Runs.Count == 0) return [];

        // Deduplicate identical overlapping runs (Type3 layered color emoji / double-strike bold)
        var deduped = new List<PdfTextRun>(page.Runs.Count);
        for (int i = 0; i < page.Runs.Count; i++)
        {
            var r = page.Runs[i];
            if (r.Text.Length == 0) continue;
            bool duplicate = false;
            int backLimit = Math.Max(0, deduped.Count - 16);
            for (int k = deduped.Count - 1; k >= backLimit; k--)
            {
                var prev = deduped[k];
                if (Math.Abs(prev.Y - r.Y) <= 1.5 &&
                    Math.Abs(prev.X - r.X) <= 2.0 &&
                    prev.Text == r.Text)
                {
                    if (!prev.Bold && r.Bold) deduped[k] = prev with { Bold = true };
                    duplicate = true;
                    break;
                }
            }
            if (!duplicate) deduped.Add(r);
        }

        if (deduped.Count == 0) return [];
        if (TableAnalysis) SplitWideBlanks(deduped);
        var ruled = ExtractRuledTables(page.Rules, deduped);
        NormalizeDirections(deduped, page.Boxes);

        // Cluster runs by Y baseline
        deduped.Sort(static (a, b) =>
        {
            int yc = b.Y.CompareTo(a.Y);
            return yc != 0 ? yc : a.X.CompareTo(b.X);
        });

        var lines = new List<VisualLine>();
        foreach (var run in deduped)
        {
            if (lines.Count > 0)
            {
                var cur = lines[^1];
                double tol = Math.Max(cur.FontSize, run.FontSize) * 0.45;
                if (Math.Abs(cur.Y - run.Y) <= tol)
                {
                    cur.Runs.Add(run);
                    cur.MinX = Math.Min(cur.MinX, run.X);
                    cur.MaxX = Math.Max(cur.MaxX, run.EndX);
                    cur.FontSize = Math.Max(cur.FontSize, run.FontSize);
                    continue;
                }
            }
            var vl = new VisualLine
            {
                Y = run.Y,
                MinX = run.X,
                MaxX = run.EndX,
                FontSize = run.FontSize,
            };
            vl.Runs.Add(run);
            lines.Add(vl);
        }

        // Column layout: read each column top to bottom, sections cut by full-width lines.
        lines = ReorderColumns(lines);
        MergeStackedMath(lines);

        // Compute dominant baseline Y and BaseFontSize for each line (ignoring raised superscripts)
        for (int i = 0; i < lines.Count; i++)
            ComputeLineBaselineMetrics(lines[i]);

        if (ruled is not null)
        {
            foreach (var t in ruled)
                InsertTableLine(lines, t);
        }
        return lines;
    }

    /// Places a ruled table in reading order: before the first line below its top edge that shares its x-range,
    /// else after the last line above it that does.
    private static void InsertTableLine(List<VisualLine> lines, TableRegion t)
    {
        var tl = new VisualLine { Y = t.Y1, BaseY = t.Y1, MinX = t.X0, MaxX = t.X1, Column = -1, Table = t.Block, TableY0 = t.Y0 };
        int at = -1, lastAbove = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (l.MaxX <= t.X0 || l.MinX >= t.X1) continue;
            if (l.Y < t.Y1) { at = i; break; }
            lastAbove = i;
        }
        if (at < 0) at = lastAbove >= 0 ? lastAbove + 1 : lines.Count;
        lines.Insert(at, tl);
    }

    /// Brings every run into one left-to-right frame. A page whose text mostly runs vertically (a landscape table
    /// printed on a portrait page) is turned so that its text reads left to right. The remaining vertical runs
    /// (chart axis labels, margin notes) become narrow horizontal runs hanging from their top end, so that labels
    /// side by side read as one line instead of breaking every line they cross.
    private static bool NormalizeDirections(List<PdfTextRun> runs, List<double[]>? boxes)
    {
        int horiz = 0, up = 0, down = 0;
        bool anyTurned = false;
        foreach (var r in runs)
        {
            switch (r.Dir)
            {
                case 0: horiz += r.Text.Length; break;
                case 1: up += r.Text.Length; break;
                case 3: down += r.Text.Length; break;
            }
            anyTurned |= r.Dir != 0;
        }
        if (!anyTurned) return false;

        // Vertical text drawn glyph by glyph: join runs that continue each other along the writing direction.
        int w = 0;
        for (int i = 0; i < runs.Count; i++)
        {
            var r = runs[i];
            if (w > 0 && r.Dir is 1 or 3 && runs[w - 1] is var p && p.Dir == r.Dir &&
                Math.Abs(p.FontSize - r.FontSize) <= 0.5 && Math.Abs(p.X - r.X) <= r.FontSize * 0.3 &&
                Math.Abs(r.Y - p.EndY) <= r.FontSize * 0.6)
            {
                bool space = Math.Abs(r.Y - p.EndY) > r.FontSize * 0.2 && !p.Text.EndsWith(' ') && !r.Text.StartsWith(' ');
                runs[w - 1] = p with { Text = space ? p.Text + " " + r.Text : p.Text + r.Text, EndY = r.EndY, Box = UnionBoxes(boxes, p.Box, r.Box) };
                continue;
            }
            runs[w++] = r;
        }
        runs.RemoveRange(w, runs.Count - w);

        byte pageDir = up > horiz && up >= down ? (byte)1 : down > horiz && down > up ? (byte)3 : (byte)0;
        for (int i = 0; i < runs.Count; i++)
        {
            var r = runs[i];
            if (r.Dir == pageDir)
            {
                runs[i] = pageDir switch
                {
                    1 => r with { X = r.Y, EndX = Math.Max(r.Y, r.EndY), Y = -r.X, CharXs = null, Dir = 0 },
                    3 => r with { X = -r.Y, EndX = Math.Max(-r.Y, -r.EndY), Y = r.X, CharXs = null, Dir = 0 },
                    _ => r,
                };
                continue;
            }

            // Minority direction: a narrow run at the top end of the text.
            double x, top;
            switch (pageDir)
            {
                case 1: x = r.Y; top = -r.X; break;
                case 3: x = -r.Y; top = r.X; break;
                default:
                    x = r.X - (r.Dir == 1 ? r.FontSize : 0);
                    top = r.Dir == 0 ? r.Y : Math.Max(r.Y, r.EndY);
                    break;
            }
            runs[i] = r with { X = x, EndX = x + r.FontSize * 0.6, Y = top, CharXs = null, Dir = 0 };
        }
        return true;
    }

    private static void ComputeLineBaselineMetrics(VisualLine line)
    {
        if (line.Runs.Count == 0)
        {
            line.BaseY = line.Y;
            line.BaseFontSize = line.FontSize;
            return;
        }

        var sizeWeights = new Dictionary<double, int>();
        foreach (var r in line.Runs)
        {
            int w = Text.CleanText(r.Text).Trim().Length;
            if (w == 0) continue;
            double key = Math.Round(r.FontSize * 2.0) * 0.5;
            sizeWeights[key] = sizeWeights.GetValueOrDefault(key) + w;
        }

        double domSize = line.FontSize;
        int bestSzW = -1;
        foreach (var (sz, w) in sizeWeights)
        {
            if (w > bestSzW) { bestSzW = w; domSize = sz; }
        }

        var yWeights = new Dictionary<double, int>();
        foreach (var r in line.Runs)
        {
            if (Math.Abs(r.FontSize - domSize) > Math.Max(0.8, domSize * 0.15)) continue;
            int w = Text.CleanText(r.Text).Trim().Length;
            if (w == 0) continue;
            double yKey = Math.Round(r.Y * 4.0) * 0.25;
            yWeights[yKey] = yWeights.GetValueOrDefault(yKey) + w;
        }

        double domY = line.Y;
        int bestYW = -1;
        foreach (var (y, w) in yWeights)
        {
            if (w > bestYW) { bestYW = w; domY = y; }
        }

        line.BaseFontSize = domSize;
        line.BaseY = domY;
    }

    private static VisualLine MakeLineFromRuns(List<PdfTextRun> runs, int col)
    {
        var vl = new VisualLine
        {
            Y = runs[0].Y,
            MinX = runs[0].X,
            MaxX = runs[^1].EndX,
            FontSize = runs.Max(r => r.FontSize),
            Column = col,
        };
        vl.Runs.AddRange(runs);
        return vl;
    }

    private static void FinalizeLine(VisualLine line, List<PdfLinkBox> links, HashSet<string> validNoteIds)
    {
        if (TableAnalysis) TrimWidePadding(line.Runs);
        if (!line.StackOrdered) line.Runs.Sort(static (a, b) => a.X.CompareTo(b.X));
        SplitRunsByLinks(line.Runs, links);

        bool allBold = true;
        bool hasChars = false;
        var plainSb = new StringBuilder();

        // Split line into horizontal segments (table cell candidates) wherever the gap is wider than a word space
        // can be, while still emitting complete Inlines for normal prose.
        double cellGapThresh = Math.Max(4.0, line.BaseFontSize * 0.8);
        int segStartIdx = 0;

        for (int i = 0; i < line.Runs.Count; i++)
        {
            var r = line.Runs[i];
            if (i > 0)
            {
                var prev = line.Runs[i - 1];
                double gap = r.X - prev.EndX;
                if (gap > cellGapThresh)
                {
                    FlushSegment(line, segStartIdx, i, links, validNoteIds);
                    segStartIdx = i;
                }
            }
        }
        FlushSegment(line, segStartIdx, line.Runs.Count, links, validNoteIds);

        // A bullet or list number set apart from its text by a tab stop belongs to the text, not to a cell.
        if (line.Segments.Count >= 2 && IsListMarkerOnly(line.Segments[0].Text))
        {
            var a = line.Segments[0];
            var b = line.Segments[1];
            var joined = new List<Inline>(a.Inlines.Count + b.Inlines.Count + 1);
            joined.AddRange(a.Inlines);
            joined.Add(Inline.Plain(" "));
            joined.AddRange(b.Inlines);
            line.Segments[0] = new LineSegment(a.X0, b.X1, a.Text + " " + b.Text, joined);
            line.Segments.RemoveAt(1);
        }

        // Build unified Inlines for non-table interpretation
        for (int s = 0; s < line.Segments.Count; s++)
        {
            if (s > 0 && line.Inlines.Count > 0)
                line.Inlines.Add(Inline.Plain(" "));
            line.Inlines.AddRange(line.Segments[s].Inlines);
        }

        foreach (var r in line.Runs)
        {
            string cleaned = Text.CleanText(r.Text);
            if (cleaned.Trim().Length > 0)
            {
                hasChars = true;
                if (!r.Bold) allBold = false;
            }
            plainSb.Append(cleaned);
        }
        line.AllBold = hasChars && allBold;
        line.PlainText = Inline.ToPlainText(line.Inlines);
    }

    /// A table-of-contents entry: a title, then (after a tab stop or dot leaders) a page number.
    private static bool IsTocEntry(VisualLine line)
    {
        if (line.Segments.Count < 2) return false;
        var last = line.Segments[^1].Text.AsSpan().Trim();
        if (last.Length is 0 or > 4) return false;
        foreach (char c in last)
        {
            if (!char.IsAsciiDigit(c) && c is not ('i' or 'v' or 'x')) return false;
        }
        return true;
    }

    /// A bullet glyph, or a short list number such as "1.", "a)", "(iv)", "2.3".
    private static bool IsListMarkerOnly(string text)
    {
        var t = text.AsSpan().Trim();
        if (t.Length == 0 || t.Length > 6) return false;
        if (t.Length == 1)
            return t[0] is '•' or '◦' or '▪' or '●' or '○' or '■' or '□' or '-' or '–' or '—' or '‣' or '⁃' or '*' or '·'
                or '⮚' or '➢' or '►' or '▶' or '✓' or '✔' or '' or '' or '';
        int start = t[0] == '(' ? 1 : 0;
        char last = t[^1];
        if (last is not ('.' or ')')) return false;
        var body = t[start..^1];
        if (body.Length == 0) return false;
        foreach (char c in body)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '.') return false;
        }
        return body.Length <= 2 || body.ToString().All(c => char.IsAsciiDigit(c) || c == '.') || TryParseRoman(body.ToString().ToLowerInvariant(), upper: false, out _);
    }

    private static void FlushSegment(VisualLine line, int startIdx, int endIdx, List<PdfLinkBox> links, HashSet<string> validNoteIds)
    {
        if (startIdx >= endIdx) return;
        var segInlines = new List<Inline>();
        double segX0 = line.Runs[startIdx].X;
        double segX1 = line.Runs[startIdx].EndX;

        string? openUrl = null;
        var linkInlines = new List<Inline>();

        void FlushOpenLink()
        {
            if (openUrl is { } url && linkInlines.Count > 0)
            {
                segInlines.Add(new Inline.Link(MergeAdjacentSameStyle(linkInlines), new LinkTarget.External(url)));
                linkInlines.Clear();
            }
            openUrl = null;
        }

        for (int i = startIdx; i < endIdx; i++)
        {
            var r = line.Runs[i];
            segX1 = Math.Max(segX1, r.EndX);
            string cleaned = NormalizeVisualRtl(Text.CleanText(r.Text));
            if (cleaned.Length == 0) continue;

            if (i > startIdx)
            {
                var prev = line.Runs[i - 1];
                double gap = r.X - prev.EndX;
                double spaceThreshold = Math.Max(1.0, Math.Min(prev.SpaceEm, r.SpaceEm) * Math.Min(prev.FontSize, r.FontSize) * 0.55);
                if (gap > spaceThreshold && !EndsWithWs(segInlines, linkInlines) && !char.IsWhiteSpace(cleaned[0]))
                {
                    if (openUrl is not null) linkInlines.Add(Inline.Plain(" "));
                    else segInlines.Add(Inline.Plain(" "));
                }
            }

            if (IsSuperscriptNoteCandidate(r, line.BaseY, line.BaseFontSize, out string noteId) &&
                validNoteIds.Contains(noteId))
            {
                FlushOpenLink();
                segInlines.Add(new Inline.NoteRef($"pdf:{noteId}"));
                continue;
            }

            string? hitUrl = FindLinkUrl(r, links);
            if (hitUrl != openUrl)
                FlushOpenLink();

            var style = new Style(r.Bold, r.Italic, r.Struck, false);
            var inline = new Inline.Text(cleaned, style);
            if (hitUrl is not null)
            {
                openUrl = hitUrl;
                linkInlines.Add(inline);
            }
            else
            {
                segInlines.Add(inline);
            }
        }
        FlushOpenLink();

        var merged = MergeAdjacentSameStyle(segInlines);
        TrimEdgeSpaces(merged);
        if (merged.Count > 0)
        {
            line.Segments.Add(new LineSegment(segX0, segX1, Inline.ToPlainText(merged), merged));
        }
    }

    private static void SplitRunsByLinks(List<PdfTextRun> runs, List<PdfLinkBox> links)
    {
        if (links.Count == 0 || runs.Count == 0) return;
        for (int i = 0; i < runs.Count; i++)
        {
            var r = runs[i];
            if (r.CharXs is not { } cxs || cxs.Length != r.Text.Length + 1 || r.Text.Length <= 1)
                continue;

            string?[] urls = new string?[r.Text.Length];
            bool anyDiff = false;
            double my = r.Y + r.FontSize * 0.3;
            for (int ci = 0; ci < r.Text.Length; ci++)
            {
                double mid = (cxs[ci] + cxs[ci + 1]) * 0.5;
                urls[ci] = char.IsWhiteSpace(r.Text[ci]) ? (ci > 0 ? urls[ci - 1] : null) : FindLinkUrlAt(mid, my, links);
                if (ci > 0 && urls[ci] != urls[ci - 1]) anyDiff = true;
            }

            if (!anyDiff) continue;

            // Keep surrogate pairs inseparable
            for (int ci = 0; ci + 1 < r.Text.Length; ci++)
            {
                if (char.IsHighSurrogate(r.Text[ci]))
                {
                    urls[ci + 1] = urls[ci];
                    ci++;
                }
            }

            runs.RemoveAt(i);
            int start = 0;
            int ins = i;
            while (start < r.Text.Length)
            {
                string? curUrl = urls[start];
                int end = start + 1;
                while (end < r.Text.Length && urls[end] == curUrl) end++;
                var subXs = cxs[start..(end + 1)];
                runs.Insert(ins++, r with
                {
                    X = subXs[0],
                    EndX = subXs[^1],
                    Text = r.Text[start..end],
                    CharXs = subXs,
                });
                start = end;
            }
            i = ins - 1;
        }
    }

    private static string? FindLinkUrl(PdfTextRun run, List<PdfLinkBox> links)
    {
        if (links.Count == 0 || string.IsNullOrWhiteSpace(run.Text)) return null;
        double mx = (run.X + run.EndX) * 0.5;
        double my = run.Y + run.FontSize * 0.3;
        return FindLinkUrlAt(mx, my, links);
    }

    private static string? FindLinkUrlAt(double mx, double my, List<PdfLinkBox> links)
    {
        for (int i = 0; i < links.Count; i++)
        {
            var b = links[i];
            if (mx >= b.X0 - 0.1 && mx <= b.X1 + 0.1 && my >= b.Y0 - 1.5 && my <= b.Y1 + 1.5)
                return b.Url;
        }
        return null;
    }

    private static bool EndsWithWs(List<Inline> main, List<Inline> link)
    {
        var list = link.Count > 0 ? link : main;
        if (list.Count == 0) return false;
        if (list[^1] is Inline.Text t && t.Value.Length > 0)
            return char.IsWhiteSpace(t.Value[^1]);
        return false;
    }

    private static double ComputeBodyFontSize(List<VisualLine>[] pages)
    {
        var counts = new Dictionary<double, int>();
        foreach (var lines in pages)
        {
            foreach (var l in lines)
            {
                double sz = l.BaseFontSize > 0 ? l.BaseFontSize : l.FontSize;
                double rounded = Math.Round(sz * 2.0) * 0.5;
                if (rounded <= 0) continue;
                int weight = l.PlainText.Length > 0 ? l.PlainText.Trim().Length : l.Runs.Sum(r => Text.CleanText(r.Text).Trim().Length);
                counts[rounded] = counts.GetValueOrDefault(rounded) + weight;
            }
        }
        double bestSize = 12.0;
        int bestCount = -1;
        foreach (var (sz, c) in counts)
        {
            if (c > bestCount) { bestCount = c; bestSize = sz; }
        }
        return bestSize;
    }

    private static HashSet<string> DiscoverValidNoteIds(List<VisualLine>[] pageLines, double bodySize)
    {
        var superIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var lines in pageLines)
        {
            foreach (var l in lines)
            {
                foreach (var r in l.Runs)
                {
                    if (IsSuperscriptNoteCandidate(r, l.BaseY, l.BaseFontSize, out string id))
                        superIds.Add(id);
                }
            }
        }

        if (superIds.Count == 0) return superIds;

        var valid = new HashSet<string>(StringComparer.Ordinal);
        foreach (var lines in pageLines)
        {
            foreach (var l in lines)
            {
                if (l.BaseFontSize > bodySize * 0.92 || l.Runs.Count == 0) continue;
                var sorted = l.Runs.OrderBy(static r => r.X).ToList();
                string firstRun = Text.CleanText(sorted[0].Text).Trim();
                if (superIds.Contains(firstRun) && sorted.Count >= 2)
                {
                    valid.Add(firstRun);
                    continue;
                }

                string raw = string.Concat(sorted.Select(r => Text.CleanText(r.Text))).Trim();
                int sp = raw.IndexOf(' ');
                if (sp > 0 && superIds.Contains(raw[..sp].Trim()))
                    valid.Add(raw[..sp].Trim());
            }
        }
        return valid;
    }

    private static bool IsSuperscriptNoteCandidate(PdfTextRun r, double baseY, double baseSize, out string noteId)
    {
        noteId = "";
        if (baseSize <= 0 || r.FontSize > baseSize * 0.82 || r.Y < baseY + baseSize * 0.14)
            return false;

        string t = Text.CleanText(r.Text).Trim();
        if (t.Length == 0 || t.Length > 6) return false;

        bool allDigits = true;
        bool allLowerRoman = true;
        foreach (char c in t)
        {
            if (!char.IsAsciiDigit(c)) allDigits = false;
            if (c is not ('i' or 'v' or 'x' or 'l' or 'c' or 'd' or 'm')) allLowerRoman = false;
        }

        if (allDigits && t.Length <= 3) { noteId = t; return true; }
        if (allLowerRoman && TryParseRoman(t, upper: false, out _)) { noteId = t; return true; }
        return false;
    }

    private static bool TryMatchNoteDefinition(string trimmed, HashSet<string> validNoteIds, out string noteId, out int stripLen)
    {
        noteId = "";
        stripLen = 0;
        if (validNoteIds.Count == 0) return false;
        int sp = trimmed.IndexOf(' ');
        if (sp <= 0 || sp >= trimmed.Length - 1) return false;
        string prefix = trimmed[..sp];
        if (!validNoteIds.Contains(prefix)) return false;
        noteId = prefix;
        stripLen = sp + 1;
        return true;
    }

    private static byte? ClassifyHeading(double fontSize, double bodySize, bool allBold, string trimmed)
    {
        if (fontSize >= bodySize * 1.42) return 1;
        if (fontSize >= bodySize * 1.18) return 2;
        if (fontSize >= bodySize * 1.07 && trimmed.Length <= 120) return 3;
        return null;
    }

    private static string NormalizeVisualRtl(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        bool hasRtl = false;
        foreach (char c in text)
        {
            if (IsRtlCodeUnit(c))
            {
                hasRtl = true;
                break;
            }
        }
        if (!hasRtl)
            return text;

        // Split into base rune + combining diacritic clusters (keeping ZWNJ U+200C / ZWJ U+200D standalone so they reverse cleanly!)
        var clusters = new List<string>();
        foreach (var rune in text.EnumerateRunes())
        {
            var cat = Rune.GetUnicodeCategory(rune);
            bool isMark = cat is System.Globalization.UnicodeCategory.NonSpacingMark
                or System.Globalization.UnicodeCategory.SpacingCombiningMark
                or System.Globalization.UnicodeCategory.EnclosingMark;
            string s = rune.ToString();
            if (isMark && clusters.Count > 0)
            {
                clusters[^1] += s;
            }
            else
            {
                clusters.Add(s);
            }
        }

        if (clusters.Count <= 1)
            return text;

        var sb = new StringBuilder(text.Length);
        int i = 0;
        while (i < clusters.Count)
        {
            if (!IsStrongRtlCluster(clusters[i]))
            {
                sb.Append(clusters[i++]);
                continue;
            }

            // Expand contiguous visual RTL span: strong RTL plus internal ZWNJ/ZWJ/spaces bridging to another strong RTL cluster.
            int end = i;
            int scan = i + 1;
            while (scan < clusters.Count)
            {
                if (IsStrongRtlCluster(clusters[scan]))
                {
                    end = scan;
                    scan++;
                }
                else if (IsRtlBridgeCluster(clusters[scan]))
                {
                    scan++;
                }
                else
                {
                    break;
                }
            }

            for (int k = end; k >= i; k--)
            {
                sb.Append(MirrorRtlCluster(clusters[k]));
            }
            i = end + 1;
        }

        return sb.ToString();
    }

    private static bool IsRtlCodeUnit(char c) =>
        (c >= '\u0590' && c <= '\u08FF') ||
        (c >= '\uFB1D' && c <= '\uFEFF');

    private static bool IsStrongRtlCluster(string cluster)
    {
        if (cluster.Length == 0) return false;
        char c = cluster[0];
        return (c >= '\u0590' && c <= '\u05FF') ||
               (c >= '\u0600' && c <= '\u06FF' && !IsArabicIndicDigit(c)) ||
               (c >= '\u0700' && c <= '\u08FF') ||
               (c >= '\uFB1D' && c <= '\uFEFF');
    }

    private static bool IsArabicIndicDigit(char c) =>
        (c >= '\u0660' && c <= '\u0669') || (c >= '\u06F0' && c <= '\u06F9');

    private static bool IsRtlBridgeCluster(string cluster) =>
        cluster is "\u200C" or "\u200D" or " " or "\u00A0" or "-" or "ـ";

    private static string MirrorRtlCluster(string cluster) => cluster switch
    {
        "(" => ")",
        ")" => "(",
        "[" => "]",
        "]" => "[",
        "{" => "}",
        "}" => "{",
        "<" => ">",
        ">" => "<",
        _ => cluster,
    };

    private static bool TryMatchListMarker(
        string trimmed,
        List<ListLevelState> activeStack,
        out MarkerKind kind,
        out ulong number,
        out char? bulletGlyph,
        out string? markerLabel,
        out int stripLen)
    {
        kind = MarkerKind.Bullet;
        number = 0;
        bulletGlyph = null;
        markerLabel = null;
        stripLen = 0;
        if (trimmed.Length < 2) return false;

        char first = trimmed[0];
        if (first is '•' or '◦' or '▪' or '●' or '○')
        {
            bulletGlyph = first;
            stripLen = char.IsWhiteSpace(trimmed[1]) ? 2 : 1;
            return true;
        }

        if (first == '-' && char.IsWhiteSpace(trimmed[1]))
        {
            bulletGlyph = '-';
            stripLen = 2;
            return true;
        }

        // Find '.' or ')' delimiter within first 8 chars
        int delim = -1;
        for (int i = 1; i < Math.Min(trimmed.Length, 8); i++)
        {
            char c = trimmed[i];
            if (c is '.' or ')')
            {
                delim = i;
                break;
            }
            if (!char.IsAsciiLetterOrDigit(c))
                return false;
        }

        if (delim <= 0 || delim + 1 >= trimmed.Length) return false;

        char delimCh = trimmed[delim];
        char after = trimmed[delim + 1];
        // Avoid matching decimal numbers ("0.0000004") or abbreviations ("i.e.")
        if (char.IsAsciiDigit(after)) return false;
        if (delimCh == '.' && delim + 2 < trimmed.Length && trimmed[delim + 2] == '.') return false;

        string token = trimmed[..delim];
        int skipWs = char.IsWhiteSpace(after) ? 2 : 1;
        stripLen = delim + skipWs;

        if (ulong.TryParse(token, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ulong decVal) && decVal > 0)
        {
            kind = MarkerKind.Decimal;
            number = decVal;
            return true;
        }

        bool activeLowerRoman = activeStack.Count > 0 && activeStack[^1].Kind == MarkerKind.LowerRoman;
        bool insideAlphaOrDecimal = activeStack.Count > 0 && activeStack[^1].Kind is MarkerKind.LowerAlpha or MarkerKind.Decimal;

        if (TryParseRoman(token, upper: true, out ulong upRom))
        {
            if (token.Length > 1 || char.IsWhiteSpace(after) || (activeStack.Count > 0 && activeStack[^1].Kind == MarkerKind.UpperRoman))
            {
                kind = MarkerKind.UpperRoman;
                number = upRom;
                if (delimCh == ')') markerLabel = $"{token})";
                return true;
            }
        }

        if (TryParseRoman(token, upper: false, out ulong loRom) &&
            (token.Length > 1 || activeLowerRoman || (insideAlphaOrDecimal && token is "i") || (token is "i" && delimCh == '.')))
        {
            kind = MarkerKind.LowerRoman;
            number = loRom;
            if (delimCh == ')') markerLabel = $"{token})";
            return true;
        }

        if (token.Length == 1 && token[0] is >= 'a' and <= 'z' &&
            (delimCh == ')' || activeStack.Count > 0))
        {
            kind = MarkerKind.LowerAlpha;
            number = (ulong)(token[0] - 'a' + 1);
            if (delimCh == ')') markerLabel = $"{token})";
            return true;
        }

        if (token.Length == 1 && token[0] is >= 'A' and <= 'Z' && delimCh == ')')
        {
            kind = MarkerKind.UpperAlpha;
            number = (ulong)(token[0] - 'A' + 1);
            markerLabel = $"{token})";
            return true;
        }

        return false;
    }

    private static int ResolveListDepth(
        List<ListLevelState> stack,
        double minX,
        double bodySize,
        MarkerKind kind,
        ulong number,
        char? bulletGlyph)
    {
        if (stack.Count == 0)
        {
            stack.Add(new ListLevelState(minX, kind, bulletGlyph));
            return 0;
        }

        double indentThresh = Math.Max(6.0, bodySize * 0.75);

        // 1. Deeper geometric X indent
        if (minX > stack[^1].BaseX + indentThresh)
        {
            stack.Add(new ListLevelState(minX, kind, bulletGlyph));
            return stack.Count - 1;
        }

        // 2. Match existing stack level by X + compatible marker identity (unwind sub-levels)
        for (int k = stack.Count - 1; k >= 0; k--)
        {
            bool xMatches = Math.Abs(minX - stack[k].BaseX) <= Math.Max(6.0, bodySize * 0.6);
            if (!xMatches) continue;
            if (stack[k].Kind == kind && stack[k].BulletGlyph == bulletGlyph)
            {
                if (k + 1 < stack.Count)
                    stack.RemoveRange(k + 1, stack.Count - (k + 1));
                return k;
            }
        }

        // 3. Same-X hierarchical sub-list transition (e.g., 1.,2. -> a); a),b) -> i.; • -> ◦)
        var top = stack[^1];
        if (Math.Abs(minX - top.BaseX) <= Math.Max(6.0, bodySize * 0.6))
        {
            bool isSubBullet = top.Kind == MarkerKind.Bullet && kind == MarkerKind.Bullet &&
                               top.BulletGlyph is '•' or '●' or null && bulletGlyph is '◦' or '○' or '▪';
            bool isSubOrdered = number == 1 &&
                                ((top.Kind == MarkerKind.Decimal && kind is MarkerKind.LowerAlpha or MarkerKind.LowerRoman or MarkerKind.Bullet) ||
                                 (top.Kind == MarkerKind.LowerAlpha && kind is MarkerKind.LowerRoman or MarkerKind.Bullet) ||
                                 (top.Kind == MarkerKind.UpperRoman && kind is MarkerKind.LowerAlpha or MarkerKind.Decimal));

            if (isSubBullet || isSubOrdered)
            {
                stack.Add(new ListLevelState(minX, kind, bulletGlyph));
                return stack.Count - 1;
            }

            // Sibling list change at top level (e.g. 4. -> IV. -> •)
            stack[0] = new ListLevelState(minX, kind, bulletGlyph);
            if (stack.Count > 1) stack.RemoveRange(1, stack.Count - 1);
            return 0;
        }

        // Fallback for outdent above stack[0]
        stack.Clear();
        stack.Add(new ListLevelState(minX, kind, bulletGlyph));
        return 0;
    }

    private static bool TryParseRoman(string token, bool upper, out ulong value)
    {
        value = 0;
        if (string.IsNullOrEmpty(token) || token.Length > 7) return false;

        int prev = int.MaxValue;
        int total = 0;
        int i = 0;
        while (i < token.Length)
        {
            int cur = RomanDigit(token[i], upper);
            if (cur <= 0) return false;
            int next = i + 1 < token.Length ? RomanDigit(token[i + 1], upper) : 0;
            if (next < 0) return false;

            int sym;
            if (next > cur)
            {
                sym = next - cur;
                i += 2;
            }
            else
            {
                sym = cur;
                i++;
            }

            if (sym > prev && prev != int.MaxValue) return false;
            total += sym;
            prev = cur;
        }

        value = (ulong)total;
        return value > 0;
    }

    private static int RomanDigit(char c, bool upper) => upper
        ? c switch { 'I' => 1, 'V' => 5, 'X' => 10, 'L' => 50, 'C' => 100, 'D' => 500, 'M' => 1000, _ => -1 }
        : c switch { 'i' => 1, 'v' => 5, 'x' => 10, 'l' => 50, 'c' => 100, 'd' => 500, 'm' => 1000, _ => -1 };

    private static List<Inline> StripLeadingChars(List<Inline> inlines, int count)
    {
        if (count <= 0) return inlines;
        var output = new List<Inline>(inlines.Count);
        int remaining = count;
        foreach (var inline in inlines)
        {
            if (remaining <= 0) { output.Add(inline); continue; }
            if (inline is Inline.Text t)
            {
                string trimmed = t.Value.TrimStart();
                int wsLead = t.Value.Length - trimmed.Length;
                if (trimmed.Length >= remaining)
                {
                    string rest = trimmed[remaining..];
                    remaining = 0;
                    if (rest.Length > 0) output.Add(t with { Value = rest });
                }
                else
                {
                    remaining -= trimmed.Length;
                    _ = wsLead;
                }
            }
            else
            {
                output.Add(inline);
            }
        }
        return output;
    }

    private static List<Inline> MergeAdjacentSameStyle(List<Inline> inlines)
    {
        if (inlines.Count == 0) return [];
        if (inlines.Count == 1) return [inlines[0]];
        var merged = new List<Inline>(inlines.Count);
        foreach (var cur in inlines)
        {
            if (merged.Count > 0 && cur is Inline.Text ct && merged[^1] is Inline.Text pt && pt.Style == ct.Style)
            {
                merged[^1] = pt with { Value = pt.Value + ct.Value };
            }
            else
            {
                merged.Add(cur);
            }
        }
        return merged;
    }

    private static void TrimEdgeSpaces(List<Inline> inlines)
    {
        while (inlines.Count > 0 && inlines[0] is Inline.Text first)
        {
            string trimmed = first.Value.TrimStart();
            if (trimmed.Length == 0) inlines.RemoveAt(0);
            else { inlines[0] = first with { Value = trimmed }; break; }
        }
        while (inlines.Count > 0 && inlines[^1] is Inline.Text last)
        {
            string trimmed = last.Value.TrimEnd();
            if (trimmed.Length == 0) inlines.RemoveAt(inlines.Count - 1);
            else { inlines[^1] = last with { Value = trimmed }; break; }
        }
    }
}

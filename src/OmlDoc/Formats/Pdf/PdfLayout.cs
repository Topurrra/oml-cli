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
        public int Column;
        public readonly List<PdfTextRun> Runs = [];
        public readonly List<LineSegment> Segments = [];
        public readonly List<Inline> Inlines = [];
        public string PlainText = "";
        public bool AllBold;
    }

    public static Document Assemble(PdfPageExtract[] pages)
    {
        var pageLines = new List<VisualLine>[pages.Length];
        for (int p = 0; p < pages.Length; p++)
            pageLines[p] = BuildPageLines(pages[p]);

        double bodySize = ComputeBodyFontSize(pageLines);

        var blocks = new List<Block>();
        var listRun = new List<ListEntry>();
        var paraInlines = new List<Inline>();
        double? lastParaBaseline = null;
        double lastParaFont = bodySize;
        int? lastColumn = null;
        double? lastLeftX = null;

        void FlushParagraph()
        {
            if (paraInlines.Count == 0) return;
            var merged = MergeAdjacentSameStyle(paraInlines);
            paraInlines = [];
            if (!Inline.AreEmpty(merged))
                blocks.Add(new Block.Paragraph(merged));
            lastParaBaseline = null;
        }

        for (int p = 0; p < pageLines.Length; p++)
        {
            // Flush across page breaks only on vertical reset when blank gap exists;
            // keep paragraphs separated per page cleanly unless we know it flows.
            FlushParagraph();
            ListAssembler.FlushList(blocks, listRun);
            lastParaBaseline = null;
            lastColumn = null;

            var lines = pageLines[p];
            int idx = 0;
            while (idx < lines.Count)
            {
                // 1. Check multi-column table span (>= 2 consecutive aligned multi-cell lines)
                if (TryConsumeTable(lines, ref idx, bodySize, out var tblBlock))
                {
                    FlushParagraph();
                    ListAssembler.FlushList(blocks, listRun);
                    blocks.Add(tblBlock);
                    lastParaBaseline = null;
                    continue;
                }

                var line = lines[idx++];
                string trimmed = line.PlainText.Trim();
                if (trimmed.Length == 0) continue;

                // 2. Check heading by font size ratio
                byte? headingLevel = ClassifyHeading(line.FontSize, bodySize, line.AllBold, trimmed);
                if (headingLevel is { } hLevel)
                {
                    FlushParagraph();
                    ListAssembler.FlushList(blocks, listRun);
                    var content = MergeAdjacentSameStyle(line.Inlines);
                    TrimEdgeSpaces(content);
                    if (line.AllBold)
                        Delta.RebaseEmphasis(content, new Style(Bold: true, false, false, false));
                    if (!Inline.AreEmpty(content))
                        blocks.Add(new Block.Heading(hLevel, null, content));
                    lastParaBaseline = null;
                    lastLeftX = line.MinX;
                    continue;
                }

                // 3. Check bullet or ordered list item
                if (TryMatchListMarker(trimmed, out var markerKind, out int markerLen))
                {
                    FlushParagraph();
                    var itemInlines = StripLeadingChars(MergeAdjacentSameStyle(line.Inlines), markerLen);
                    TrimEdgeSpaces(itemInlines);
                    int depth = 0;
                    if (lastLeftX is { } baseLeft && line.MinX - baseLeft > bodySize * 0.9)
                        depth = 1;
                    listRun.Add(new ListEntry
                    {
                        Level = depth,
                        Key = new ListKey((ulong)p + 1, markerKind),
                        Number = 0,
                        Label = null,
                        Blocks = [new Block.Paragraph(itemInlines)],
                    });
                    lastParaBaseline = line.Y;
                    lastParaFont = line.FontSize;
                    continue;
                }

                // 4. Paragraph flow merging
                bool startNewPara = paraInlines.Count == 0 ||
                    lastColumn != line.Column ||
                    (lastParaBaseline is { } prevY &&
                        (prevY - line.Y > Math.Max(lastParaFont, line.FontSize) * 1.55 ||
                         line.Y > prevY + line.FontSize * 0.5));

                if (startNewPara)
                {
                    FlushParagraph();
                    ListAssembler.FlushList(blocks, listRun);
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

                lastParaBaseline = line.Y;
                lastParaFont = line.FontSize;
                lastColumn = line.Column;
                lastLeftX ??= line.MinX;
            }
        }

        FlushParagraph();
        ListAssembler.FlushList(blocks, listRun);

        return new Document { Blocks = blocks, Notes = [], Assets = [] };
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

        // Check for 2-column reading order split if page clearly has left & right prose columns
        lines = ReorderTwoColumnIfPresent(lines);

        // Finalize segments & inlines per line
        for (int i = 0; i < lines.Count; i++)
            FinalizeLine(lines[i], page.Links);

        return lines;
    }

    private static List<VisualLine> ReorderTwoColumnIfPresent(List<VisualLine> lines)
    {
        if (lines.Count < 8) return lines;
        double minX = double.MaxValue, maxX = double.MinValue;
        foreach (var l in lines)
        {
            if (l.MinX < minX) minX = l.MinX;
            if (l.MaxX > maxX) maxX = l.MaxX;
        }
        double width = maxX - minX;
        if (width < 200) return lines;

        double mid = minX + width * 0.5;
        double gutterLo = mid - 12;
        double gutterHi = mid + 12;

        // If lines contain long prose spans entirely inside left half AND right half on similar Y bands,
        // split each visual line across the central gutter only when left & right look like multi-word columns.
        int pureLeft = 0, pureRight = 0, spansGutter = 0;
        foreach (var l in lines)
        {
            if (l.MaxX < gutterLo) pureLeft++;
            else if (l.MinX > gutterHi) pureRight++;
            else
            {
                // Check if this line actually crosses the central gutter without a big gap
                l.Runs.Sort(static (a, b) => a.X.CompareTo(b.X));
                bool hasBigCentralGap = false;
                for (int r = 1; r < l.Runs.Count; r++)
                {
                    if (l.Runs[r - 1].EndX < gutterLo && l.Runs[r].X > gutterHi &&
                        l.Runs[r].X - l.Runs[r - 1].EndX >= 24.0)
                    {
                        hasBigCentralGap = true;
                        break;
                    }
                }
                if (!hasBigCentralGap) spansGutter++;
            }
        }

        if (pureLeft >= 4 && pureRight >= 4 && spansGutter <= lines.Count / 4)
        {
            var leftCol = new List<VisualLine>();
            var rightCol = new List<VisualLine>();
            foreach (var l in lines)
            {
                l.Runs.Sort(static (a, b) => a.X.CompareTo(b.X));
                var leftRuns = new List<PdfTextRun>();
                var rightRuns = new List<PdfTextRun>();
                foreach (var r in l.Runs)
                {
                    if (r.EndX <= mid + 6) leftRuns.Add(r);
                    else rightRuns.Add(r);
                }
                if (leftRuns.Count > 0)
                {
                    var ll = MakeLineFromRuns(leftRuns, col: 0);
                    leftCol.Add(ll);
                }
                if (rightRuns.Count > 0)
                {
                    var rl = MakeLineFromRuns(rightRuns, col: 1);
                    rightCol.Add(rl);
                }
            }
            if (leftCol.Count >= 4 && rightCol.Count >= 4)
            {
                // Check average line chars so narrow 2-column tables aren't split into reading columns!
                int leftChars = leftCol.Sum(c => c.Runs.Sum(r => r.Text.Length));
                int rightChars = rightCol.Sum(c => c.Runs.Sum(r => r.Text.Length));
                if (leftChars / leftCol.Count >= 22 && rightChars / rightCol.Count >= 22)
                {
                    leftCol.AddRange(rightCol);
                    return leftCol;
                }
            }
        }
        return lines;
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

    private static void FinalizeLine(VisualLine line, List<PdfLinkBox> links)
    {
        line.Runs.Sort(static (a, b) => a.X.CompareTo(b.X));

        bool allBold = true;
        bool hasChars = false;
        var plainSb = new StringBuilder();

        // Split line into horizontal segments wherever gap exceeds wide column-cell threshold,
        // while still emitting complete Inlines for normal prose.
        double cellGapThresh = Math.Max(14.0, line.FontSize * 1.15);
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
                    FlushSegment(line, segStartIdx, i, links);
                    segStartIdx = i;
                }
            }
        }
        FlushSegment(line, segStartIdx, line.Runs.Count, links);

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

    private static void FlushSegment(VisualLine line, int startIdx, int endIdx, List<PdfLinkBox> links)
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
            string cleaned = Text.CleanText(r.Text);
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

    private static string? FindLinkUrl(PdfTextRun run, List<PdfLinkBox> links)
    {
        if (links.Count == 0 || string.IsNullOrWhiteSpace(run.Text)) return null;
        double mx = (run.X + run.EndX) * 0.5;
        double my = run.Y + run.FontSize * 0.3;
        for (int i = 0; i < links.Count; i++)
        {
            var b = links[i];
            if (mx >= b.X0 - 2.0 && mx <= b.X1 + 2.0 && my >= b.Y0 - 2.0 && my <= b.Y1 + 2.0)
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
                double rounded = Math.Round(l.FontSize * 2.0) * 0.5;
                if (rounded <= 0) continue;
                counts[rounded] = counts.GetValueOrDefault(rounded) + l.PlainText.Trim().Length;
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

    private static byte? ClassifyHeading(double fontSize, double bodySize, bool allBold, string trimmed)
    {
        if (fontSize >= bodySize * 1.42) return 1;
        if (fontSize >= bodySize * 1.18) return 2;
        if (fontSize >= bodySize * 1.07 && trimmed.Length <= 120) return 3;
        return null;
    }

    private static bool TryConsumeTable(List<VisualLine> lines, ref int idx, double bodySize, out Block tableBlock)
    {
        tableBlock = default!;
        if (idx + 1 >= lines.Count) return false;
        if (lines[idx].Segments.Count < 2) return false;

        int end = idx;
        while (end < lines.Count && lines[end].Segments.Count >= 2)
        {
            if (end > idx && Math.Abs(lines[end - 1].Y - lines[end].Y) > bodySize * 3.0)
                break;
            end++;
        }
        int rowCount = end - idx;
        if (rowCount < 2) return false;

        // Collect column intervals by overlapping X ranges across rows
        var colBounds = new List<(double X0, double X1)>();
        for (int r = idx; r < end; r++)
        {
            foreach (var seg in lines[r].Segments)
            {
                bool matched = false;
                for (int c = 0; c < colBounds.Count; c++)
                {
                    var (cx0, cx1) = colBounds[c];
                    if (seg.X0 <= cx1 + 8.0 && seg.X1 >= cx0 - 8.0)
                    {
                        colBounds[c] = (Math.Min(cx0, seg.X0), Math.Max(cx1, seg.X1));
                        matched = true;
                        break;
                    }
                }
                if (!matched) colBounds.Add((seg.X0, seg.X1));
            }
        }

        colBounds.Sort(static (a, b) => a.X0.CompareTo(b.X0));
        // Merge any touching intervals
        for (int c = 1; c < colBounds.Count; c++)
        {
            if (colBounds[c].X0 <= colBounds[c - 1].X1 + 4.0)
            {
                colBounds[c - 1] = (colBounds[c - 1].X0, Math.Max(colBounds[c - 1].X1, colBounds[c].X1));
                colBounds.RemoveAt(c);
                c--;
            }
        }

        if (colBounds.Count < 2 || colBounds.Count > 24) return false;

        // Require non-trivial column alignment (>= 2 columns occupied in most rows)
        int multiCellRows = 0;
        for (int r = idx; r < end; r++)
            if (lines[r].Segments.Count >= 2) multiCellRows++;
        if (multiCellRows < 2) return false;

        var grid = new GridBuilder();
        for (int r = idx; r < end; r++)
        {
            grid.NextRow();
            var rowCells = new List<Inline>?[colBounds.Count];
            foreach (var seg in lines[r].Segments)
            {
                int colIdx = 0;
                double bestDist = double.MaxValue;
                for (int c = 0; c < colBounds.Count; c++)
                {
                    if (seg.X0 <= colBounds[c].X1 + 8.0 && seg.X1 >= colBounds[c].X0 - 8.0)
                    {
                        colIdx = c;
                        break;
                    }
                    double d = Math.Abs(seg.X0 - colBounds[c].X0);
                    if (d < bestDist) { bestDist = d; colIdx = c; }
                }
                if (rowCells[colIdx] is null)
                {
                    rowCells[colIdx] = [.. seg.Inlines];
                }
                else
                {
                    rowCells[colIdx]!.Add(Inline.Plain(" "));
                    rowCells[colIdx]!.AddRange(seg.Inlines);
                }
            }
            for (int c = 0; c < colBounds.Count; c++)
            {
                var cellInlines = rowCells[c];
                if (cellInlines is { Count: > 0 })
                    grid.Place(Cell.FromInlines(MergeAdjacentSameStyle(cellInlines)));
                else
                    grid.Place(new Cell([]));
            }
        }

        var table = grid.Finish(TableKind.Data);
        table.HeaderRows = 1;
        tableBlock = new Block.TableBlock(table);
        idx = end;
        return true;
    }

    private static bool TryMatchListMarker(string trimmed, out MarkerKind kind, out int stripLen)
    {
        kind = MarkerKind.Bullet;
        stripLen = 0;
        if (trimmed.StartsWith("• ", StringComparison.Ordinal) ||
            trimmed.StartsWith("◦ ", StringComparison.Ordinal) ||
            trimmed.StartsWith("▪ ", StringComparison.Ordinal) ||
            trimmed.StartsWith("- ", StringComparison.Ordinal))
        {
            stripLen = 2;
            return true;
        }
        return false;
    }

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

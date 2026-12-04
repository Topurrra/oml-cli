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
    }

    private sealed record ListLevelState(double BaseX, MarkerKind Kind, char? BulletGlyph);

    public static Document Assemble(PdfPageExtract[] pages)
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

        void FlushParagraph()
        {
            if (paraInlines.Count == 0) return;
            var merged = MergeAdjacentSameStyle(paraInlines);
            paraInlines = [];
            if (!Inline.AreEmpty(merged))
                blocks.Add(new Block.Paragraph(merged));
            lastParaBaseline = null;
        }

        void FlushListAll()
        {
            ListAssembler.FlushList(blocks, listRun);
            listStack.Clear();
        }

        for (int p = 0; p < pageLines.Length; p++)
        {
            // Flush across page breaks so separate pages stay distinct unless stitched cleanly.
            FlushParagraph();
            FlushListAll();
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
                    FlushListAll();
                    blocks.Add(tblBlock);
                    lastParaBaseline = null;
                    continue;
                }

                var line = lines[idx++];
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

                // 2. Check heading by font size ratio
                byte? headingLevel = ClassifyHeading(line.BaseFontSize, bodySize, line.AllBold, trimmed);
                if (headingLevel is { } hLevel)
                {
                    FlushParagraph();
                    FlushListAll();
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

        // Compute dominant baseline Y and BaseFontSize for each line (ignoring raised superscripts)
        for (int i = 0; i < lines.Count; i++)
            ComputeLineBaselineMetrics(lines[i]);

        return lines;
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

    private static void FinalizeLine(VisualLine line, List<PdfLinkBox> links, HashSet<string> validNoteIds)
    {
        line.Runs.Sort(static (a, b) => a.X.CompareTo(b.X));
        SplitRunsByLinks(line.Runs, links);

        bool allBold = true;
        bool hasChars = false;
        var plainSb = new StringBuilder();

        // Split line into horizontal segments wherever gap exceeds wide column-cell threshold,
        // while still emitting complete Inlines for normal prose.
        double cellGapThresh = Math.Max(14.0, line.BaseFontSize * 1.15);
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

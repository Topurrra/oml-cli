using System.Text;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Pdf;

internal static partial class PdfLayout
{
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
        var tl = new VisualLine
        {
            Y = t.Y1,
            BaseY = t.Y1,
            MinX = t.X0,
            MaxX = t.X1,
            Column = -1,
            Table = t.Block,
            TableY0 = t.Y0
        };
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
                bool space = Math.Abs(r.Y - p.EndY) > r.FontSize * 0.2 && !p.Text.EndsWith(' ')
                    && !r.Text.StartsWith(' ');
                runs[w - 1] = p with
                {
                    Text = space ? p.Text + " " + r.Text : p.Text + r.Text,
                    EndY = r.EndY,
                    Box = UnionBoxes(boxes, p.Box, r.Box)
                };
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
            return t[0] is '•' or '◦' or '▪' or '●' or '○' or '■' or '□'
                or '-' or '–' or '—' or '‣' or '⁃' or '*' or '·'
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
        return body.Length <= 2 || body.ToString().All(c => char.IsAsciiDigit(c) || c == '.')
            || TryParseRoman(body.ToString().ToLowerInvariant(), upper: false, out _);
    }

    private static void FlushSegment(
        VisualLine line, int startIdx, int endIdx, List<PdfLinkBox> links, HashSet<string> validNoteIds)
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
                double spaceThreshold = Math.Max(
                    1.0, Math.Min(prev.SpaceEm, r.SpaceEm) * Math.Min(prev.FontSize, r.FontSize) * 0.55);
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
                urls[ci] = char.IsWhiteSpace(r.Text[ci])
                    ? (ci > 0 ? urls[ci - 1] : null)
                    : FindLinkUrlAt(mid, my, links);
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
}

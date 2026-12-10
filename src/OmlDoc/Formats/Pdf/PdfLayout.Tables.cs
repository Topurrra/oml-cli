using System.Text;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Pdf;

/// Tables drawn with ruling lines: a grid of horizontal and vertical rules (cell borders), or three or more
/// horizontal rules of the same width (the booktabs style, columns found from whitespace).
internal static partial class PdfLayout
{
    private readonly record struct TableRegion(double X0, double Y0, double X1, double Y1, Block Block);

    /// A ruled table that was built: its text runs, column bounds and row bands. Handed to `t_sampleHook` (set only by
    /// the model trainer in bench/OmlDoc.TableModel, which turns the rules into row and column labels).
    internal readonly record struct RuledSample(List<PdfTextRun> Runs, List<double> Bounds,
        List<(double Top, double Bottom)> Bands, bool LineRows, bool InnerGrid, bool Forced);

    [ThreadStatic]
    internal static Action<RuledSample>? t_sampleHook;

    private const double RuleTol = 2.0;

    /// Finds ruled tables, builds them, and removes the runs they consume from `runs`.
    private static List<TableRegion>? ExtractRuledTables(List<PdfRule> rules, List<PdfTextRun> runs)
    {
        if (rules.Count < (TableAnalysis ? 2 : 3) || runs.Count == 0) return null;

        var hs = MergeRules(rules, horizontal: true);
        var vs = MergeRules(rules, horizontal: false);
        if (hs.Count < 2) return null;

        // Grid components: horizontal and vertical rules that touch.
        int n = hs.Count + vs.Count;
        var parent = new int[n];
        for (int i = 0; i < n; i++) parent[i] = i;
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        for (int i = 0; i < hs.Count; i++)
        {
            var h = hs[i];
            for (int j = 0; j < vs.Count; j++)
            {
                var v = vs[j];
                if (v.X0 >= h.X0 - 3 && v.X0 <= h.X1 + 3 && h.Y0 >= v.Y0 - 3 && h.Y0 <= v.Y1 + 3)
                    parent[Find(i)] = Find(hs.Count + j);
            }
        }

        var regions = new List<(double X0, double Y0, double X1, double Y1, List<PdfRule> H, List<PdfRule> V)>();
        var groups = new Dictionary<int, (List<PdfRule> H, List<PdfRule> V)>();
        for (int i = 0; i < n; i++)
        {
            int root = Find(i);
            if (!groups.TryGetValue(root, out var g)) groups[root] = g = ([], []);
            if (i < hs.Count) g.H.Add(hs[i]); else g.V.Add(vs[i - hs.Count]);
        }
        var usedH = new HashSet<PdfRule>();
        foreach (var (h, v) in groups.Values.OrderBy(g => -g.H.Concat(g.V).Max(r => r.Y1)))
        {
            if (h.Count < 2 || v.Count < 2) continue;
            double x0 = Math.Min(h.Min(r => r.X0), v.Min(r => r.X0)), x1 = Math.Max(h.Max(r => r.X1), v.Max(r => r.X1));
            double y0 = Math.Min(h.Min(r => r.Y0), v.Min(r => r.Y0)), y1 = Math.Max(h.Max(r => r.Y1), v.Max(r => r.Y1));
            if (x1 - x0 < 40 || y1 - y0 < 10) continue;
            regions.Add((x0, y0, x1, y1, h, v));
            foreach (var r in h) usedH.Add(r);
        }

        // Booktabs: three or more free horizontal rules of about the same extent, stacked.
        var free = hs.Where(r => !usedH.Contains(r) && r.X1 - r.X0 >= 60).OrderByDescending(r => r.Y0).ToList();
        // Chains of stacked rules: a rule joins the chain above it when the text between them is table text, not a
        // caption or a paragraph (two tables on a page share rules of one extent, with their captions in between).
        var chain = new List<PdfRule>();
        if (!TableAnalysis)
        {
            // Output of before the chains: every rule of about the top rule's extent, wherever it lies on the page.
            for (int i = 0; i < free.Count; i++)
            {
                var top = free[i];
                var stack = new List<PdfRule> { top };
                for (int k = i + 1; k < free.Count; k++)
                {
                    var r = free[k];
                    double w = Math.Max(top.X1 - top.X0, r.X1 - r.X0);
                    if (Math.Abs(r.X0 - top.X0) <= w * 0.05 + 2 && Math.Abs(r.X1 - top.X1) <= w * 0.05 + 2)
                        stack.Add(r);
                }
                if (stack.Count < 3) continue;
                double by0 = stack[^1].Y0, by1 = top.Y0;
                if (regions.Any(g => g.Y0 < by1 && g.Y1 > by0 && g.X0 < top.X1 && g.X1 > top.X0)) continue;
                regions.Add((Math.Min(top.X0, stack.Min(r => r.X0)), by0, Math.Max(top.X1, stack.Max(r => r.X1)), by1, stack, []));
                free.RemoveAll(stack.Contains);
                i--;
            }
            free.Clear();
        }
        for (int i = 0; i <= free.Count; i++)
        {
            if (i < free.Count && (chain.Count == 0 || RulesConnected(chain[^1], free[i], runs)))
            {
                chain.Add(free[i]);
                continue;
            }
            if (chain.Count >= 3)
            {
                var top = chain[0];
                double by0 = chain[^1].Y0, by1 = top.Y0;
                double cx0 = chain.Min(r => r.X0), cx1 = chain.Max(r => r.X1);
                if (!regions.Any(g => g.Y0 < by1 && g.Y1 > by0 && g.X0 < cx1 && g.X1 > cx0) &&
                    ChainLooksTabular(runs, cx0, by0, cx1, by1))
                    regions.Add((cx0, by0, cx1, by1, chain, []));
            }
            chain = [];
            if (i < free.Count) chain.Add(free[i]);
        }
        // Two rules (top and bottom) framing a header of several pieces over a body that only fills the first column.
        Dictionary<int, List<double>>? forced = null;
        if (TableAnalysis)
        {
            for (int i = 0; i + 1 < free.Count; i++)
            {
                var a = free[i];
                var b = free[i + 1];
                double w = Math.Max(a.X1 - a.X0, b.X1 - b.X0);
                if (Math.Abs(a.X0 - b.X0) > w * 0.05 + 2 || Math.Abs(a.X1 - b.X1) > w * 0.05 + 2) continue;
                if (regions.Any(g => g.Y0 <= a.Y0 + 1 && g.Y1 >= b.Y0 - 1 && g.X0 < a.X1 && g.X1 > a.X0)) continue;
                if (!RulesConnected(a, b, runs) || !HeaderOnlyFrameBounds(runs, a, b, out var fb)) continue;
                (forced ??= [])[regions.Count] = fb;
                regions.Add((Math.Min(a.X0, b.X0), b.Y0, Math.Max(a.X1, b.X1), a.Y0, [a, b], []));
                i++;
            }
        }
        if (regions.Count == 0) return null;

        var result = new List<TableRegion>();
        var consumed = new bool[runs.Count];
        for (int ri = 0; ri < regions.Count; ri++)
        {
            var reg = regions[ri];
            var inside = new List<int>();
            for (int i = 0; i < runs.Count; i++)
            {
                var r = runs[i];
                if (consumed[i] || r.Dir != 0) continue;
                double cx = (r.X + r.EndX) * 0.5, cy = r.Y + r.FontSize * 0.3;
                if (cx >= reg.X0 - 1 && cx <= reg.X1 + 1 && cy >= reg.Y0 - 1 && cy <= reg.Y1 + 1)
                    inside.Add(i);
            }
            if (inside.Count < 3) continue;
            var cellRuns = inside.Select(i => runs[i]).ToList();
            if (TableAnalysis) TrimWidePadding(cellRuns);
            var table = BuildRuledTable(cellRuns, reg.X0, reg.Y0, reg.X1, reg.Y1, reg.H, reg.V,
                forced is not null && forced.TryGetValue(ri, out var fbounds) ? fbounds : null);
            if (table is null) continue;
            if (TableAnalysis && !(forced is not null && forced.ContainsKey(ri)) &&
                LiftHeaderAboveRules(runs, consumed, inside, (reg.X0, reg.Y0, reg.X1, reg.Y1), reg.H, reg.V, table,
                    r => regions.Any(g => (r.X + r.EndX) * 0.5 >= g.X0 && (r.X + r.EndX) * 0.5 <= g.X1 && r.Y >= g.Y0 && r.Y <= g.Y1),
                    out var liftedRuns) is { } withHeader)
            {
                table = withHeader;
                foreach (int i in liftedRuns) consumed[i] = true;
            }
            foreach (int i in inside) consumed[i] = true;
            result.Add(new TableRegion(reg.X0, reg.Y0, reg.X1, reg.Y1, new Block.TableBlock(table)));
        }
        if (result.Count == 0) return null;

        int w2 = 0;
        for (int i = 0; i < runs.Count; i++)
        {
            if (!consumed[i]) runs[w2++] = runs[i];
        }
        runs.RemoveRange(w2, runs.Count - w2);
        return result;
    }

    /// A table of contents drawn with underlines: long titles in one column, page numbers (arabic or roman) in the other.
    private static bool IsContentsList(List<List<Cell>> rows)
    {
        if (rows.Count < 4 || rows[0].Count != 2) return false;
        int titles = 0, titleChars = 0, pages = 0;
        foreach (var row in rows)
        {
            string a = CellPlain(row[0]), b = CellPlain(row[1]);
            if (a.Length > 0) { titles++; titleChars += a.Length; }
            if (b.Length == 0) continue;
            foreach (var tok in b.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                bool num = tok.Length <= 4 && tok.All(char.IsAsciiDigit);
                bool roman = tok.Length <= 6 && tok.All(c => c is 'i' or 'v' or 'x' or 'l' or 'c');
                if (!num && !roman) return false;
            }
            pages++;
        }
        return titles >= 4 && pages >= 3 && titleChars >= titles * 15;
    }

    private static string CellPlain(Cell c) =>
        c.Blocks.Count > 0 && c.Blocks[0] is Block.Paragraph p ? Inline.ToPlainText(p.Inlines).Trim() : "";

    /// True when `lower` continues the table that `upper` belongs to: the two rules overlap in x, and the text lines
    /// between them are not a caption or a paragraph.
    private static bool RulesConnected(PdfRule upper, PdfRule lower, List<PdfTextRun> runs)
    {
        double ox0 = Math.Max(upper.X0, lower.X0), ox1 = Math.Min(upper.X1, lower.X1);
        double minW = Math.Min(upper.X1 - upper.X0, lower.X1 - lower.X0);
        if (ox1 - ox0 < minW * 0.5) return false;
        double ux0 = Math.Min(upper.X0, lower.X0), ux1 = Math.Max(upper.X1, lower.X1);
        double yTop = upper.Y0, yBot = lower.Y0;
        var between = new List<PdfTextRun>();
        foreach (var r in runs)
        {
            if (r.Dir != 0) continue;
            double cy = r.Y + r.FontSize * 0.3, cx = (r.X + r.EndX) * 0.5;
            if (cy < yTop && cy > yBot && cx >= ux0 - 1 && cx <= ux1 + 1) between.Add(r);
        }
        if (between.Count == 0) return true;
        between.Sort(static (a, b) => b.Y.CompareTo(a.Y));
        int i = 0;
        while (i < between.Count)
        {
            int j = i + 1;
            double ly = between[i].Y;
            while (j < between.Count && Math.Abs(between[j].Y - ly) <= between[i].FontSize * 0.45) j++;
            var line = between.GetRange(i, j - i);
            line.Sort(static (a, b) => a.X.CompareTo(b.X));
            i = j;
            double gapLimit = Math.Max(4.0, line[0].FontSize * 0.8);
            bool multi = false;
            for (int k = 1; k < line.Count; k++)
            {
                if (line[k].X - line[k - 1].EndX > gapLimit) { multi = true; break; }
            }
            string text = CellText(line);
            if (IsCaptionStart(text)) return false;
            if (!multi && text.Length >= 60) return false;
        }
        return true;
    }

    /// Two rules around a header line of two or more pieces (a gap wider than a word space) and at least three body lines
    /// that are one piece each, left-aligned under the first header piece: a table whose other columns are empty
    /// (a form to fill in). The column bounds are the gaps of the header.
    private static bool HeaderOnlyFrameBounds(List<PdfTextRun> runs, PdfRule top, PdfRule bottom, out List<double> bounds)
    {
        bounds = [];
        double x0 = Math.Min(top.X0, bottom.X0), x1 = Math.Max(top.X1, bottom.X1);
        var inside = new List<PdfTextRun>();
        foreach (var r in runs)
        {
            if (r.Dir != 0) continue;
            double cy = r.Y + r.FontSize * 0.3, cx = (r.X + r.EndX) * 0.5;
            if (cy < top.Y0 && cy > bottom.Y0 && cx >= x0 - 1 && cx <= x1 + 1 && r.Text.Trim().Length > 0) inside.Add(r);
        }
        if (inside.Count < 4) return false;
        inside.Sort(static (a, b) => b.Y.CompareTo(a.Y));
        var lines = new List<List<PdfTextRun>>();
        int i = 0;
        while (i < inside.Count)
        {
            int j = i + 1;
            while (j < inside.Count && Math.Abs(inside[j].Y - inside[i].Y) <= inside[i].FontSize * 0.45) j++;
            var line = inside.GetRange(i, j - i);
            line.Sort(static (a, b) => a.X.CompareTo(b.X));
            lines.Add(line);
            i = j;
        }
        if (lines.Count < 4) return false;
        var pieces = LinePieces(lines[0]);
        if (pieces.Count < 2) return false;
        for (int k = 1; k < lines.Count; k++)
        {
            var body = LinePieces(lines[k]);
            if (body.Count != 1) return false;
            if (Math.Abs(body[0].X0 - pieces[0].X0) > 2.0 || body[0].X1 > pieces[1].X0 - 1) return false;
            if (IsCaptionStart(CellText(lines[k]))) return false;
        }
        bounds.Add(Math.Min(top.X0, bottom.X0) - 1);
        for (int k = 1; k < pieces.Count; k++) bounds.Add((pieces[k - 1].X1 + pieces[k].X0) * 0.5);
        bounds.Add(x1 + 1);
        return true;
    }

    /// The runs of one line joined into pieces wherever the gap is no wider than a word space (half the type size).
    private static List<(double X0, double X1)> LinePieces(List<PdfTextRun> line)
    {
        var pieces = new List<(double X0, double X1)>();
        foreach (var r in line)
        {
            double limit = Math.Max(3.0, r.FontSize * 0.5);
            if (pieces.Count > 0 && r.X - pieces[^1].X1 <= limit) pieces[^1] = (pieces[^1].X0, Math.Max(pieces[^1].X1, r.EndX));
            else pieces.Add((r.X, r.EndX));
        }
        return pieces;
    }

    /// Rules that merely underline text lines, or are the gridlines of a chart, hold lines of one piece: a stack of
    /// rules is a table when its lines split into several pieces, at least in a few lines.
    private static bool ChainLooksTabular(List<PdfTextRun> runs, double x0, double y0, double x1, double y1)
    {
        var inside = new List<PdfTextRun>();
        foreach (var r in runs)
        {
            if (r.Dir != 0) continue;
            double cy = r.Y + r.FontSize * 0.3, cx = (r.X + r.EndX) * 0.5;
            if (cy <= y1 + 1 && cy >= y0 - 1 && cx >= x0 - 1 && cx <= x1 + 1) inside.Add(r);
        }
        if (inside.Count < 3) return false;
        inside.Sort(static (a, b) => b.Y.CompareTo(a.Y));
        int lines = 0, multi = 0, i = 0;
        while (i < inside.Count)
        {
            int j = i + 1;
            double ly = inside[i].Y;
            while (j < inside.Count && Math.Abs(inside[j].Y - ly) <= inside[i].FontSize * 0.45) j++;
            var line = inside.GetRange(i, j - i);
            line.Sort(static (a, b) => a.X.CompareTo(b.X));
            i = j;
            lines++;
            double gapLimit = Math.Max(4.0, line[0].FontSize * 0.8);
            for (int k = 1; k < line.Count; k++)
            {
                if (line[k].X - line[k - 1].EndX > gapLimit) { multi++; break; }
            }
        }
        return lines >= 3 && multi >= Math.Max(2, lines * 0.4);
    }

    private static bool IsCaptionStart(string text)
    {
        var t = text.AsSpan().TrimStart();
        foreach (var key in (ReadOnlySpan<string>)["Table", "TABLE", "Figure", "FIGURE", "Fig.", "Fig ", "Source:", "Sources:", "Note:", "Notes:"])
        {
            if (!t.StartsWith(key, StringComparison.Ordinal)) continue;
            var rest = t[key.Length..].TrimStart();
            if (key.EndsWith(':') || (rest.Length > 0 && (char.IsAsciiDigit(rest[0]) || rest[0] is 'S' or 'A' or 'B' or 'C' or 'I' or 'V' or 'X'))) return true;
        }
        return false;
    }

    /// A table without rules: consecutive lines of one column split into cells by wide gaps, whose cells line up
    /// in at least two columns over three or more rows. It must look like data (short cells, filled grid); a list
    /// of entries with page numbers (a table of contents) and equations with their numbers are not tables.
    private static bool TryConsumeTable(List<VisualLine> lines, ref int idx, double bodySize, out Block tableBlock)
    {
        tableBlock = default!;
        var head = lines[idx];
        if (head.Segments.Count < 2 || head.Table is not null) return false;
        if (TableAnalysis)
        {
            if (TryRiverTable(lines, ref idx, bodySize, out tableBlock, out bool rejected)) return true;
            if (rejected) return false;
        }

        int col = head.Column;
        int end = idx + 1;
        while (end < lines.Count)
        {
            var l = lines[end];
            var p = lines[end - 1];
            if (l.Table is not null || l.Column != col) break;
            double fs = Math.Max(Math.Max(p.BaseFontSize, l.BaseFontSize), 1.0);
            double gap = p.BaseY - l.BaseY;
            if (gap > Math.Max(bodySize, fs) * 3.0 || gap < -fs * 0.5) break;
            if (l.Segments.Count >= 2) { end++; continue; }
            // A one-cell line between rows: a wrapped cell or a row label.
            if (l.Segments.Count == 1 && end + 1 < lines.Count && lines[end + 1].Segments.Count >= 2 &&
                lines[end + 1].Column == col && gap <= fs * 2.0 && l.BaseY - lines[end + 1].BaseY <= fs * 2.0)
            {
                end++;
                continue;
            }
            break;
        }
        int nRows = end - idx;
        if (nRows < 2) return false;

        // Columns: cluster the cells' x-ranges, narrowest first, so that a wide header cell over two columns does
        // not merge them.
        var segs = new List<(int Row, LineSegment Seg)>();
        for (int r = 0; r < nRows; r++)
        {
            foreach (var s in lines[idx + r].Segments) segs.Add((r, s));
        }
        var byWidth = segs.OrderBy(s => s.Seg.X1 - s.Seg.X0).ToList();
        var clusters = new List<(double X0, double X1)>();
        foreach (var (_, s) in byWidth)
        {
            int hit = -1, hits = 0;
            for (int c = 0; c < clusters.Count; c++)
            {
                if (s.X0 < clusters[c].X1 + 1 && s.X1 > clusters[c].X0 - 1) { hit = c; hits++; }
            }
            if (hits == 0) clusters.Add((s.X0, s.X1));
            else if (hits == 1) clusters[hit] = (Math.Min(clusters[hit].X0, s.X0), Math.Max(clusters[hit].X1, s.X1));
        }
        clusters.Sort(static (a, b) => a.X0.CompareTo(b.X0));
        for (int c = 1; c < clusters.Count; c++)
        {
            if (clusters[c].X0 < clusters[c - 1].X1)
            {
                clusters[c - 1] = (clusters[c - 1].X0, Math.Max(clusters[c - 1].X1, clusters[c].X1));
                clusters.RemoveAt(c);
                c--;
            }
        }
        int nCols = clusters.Count;
        if (nCols < 2 || nCols > 30) return false;

        var grid = new string[nRows, nCols];
        var edges = new List<(double X0, double X1)>[nCols];
        for (int c = 0; c < nCols; c++) edges[c] = [];
        foreach (var (r, s) in segs)
        {
            int best = 0;
            double bestOv = double.MinValue;
            for (int c = 0; c < nCols; c++)
            {
                double ov = Math.Min(s.X1, clusters[c].X1) - Math.Max(s.X0, clusters[c].X0);
                if (ov <= 0) ov = -Math.Abs(s.X0 - clusters[c].X0) - 1e6;
                if (ov > bestOv) { bestOv = ov; best = c; }
            }
            string t = s.Text.Trim();
            grid[r, best] = grid[r, best] is { Length: > 0 } prev ? prev + " " + t : t;
            edges[best].Add((s.X0, s.X1));
        }

        // Cells of a real column share an edge: left-aligned text, right-aligned numbers or centred labels.
        // Justified prose with wide word gaps splits into cells at random places.
        int aligned = 0, cellCount = 0;
        foreach (var e in edges)
        {
            if (e.Count == 0) continue;
            cellCount += e.Count;
            aligned += Math.Max(ModeCount(e.Select(v => v.X0)), Math.Max(ModeCount(e.Select(v => v.X1)), ModeCount(e.Select(v => (v.X0 + v.X1) * 0.5))));
        }
        if (aligned < cellCount * 0.7) return false;

        // Wrapped cells: a line with nothing in the first column whose cells go on in lower case joins the row above.
        var rows = JoinWrappedRows(nRows, nCols, grid);

        if (!LooksLikeDataTable(rows, nCols)) return false;
        PolishRows(rows);

        var cellRows = new List<List<Cell>>(rows.Count);
        foreach (var row in rows)
        {
            var cr = new List<Cell>(nCols);
            foreach (var t in row) cr.Add(t.Length > 0 ? Cell.FromInlines([Inline.Plain(t)]) : new Cell([]));
            cellRows.Add(cr);
        }
        DropEmptyColumns(cellRows);
        CaptureColumns(edges);
        tableBlock = new Block.TableBlock(Table.FromRows(cellRows, 1, TableKind.Data));
        idx = end;
        return true;
    }

    /// The largest number of values within 2 pt of one another (values sorted, sliding window).
    private static int ModeCount(IEnumerable<double> values)
    {
        var v = values.OrderBy(x => x).ToArray();
        int best = 0, lo = 0;
        for (int hi = 0; hi < v.Length; hi++)
        {
            while (v[hi] - v[lo] > 2.0) lo++;
            best = Math.Max(best, hi - lo + 1);
        }
        return best;
    }

    private static bool IsContinuation(string[] row, string[] above)
    {
        int filled = 0;
        for (int c = 0; c < row.Length; c++)
        {
            if (row[c].Length == 0) continue;
            filled++;
            bool lower = char.IsLower(row[c][0]);
            bool hyphen = above[c].EndsWith('-');
            if (!lower && !hyphen) return false;
        }
        return filled > 0;
    }

    private static bool LooksLikeDataTable(List<string[]> rows, int nCols)
    {
        int nRows = rows.Count;
        int multi = 0, filled = 0, words = 0, longCells = 0;
        var colFill = new int[nCols];
        foreach (var row in rows)
        {
            int f = 0;
            for (int c = 0; c < nCols; c++)
            {
                if (row[c].Length == 0) continue;
                f++;
                colFill[c]++;
                int w = CountWords(row[c]);
                words += w;
                if (w > 12) longCells++;
            }
            filled += f;
            if (f >= 2) multi++;
        }
        bool enoughRows = multi >= 3 || (nRows == 2 && multi == 2 && nCols >= 3 && filled == 2 * nCols);
        if (!enoughRows) return false;
        if (filled < nRows * nCols * 0.55) return false;
        if (words > filled * 8 || longCells * 4 > filled) return false;
        int steady = colFill.Count(f => f >= nRows * 0.6);
        if (steady < 2) return false;
        if (TableAnalysis && (IsLineNumberGutter(rows, nCols) || AreProseColumns(rows, nCols))) return false;

        // Equations with their numbers, "(3)" or "(2.1a)", in the last column.
        int lastCol = nCols - 1;
        int eqNums = 0, nums = 0, rowsWithLast = 0, descents = 0;
        double prevNum = double.MinValue;
        foreach (var row in rows)
        {
            string t = row[lastCol];
            if (t.Length == 0) continue;
            rowsWithLast++;
            if (IsEquationNumber(t)) eqNums++;
            if (int.TryParse(t, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n) && n < 10000)
            {
                nums++;
                if (n < prevNum) descents++;
                prevNum = n;
            }
        }
        if (rowsWithLast > 0 && eqNums * 2 >= rowsWithLast) return false;
        // A table of contents: titles, then page numbers that only go up.
        if (nCols == 2 && rowsWithLast >= 3 && nums == rowsWithLast && descents == 0 &&
            rows.All(r => r[0].Length == 0 || r[0].Any(char.IsLetter)))
            return false;
        // Longer lists: one entry may have lost its number to the title.
        if (TableAnalysis && nCols == 2 && rows.Count >= 6 && nums >= rows.Count * 0.85 && descents * 10 <= nums &&
            rows.Count(r => r[0].Any(char.IsLetter)) >= rows.Count * 0.9)
            return false;
        return true;
    }

    /// Manuscript line numbers (1, 2, 3 ... down the margin) beside running text are not a table column.
    private static bool IsLineNumberGutter(List<string[]> rows, int nCols)
    {
        if (rows.Count < 2) return false;
        int numeric = 0, ascending = 0, pairs = 0, textWords = 0, textCells = 0;
        long prev = -1;
        foreach (var row in rows)
        {
            string t = row[0];
            if (t.Length is > 0 and <= 4 && long.TryParse(t, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long n))
            {
                numeric++;
                if (prev >= 0)
                {
                    pairs++;
                    if (n > prev && n - prev <= 3) ascending++;
                }
                prev = n;
            }
            for (int c = 1; c < nCols; c++)
            {
                if (row[c].Length == 0) continue;
                textCells++;
                textWords += CountWords(row[c]);
            }
        }
        return numeric >= rows.Count * 0.8 && pairs > 0 && ascending >= pairs * 0.7 && textCells > 0 && textWords >= textCells * 4;
    }

    /// Two or more columns of running text (a page in columns that was not split): the cells are sentence fragments
    /// that carry on in the cell below.
    private static bool AreProseColumns(List<string[]> rows, int nCols)
    {
        int filledCols = 0, proseCols = 0;
        for (int c = 0; c < nCols; c++)
        {
            int cells = 0, words = 0, chars = 0, pairs = 0, carry = 0;
            string? prev = null;
            foreach (var row in rows)
            {
                string t = row[c];
                if (t.Length == 0) { prev = null; continue; }
                cells++;
                words += CountWords(t);
                chars += t.Length;
                if (prev is not null)
                {
                    pairs++;
                    bool lower = char.IsLower(t[0]);
                    bool open = prev[^1] is not ('.' or ':' or ';' or '?' or '!' or ')' or '%') && !char.IsAsciiDigit(prev[^1]);
                    if (lower || (open && prev.Length > 20)) carry++;
                }
                prev = t;
            }
            if (cells < 3) continue;
            filledCols++;
            if (words >= cells * 4.5 && pairs > 0 && carry >= pairs * 0.5) proseCols++;
        }
        return filledCols >= 2 && proseCols * 2 > filledCols;
    }

    private static bool IsEquationNumber(string t)
    {
        t = t.Trim();
        if (t.Length < 3 || t.Length > 10 || t[0] != '(' || t[^1] != ')') return false;
        bool digit = false;
        for (int i = 1; i < t.Length - 1; i++)
        {
            char c = t[i];
            if (char.IsAsciiDigit(c)) digit = true;
            else if (c is not ('.' or '-' or ' ') && !char.IsAsciiLetterLower(c)) return false;
        }
        return digit;
    }

    private static List<PdfRule> MergeRules(List<PdfRule> rules, bool horizontal)
    {
        var list = new List<PdfRule>();
        foreach (var r in rules)
        {
            if (r.Horizontal == horizontal) list.Add(r);
        }
        if (horizontal)
        {
            list.Sort(static (a, b) => a.Y0 != b.Y0 ? a.Y0.CompareTo(b.Y0) : a.X0.CompareTo(b.X0));
        }
        else
        {
            list.Sort(static (a, b) => a.X0 != b.X0 ? a.X0.CompareTo(b.X0) : a.Y0.CompareTo(b.Y0));
        }

        var merged = new List<PdfRule>(list.Count);
        foreach (var r in list)
        {
            bool joined = false;
            for (int k = merged.Count - 1; k >= 0 && k >= merged.Count - 8; k--)
            {
                var m = merged[k];
                if (horizontal && Math.Abs(m.Y0 - r.Y0) <= 1.0 && r.X0 <= m.X1 + RuleTol && r.X1 >= m.X0 - RuleTol)
                {
                    merged[k] = new PdfRule(Math.Min(m.X0, r.X0), m.Y0, Math.Max(m.X1, r.X1), m.Y1);
                    joined = true;
                    break;
                }
                if (!horizontal && Math.Abs(m.X0 - r.X0) <= 1.0 && r.Y0 <= m.Y1 + RuleTol && r.Y1 >= m.Y0 - RuleTol)
                {
                    merged[k] = new PdfRule(m.X0, Math.Min(m.Y0, r.Y0), m.X1, Math.Max(m.Y1, r.Y1));
                    joined = true;
                    break;
                }
            }
            if (!joined) merged.Add(r);
        }
        return merged;
    }

    private static List<double> Cluster(IEnumerable<double> values, double tol)
    {
        var sorted = values.OrderBy(v => v).ToList();
        var outList = new List<double>();
        foreach (var v in sorted)
        {
            if (outList.Count > 0 && v - outList[^1] <= tol) continue;
            outList.Add(v);
        }
        return outList;
    }

    private static Table? BuildRuledTable(List<PdfTextRun> runs, double x0, double y0, double x1, double y1,
        List<PdfRule> hRules, List<PdfRule> vRules, List<double>? forcedBounds = null)
    {
        var table = BuildRuledTableCore(runs, x0, y0, x1, y1, hRules, vRules, forcedBounds, oneColumn: false);
        if (table is not null || !TableAnalysis || forcedBounds is not null || hRules.Count < 3) return table;
        // A frame (rules left and right, none inside) around a list of short entries, one per ruled band: one column.
        var colXs = Cluster(vRules.Select(v => v.X0), RuleTol);
        if (colXs.Count != 2 || colXs.Any(x => x > x0 + 3 && x < x1 - 3)) return null;
        return BuildRuledTableCore(runs, x0, y0, x1, y1, hRules, vRules, null, oneColumn: true);
    }

    private static Table? BuildRuledTableCore(List<PdfTextRun> runs, double x0, double y0, double x1, double y1,
        List<PdfRule> hRules, List<PdfRule> vRules, List<double>? forcedBounds, bool oneColumn)
    {
        // Column bounds: the vertical rules inside the table, plus the outer edges.
        double height = y1 - y0;
        var colXs = Cluster(vRules.Select(v => v.X0), RuleTol);
        var bounds = new List<double> { x0 - 1 };
        foreach (double x in colXs)
        {
            if (x > x0 + 3 && x < x1 - 3) bounds.Add(x);
        }
        bounds.Add(x1 + 1);
        if (forcedBounds is not null)
        {
            bounds = forcedBounds;
        }
        else if (bounds.Count <= 2 && !oneColumn)
        {
            var ws = WhitespaceColumnBounds(runs, x0, x1);
            if (ws is null) return null;
            bounds = ws;
        }
        // A boundary drawn through most of the table is a grid line; where it is missing in a row, that row has a
        // cell spanning the boundary.
        var gridLine = new bool[bounds.Count];
        for (int c = 1; c + 1 < bounds.Count; c++)
        {
            double len = 0;
            foreach (var v in vRules)
            {
                if (Math.Abs(v.X0 - bounds[c]) <= RuleTol) len += v.Y1 - v.Y0;
            }
            gridLine[c] = len >= height * 0.5;
        }
        int nCols = bounds.Count - 1;
        if (nCols < 2 && !oneColumn) return null;

        // Row bounds: horizontal rules across at least a quarter of the width.
        double width = x1 - x0;
        var rowYs = Cluster(hRules.Where(h => h.X1 - h.X0 >= width * 0.25).Select(h => h.Y0), RuleTol);
        rowYs.Reverse(); // top to bottom
        var lines = TextLines(runs);
        var bands = new List<(double Top, double Bottom)>();
        var bandEdges = new List<double> { y1 + 1 };
        foreach (double y in rowYs)
        {
            if (y < y1 - 2 && y > y0 + 2) bandEdges.Add(y);
        }
        bandEdges.Add(y0 - 1);
        for (int i = 0; i + 1 < bandEdges.Count; i++) bands.Add((bandEdges[i], bandEdges[i + 1]));

        int bandsWithText = 0;
        foreach (var (top, bottom) in bands)
        {
            if (lines.Any(l => l.Y + l.Fs * 0.3 <= top && l.Y + l.Fs * 0.3 > bottom)) bandsWithText++;
        }
        // Few bands holding many lines and no inner vertical rules: the rules only frame the table (booktabs, a
        // box) and each text line is a row. With inner vertical rules it is a grid whose cells hold several lines.
        bool innerGrid = false;
        for (int c = 1; c + 1 < gridLine.Length; c++) innerGrid |= gridLine[c];
        bool lineRows = !innerGrid && lines.Count > bandsWithText * 2 && bandsWithText <= 3;

        // Rows: one per band, except that a band whose lines each fill most columns holds several unruled rows
        // (rules only around the header, shaded rows), and then each line is a row. A band whose columns wrap
        // differently (a cell of three lines beside a cell of one) is one row of multi-line cells.
        var rowDefs = new List<(int Band, double LineY)>();
        var tight = new List<bool>();
        if (lineRows)
        {
            foreach (var l in lines)
            {
                rowDefs.Add((-1, l.Y));
                tight.Add(false);
            }
        }
        else
        {
            for (int b = 0; b < bands.Count; b++)
            {
                var (top, bottom) = bands[b];
                var bandRuns = runs.Where(r => r.Y + r.FontSize * 0.3 <= top && r.Y + r.FontSize * 0.3 > bottom).ToList();
                var bl = TextLines(bandRuns);
                // P9a: the header band's lines are rows only when every one fills every column in use (a header cell
                // that wraps over three lines is one cell); a body band of two lines is two rows when both are filled
                // across and carry numbers (two data rows without a rule between them).
                bool header = TableAnalysis && b == 0 && bands.Count >= 3;
                bool pair = TableAnalysis && b > 0 && bl.Count == 2;
                if ((bl.Count >= 3 || pair) && LinesAreRows(bandRuns, bl, bounds, strict: pair, numbers: pair, wrappedHeader: header))
                {
                    var wrapped = TableAnalysis && !header ? TightLines(bl) : null;
                    for (int k = 0; k < bl.Count; k++)
                    {
                        rowDefs.Add((b, bl[k].Y));
                        tight.Add(wrapped is not null && wrapped[k]);
                    }
                }
                else
                {
                    rowDefs.Add((b, double.NaN));
                    tight.Add(false);
                }
            }
        }

        int rowCount = rowDefs.Count;
        var cells = new List<PdfTextRun>?[rowCount, nCols];
        foreach (var r in runs)
        {
            double cy = r.Y + r.FontSize * 0.3;
            int band = lineRows ? -1 : bands.FindIndex(b => cy <= b.Top && cy > b.Bottom);
            if (!lineRows && band < 0) continue;
            int row = -1;
            double best = double.MaxValue;
            for (int i = 0; i < rowDefs.Count; i++)
            {
                if (rowDefs[i].Band != band) continue;
                if (double.IsNaN(rowDefs[i].LineY)) { row = i; break; }
                double d = Math.Abs(rowDefs[i].LineY - r.Y);
                if (d < best) { best = d; row = i; }
            }
            if (row < 0) continue;
            int col = ColumnOf(bounds, r);
            if (!lineRows)
            {
                var (top, bottom) = bands[band];
                // A cell spanning columns: its text crosses a grid line that is missing in this band, so it joins
                // the leftmost column of the span.
                while (col > 0 && gridLine[col] && r.X < bounds[col] - 1 && !RuleCovers(vRules, bounds[col], top, bottom)) col--;
                // A cell spanning rows: the rule above this band is missing over this column, so the text belongs
                // to the cell above.
                while (row > 0 && rowDefs[row].Band == band && double.IsNaN(rowDefs[row].LineY) && band > 0 &&
                       rowDefs[row - 1].Band == band - 1 &&
                       !HRuleCovers(hRules, top, bounds[col], bounds[col + 1]))
                {
                    row--;
                    band--;
                    top = bands[band].Top;
                }
            }
            (cells[row, col] ??= []).Add(r);
        }

        var rows = new List<List<Cell>>();
        var keptRows = new List<int>();
        var texts = new string[rowCount, nCols];
        for (int i = 0; i < rowCount; i++)
        {
            for (int c = 0; c < nCols; c++) texts[i, c] = cells[i, c] is { } cr ? (TableAnalysis ? StripLeaderDots(CellText(cr)) : CellText(cr)) : "";
        }
        if (TableAnalysis && tight.Contains(true)) JoinTightRows(texts, tight);
        int filled = 0, total = 0, words = 0;
        for (int i = 0; i < rowCount; i++)
        {
            var row = new List<Cell>(nCols);
            bool any = false;
            for (int c = 0; c < nCols; c++)
            {
                string text = texts[i, c];
                if (text.Length > 0) { any = true; filled++; words += CountWords(text); }
                row.Add(text.Length > 0 ? Cell.FromInlines([Inline.Plain(text)]) : new Cell([]));
            }
            if (any) { rows.Add(row); keptRows.Add(i); total += nCols; }
        }
        // Merged cells (opt-in): the grid before columns are dropped, as the same rows and columns that stay.
        var keptCols = new List<int>();
        for (int c = 0; c < nCols; c++)
        {
            if (keptRows.Any(i => texts[i, c].Length > 0)) keptCols.Add(c);
        }
        DropEmptyColumns(rows);
        if (oneColumn)
        {
            // A framed list of short entries, one per ruled band; a framed note is a paragraph.
            // Entries of one or two words are the legend box of a chart.
            double perEntry = words / (double)Math.Max(filled, 1);
            if (rows.Count < 3 || rows[0].Count != 1 || perEntry > 12 || perEntry < 3) return null;
            foreach (var row in rows)
            {
                if (CountWords(CellPlain(row[0])) > 20) return null;
            }
            // Entries are one piece per line; a line with a wide gap holds columns that the frame does not show.
            foreach (var line in lines)
            {
                var lr = runs.Where(r => Math.Abs(r.Y - line.Y) <= line.Fs * 0.45).OrderBy(r => r.X).ToList();
                if (LinePieces(lr).Count > 1) return null;
            }
        }
        else if (rows.Count < 2 || rows[0].Count < 2) return null;
        // A box around prose (a framed note) is not a table.
        if (filled > 0 && words / (double)filled > 25) return null;
        if (total > 0 && filled < total * 0.3) return null;
        if (TableAnalysis && IsContentsList(rows)) return null;
        t_sampleHook?.Invoke(new RuledSample(runs, bounds, bands, lineRows, innerGrid, forcedBounds is not null));
        if (HtmlTables && !lineRows && !oneColumn && forcedBounds is null)
        {
            var merged = MergedCellTable(texts, rowDefs, bands, bounds, gridLine, vRules, hRules, keptRows, keptCols);
            if (merged is not null) return merged;
        }
        if (!oneColumn && forcedBounds is null) PolishCellRows(rows);
        var table = Table.FromRows(rows, 1, TableKind.Data);
        return table;
    }

    /// The ruled grid with merged cells: a text cell whose right-hand boundary is missing in its band spans into the
    /// empty cells beside it, and an empty cell whose rule above is missing joins the cell above. Null when nothing is
    /// merged (the caller builds the plain table, so tables without merged cells are the same either way).
    private static Table? MergedCellTable(string[,] texts, List<(int Band, double LineY)> rowDefs,
        List<(double Top, double Bottom)> bands, List<double> bounds, bool[] gridLine, List<PdfRule> vRules,
        List<PdfRule> hRules, List<int> keptRows, List<int> keptCols)
    {
        int nRows = texts.GetLength(0), nCols = texts.GetLength(1);
        var cs = new int[nRows, nCols];
        var rs = new int[nRows, nCols];
        var originRow = new int[nRows, nCols];
        var originCol = new int[nRows, nCols];
        var covered = new bool[nRows, nCols];
        for (int i = 0; i < nRows; i++)
        {
            for (int c = 0; c < nCols; c++) { cs[i, c] = 1; rs[i, c] = 1; originRow[i, c] = i; originCol[i, c] = c; }
        }
        bool any = false;
        for (int i = 0; i < nRows; i++)
        {
            if (rowDefs[i].Band < 0) continue;
            var (top, bottom) = bands[rowDefs[i].Band];
            for (int c = 0; c < nCols; c++)
            {
                if (texts[i, c].Length == 0 || covered[i, c]) continue;
                int k = c + 1;
                while (k < nCols && gridLine[k] && texts[i, k].Length == 0 && !covered[i, k] &&
                       !RuleCovers(vRules, bounds[k], top, bottom))
                {
                    covered[i, k] = true;
                    originRow[i, k] = i;
                    originCol[i, k] = c;
                    k++;
                }
                if (k > c + 1) { cs[i, c] = k - c; any = true; }
            }
        }
        for (int i = 1; i < nRows; i++)
        {
            if (!double.IsNaN(rowDefs[i].LineY) || !double.IsNaN(rowDefs[i - 1].LineY) || rowDefs[i].Band != rowDefs[i - 1].Band + 1) continue;
            double top = bands[rowDefs[i].Band].Top;
            for (int c = 0; c < nCols; c++)
            {
                if (covered[i, c]) continue;
                // The cell above this one: its own origin, a column of a wide cell, or a cell merged from further up.
                int oi = covered[i - 1, c] ? originRow[i - 1, c] : i - 1;
                int oc = covered[i - 1, c] ? originCol[i - 1, c] : c;
                if (oc != c || texts[oi, oc].Length == 0) continue;
                int w = cs[oi, oc];
                bool free = true;
                for (int k = oc; k < oc + w && free; k++) free = texts[i, k].Length == 0 && !covered[i, k];
                if (!free || HRuleCovers(hRules, top, bounds[oc], bounds[oc + w])) continue;
                for (int k = oc; k < oc + w; k++)
                {
                    covered[i, k] = true;
                    originRow[i, k] = oi;
                    originCol[i, k] = oc;
                }
                rs[oi, oc] = i - oi + 1;
                any = true;
            }
        }
        if (!any) return null;

        var rowKept = new bool[nRows];
        foreach (int i in keptRows) rowKept[i] = true;
        var colKept = new bool[nCols];
        foreach (int c in keptCols) colKept[c] = true;
        var gb = new GridBuilder();
        foreach (int i in keptRows)
        {
            gb.NextRow();
            foreach (int c in keptCols)
            {
                if (covered[i, c]) continue;
                var cell = texts[i, c].Length > 0 ? Cell.FromInlines([Inline.Plain(texts[i, c])]) : new Cell([]);
                int cw = 0, rh = 0;
                for (int k = c; k < c + cs[i, c]; k++) if (colKept[k]) cw++;
                for (int k = i; k < i + rs[i, c]; k++) if (rowKept[k]) rh++;
                cell.ColSpan = (uint)Math.Max(cw, 1);
                cell.RowSpan = (uint)Math.Max(rh, 1);
                gb.Place(cell);
            }
        }
        var table = gb.Finish(TableKind.Data);
        table.HeaderRows = 1;
        return table;
    }

    /// True when the lines of a band each have text in most of the band's non-empty columns.
    private static bool LinesAreRows(List<PdfTextRun> bandRuns, List<TextLine> lines, List<double> bounds,
        bool strict = false, bool numbers = false, bool wrappedHeader = false)
    {
        int nCols = bounds.Count - 1;
        var used = new bool[nCols];
        // Per line and column, the leftmost run (its first letter tells a wrapped cell from a new row).
        var first = new Dictionary<(int Line, int Col), PdfTextRun>();
        foreach (var r in bandRuns)
        {
            int li = 0;
            double best = double.MaxValue;
            for (int i = 0; i < lines.Count; i++)
            {
                double d = Math.Abs(lines[i].Y - r.Y);
                if (d < best) { best = d; li = i; }
            }
            int c = ColumnOf(bounds, r);
            used[c] = true;
            if (!first.TryGetValue((li, c), out var f) || r.X < f.X) first[(li, c)] = r;
        }
        int usedCols = used.Count(u => u);
        if (usedCols < 2) return false;
        if (first.Count < lines.Count * usedCols * 0.7) return false;
        if (strict && first.Count < lines.Count * usedCols) return false;
        if (wrappedHeader)
        {
            // A header whose first line fills every column and whose later lines only some: cells that wrap.
            int firstLine = first.Count(kv => kv.Key.Line == 0);
            bool partialLater = false;
            for (int li = 1; li < lines.Count; li++) partialLater |= first.Count(kv => kv.Key.Line == li) < usedCols;
            if (firstLine == usedCols && partialLater) return false;
        }
        if (numbers)
        {
            // Every line has numbers in at least two of its columns.
            for (int li = 0; li < lines.Count; li++)
            {
                int nums = first.Count(kv => kv.Key.Line == li && IsNumericLike(kv.Value.Text));
                if (nums < 2) return false;
            }
        }
        // Cells that go on in lower case on the next line are wrapped text, not new rows.
        int later = 0, lower = 0;
        foreach (var ((li, _), r) in first)
        {
            if (li == 0) continue;
            later++;
            string t = r.Text.TrimStart();
            if (t.Length > 0 && char.IsLower(t[0])) lower++;
        }
        return later == 0 || lower < later * 0.3;
    }

    private static bool HRuleCovers(List<PdfRule> hRules, double y, double cx0, double cx1)
    {
        double need = (cx1 - cx0) * 0.5;
        foreach (var h in hRules)
        {
            if (Math.Abs(h.Y0 - y) > RuleTol) continue;
            double ov = Math.Min(h.X1, cx1) - Math.Max(h.X0, cx0);
            if (ov >= need) return true;
        }
        return false;
    }

    private static bool RuleCovers(List<PdfRule> vRules, double x, double top, double bottom)
    {
        double need = (top - bottom) * 0.5;
        foreach (var v in vRules)
        {
            if (Math.Abs(v.X0 - x) > RuleTol) continue;
            double ov = Math.Min(v.Y1, top) - Math.Max(v.Y0, bottom);
            if (ov >= need) return true;
        }
        return false;
    }

    internal static int ColumnOf(List<double> bounds, PdfTextRun r)
    {
        // The column holding most of the run.
        int best = 0;
        double bestOv = double.MinValue;
        for (int c = 0; c + 1 < bounds.Count; c++)
        {
            double ov = Math.Min(r.EndX, bounds[c + 1]) - Math.Max(r.X, bounds[c]);
            if (ov > bestOv) { bestOv = ov; best = c; }
        }
        return best;
    }

    private static void DropEmptyColumns(List<List<Cell>> rows)
    {
        if (rows.Count == 0) return;
        for (int c = rows[0].Count - 1; c >= 0; c--)
        {
            bool empty = true;
            foreach (var row in rows)
            {
                if (c < row.Count && !row[c].IsEmpty()) { empty = false; break; }
            }
            if (!empty) continue;
            foreach (var row in rows)
            {
                if (c < row.Count) row.RemoveAt(c);
            }
        }
    }

    internal readonly record struct TextLine(double Y, double Fs);

    /// Baselines of the runs, top to bottom (runs within 0.45 em share a line).
    internal static List<TextLine> TextLines(List<PdfTextRun> runs)
    {
        var ys = runs.Select(r => (r.Y, r.FontSize)).OrderByDescending(t => t.Y).ToList();
        var lines = new List<TextLine>();
        foreach (var (y, fs) in ys)
        {
            if (lines.Count > 0 && lines[^1].Y - y <= Math.Max(lines[^1].Fs, fs) * 0.45) continue;
            lines.Add(new TextLine(y, fs));
        }
        return lines;
    }

    /// Column bounds from vertical whitespace that runs through (nearly) every text line of the table.
    private static List<double>? WhitespaceColumnBounds(List<PdfTextRun> runs, double x0, double x1)
    {
        var lines = TextLines(runs);
        if (lines.Count < 2) return null;
        int bins = (int)Math.Ceiling(x1 - x0) + 2;
        if (bins <= 4 || bins > 10000) return null;
        var cov = new int[bins];
        // Pieces per line: runs joined while the gap is word-sized.
        foreach (var line in lines)
        {
            var lr = runs.Where(r => Math.Abs(r.Y - line.Y) <= line.Fs * 0.45).OrderBy(r => r.X).ToList();
            var mark = new bool[bins];
            for (int i = 0; i < lr.Count; i++)
            {
                double a = lr[i].X, b = lr[i].EndX;
                // bridge word gaps to the next run
                if (i + 1 < lr.Count && lr[i + 1].X - b <= Math.Max(3.0, lr[i].FontSize * 0.5)) b = lr[i + 1].X;
                int b0 = Math.Clamp((int)Math.Floor(a - x0), 0, bins - 1), b1 = Math.Clamp((int)Math.Ceiling(b - x0), 0, bins);
                for (int k = b0; k < b1; k++) mark[k] = true;
            }
            for (int k = 0; k < bins; k++) if (mark[k]) cov[k]++;
        }
        int tol = lines.Count / 5;
        var bounds = new List<double> { x0 - 1 };
        int first = -1, last = -1;
        for (int k = 0; k < bins; k++) if (cov[k] > 0) { if (first < 0) first = k; last = k; }
        if (first < 0) return null;
        int start = -1;
        for (int k = first; k <= last + 1; k++)
        {
            bool gap = k <= last && cov[k] <= tol;
            if (gap && start < 0) start = k;
            else if (!gap && start >= 0)
            {
                if (k - start >= 3) bounds.Add(x0 + (start + k) * 0.5);
                start = -1;
            }
        }
        bounds.Add(x1 + 1);
        return bounds.Count >= 3 ? bounds : null;
    }

    private static int CountWords(string s)
    {
        int w = 0;
        bool inWord = false;
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c)) inWord = false;
            else if (!inWord) { inWord = true; w++; }
        }
        return w;
    }

    /// Text of one cell: its runs in reading order, lines joined by a space, a word hyphenated across lines rejoined.
    internal static string CellText(List<PdfTextRun> runs)
    {
        runs.Sort(static (a, b) =>
        {
            double tol = Math.Max(a.FontSize, b.FontSize) * 0.45;
            if (Math.Abs(a.Y - b.Y) > tol) return b.Y.CompareTo(a.Y);
            return a.X.CompareTo(b.X);
        });
        var sb = new StringBuilder();
        PdfTextRun? prev = null;
        foreach (var r in runs)
        {
            string t = NormalizeVisualRtl(Text.CleanText(r.Text));
            if (t.Length == 0) continue;
            if (prev is { } p && sb.Length > 0)
            {
                bool newLine = Math.Abs(p.Y - r.Y) > Math.Max(p.FontSize, r.FontSize) * 0.45;
                if (newLine)
                {
                    if (sb[^1] == '-' && sb.Length >= 2 && char.IsLetter(sb[^2]) && char.IsLower(t[0])) sb.Length--;
                    else if (!char.IsWhiteSpace(sb[^1])) sb.Append(' ');
                }
                else
                {
                    double gap = r.X - p.EndX;
                    double spaceThreshold = Math.Max(1.0, Math.Min(p.SpaceEm, r.SpaceEm) * Math.Min(p.FontSize, r.FontSize) * 0.55);
                    if (gap > spaceThreshold && !char.IsWhiteSpace(sb[^1]) && !char.IsWhiteSpace(t[0])) sb.Append(' ');
                }
            }
            sb.Append(t);
            prev = r;
        }
        return sb.ToString().Trim();
    }
}

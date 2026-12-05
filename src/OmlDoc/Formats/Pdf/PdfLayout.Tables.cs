using System.Text;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Pdf;

/// Tables drawn with ruling lines: a grid of horizontal and vertical rules (cell borders), or three or more
/// horizontal rules of the same width (the booktabs style, columns found from whitespace).
internal static partial class PdfLayout
{
    private readonly record struct TableRegion(double X0, double Y0, double X1, double Y1, Block Block);

    private const double RuleTol = 2.0;

    /// Finds ruled tables, builds them, and removes the runs they consume from `runs`.
    private static List<TableRegion>? ExtractRuledTables(List<PdfRule> rules, List<PdfTextRun> runs)
    {
        if (rules.Count < 3 || runs.Count == 0) return null;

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
        if (regions.Count == 0) return null;

        var result = new List<TableRegion>();
        var consumed = new bool[runs.Count];
        foreach (var reg in regions)
        {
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
            var table = BuildRuledTable(cellRuns, reg.X0, reg.Y0, reg.X1, reg.Y1, reg.H, reg.V);
            if (table is null) continue;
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

    /// A table without rules: consecutive lines of one column split into cells by wide gaps, whose cells line up
    /// in at least two columns over three or more rows. It must look like data (short cells, filled grid); a list
    /// of entries with page numbers (a table of contents) and equations with their numbers are not tables.
    private static bool TryConsumeTable(List<VisualLine> lines, ref int idx, double bodySize, out Block tableBlock)
    {
        tableBlock = default!;
        var head = lines[idx];
        if (head.Segments.Count < 2 || head.Table is not null) return false;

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
        var rows = new List<string[]>();
        for (int r = 0; r < nRows; r++)
        {
            var row = new string[nCols];
            for (int c = 0; c < nCols; c++) row[c] = grid[r, c] ?? "";
            if (rows.Count > 0 && row[0].Length == 0 && IsContinuation(row, rows[^1]))
            {
                var above = rows[^1];
                for (int c = 0; c < nCols; c++)
                {
                    if (row[c].Length == 0) continue;
                    above[c] = above[c].Length == 0 ? row[c]
                        : above[c].EndsWith('-') ? above[c][..^1] + row[c]
                        : above[c] + " " + row[c];
                }
                continue;
            }
            rows.Add(row);
        }

        if (!LooksLikeDataTable(rows, nCols)) return false;

        var cellRows = new List<List<Cell>>(rows.Count);
        foreach (var row in rows)
        {
            var cr = new List<Cell>(nCols);
            foreach (var t in row) cr.Add(t.Length > 0 ? Cell.FromInlines([Inline.Plain(t)]) : new Cell([]));
            cellRows.Add(cr);
        }
        DropEmptyColumns(cellRows);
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

        // Equations with their numbers, "(3)" or "(2.1a)", in the last column.
        int lastCol = nCols - 1;
        int eqNums = 0, nums = 0, rowsWithLast = 0;
        double prevNum = double.MinValue;
        bool ascending = true;
        foreach (var row in rows)
        {
            string t = row[lastCol];
            if (t.Length == 0) continue;
            rowsWithLast++;
            if (IsEquationNumber(t)) eqNums++;
            if (int.TryParse(t, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n) && n < 10000)
            {
                nums++;
                if (n < prevNum) ascending = false;
                prevNum = n;
            }
        }
        if (rowsWithLast > 0 && eqNums * 2 >= rowsWithLast) return false;
        // A table of contents: titles, then page numbers that only go up.
        if (nCols == 2 && rowsWithLast >= 3 && nums == rowsWithLast && ascending &&
            rows.All(r => r[0].Length == 0 || r[0].Any(char.IsLetter)))
            return false;
        return true;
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
        List<PdfRule> hRules, List<PdfRule> vRules)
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
        if (bounds.Count <= 2)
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
        if (nCols < 2) return null;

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
        if (lineRows)
        {
            foreach (var l in lines) rowDefs.Add((-1, l.Y));
        }
        else
        {
            for (int b = 0; b < bands.Count; b++)
            {
                var (top, bottom) = bands[b];
                var bandRuns = runs.Where(r => r.Y + r.FontSize * 0.3 <= top && r.Y + r.FontSize * 0.3 > bottom).ToList();
                var bl = TextLines(bandRuns);
                if (bl.Count >= 3 && LinesAreRows(bandRuns, bl, bounds))
                {
                    foreach (var l in bl) rowDefs.Add((b, l.Y));
                }
                else
                {
                    rowDefs.Add((b, double.NaN));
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
        int filled = 0, total = 0, words = 0;
        for (int i = 0; i < rowCount; i++)
        {
            var row = new List<Cell>(nCols);
            bool any = false;
            for (int c = 0; c < nCols; c++)
            {
                string text = cells[i, c] is { } cr ? CellText(cr) : "";
                if (text.Length > 0) { any = true; filled++; words += CountWords(text); }
                row.Add(text.Length > 0 ? Cell.FromInlines([Inline.Plain(text)]) : new Cell([]));
            }
            if (any) { rows.Add(row); total += nCols; }
        }
        DropEmptyColumns(rows);
        if (rows.Count < 2 || rows[0].Count < 2) return null;
        // A box around prose (a framed note) is not a table.
        if (filled > 0 && words / (double)filled > 25) return null;
        if (total > 0 && filled < total * 0.3) return null;
        var table = Table.FromRows(rows, 1, TableKind.Data);
        return table;
    }

    /// True when the lines of a band each have text in most of the band's non-empty columns.
    private static bool LinesAreRows(List<PdfTextRun> bandRuns, List<TextLine> lines, List<double> bounds)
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

    private static int ColumnOf(List<double> bounds, PdfTextRun r)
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

    private readonly record struct TextLine(double Y, double Fs);

    /// Baselines of the runs, top to bottom (runs within 0.45 em share a line).
    private static List<TextLine> TextLines(List<PdfTextRun> runs)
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
    private static string CellText(List<PdfTextRun> runs)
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

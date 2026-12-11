using OmlDoc.Model;

namespace OmlDoc.Formats.Pdf;

internal static partial class PdfLayout
{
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
                var bandRuns = runs
                    .Where(r => r.Y + r.FontSize * 0.3 <= top && r.Y + r.FontSize * 0.3 > bottom)
                    .ToList();
                var bl = TextLines(bandRuns);
                // The header band's lines are rows only when every one fills every column in use (a header cell
                // that wraps over three lines is one cell); a body band of two lines is two rows when both are filled
                // across and carry numbers (two data rows without a rule between them).
                bool header = TableAnalysis && b == 0 && bands.Count >= 3;
                bool pair = TableAnalysis && b > 0 && bl.Count == 2;
                if ((bl.Count >= 3 || pair)
                    && LinesAreRows(bandRuns, bl, bounds, strict: pair, numbers: pair, wrappedHeader: header))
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
                while (col > 0 && gridLine[col] && r.X < bounds[col] - 1
                    && !RuleCovers(vRules, bounds[col], top, bottom)) col--;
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
            for (int c = 0; c < nCols; c++)
                texts[i, c] = cells[i, c] is { } cr
                    ? (TableAnalysis ? StripLeaderDots(CellText(cr)) : CellText(cr))
                    : "";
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
            if (!double.IsNaN(rowDefs[i].LineY) || !double.IsNaN(rowDefs[i - 1].LineY)
                || rowDefs[i].Band != rowDefs[i - 1].Band + 1) continue;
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
}

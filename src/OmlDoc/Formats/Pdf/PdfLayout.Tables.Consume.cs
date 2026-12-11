using OmlDoc.Model;

namespace OmlDoc.Formats.Pdf;

internal static partial class PdfLayout
{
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
            aligned += Math.Max(
                ModeCount(e.Select(v => v.X0)),
                Math.Max(ModeCount(e.Select(v => v.X1)), ModeCount(e.Select(v => (v.X0 + v.X1) * 0.5))));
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
            if (int.TryParse(
                    t, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                    out int n)
                && n < 10000)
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
            if (t.Length is > 0 and <= 4 && long.TryParse(
                    t, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                    out long n))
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
        return numeric >= rows.Count * 0.8 && pairs > 0 && ascending >= pairs * 0.7 && textCells > 0
            && textWords >= textCells * 4;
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
                    bool open = prev[^1] is not ('.' or ':' or ';' or '?' or '!' or ')' or '%')
                        && !char.IsAsciiDigit(prev[^1]);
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
}

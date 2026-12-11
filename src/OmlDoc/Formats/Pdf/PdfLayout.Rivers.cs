using OmlDoc.Model;

namespace OmlDoc.Formats.Pdf;

/// Tables without rules, found from whitespace rivers: a block of consecutive lines whose ink leaves the same narrow
/// vertical strips free in (nearly) every line. Cells are the text between rivers, so columns that are only a few
/// points apart, and rows that have a gap of a different size from the other rows, still split in the right place.
internal static partial class PdfLayout
{
    private readonly record struct River(double Lo, double Hi)
    {
        public double Mid => (Lo + Hi) * 0.5;
    }

    /// Resolution of the river scan: 2 bins per point.
    private const double RiverRes = 2.0;

    /// Ink intervals of a line: non-blank runs joined while the gap between them is smaller than `bridge`.
    private static void InkIntervals(VisualLine l, double bridge, List<(double A, double B)> into)
    {
        into.Clear();
        double a = 0, b = 0;
        bool open = false;
        foreach (var r in l.Runs)
        {
            if (r.Dir != 0 || IsBlank(r.Text)) continue;
            if (open && r.X - b <= bridge)
            {
                if (r.EndX > b) b = r.EndX;
                continue;
            }
            if (open) into.Add((a, b));
            a = r.X;
            b = r.EndX;
            open = true;
        }
        if (open) into.Add((a, b));
        // A bullet or list number belongs to the text after it: no river between them.
        if (into.Count >= 2)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var r in l.Runs)
            {
                if (r.Dir == 0 && !IsBlank(r.Text) && r.EndX <= into[0].B + 0.01) sb.Append(r.Text);
            }
            if (sb.Length > 0 && IsListMarkerOnly(sb.ToString()))
            {
                into[0] = (into[0].A, into[1].B);
                into.RemoveAt(1);
            }
        }
    }

    private static bool IsBlank(string s)
    {
        foreach (char c in s)
        {
            if (!char.IsWhiteSpace(c)) return false;
        }
        return true;
    }

    /// Rivers of the lines [from, to): strips at least `minWidth` wide that are free of ink in all lines but a
    /// tolerated few, with ink on both sides in at least half of the lines.
    private static List<River> FindRivers(List<VisualLine> lines, int from, int to, bool generous = false)
    {
        var rivers = new List<River>();
        int n = to - from;
        if (n < 3) return rivers;
        double x0 = double.MaxValue, x1 = double.MinValue, fsSum = 0;
        for (int i = from; i < to; i++)
        {
            x0 = Math.Min(x0, lines[i].MinX);
            x1 = Math.Max(x1, lines[i].MaxX);
            fsSum += lines[i].BaseFontSize;
        }
        double fs = fsSum / n;
        int bins = (int)Math.Ceiling((x1 - x0) * RiverRes) + 2;
        if (bins < 12 || bins > 40000) return rivers;
        var cov = t_cov is { } buf && buf.Length >= bins ? buf : (t_cov = new int[Math.Max(bins, 1024)]);
        Array.Clear(cov, 0, bins);
        var lineInk = new List<(double A, double B)>[n];
        for (int i = 0; i < n; i++)
        {
            var iv = InkOf(lines[from + i]);
            lineInk[i] = iv;
            foreach (var (a, b) in iv)
            {
                int b0 = Math.Clamp((int)Math.Floor((a - x0) * RiverRes), 0, bins - 1);
                int b1 = Math.Clamp((int)Math.Ceiling((b - x0) * RiverRes), 0, bins);
                for (int k = b0; k < b1; k++) cov[k]++;
            }
        }
        // Lines allowed to cross a river: spanning headers, a stray label.
        int tol = generous ? (int)(n * 0.4) : n >= 10 ? n / 5 : n >= 5 ? 1 : 0;
        double minWidth = Math.Max(3.0, fs * 0.33);
        int firstInk = -1, lastInk = -1;
        for (int k = 0; k < bins; k++)
        {
            if (cov[k] > 0) { if (firstInk < 0) firstInk = k; lastInk = k; }
        }
        if (firstInk < 0) return rivers;
        int start = -1;
        for (int k = firstInk; k <= lastInk + 1; k++)
        {
            bool free = k <= lastInk && cov[k] <= tol;
            if (free && start < 0) start = k;
            else if (!free && start >= 0)
            {
                double lo = x0 + start / RiverRes, hi = x0 + k / RiverRes;
                start = -1;
                if (hi - lo < minWidth) continue;
                int left = 0, right = 0;
                for (int i = 0; i < n; i++)
                {
                    bool l = false, r = false;
                    foreach (var (a, b) in lineInk[i])
                    {
                        if (b <= lo + 0.5) l = true;
                        if (a >= hi - 0.5) r = true;
                    }
                    if (l) left++;
                    if (r) right++;
                }
                if (right * 2 < n) continue;
                if (left * 2 < n && (generous || !SparseLabelColumn(lineInk, hi, left, right, n))) continue;
                rivers.Add(new River(lo, hi));
            }
        }
        return rivers;
    }

    /// A first column of row-group labels ("Alcohols", "Amines" on the first row of each group): ink left of the strip
    /// in only some lines (at least 2 and a fifth of them), while the text right of it starts at one x in nearly every
    /// line (a left-aligned column, so not a hanging indent of running text).
    private static bool SparseLabelColumn(List<(double A, double B)>[] lineInk, double hi, int left, int right, int n)
    {
        if (left < 2 || left * 5 < n || right * 10 < n * 9) return false;
        // Every line has its first ink after the strip at one x (within 1.5 pt), and the label lines too.
        Span<double> starts = n <= 256 ? stackalloc double[n] : new double[n];
        int m = 0;
        foreach (var iv in lineInk)
        {
            foreach (var (a, _) in iv)
            {
                if (a >= hi - 0.5) { starts[m++] = a; break; }
            }
        }
        var s = starts[..m];
        s.Sort();
        int best = 0, j = 0;
        for (int i = 0; i < m; i++)
        {
            while (s[i] - s[j] > 1.5) j++;
            best = Math.Max(best, i - j + 1);
        }
        return best * 10 >= n * 9;
    }

    /// True when no run of the line covers the river's middle (so that the line has a gap there) and the line has
    /// ink on both sides of it.
    private static bool LineRespectsRiver(VisualLine l, River rv)
    {
        // The line has a gap that overlaps the river by about its minimum width, with ink on both sides.
        var ink = InkOf(l);
        double need = Math.Min(rv.Hi - rv.Lo, Math.Max(3.0, l.BaseFontSize * 0.33)) * 0.8;
        for (int i = 0; i + 1 < ink.Count; i++)
        {
            double lo = Math.Max(ink[i].B, rv.Lo), hi = Math.Min(ink[i + 1].A, rv.Hi);
            if (hi - lo >= need) return true;
        }
        return false;
    }

    [ThreadStatic]
    private static int[]? t_cov;

    /// The ink intervals of a line, worked out once.
    private static List<(double A, double B)> InkOf(VisualLine l)
    {
        if (l.Ink is null)
        {
            var into = new List<(double A, double B)>();
            InkIntervals(l, Math.Max(1.2, l.BaseFontSize * 0.15), into);
            l.Ink = into;
        }
        return l.Ink;
    }

    /// A borderless table found from rivers. Falls back (returns false) when the block has no consistent rivers
    /// or the cells do not look like data.
    private static bool TryRiverTable(
        List<VisualLine> lines, ref int idx, double bodySize, out Block tableBlock, out bool reject)
    {
        tableBlock = default!;
        reject = false;
        var head = lines[idx];
        if (head.Segments.Count < 2 || head.Table is not null) return false;

        int col = head.Column;
        int end = idx + 1;
        // Pass 1: lines that already split into cells, plus a one-cell line between two of them.
        while (end < lines.Count)
        {
            var l = lines[end];
            var p = lines[end - 1];
            if (l.Table is not null || l.Column != col) break;
            double fs = Math.Max(Math.Max(p.BaseFontSize, l.BaseFontSize), 1.0);
            double gap = p.BaseY - l.BaseY;
            if (gap > Math.Max(bodySize, fs) * 3.0 || gap < -fs * 0.5) break;
            if (l.Segments.Count >= 2) { end++; continue; }
            if (l.Segments.Count == 1 && end + 1 < lines.Count && lines[end + 1].Segments.Count >= 2 &&
                lines[end + 1].Column == col && gap <= fs * 2.6 && l.BaseY - lines[end + 1].BaseY <= fs * 2.6)
            {
                end++;
                continue;
            }
            break;
        }
        if (end - idx < 2) return false;

        // Generous rivers first: the strips that most lines share. A line that keeps to few of them is not part of
        // the table: a head of running text makes the caller start again one line lower, a tail is cut off.
        var rivers = FindRivers(lines, idx, end, generous: true);
        if (rivers.Count == 0) return false;
        int minRespect = Math.Max(1, (rivers.Count + 1) / 2);
        bool Conforms(VisualLine l)
        {
            int k = 0;
            foreach (var rv in rivers)
            {
                if (LineRespectsRiver(l, rv)) k++;
            }
            return k >= minRespect;
        }
        int headWords = CountWords(head.PlainText);
        bool headProse = false;
        if (end - idx - 1 >= 3 && headWords > head.Segments.Count * 2.5)
        {
            // Running text above the table: it keeps to few of the strips the lines below share.
            var rest = FindRivers(lines, idx + 1, end, generous: true);
            if (rest.Count > 0)
            {
                int k = 0;
                foreach (var rv in rest)
                {
                    if (LineRespectsRiver(head, rv)) k++;
                }
                headProse = k * 2 < rest.Count;
            }
        }
        if (headProse || (!Conforms(head) && headWords >= 8 && headWords >= head.Segments.Count * 3.5)
            || IsCaptionStart(head.PlainText))
        {
            reject = true;
            return false;
        }
        while (end - 1 > idx && (!Conforms(lines[end - 1]) || IsCaptionStart(lines[end - 1].PlainText))) end--;
        if (end - idx < 2) return false;
        rivers = FindRivers(lines, idx, end);
        if (rivers.Count == 0) return false;

        // Pass 2: lines below that have a gap at one of the rivers (cells the segmenter did not split).
        while (end < lines.Count)
        {
            var l = lines[end];
            var p = lines[end - 1];
            if (l.Table is not null || l.Column != col || l.Furniture) break;
            double fs = Math.Max(Math.Max(p.BaseFontSize, l.BaseFontSize), 1.0);
            double gap = p.BaseY - l.BaseY;
            if (gap > Math.Max(bodySize, fs) * 3.0 || gap < -fs * 0.5) break;
            int respected = 0;
            foreach (var rv in rivers)
            {
                if (LineRespectsRiver(l, rv)) respected++;
            }
            if (respected < Math.Max(1, (rivers.Count + 1) / 2)) break;
            end++;
        }
        int nRows = end - idx;
        if (nRows < 3) return false;
        // Rivers again over the final block, so that the new lines vote too.
        rivers = FindRivers(lines, idx, end);
        if (rivers.Count == 0) return false;
        int nCols = rivers.Count + 1;
        if (nCols > 30) return false;

        var cellRuns = new List<PdfTextRun>?[nRows, nCols];
        var edges = new List<(double X0, double X1)>[nCols];
        for (int c = 0; c < nCols; c++) edges[c] = [];
        for (int r = 0; r < nRows; r++)
        {
            foreach (var run in lines[idx + r].Runs)
            {
                if (run.Dir != 0 || IsBlank(run.Text)) continue;
                double mid = (run.X + run.EndX) * 0.5;
                int c = 0;
                while (c < rivers.Count && mid > rivers[c].Mid) c++;
                (cellRuns[r, c] ??= []).Add(run);
            }
        }
        var grid = new string[nRows, nCols];
        for (int r = 0; r < nRows; r++)
        {
            for (int c = 0; c < nCols; c++)
            {
                if (cellRuns[r, c] is not { Count: > 0 } cr) { grid[r, c] = ""; continue; }
                grid[r, c] = CellText(cr);
                edges[c].Add((cr.Min(x => x.X), cr.Max(x => x.EndX)));
            }
        }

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

        var rows = JoinWrappedRows(nRows, nCols, grid, lines, idx);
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
        if (cellRows.Count == 0 || cellRows[0].Count < 2) return false;
        CaptureColumns(edges);
        tableBlock = new Block.TableBlock(Table.FromRows(cellRows, 1, TableKind.Data));
        idx = end;
        return true;
    }

    /// Rows of cell text, with a line that wraps the cells above it joined to them: a line with nothing in the first
    /// column whose cells go on in lower case. With `lines` (the river tables, and only when ConvertOptions.TableModel
    /// is on) the decision per line comes from the row model instead, which also reads the line pitch and type size;
    /// `from` is the index of the first line of the table in `lines`.
    private static List<string[]> JoinWrappedRows(
        int nRows, int nCols, string[,] grid, List<VisualLine>? lines = null, int from = 0)
    {
        string[][]? raw = null;
        double[]? ys = null, fss = null;
        if (TableModelOn && lines is not null && nRows >= 3 && TableRowModel.Available)
        {
            raw = new string[nRows][];
            ys = new double[nRows];
            fss = new double[nRows];
            for (int r = 0; r < nRows; r++)
            {
                raw[r] = new string[nCols];
                for (int c = 0; c < nCols; c++) raw[r][c] = grid[r, c] ?? "";
                ys[r] = lines[from + r].BaseY;
                fss[r] = Math.Max(lines[from + r].BaseFontSize, 1.0);
            }
        }
        var rows = new List<string[]>();
        for (int r = 0; r < nRows; r++)
        {
            var row = new string[nCols];
            for (int c = 0; c < nCols; c++) row[c] = grid[r, c] ?? "";
            bool continues = raw is not null
                ? rows.Count > 0 && TableRowModel.ContinuesAbove(raw, ys!, fss!, r)
                : rows.Count > 0 && row[0].Length == 0 && IsContinuation(row, rows[^1]);
            if (continues)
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
        return rows;
    }
}

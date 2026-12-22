using OmlDoc.Model;

namespace OmlDoc.Formats.Pdf;

/// Header rows and wrapped cells of PDF tables. All rules need ConvertOptions.PdfTables (off in AnydocCompat).
internal static partial class PdfLayout
{
    /// Left edge, right edge and number of rows that share the left edge, of one column of a borderless table.
    private readonly record struct ColEdge(double L, double R, int N);

    /// Columns of the table the last TryRiverTable or TryConsumeTable built (kept columns, left to right).
    [ThreadStatic]
    private static List<ColEdge>? t_tableCols;

    /// The most common value (values within 2 pt count together) and how many share it.
    private static (double Value, int Count) ModeValue(IEnumerable<double> values)
    {
        var v = values.OrderBy(x => x).ToArray();
        int best = 0, bestLo = 0, lo = 0;
        for (int hi = 0; hi < v.Length; hi++)
        {
            while (v[hi] - v[lo] > 2.0) lo++;
            if (hi - lo + 1 > best) { best = hi - lo + 1; bestLo = lo; }
        }
        return best == 0 ? (0, 0) : (v[bestLo + best / 2], best);
    }

    private static void CaptureColumns(List<(double X0, double X1)>[] edges)
    {
        var cols = new List<ColEdge>(edges.Length);
        foreach (var e in edges)
        {
            if (e.Count == 0) continue;
            var (l, n) = ModeValue(e.Select(v => v.X0));
            var (r, _) = ModeValue(e.Select(v => v.X1));
            cols.Add(new ColEdge(l, r, n));
        }
        t_tableCols = cols;
    }

    /// A line directly above a borderless table whose words start at the left edge of every column of the table is
    /// the table's header row (a header set in the same type as the body is a heading or a paragraph to the line
    /// scan, and its words are a normal space apart, so no gap splits it). Needs three columns, each with a word
    /// starting within 1.6 pt of the column's left edge, so that a sentence above a table is not taken for one.
    private static bool TryHeaderAboveTable(List<VisualLine> lines, ref int idx, double bodySize, out Block tableBlock,
        ref int noTableAt)
    {
        tableBlock = default!;
        if (!TableAnalysis || idx + 1 >= lines.Count) return false;
        var h = lines[idx];
        var next = lines[idx + 1];
        if (h.Table is not null || h.Furniture || next.Table is not null || next.Segments.Count < 2
            || next.Column != h.Column) return false;
        double fs = Math.Max(Math.Max(h.BaseFontSize, next.BaseFontSize), 1.0);
        double gap = h.BaseY - next.BaseY;
        if (gap <= 0 || gap > fs * 2.2 || h.BaseFontSize > next.BaseFontSize * 1.35
            || h.BaseFontSize < next.BaseFontSize * 0.7) return false;
        int words = CountWords(h.PlainText);
        if (words < 3 || words > 30 || IsCaptionStart(h.PlainText)) return false;

        int j = idx + 1;
        t_tableCols = null;
        if (!TryConsumeTable(lines, ref j, bodySize, out var block))
        {
            noTableAt = idx + 1;
            return false;
        }
        if (t_tableCols is not { Count: >= 3 } cols || block is not Block.TableBlock tb) return false;
        var header = HeaderCells(h, cols);
        if (header is null) return false;

        var row = new List<CellSlot>(header.Count);
        foreach (string t in header)
            row.Add(new CellSlot.Origin(t.Length > 0 ? Cell.FromInlines([Inline.Plain(t)]) : new Cell([])));
        if (tb.Table.Grid.Count == 0 || tb.Table.Grid[0].Count != row.Count) return false;
        tb.Table.Grid.Insert(0, row);
        tableBlock = tb;
        idx = j;
        return true;
    }

    /// A figure: digits with the signs, separators and units of numbers, nothing else (a wrapped cell is words).
    private static bool IsNumericLike(string s)
    {
        bool digit = false;
        foreach (char ch in s)
        {
            if (char.IsAsciiDigit(ch)) digit = true;
            else if (ch is not ('.' or ',' or '%' or '$' or '-' or '(' or ')' or '+' or '/' or ' ' or '−' or '–'))
                return false;
        }
        return digit;
    }

    /// The lines of a band that are set closer to the line above than the band's other lines are to theirs: the second
    /// and later lines of a wrapped cell. Null unless the band has two line pitches (a band of even pitch has no
    /// way to tell a wrapped line from a row).
    private static bool[]? TightLines(List<TextLine> band)
    {
        if (band.Count < 3) return null;
        double min = double.MaxValue, max = 0;
        for (int k = 1; k < band.Count; k++)
        {
            double p = band[k - 1].Y - band[k].Y;
            if (p <= 0) return null;
            min = Math.Min(min, p);
            max = Math.Max(max, p);
        }
        if (max < min * 1.25) return null;
        var tight = new bool[band.Count];
        for (int k = 1; k < band.Count; k++)
        {
            double p = band[k - 1].Y - band[k].Y;
            tight[k] = p <= min * 1.15 && p <= band[k].Fs * 1.45;
        }
        return tight;
    }

    /// Joins the rows flagged `tight` to the row above when their cells all continue a filled, non-numeric cell
    /// there: the second line of a wrapped name, not a row of its own. The joined row is left empty (and dropped
    /// later).
    private static void JoinTightRows(string[,] texts, List<bool> tight)
    {
        int n = texts.GetLength(0), nCols = texts.GetLength(1);
        int parent = -1;
        for (int i = 0; i < n; i++)
        {
            if (!tight[i] || parent < 0) { parent = i; continue; }
            var row = new string[nCols];
            var above = new string[nCols];
            for (int c = 0; c < nCols; c++)
            {
                row[c] = texts[i, c];
                above[c] = texts[parent, c];
            }
            if (!TightJoinOk(row, above)) { parent = i; continue; }
            for (int c = 0; c < nCols; c++)
            {
                if (row[c].Length == 0) continue;
                texts[parent, c] = AppendWrapped(above[c], row[c]);
                texts[i, c] = "";
            }
        }
    }

    /// Every cell of the line goes on a filled, non-numeric cell above; and either each goes on in lower case (or after
    /// a hyphen), or the line is one cell with nothing in the first column (the tail of a wrapped name).
    private static bool TightJoinOk(string[] row, string[] above)
    {
        bool ok = false, wraps = true;
        int cellsHere = 0;
        for (int c = 0; c < row.Length; c++)
        {
            string t = row[c];
            if (t.Length == 0) continue;
            cellsHere++;
            if (above[c].Length == 0 || IsNumericLike(t) || IsNumericLike(above[c])) return false;
            ok = true;
            wraps &= char.IsLower(t[0]) || above[c].EndsWith('-');
        }
        return ok && (wraps || (cellsHere == 1 && row[0].Length == 0));
    }

    private static string AppendWrapped(string above, string t)
    {
        bool soft = above.EndsWith('-') && above.Length >= 2 && char.IsLetter(above[^2]) && char.IsLower(t[0]);
        return soft ? above[..^1] + t : above.EndsWith('-') ? above + t : above + " " + t;
    }


    private static string SlotText(CellSlot s) => s is CellSlot.Origin o ? CellPlain(o.Cell) : "";

    private static bool SameTableHeader(Table previous, Table current)
    {
        if (previous.HeaderRows != 1 || current.HeaderRows != 1 ||
            previous.Grid.Count < 2 || current.Grid.Count < 2) return false;
        var a = previous.Grid[0];
        var b = current.Grid[0];
        if (a.Count < 2 || a.Count != b.Count) return false;
        for (int c = 0; c < a.Count; c++)
        {
            string label = SlotText(a[c]);
            if (label.Length == 0 || IsNumericLike(label) || label != SlotText(b[c])) return false;
        }
        // Merged HTML tables need their own opening and closing tags.
        return !HtmlTables || (!HasSpans(previous) && !HasSpans(current));

        static bool HasSpans(Table table) => table.Grid.Exists(row => row.Exists(slot => slot is CellSlot.Covered));
    }

    /// A ruled table whose header sits on the line just above its top rule (the rules start under the header):
    /// the line is the header row when it splits into two or more pieces that land in as many columns, the table
    /// keeps its columns, and no cell is long. Returns the table with the header row, or null.
    private static Table? LiftHeaderAboveRules(List<PdfTextRun> runs, bool[] consumed, List<int> inside,
        (double X0, double Y0, double X1, double Y1) reg, List<PdfRule> hRules, List<PdfRule> vRules, Table plain,
        Func<PdfTextRun, bool> inOtherRegion, out List<int> lifted)
    {
        lifted = [];
        if (plain.Grid.Count < 2 || plain.Grid[0].Count < 2) return null;
        var insideSet = new HashSet<int>(inside);
        double bodyFs = inside.Select(i => runs[i].FontSize).OrderBy(f => f).ElementAt(inside.Count / 2);
        double nearest = double.MaxValue;
        for (int i = 0; i < runs.Count; i++)
        {
            var r = runs[i];
            if (consumed[i] || insideSet.Contains(i) || r.Dir != 0 || IsBlank(r.Text)) continue;
            double cx = (r.X + r.EndX) * 0.5, cy = r.Y + r.FontSize * 0.3;
            if (cx < reg.X0 - 1 || cx > reg.X1 + 1 || cy <= reg.Y1 || r.Y - reg.Y1 > bodyFs * 2.0
                || inOtherRegion(r)) continue;
            if (r.Y < nearest) nearest = r.Y;
        }
        if (nearest == double.MaxValue) return null;
        var cand = new List<int>();
        for (int i = 0; i < runs.Count; i++)
        {
            var r = runs[i];
            if (consumed[i] || insideSet.Contains(i) || r.Dir != 0) continue;
            double cx = (r.X + r.EndX) * 0.5;
            if (cx < reg.X0 - 1 || cx > reg.X1 + 1
                || Math.Abs(r.Y - nearest) > Math.Max(r.FontSize, bodyFs) * 0.45) continue;
            if (r.FontSize > bodyFs * 1.35 || r.FontSize < bodyFs * 0.7) return null;
            cand.Add(i);
        }
        var lineRuns = cand.Select(i => runs[i]).Where(r => !IsBlank(r.Text)).OrderBy(r => r.X).ToList();
        if (lineRuns.Count < 2 || LinePieces(lineRuns).Count < 2) return null;
        if (IsCaptionStart(CellText(lineRuns.ToList()))) return null;

        double top = lineRuns.Max(r => r.Y + r.FontSize) + 1;
        var all = inside.Select(i => runs[i]).ToList();
        all.AddRange(cand.Select(i => runs[i]));
        var lifted2 = BuildRuledTable(all, reg.X0, reg.Y0, reg.X1, Math.Max(top, reg.Y1 + 1), hRules, vRules);
        if (lifted2 is null || lifted2.Grid.Count != plain.Grid.Count + 1
            || lifted2.Grid[0].Count != plain.Grid[0].Count) return null;
        int filled = 0;
        foreach (var s in lifted2.Grid[0])
        {
            string t = SlotText(s);
            if (t.Length > 0) filled++;
            if (CountWords(t) > 10) return null;
        }
        if (filled < Math.Max(2, lifted2.Grid[0].Count - 1)) return null;
        // A line with another text line right above it is the end of a paragraph or a wrapped caption.
        double fsH = lineRuns.Max(r => r.FontSize);
        foreach (var r in runs)
        {
            if (r.Dir != 0 || IsBlank(r.Text)) continue;
            double cx = (r.X + r.EndX) * 0.5;
            if (cx < reg.X0 - 1 || cx > reg.X1 + 1) continue;
            double up = r.Y - nearest;
            if (up > fsH * 0.45 && up <= fsH * 1.35) return null;
        }
        lifted = cand;
        return lifted2;
    }

    /// Cells of a header line: the text from the word that starts at a column's left edge to the word before the next
    /// column's. Null unless every column has such a word, in order, with nothing to the left of the first, and no
    /// cell is long.
    private static List<string>? HeaderCells(VisualLine h, List<ColEdge> cols)
    {
        var all = h.Runs.Where(r => r.Dir == 0).OrderBy(r => r.X).ToList();
        var words = new List<PdfTextRun>();
        var startIdx = new List<int>();
        for (int i = 0; i < all.Count; i++)
        {
            if (!IsBlank(all[i].Text)) words.Add(all[i]);
        }
        if (words.Count < cols.Count) return null;
        int from = 0;
        foreach (var c in cols)
        {
            int found = -1;
            for (int k = from; k < words.Count; k++)
            {
                var r = words[k];
                if (r.X > c.L + 1.6) break;
                if (Math.Abs(r.X - c.L) > 1.6) continue;
                bool wordStart = k == 0;
                if (!wordStart)
                {
                    var p = words[k - 1];
                    wordStart = p.Text.EndsWith(' ') || r.Text.StartsWith(' ') || r.X - p.EndX >= 0.8;
                }
                if (!wordStart) continue;
                found = k;
                break;
            }
            if (found < 0) return null;
            startIdx.Add(found);
            from = found + 1;
        }
        if (startIdx[0] != 0) return null;
        var cells = new List<string>(cols.Count);
        for (int c = 0; c < cols.Count; c++)
        {
            int end = c + 1 < cols.Count ? startIdx[c + 1] : words.Count;
            string t = CellText(words.GetRange(startIdx[c], end - startIdx[c]));
            if (CountWords(t) > 8) return null;
            cells.Add(t);
        }
        return cells;
    }
}

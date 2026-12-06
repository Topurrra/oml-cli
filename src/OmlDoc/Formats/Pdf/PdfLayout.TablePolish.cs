using OmlDoc.Model;

namespace OmlDoc.Formats.Pdf;

/// P11: clean-ups of the cell grid of a PDF table, after its rows are built. All need ConvertOptions.PdfTables
/// (off in AnydocCompat). Leader dots (all tables), spill columns and repeated row-group labels (tables whose columns
/// come from gaps, not from rules).
internal static partial class PdfLayout
{
    /// The grid clean-ups of a table without rules.
    private static void PolishRows(List<string[]> rows)
    {
        if (!TableAnalysis || rows.Count == 0) return;
        foreach (var row in rows)
        {
            for (int c = 0; c < row.Length; c++) row[c] = StripLeaderDots(row[c]);
        }
        MergeSpillColumns(rows);
        FillDownLabels(rows);
    }

    /// The spill-column clean-up for the cells of a ruled table whose columns come from gaps, not from rules.
    private static void PolishCellRows(List<List<Cell>> cellRows)
    {
        if (!TableAnalysis || cellRows.Count < 4) return;
        int n = cellRows[0].Count;
        var rows = new List<string[]>(cellRows.Count);
        foreach (var r in cellRows)
        {
            if (r.Count != n) return;
            var s = new string[n];
            for (int c = 0; c < n; c++) s[c] = CellPlain(r[c]);
            rows.Add(s);
        }
        if (!MergeSpillColumns(rows)) return;
        cellRows.Clear();
        foreach (var row in rows)
        {
            var cr = new List<Cell>(row.Length);
            foreach (var t in row) cr.Add(t.Length > 0 ? Cell.FromInlines([Inline.Plain(t)]) : new Cell([]));
            cellRows.Add(cr);
        }
    }

    /// Dot leaders ("Very Short ........ 6") are page furniture, not cell text: a run of four or more dots becomes
    /// one space, and the cell is trimmed.
    internal static string StripLeaderDots(string t)
    {
        if (t.Length < 5 || !t.Contains("....", StringComparison.Ordinal)) return t;
        var sb = new System.Text.StringBuilder(t.Length);
        int i = 0;
        while (i < t.Length)
        {
            if (t[i] == '.')
            {
                int j = i;
                while (j < t.Length && t[j] == '.') j++;
                if (j - i >= 4) sb.Append(' ');
                else sb.Append(t, i, j - i);
                i = j;
                continue;
            }
            sb.Append(t[i++]);
        }
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// A column that is filled in at most a quarter of the rows (two or more), mostly in rows where the column left of
    /// it is empty, and that column mostly filled: text that spilled over from the left cell ("Total number of
    /// credits" set to the right of the label column). It joins the left cell. Returns true when a column went.
    internal static bool MergeSpillColumns(List<string[]> rows)
    {
        bool changed = false;
        int nCols = rows[0].Length;
        for (int c = nCols - 1; c >= 1; c--)
        {
            int fc = 0, fp = 0, both = 0;
            foreach (var row in rows)
            {
                if (row.Length != nCols) return changed;
                bool a = row[c].Length > 0, p = row[c - 1].Length > 0;
                if (a) fc++;
                if (p) fp++;
                if (a && p) both++;
            }
            if (fc < 2 || fc * 4 > rows.Count || fp < fc * 3 || both * 2 > fc) continue;
            foreach (var row in rows)
            {
                if (row[c].Length == 0) continue;
                row[c - 1] = row[c - 1].Length == 0 ? row[c] : row[c - 1] + " " + row[c];
            }
            for (int r = 0; r < rows.Count; r++)
            {
                var old = rows[r];
                var neu = new string[nCols - 1];
                Array.Copy(old, 0, neu, 0, c);
                Array.Copy(old, c + 1, neu, c, nCols - c - 1);
                rows[r] = neu;
            }
            nCols--;
            changed = true;
        }
        return changed;
    }

    /// A first column of row-group labels, set only on the first row of each group ("Heterocycles" over its rows): the
    /// label is repeated on the rows below it, as the cell that spans them reads. Needs the column filled in at most
    /// three quarters of the rows (two or more), labels that do not start in lower case and hold no figure, and a row
    /// that gets the label must carry data in two or more other cells (a header line or a note does not).
    internal static void FillDownLabels(List<string[]> rows)
    {
        if (rows.Count < 4) return;
        int nCols = rows[0].Length;
        if (nCols < 2) return;
        int filled = 0, bad = 0;
        foreach (var row in rows)
        {
            if (row.Length != nCols) return;
            if (row[0].Length == 0) continue;
            filled++;
            if (IsNumericLike(row[0]) || char.IsLower(row[0][0])) bad++;
        }
        if (filled < 2 || filled * 4 > rows.Count * 3 || bad > 0) return;
        // The first row is a header unless it holds a figure; a header label is not a group label.
        bool firstIsData = false;
        foreach (var t in rows[0]) firstIsData |= t.Length > 0 && IsNumericLike(t);
        string label = "";
        for (int r = firstIsData ? 0 : 1; r < rows.Count; r++)
        {
            var row = rows[r];
            if (row[0].Length > 0) { label = row[0]; continue; }
            if (label.Length == 0) continue;
            int others = 0;
            for (int c = 1; c < nCols; c++)
            {
                if (row[c].Length > 0) others++;
            }
            if (others >= 2) row[0] = label;
        }
    }
}

using System.Text;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Render.Markdown;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Sheet;

internal static partial class XlsxFast
{
    public static Xlsx.SheetContent ToSheetContent(
        SheetParseResult fast, Dictionary<(uint Row, uint Col), List<Checkbox>> checkboxes)
    {
        var sc = new Xlsx.SheetContent
        {
            Checkboxes = checkboxes,
            HiddenCols = fast.HiddenCols,
            Merges = fast.Merges,
        };
        for (int i = 0; i < fast.Rows.Count; i++)
        {
            var r = fast.Rows[i];
            if (r.Hidden) sc.HiddenRows.Add(r.RowIndex);
            for (int j = 0; j < r.Cells.Count; j++)
            {
                var cell = r.Cells[j];
                sc.Cells[(r.RowIndex, cell.Col)] = cell.Text;
            }
        }
        return sc;
    }

    /// Directly render a clean, span-free worksheet into GFM Markdown without
    /// allocating Dictionary<(row,col)> or Cell/Block/Inline/Table objects.
    public static bool TryRenderSheetMarkdownDirect(
        SheetParseResult fast,
        Dictionary<(uint Row, uint Col), List<Checkbox>> checkboxes,
        ref ulong slots,
        out StringBuilder? mdOut)
    {
        mdOut = null;
        if (checkboxes.Count > 0 || fast.Merges.Count > 0 || fast.HiddenCols.Count > 0 || fast.HasHiddenRows
            || fast.HasWhitespaceOnlyCells || !fast.AscendingUniqueCoords)
            return false;

        if (fast.MinRow == uint.MaxValue)
        {
            mdOut = null;
            return true;
        }

        ulong rowCount64 = (ulong)fast.MaxRow - fast.MinRow + 1;
        ulong colCount64 = (ulong)fast.MaxCol - fast.MinCol + 1;
        slots = Xlsx.SaturatingAdd(
            slots,
            rowCount64 > 0 && colCount64 > ulong.MaxValue / rowCount64 ? ulong.MaxValue : rowCount64 * colCount64);
        if (slots > Limits.MaxGridSlots)
        {
            throw ConvertException.ResourceLimit("max_grid_slots", $"workbook extent covers {slots} grid positions");
        }

        ulong filled = 0;
        foreach (var fr in fast.Rows) filled += (ulong)fr.Cells.Count;
        Xlsx.CheckSparseGrid(rowCount64 * colCount64, filled);

        int width = (int)colCount64;
        uint minRow = fast.MinRow;
        uint minCol = fast.MinCol;

        // Collect surviving rows indexed smoothly for header resolution (rows 0..min(50, rowCount-1))
        var rows = fast.Rows;
        int firstNonEmptyIdx = 0;
        while (firstNonEmptyIdx < rows.Count && rows[firstNonEmptyIdx].Cells.Count == 0) firstNonEmptyIdx++;
        int lastNonEmptyIdx = rows.Count - 1;
        while (lastNonEmptyIdx >= firstNonEmptyIdx && rows[lastNonEmptyIdx].Cells.Count == 0) lastNonEmptyIdx--;

        // Build mini table up to relative row index 50 for exact Header.ResolveHeaderRows parity
        int headerRows = 0;
        if (rowCount64 >= 2)
        {
            int sampleRowsCount = (int)Math.Min(rowCount64, 51ul);
            var builder = new GridBuilder();
            int ptr = firstNonEmptyIdx;
            for (int relR = 0; relR < sampleRowsCount; relR++)
            {
                uint targetR = minRow + (uint)relR;
                while (ptr <= lastNonEmptyIdx && rows[ptr].RowIndex < targetR) ptr++;
                builder.NextRow();
                FastRow? fr = ptr <= lastNonEmptyIdx && rows[ptr].RowIndex == targetR ? rows[ptr] : null;
                int cPtr = 0;
                for (int relC = 0; relC < width; relC++)
                {
                    uint targetC = minCol + (uint)relC;
                    if (fr is not null && cPtr < fr.Cells.Count && fr.Cells[cPtr].Col == targetC)
                    {
                        builder.Place(Cell.FromInlines([Inline.Plain(fr.Cells[cPtr].Text)]));
                        cPtr++;
                    }
                    else
                    {
                        builder.Place(new Cell([]));
                    }
                }
            }
            var miniTable = builder.Finish(TableKind.Data);
            headerRows = Header.ResolveHeaderRows(miniTable, 0);
        }

        int totalOutputRows = (int)rowCount64;
        var outSb = new StringBuilder(Math.Min(totalOutputRows * width * 10 + 32, 32 * 1024 * 1024));

        if (headerRows >= 1)
            AppendSheetRow(outSb, rows[firstNonEmptyIdx], minCol, width, leadingNewline: false);
        else
            AppendEmptyRow(outSb, width, leadingNewline: false);

        outSb.Append("\n|");
        for (int c = 0; c < width; c++) outSb.Append(" --- |");

        int bodyStartRelRow = headerRows >= 1 ? 1 : 0;
        if (bodyStartRelRow < totalOutputRows)
        {
            int bodyCount = totalOutputRows - bodyStartRelRow;
            bool denseNoGaps = rows.Count == totalOutputRows && firstNonEmptyIdx == 0
                && lastNonEmptyIdx == rows.Count - 1;

            if (denseNoGaps && bodyCount >= ParallelRowRenderThreshold && ParallelContext.Depth == 0)
            {
                int bodyChunks = (bodyCount + RenderChunkRows - 1) / RenderChunkRows;
                var builders = new StringBuilder[bodyChunks];
                Parallel.For(0, bodyChunks, bIdx =>
                {
                    int start = bodyStartRelRow + bIdx * RenderChunkRows;
                    int end = Math.Min(start + RenderChunkRows, totalOutputRows);
                    var localSb = new StringBuilder((end - start) * width * 10);
                    for (int r = start; r < end; r++)
                        AppendSheetRow(localSb, rows[r], minCol, width, leadingNewline: true);
                    builders[bIdx] = localSb;
                });
                int addCap = 0;
                for (int b = 0; b < bodyChunks; b++) addCap += builders[b].Length;
                outSb.EnsureCapacity(outSb.Length + addCap);
                for (int b = 0; b < bodyChunks; b++) outSb.Append(builders[b]);
            }
            else if (denseNoGaps)
            {
                for (int r = bodyStartRelRow; r < totalOutputRows; r++)
                    AppendSheetRow(outSb, rows[r], minCol, width, leadingNewline: true);
            }
            else
            {
                // Sparse rows (with interior empty gap rows)
                int ptr = firstNonEmptyIdx;
                for (int relR = bodyStartRelRow; relR < totalOutputRows; relR++)
                {
                    uint targetR = minRow + (uint)relR;
                    while (ptr <= lastNonEmptyIdx && rows[ptr].RowIndex < targetR) ptr++;
                    if (ptr <= lastNonEmptyIdx && rows[ptr].RowIndex == targetR && rows[ptr].Cells.Count > 0)
                        AppendSheetRow(outSb, rows[ptr], minCol, width, leadingNewline: true);
                    else
                        AppendEmptyRow(outSb, width, leadingNewline: true);
                }
            }
        }

        mdOut = outSb;
        return true;
    }

    private static void AppendSheetRow(StringBuilder sb, FastRow row, uint minCol, int width, bool leadingNewline)
    {
        sb.Append(leadingNewline ? "\n|" : "|");
        int cPtr = 0;
        var cells = row.Cells;
        for (int relC = 0; relC < width; relC++)
        {
            uint targetC = minCol + (uint)relC;
            if (cPtr < cells.Count && cells[cPtr].Col == targetC)
            {
                sb.Append(' ');
                string text = cells[cPtr].Text;
                if (Escaper.CanPassVerbatim(text.AsSpan(), InlineContext.TableCell, default))
                    sb.Append(text.AsSpan().Trim());
                else
                    sb.Append(Escaper.EscapeText(text, InlineContext.TableCell, default).AsSpan().Trim());
                sb.Append(" |");
                cPtr++;
            }
            else
            {
                sb.Append("  |");
            }
        }
    }

    private static void AppendEmptyRow(StringBuilder sb, int width, bool leadingNewline)
    {
        sb.Append(leadingNewline ? "\n|" : "|");
        for (int c = 0; c < width; c++) sb.Append("  |");
    }
}

using System.Text;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Render.Markdown;

/// Table rendering over the canonical grid. Covered positions render as blank
/// cells (GFM has no span syntax). Port of render/markdown/table.rs.
internal static class TableRenderer
{
    private const int ParallelRowThreshold = 4000;
    private const int ChunkSize = 2048;

    public static string? RenderTable(Table table, Ctx rc)
    {
        var sb = new StringBuilder();
        return AppendTable(table, rc, sb) ? sb.ToString() : null;
    }

    public static bool AppendTable(Table table, Ctx rc, StringBuilder outSb, bool continuation = false)
    {
        var grid = table.Grid;
        int rowCount = grid.Count;
        if (rowCount == 0) return false;

        if (rc.Options.HtmlTables && HasMergedCell(grid)) return AppendHtmlTable(table, rc, outSb);

        if (!continuation && rowCount >= ParallelRowThreshold && ParallelContext.Depth == 0)
        {
            return AppendTableParallel(grid, table.HeaderRows, rc, outSb);
        }

        Dictionary<(int r, int c), string>? complex = null;
        int lastNonEmptyRow = -1;
        int width = 0;

        for (int r = 0; r < rowCount; r++)
        {
            var row = grid[r];
            int rowLast = -1;
            for (int c = 0; c < row.Count; c++)
            {
                var slot = row[c];
                if (slot is CellSlot.Covered)
                {
                    rowLast = c;
                }
                else if (slot is CellSlot.Origin o && TryMeasureCell(o.Cell, rc, out string? fallback))
                {
                    rowLast = c;
                    if (fallback is not null)
                    {
                        complex ??= new Dictionary<(int r, int c), string>();
                        complex[(r, c)] = fallback;
                    }
                }
            }
            if (rowLast >= 0)
            {
                lastNonEmptyRow = r;
                if (rowLast + 1 > width) width = rowLast + 1;
            }
        }

        if (width == 0) return false;
        int effectiveRows = Math.Max(1, lastNonEmptyRow + 1);

        int estCap = effectiveRows * Math.Max(1, width) * 10;
        outSb.EnsureCapacity(outSb.Length + Math.Min(estCap, 32 * 1024 * 1024));

        int bodyStart = table.HeaderRows >= 1 ? 1 : 0;
        if (!continuation)
        {
            if (bodyStart == 1) AppendRow(outSb, grid[0], 0, width, complex);
            else AppendEmptyHeaderRow(outSb, width);
            AppendSeparatorRow(outSb, width);
        }
        for (int r = bodyStart; r < effectiveRows; r++)
        {
            if (!continuation || r > bodyStart) outSb.Append('\n');
            AppendRow(outSb, grid[r], r, width, complex);
        }
        return true;
    }

    private static bool HasMergedCell(List<List<CellSlot>> grid)
    {
        foreach (var row in grid)
        {
            foreach (var slot in row)
            {
                if (slot is CellSlot.Origin o && (o.Cell.ColSpan > 1 || o.Cell.RowSpan > 1)) return true;
            }
        }
        return false;
    }

    /// A table with merged cells as HTML (ConvertOptions.HtmlTables): header cells as th, covered positions left out,
    /// one line per row. Text is escaped; a cell with several paragraphs keeps them apart with br.
    private static bool AppendHtmlTable(Table table, Ctx rc, StringBuilder outSb)
    {
        var grid = table.Grid;
        int start = outSb.Length;
        outSb.Append("<table>");
        for (int r = 0; r < grid.Count; r++)
        {
            string tag = r < table.HeaderRows ? "th" : "td";
            outSb.Append("\n<tr>");
            foreach (var slot in grid[r])
            {
                if (slot is not CellSlot.Origin o) continue;
                outSb.Append('<').Append(tag);
                if (o.Cell.ColSpan > 1) outSb.Append(" colspan=\"").Append(o.Cell.ColSpan).Append('"');
                if (o.Cell.RowSpan > 1) outSb.Append(" rowspan=\"").Append(o.Cell.RowSpan).Append('"');
                outSb.Append('>').Append(HtmlCellText(o.Cell, rc)).Append("</").Append(tag).Append('>');
            }
            outSb.Append("</tr>");
        }
        outSb.Append("\n</table>");
        return outSb.Length > start;
    }

    private static string HtmlCellText(Cell cell, Ctx rc)
    {
        var parts = new List<string>();
        bool plain = true;
        foreach (var b in cell.Blocks)
        {
            if (b is Block.Paragraph p) parts.Add(Inline.ToPlainText(p.Inlines).Trim());
            else { plain = false; break; }
        }
        if (plain) return string.Join("<br>", parts.Where(t => t.Length != 0).Select(HtmlEscape));
        return HtmlEscape(RenderCell(cell, rc)).Replace("&lt;br&gt;", "<br>", StringComparison.Ordinal);
    }

    private static string HtmlEscape(string s) =>
        s.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);

    private static bool AppendTableParallel(List<List<CellSlot>> grid, int headerRows, Ctx rc, StringBuilder outSb)
    {
        int rowCount = grid.Count;
        int numChunks = (rowCount + ChunkSize - 1) / ChunkSize;
        var chunkLastRow = new int[numChunks];
        var chunkWidth = new int[numChunks];
        var chunkComplex = new Dictionary<(int r, int c), string>?[numChunks];

        Parallel.For(0, numChunks, chunkIdx =>
        {
            ParallelContext.Depth++;
            try
            {
                int start = chunkIdx * ChunkSize;
                int end = Math.Min(start + ChunkSize, rowCount);
                int lastRow = -1;
                int maxW = 0;
                Dictionary<(int r, int c), string>? complex = null;

                for (int r = start; r < end; r++)
                {
                    var row = grid[r];
                    int rowLast = -1;
                    for (int c = 0; c < row.Count; c++)
                    {
                        var slot = row[c];
                        if (slot is CellSlot.Covered)
                        {
                            rowLast = c;
                        }
                        else if (slot is CellSlot.Origin o && TryMeasureCell(o.Cell, rc, out string? fallback))
                        {
                            rowLast = c;
                            if (fallback is not null)
                            {
                                complex ??= new Dictionary<(int r, int c), string>();
                                complex[(r, c)] = fallback;
                            }
                        }
                    }
                    if (rowLast >= 0)
                    {
                        lastRow = r;
                        if (rowLast + 1 > maxW) maxW = rowLast + 1;
                    }
                }

                chunkLastRow[chunkIdx] = lastRow;
                chunkWidth[chunkIdx] = maxW;
                chunkComplex[chunkIdx] = complex;
            }
            finally
            {
                ParallelContext.Depth--;
            }
        });

        int lastNonEmptyRow = -1;
        int width = 0;
        for (int c = 0; c < numChunks; c++)
        {
            if (chunkLastRow[c] > lastNonEmptyRow) lastNonEmptyRow = chunkLastRow[c];
            if (chunkWidth[c] > width) width = chunkWidth[c];
        }

        if (width == 0) return false;
        int effectiveRows = Math.Max(1, lastNonEmptyRow + 1);
        int bodyStart = headerRows >= 1 ? 1 : 0;

        if (bodyStart < effectiveRows)
        {
            int bodyCount = effectiveRows - bodyStart;
            int bodyChunks = (bodyCount + ChunkSize - 1) / ChunkSize;
            var chunkBuilders = new StringBuilder[bodyChunks];

            Parallel.For(0, bodyChunks, bIdx =>
            {
                int start = bodyStart + bIdx * ChunkSize;
                int end = Math.Min(start + ChunkSize, effectiveRows);
                var localSb = new StringBuilder((end - start) * Math.Max(1, width) * 10);
                for (int r = start; r < end; r++)
                {
                    localSb.Append('\n');
                    var complex = chunkComplex[r / ChunkSize];
                    AppendRow(localSb, grid[r], r, width, complex);
                }
                chunkBuilders[bIdx] = localSb;
            });

            int totalBodyChars = 0;
            foreach (var cb in chunkBuilders) totalBodyChars += cb.Length;
            outSb.EnsureCapacity(outSb.Length + totalBodyChars + width * 16 + 16);

            if (headerRows >= 1)
                AppendRow(outSb, grid[0], 0, width, chunkComplex[0]);
            else
                AppendEmptyHeaderRow(outSb, width);

            AppendSeparatorRow(outSb, width);
            for (int bIdx = 0; bIdx < bodyChunks; bIdx++)
            {
                outSb.Append(chunkBuilders[bIdx]);
            }
        }
        else
        {
            if (headerRows >= 1)
                AppendRow(outSb, grid[0], 0, width, chunkComplex[0]);
            else
                AppendEmptyHeaderRow(outSb, width);

            AppendSeparatorRow(outSb, width);
        }

        return true;
    }

    /// Returns true if the cell renders to non-empty text. When it is a simple
    /// single-line plain text cell with no Markdown special characters, sets
    /// fallback = null so AppendRow reads directly from the cell's string without allocating.
    private static bool TryMeasureCell(Cell cell, Ctx rc, out string? fallback)
    {
        bool hasSpan = rc.Options.EmitSpanMarkers && (cell.ColSpan > 1 || cell.RowSpan > 1);
        if (!hasSpan
            && cell.Blocks.Count == 1
            && cell.Blocks[0] is Block.Paragraph p
            && p.Inlines.Count == 1
            && p.Inlines[0] is Inline.Text t
            && t.Style == Style.Plain)
        {
            ReadOnlySpan<char> span = t.Value.AsSpan();
            if (span.IndexOfAny('\r', '\n') < 0 && Escaper.CanPassVerbatim(span, InlineContext.TableCell, default))
            {
                ReadOnlySpan<char> trimmed = span.Trim();
                fallback = null;
                return !trimmed.IsEmpty;
            }
        }

        string rendered = RenderCell(cell, rc);
        if (hasSpan)
        {
            string markers = FormatSpanMarkers(cell.ColSpan, cell.RowSpan);
            rendered = rendered.Length > 0 ? $"{rendered} {markers}" : markers;
        }
        fallback = rendered;
        return rendered.Length != 0;
    }

    private static string FormatSpanMarkers(uint colSpan, uint rowSpan)
    {
        if (colSpan > 1 && rowSpan > 1) return $"[colspan={colSpan}] [rowspan={rowSpan}]";
        if (colSpan > 1) return $"[colspan={colSpan}]";
        return $"[rowspan={rowSpan}]";
    }

    private static void AppendRow(
        StringBuilder sb,
        List<CellSlot> row,
        int rowIdx,
        int width,
        Dictionary<(int r, int c), string>? complex)
    {
        sb.Append('|');
        int limit = Math.Min(width, row.Count);
        for (int c = 0; c < limit; c++)
        {
            sb.Append(' ');
            var slot = row[c];
            if (slot is CellSlot.Origin o)
            {
                if (complex is not null && complex.TryGetValue((rowIdx, c), out string? cached))
                {
                    sb.Append(cached);
                }
                else if (o.Cell.Blocks.Count == 1
                    && o.Cell.Blocks[0] is Block.Paragraph p
                    && p.Inlines.Count == 1
                    && p.Inlines[0] is Inline.Text t
                    && t.Style == Style.Plain)
                {
                    sb.Append(t.Value.AsSpan().Trim());
                }
            }
            sb.Append(" |");
        }
        for (int c = limit; c < width; c++)
        {
            sb.Append("  |");
        }
    }

    private static void AppendEmptyHeaderRow(StringBuilder sb, int width)
    {
        sb.Append('|');
        for (int c = 0; c < width; c++) sb.Append("  |");
    }

    private static void AppendSeparatorRow(StringBuilder sb, int width)
    {
        sb.Append("\n|");
        for (int c = 0; c < width; c++) sb.Append(" --- |");
    }

    /// Flatten arbitrary block content into a single table-cell line.
    public static string RenderCell(Cell cell, Ctx rc)
    {
        var parts = new List<string>();
        foreach (var block in cell.Blocks) CellBlockText(block, rc, parts);
        return string.Join("<br>",
            Str.Lines(string.Join("<br>", parts))
                .Where(l => l.Trim().Length != 0)
                .Select(l => l.Trim()));
    }

    private static void CellBlockText(Block block, Ctx rc, List<string> parts)
    {
        switch (block)
        {
            case Block.Heading h:
            {
                string t = InlineRenderer.RenderInlines(h.Content, InlineContext.TableCell, rc);
                if (t.Trim().Length != 0) parts.Add($"**{t.Trim()}**");
                break;
            }
            case Block.Paragraph p:
            {
                string t = InlineRenderer.RenderInlines(p.Inlines, InlineContext.TableCell, rc);
                if (t.Trim().Length != 0) parts.Add(t);
                break;
            }
            case Block.ListBlock lb:
            {
                var list = lb.List;
                for (int i = 0; i < list.Items.Count; i++)
                {
                    var item = list.Items[i];
                    var inner = new List<string>();
                    foreach (var b in item.Blocks) CellBlockText(b, rc, inner);
                    ulong n = list.Start > ulong.MaxValue - (ulong)i ? ulong.MaxValue : list.Start + (ulong)i;
                    string marker = item.MarkerLabel is { } label
                        ? MarkdownRenderer.EscapeMarkerLabel(label, InlineContext.TableCell) + " "
                        : list.Marker == MarkerKind.Bullet
                            ? "• "
                            : list.Marker.Label(n) + " ";
                    if (inner.Count != 0) parts.Add(marker + string.Join(" ", inner));
                }
                break;
            }
            case Block.TableBlock tb:
            {
                foreach (var row in tb.Table.Grid)
                {
                    var cells = row.Select(slot => slot switch
                    {
                        CellSlot.Origin o => RenderCell(o.Cell, rc),
                        _ => "",
                    }).ToList();
                    if (cells.Any(c => c.Length != 0)) parts.Add(string.Join(" / ", cells));
                }
                break;
            }
            case Block.BlockQuote bq:
                foreach (var b in bq.Blocks) CellBlockText(b, rc, parts);
                break;
            case Block.CodeBlock cb:
            {
                string t = cb.Text.Trim();
                if (t.Length != 0)
                {
                    var s = new StringBuilder();
                    InlineRenderer.PushCodeSpan(t, InlineContext.TableCell, s);
                    parts.Add(s.ToString());
                }
                break;
            }
            case Block.Math m:
                if (m.Tex.Trim().Length != 0)
                {
                    var s = new StringBuilder();
                    InlineRenderer.PushMathSpan(m.Tex, InlineContext.TableCell, s);
                    parts.Add(s.ToString());
                }
                break;
            case Block.Rule:
                break;
        }
    }
}

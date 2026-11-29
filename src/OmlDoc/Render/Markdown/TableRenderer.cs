using System.Text;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Render.Markdown;

/// Table rendering over the canonical grid. Covered positions render as blank
/// cells (GFM has no span syntax). Port of render/markdown/table.rs.
internal static class TableRenderer
{
    private readonly record struct RenderedCell(string Text, bool CoveredSpan);

    public static string? RenderTable(Table table, Ctx rc)
    {
        if (table.Grid.Count == 0) return null;
        int width = table.Grid.Max(r => r.Count);
        var rendered = new List<List<RenderedCell>>();
        foreach (var row in table.Grid)
        {
            var cells = new List<RenderedCell>();
            foreach (var slot in row)
            {
                cells.Add(slot switch
                {
                    CellSlot.Origin o => new RenderedCell(RenderCell(o.Cell, rc), false),
                    CellSlot.Covered => new RenderedCell("", true),
                    _ => new RenderedCell("", false),
                });
            }
            while (cells.Count < width) cells.Add(new RenderedCell("", false));
            rendered.Add(cells);
        }
        while (rendered.Count > 1 && rendered[^1].All(c => c.Text.Length == 0 && !c.CoveredSpan))
        {
            rendered.RemoveAt(rendered.Count - 1);
        }
        width = rendered.Max(r =>
        {
            int last = -1;
            for (int i = 0; i < r.Count; i++)
            {
                if (r[i].Text.Length != 0 || r[i].CoveredSpan) last = i;
            }
            return last + 1;
        });
        if (width == 0) return null;
        foreach (var row in rendered)
        {
            if (row.Count > width) row.RemoveRange(width, row.Count - width);
        }

        var outSb = new StringBuilder();
        List<string> header;
        if (table.HeaderRows >= 1 && rendered.Count != 0)
        {
            header = rendered[0].Select(c => c.Text).ToList();
            rendered.RemoveAt(0);
        }
        else
        {
            header = Enumerable.Repeat("", width).ToList();
        }
        outSb.Append(FormatRow(header));
        outSb.Append('\n');
        outSb.Append(FormatRow(Enumerable.Repeat("---", width)));
        foreach (var row in rendered)
        {
            outSb.Append('\n');
            outSb.Append(FormatRow(row.Select(c => c.Text)));
        }
        return outSb.ToString();
    }

    private static string FormatRow(IEnumerable<string> cells)
    {
        var s = new StringBuilder("|");
        foreach (var cell in cells)
        {
            s.Append(' ').Append(cell).Append(" |");
        }
        return s.ToString();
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

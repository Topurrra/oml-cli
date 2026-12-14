using OmlDoc.Model;

namespace OmlDoc.Formats;

/// Provenance helpers. Call only when ConvertOptions.Provenance is on.
internal static class ProvenanceFill
{
    /// Every top-level block with no Source gets Index = its ordinal in Document.Blocks.
    public static void Ordinals(Document doc, string? part = null) => Ordinals(doc.Blocks, part);

    /// Same for a plain block list (a Part-bound slice such as a DOCX body), from block `from` on.
    public static void Ordinals(IReadOnlyList<Block> blocks, string? part, int from = 0)
    {
        for (int i = from; i < blocks.Count; i++)
            blocks[i].Source ??= new Provenance { Part = part, Index = i };
    }

    /// Blocks inside a list, quote or table cell take the part and page of the top-level block that
    /// holds them, unless their parser gave them their own.
    public static void Nested(Block top)
    {
        if (top.Source is not { } outer || top is not (Block.ListBlock or Block.BlockQuote or Block.TableBlock)) return;
        var inherited = new Provenance { Part = outer.Part, Page = outer.Page };
        var stack = new Stack<Block>();
        Push(top, stack);
        while (stack.Count > 0)
        {
            var b = stack.Pop();
            b.Source ??= inherited;
            Push(b, stack);
        }
    }

    private static void Push(Block b, Stack<Block> stack)
    {
        switch (b)
        {
            case Block.ListBlock lb:
                foreach (var item in lb.List.Items)
                    foreach (var inner in item.Blocks) stack.Push(inner);
                break;
            case Block.BlockQuote bq:
                foreach (var inner in bq.Blocks) stack.Push(inner);
                break;
            case Block.TableBlock tb:
                foreach (var row in tb.Table.Grid)
                    foreach (var slot in row)
                        if (slot is CellSlot.Origin o)
                            foreach (var inner in o.Cell.Blocks) stack.Push(inner);
                break;
        }
    }

    /// Stamp the blocks of one sheet (blocks[start..]): part, 1-based sheet ordinal, block order in the
    /// sheet, and the table's A1 range (the heading block carries none).
    public static void Sheet(List<Block> blocks, int start, string? part, int page)
    {
        for (int j = start; j < blocks.Count; j++)
        {
            string? range = blocks[j] is Block.TableBlock tb ? tb.Table.SourceRange ?? GridRange(tb.Table) : null;
            blocks[j].Source = new Provenance { Part = part, Page = page, Range = range, Index = j - start };
        }
    }

    /// "A1:D20" for a grid anchored at A1 (formats that keep no cell origin, such as ODS).
    public static string? GridRange(Table table)
    {
        int rows = table.Grid.Count, cols = 0;
        foreach (var r in table.Grid) if (r.Count > cols) cols = r.Count;
        return rows == 0 || cols == 0 ? null : A1Range(0, 0, (uint)(rows - 1), (uint)(cols - 1));
    }

    /// Zero-based (row, col) corners to "A1:D20" (a single cell gives "A1").
    public static string A1Range(uint r1, uint c1, uint r2, uint c2)
    {
        string a = CellRef(r1, c1);
        return r1 == r2 && c1 == c2 ? a : a + ":" + CellRef(r2, c2);
    }

    private static string CellRef(uint row, uint col)
    {
        Span<char> buf = stackalloc char[8];
        int n = buf.Length;
        uint c = col + 1;
        while (c > 0)
        {
            c--;
            buf[--n] = (char)('A' + c % 26);
            c /= 26;
        }
        return string.Concat(buf[n..], (row + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}

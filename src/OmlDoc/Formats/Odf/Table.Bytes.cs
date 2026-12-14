using System.Text;
using OmlDoc.Model;

namespace OmlDoc.Formats.Odf;

internal static partial class OdfTable
{
    /// Approximate retained text bytes of parsed cell content.
    private static ulong BlockBytes(IReadOnlyList<Block> blocks)
    {
        ulong total = 0;
        foreach (var b in blocks)
        {
            total += b switch
            {
                Block.Paragraph p => InlineBytes(p.Inlines),
                Block.Heading h => InlineBytes(h.Content),
                Block.Math m => Bytes(m.Tex),
                Block.ListBlock l => ListBytes(l.List),
                Block.TableBlock t => TableBytes(t.Table),
                Block.BlockQuote q => BlockBytes(q.Blocks),
                Block.CodeBlock c => Bytes(c.Text),
                _ => 0ul,
            };
        }
        return total;
    }

    private static ulong ListBytes(Model.List list)
    {
        ulong total = 0;
        foreach (var item in list.Items) total += BlockBytes(item.Blocks);
        return total;
    }

    private static ulong TableBytes(Table table)
    {
        ulong total = 0;
        foreach (var row in table.Grid)
        {
            foreach (var slot in row)
            {
                if (slot is CellSlot.Origin origin) total += BlockBytes(origin.Cell.Blocks);
            }
        }
        return total;
    }

    private static ulong InlineBytes(IReadOnlyList<Inline> inlines)
    {
        ulong total = 0;
        foreach (var i in inlines)
        {
            total += i switch
            {
                Inline.Text t => Bytes(t.Value),
                Inline.Link l => InlineBytes(l.Content) + Bytes(l.Target.Value),
                Inline.Image img => Bytes(img.Alt),
                Inline.Math m => Bytes(m.Tex),
                Inline.Anchor a => Bytes(a.Id),
                Inline.NoteRef n => Bytes(n.Id),
                Inline.Checkbox => 3ul,
                Inline.LineBreak => 1ul,
                _ => 0ul,
            };
        }
        return total;
    }

    private static ulong Bytes(string s) => (ulong)Encoding.UTF8.GetByteCount(s);
}

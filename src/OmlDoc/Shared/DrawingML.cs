using OmlDoc.Model;
using OmlDoc.Package.Xml;

namespace OmlDoc.Shared;

/// Textual extraction of DrawingML rich objects shared by DOCX and PPTX:
/// charts (title, axis titles, cached series data) and SmartArt diagram
/// data (text points).
public static class DrawingML
{
    /// A chart part as blocks: bold title paragraph plus a categories x
    /// series table built from the cached display strings.
    public static List<Block> ChartBlocks(XmlElement root)
    {
        var blocks = new List<Block>();
        var title = root.FirstDescendant(Ns.Chart, "title") is { } t
            ? Text.CleanText(DrawingText(t))
            : null;
        if (title is not null && title.Trim().Length > 0)
        {
            blocks.Add(new Block.Paragraph([new Inline.Text(title, new Style(true, false, false, false))]));
        }

        var categories = new List<string>();
        var series = new List<(string Name, List<string> Values)>();
        foreach (var ser in root.Descendants(Ns.Chart, "ser"))
        {
            // Cached display strings only; c:f formula references are not text.
            var name = ser.Find(Ns.Chart, "tx")?.FirstDescendant(Ns.Chart, "v") is { } v
                ? Text.CleanText(v.Text())
                : "";
            var cats = ser.Find(Ns.Chart, "cat") is { } c
                ? c.Descendants(Ns.Chart, "v").Select(x => Text.CleanText(x.Text())).ToList()
                : [];
            if (categories.Count == 0) categories = cats;
            var values = ser.Find(Ns.Chart, "val") is { } val
                ? val.Descendants(Ns.Chart, "v").Select(x => Text.CleanText(x.Text())).ToList()
                : [];
            series.Add((name, values));
        }

        if (series.Count > 0 && categories.Count > 0)
        {
            var catTitle = root.FirstDescendant(Ns.Chart, "catAx")?.Find(Ns.Chart, "title") is { } ax
                ? Text.CleanText(DrawingText(ax))
                : "";
            var header = new List<Cell> { Cell.FromInlines([Inline.Plain(catTitle)]) };
            header.AddRange(series.Select(s => Cell.FromInlines([Inline.Plain(s.Name)])));
            var rows = new List<List<Cell>> { header };
            for (int i = 0; i < categories.Count; i++)
            {
                var row = new List<Cell> { Cell.FromInlines([Inline.Plain(categories[i])]) };
                foreach (var s in series)
                {
                    var value = i < s.Values.Count ? s.Values[i] : "";
                    row.Add(Cell.FromInlines([Inline.Plain(value)]));
                }
                rows.Add(row);
            }
            blocks.Add(new Block.TableBlock(Table.FromRows(rows, 1, TableKind.Data)));
        }
        return blocks;
    }

    /// A SmartArt data part as a bullet list of its text points in order.
    public static List<Block> DiagramBlocks(XmlElement root)
    {
        var items = new List<ListItem>();
        foreach (var pt in root.Descendants(Ns.Dgm, "pt"))
        {
            if (pt.Find(Ns.Dgm, "t") is not { } t) continue;
            var text = Text.CleanText(t.Text());
            if (text.Trim().Length == 0) continue;
            items.Add(new ListItem { Blocks = [new Block.Paragraph([Inline.Plain(text)])] });
        }
        if (items.Count == 0) return [];
        return [new Block.ListBlock(new List { Marker = MarkerKind.Bullet, Start = 1, Items = items })];
    }

    /// Text runs inside DrawingML rich text (a:p/a:r/a:t), joined.
    public static string DrawingText(XmlElement elem)
    {
        var parts = new List<string>();
        foreach (var p in elem.Descendants(Ns.A, "p"))
        {
            var text = p.Text();
            if (text.Trim().Length > 0) parts.Add(text);
        }
        return parts.Count == 0 ? elem.Text() : string.Join(" ", parts);
    }
}

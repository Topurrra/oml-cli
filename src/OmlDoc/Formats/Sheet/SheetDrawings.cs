using System.Globalization;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Sheet;

/// Objects drawn on a worksheet (`xl/drawings/drawingN.xml`): pictures with alt text and text boxes.
/// They come out as blocks after the sheet's table, ordered by anchor row, then column, then document
/// order. Pictures print their alt text the way docx and pptx do (a picture without alt text prints
/// nothing); text boxes print their paragraphs. Charts are handled by ChartExtractor.
internal static class SheetDrawings
{
    private const string Xdr = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
    private static readonly string[] SupportedNs = [Ns.A, Ns.R, Ns.Mc, Ns.A14, Xdr];

    private readonly record struct Item(uint Row, uint Col, int Seq, List<Block> Blocks);

    /// The blocks for one sheet part (null when it has none). `hidden` counts objects marked hidden that were
    /// left out (only when omitHidden is on).
    public static List<Block>? Blocks(
        Package.Package pkg, string sheetPart, AssetSink assets, bool omitHidden, ref int hidden)
    {
        string relsPart = Relationships.RelsPartFor(sheetPart);
        if (!pkg.HasPart(relsPart)) return null;
        var rels = Relationships.ReadRels(pkg, relsPart);
        List<Item>? items = null;
        foreach (var (_, rel) in rels.Iter())
        {
            if (rel.Mode != TargetMode.Internal
                || !rel.RelType.EndsWith("/relationships/drawing", StringComparison.Ordinal)) continue;
            string drawingPart;
            try { drawingPart = PathResolver.Resolve(sheetPart, rel.Target).Path; }
            catch (ConvertException) { continue; } // a relationship target outside the package: nothing to read
            XmlElement? drawing;
            try { drawing = pkg.OptionalXmlPart(drawingPart); }
            catch (ConvertException e) when (!e.IsFatal)
            {
                Log.Warn($"skipping corrupt part {drawingPart}: {e.Message}");
                continue;
            }
            if (drawing?.Find(Xdr, "wsDr") is not { } root) continue;
            var drawingRels = Relationships.ReadRels(pkg, Relationships.RelsPartFor(drawingPart));
            var walker = new Walker(pkg, drawingPart, drawingRels, assets, omitHidden);
            walker.Anchors(root, items ??= []);
            hidden += walker.Hidden;
        }
        if (items is null || items.Count == 0) return null;
        items.Sort(static (a, b) =>
        {
            int c = a.Row.CompareTo(b.Row);
            if (c == 0) c = a.Col.CompareTo(b.Col);
            return c != 0 ? c : a.Seq.CompareTo(b.Seq);
        });
        var blocks = new List<Block>();
        foreach (var item in items) blocks.AddRange(item.Blocks);
        return blocks;
    }

    private sealed class Walker(Package.Package pkg, string part, Relationships rels, AssetSink assets, bool omitHidden)
    {
        public int Hidden;
        private int _seq;

        public void Anchors(XmlElement parent, List<Item> items)
        {
            foreach (var child in parent.ChildElems())
            {
                if (child.Is(Ns.Mc, "AlternateContent"))
                {
                    if (Mc.AlternateBranch(child, SupportedNs) is { } branch) Anchors(branch, items);
                    continue;
                }
                if (child.Ns != Xdr
                    || child.Local is not ("oneCellAnchor" or "twoCellAnchor" or "absoluteAnchor")) continue;
                uint row = uint.MaxValue, col = 0;
                if (child.Find(Xdr, "from") is { } from)
                {
                    row = Number(from.Find(Xdr, "row"));
                    col = Number(from.Find(Xdr, "col"));
                }
                Objects(child, row, col, items);
            }
        }

        private static uint Number(XmlElement? e) =>
            e is not null && uint.TryParse(e.Text().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint v)
                ? v
                : 0;

        private void Objects(XmlElement parent, uint row, uint col, List<Item> items)
        {
            foreach (var child in parent.ChildElems())
            {
                if (child.Is(Ns.Mc, "AlternateContent"))
                {
                    if (Mc.AlternateBranch(child, SupportedNs) is { } branch) Objects(branch, row, col, items);
                    continue;
                }
                if (child.Ns != Xdr || child.Local is not ("pic" or "sp" or "grpSp" or "cxnSp")) continue;
                if (omitHidden && IsHidden(child))
                {
                    Hidden++;
                    continue;
                }
                switch (child.Local)
                {
                    case "grpSp":
                        Objects(child, row, col, items);
                        break;
                    case "pic":
                        if (Picture(child) is { } pic) items.Add(new Item(row, col, _seq++, [pic]));
                        break;
                    default:
                        if (TextBox(child) is { Count: > 0 } paragraphs)
                            items.Add(new Item(row, col, _seq++, paragraphs));
                        break;
                }
            }
        }

        private static bool IsHidden(XmlElement shape)
        {
            foreach (var nv in shape.ChildElems())
            {
                return nv.Find(Xdr, "cNvPr")?.AttrUnqualified("hidden") is "1" or "true";
            }
            return false;
        }

        private Block.Paragraph? Picture(XmlElement pic)
        {
            string alt = pic.FirstDescendant(Xdr, "cNvPr")?.AttrUnqualified("descr") is { } d
                ? Text.CleanText(d).Trim()
                : "";
            if (alt.Length == 0) return null;
            var blip = pic.FirstDescendant(Ns.A, "blip");
            var rid = blip?.AttrQualified(Ns.R, "embed") ?? blip?.AttrQualified(Ns.R, "link");
            var source = rid is null ? null : Assets.RelImageSource(pkg, rels, part, assets, rid);
            return new Block.Paragraph([new Inline.Image(alt, source ?? new ImageSource.Unavailable())]);
        }

        private static List<Block>? TextBox(XmlElement shape)
        {
            if (shape.Find(Xdr, "txBody") is not { } body) return null;
            var blocks = new List<Block>();
            foreach (var p in body.FindAll(Ns.A, "p"))
            {
                var inlines = new List<Inline>();
                foreach (var run in p.ChildElems())
                {
                    if (run.Ns != Ns.A) continue;
                    switch (run.Local)
                    {
                        case "r" or "fld":
                        {
                            string text = Text.CleanText(run.Find(Ns.A, "t")?.Text() ?? "");
                            if (text.Length > 0) inlines.Add(new Inline.Text(text, Style.Plain));
                            break;
                        }
                        case "br":
                            inlines.Add(new Inline.LineBreak());
                            break;
                    }
                }
                if (!Inline.AreEmpty(inlines)) blocks.Add(new Block.Paragraph(inlines));
            }
            return blocks;
        }
    }
}

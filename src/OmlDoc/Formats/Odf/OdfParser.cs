// OpenDocument Text (.odt), Spreadsheet (.ods), and Presentation (.odp).

using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Odf;

using Package = OmlDoc.Package.Package;

internal static class OdfParser
{
    public static Document Parse(byte[] bytes)
    {
        using var pkg = Package.Open(bytes);
        if (IsEncrypted(pkg)) throw ConvertException.Encrypted();

        // styles.xml is optional; corrupt -> skipped (default styling).
        var stylesTree = pkg.OptionalXmlPart("styles.xml");
        var contentTree = pkg.RequiredXmlPart("content.xml");

        var styles = new OdfStyles();
        if (stylesTree is { } tree) styles.Collect(tree);
        styles.Collect(contentTree);

        var body = contentTree.Find(Ns.Office, "document-content")?.Find(Ns.Office, "body")
            ?? throw ConvertException.MalformedPart("content.xml", "no office:body");

        var assets = new AssetSink();
        var ctx = new OdfCtx(styles, pkg, assets);

        List<Block> blocks;
        if (body.Find(Ns.Office, "text") is { } text) blocks = OdfText.ParseContainer(text, ctx);
        else if (body.Find(Ns.Office, "spreadsheet") is { } sheet) blocks = OdfTable.ParseSpreadsheet(sheet, ctx);
        else if (body.Find(Ns.Office, "presentation") is { } pres) blocks = ParsePresentation(pres, ctx);
        else
        {
            throw ConvertException.MalformedPart(
                "content.xml", "no recognized office body (text, spreadsheet, or presentation)");
        }

        return new Document { Blocks = blocks, Notes = ctx.Notes, Assets = assets.Assets };
    }

    /// Encrypted ODF packages carry `manifest:encryption-data` elements on file
    /// entries. The manifest is parsed properly - substring matching would
    /// classify a document as encrypted over a mere comment. An absent or
    /// unreadable manifest proves nothing (content parsing decides), but fatal
    /// resource-limit errors propagate.
    private static bool IsEncrypted(Package pkg)
    {
        if (pkg.OptionalXmlPart("META-INF/manifest.xml") is not { } tree) return false;
        return tree.FirstDescendant(Ns.Manifest, "encryption-data") is not null;
    }

    private static List<Block> ParsePresentation(XmlElement pres, OdfCtx ctx)
    {
        var blocks = new List<Block>();
        foreach (var page in pres.FindAll(Ns.Draw, "page"))
        {
            var title = new List<Block>();
            var body = new List<Block>();
            var notes = new List<Block>();
            WalkShapes(page, ctx, title, body, notes);
            blocks.AddRange(title);
            blocks.AddRange(body);
            // Speaker notes are included (fixed policy), set off as a quote.
            if (notes.Count != 0) blocks.Add(new Block.BlockQuote(notes));
        }
        return blocks;
    }

    /// Walk a page's shapes in document order, recursing into `draw:g` groups.
    private static void WalkShapes(
        XmlElement parent, OdfCtx ctx, List<Block> title, List<Block> body, List<Block> notes)
    {
        foreach (var child in parent.ChildElems())
        {
            if (child.Is(Ns.Presentation, "notes"))
            {
                foreach (var frame in child.Descendants(Ns.Draw, "frame"))
                {
                    if (frame.Find(Ns.Draw, "text-box") is { } textBox)
                    {
                        notes.AddRange(OdfText.ParseContainer(textBox, ctx));
                    }
                }
                continue;
            }
            if (child.Ns != Ns.Draw) continue;
            switch (child.Local)
            {
                case "frame":
                {
                    string cls = child.Attr(Ns.Presentation, "class") ?? "";
                    if (cls is "page-number" or "date-time" or "footer" or "header") continue;
                    var inner = new List<Block>();
                    foreach (var content in child.ChildElems())
                    {
                        if (content.Is(Ns.Draw, "text-box"))
                        {
                            inner.AddRange(OdfText.ParseContainer(content, ctx));
                        }
                        else if (content.Is(Ns.Table, "table"))
                        {
                            inner.AddRange(OdfTable.ParseTable(content, ctx));
                        }
                        else if (content.Is(Ns.Draw, "object") && OdfText.FormulaTex(ctx, content) is { } tex)
                        {
                            inner.Add(new Block.Math(tex));
                            break;
                        }
                        else if (content.Is(Ns.Draw, "image"))
                        {
                            var output = new List<Inline>();
                            var boxes = new List<Block>();
                            OdfText.WalkFrame(child, ctx, output, boxes);
                            if (!Inline.AreEmpty(output)) inner.Add(new Block.Paragraph(output));
                            inner.AddRange(boxes);
                            break;
                        }
                    }
                    if (cls == "title") PushTitleHeading(inner, title);
                    else body.AddRange(inner);
                    break;
                }
                case "g":
                    WalkShapes(child, ctx, title, body, notes);
                    break;
                case "custom-shape" or "rect" or "ellipse" or "polygon" or "path" or "line"
                    or "connector" or "caption":
                {
                    foreach (var content in child.ChildElems())
                    {
                        if (content.Is(Ns.Text, "p") || content.Is(Ns.Text, "list"))
                        {
                            body.AddRange(OdfText.ParseContainer(child, ctx));
                            break;
                        }
                    }
                    break;
                }
            }
        }
    }

    /// Collapse a title frame's paragraphs into one slide heading.
    private static void PushTitleHeading(List<Block> inner, List<Block> blocks)
    {
        var inlines = new List<Inline>();
        foreach (var block in inner)
        {
            if (block is not Block.Paragraph para) continue;
            if (Inline.AreEmpty(para.Inlines)) continue;
            if (inlines.Count != 0) inlines.Add(new Inline.LineBreak());
            inlines.AddRange(para.Inlines);
        }
        if (!Inline.AreEmpty(inlines))
        {
            blocks.Add(new Block.Heading(2, Inline.ToPlainText(inlines), inlines));
        }
    }
}

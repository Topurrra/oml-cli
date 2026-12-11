using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Docx;

internal sealed class InlineWalker(Ctx ctx, Style baseStyle)
{
    private readonly List<Piece> _pieces = [];
    private readonly List<Inline> _current = [];
    private List<FieldFrame>? _fields;

    private void Push(Inline inline)
    {
        if (_fields is { Count: > 0 })
        {
            var frame = _fields[^1];
            if (frame.InResult) frame.Inlines.Add(inline);
        }
        else
        {
            _current.Add(inline);
        }
    }

    /// Attach block content at the current position in run order.
    private void PushBlocks(List<Block> blocks)
    {
        if (blocks.Count == 0) return;
        if (_current.Count > 0)
        {
            _pieces.Add(new Piece.InlinePiece([.. _current]));
            _current.Clear();
        }
        _pieces.Add(new Piece.BlockPiece(blocks));
    }

    public void Walk(XmlElement elem)
    {
        var children = elem.Children;
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i] is not XmlElement child) continue;
            if (child.Is(Ns.Mc, "AlternateContent"))
            {
                if (Ctx.AlternateBranch(child) is { } branch) Walk(branch);
                continue;
            }
            if (child.Is(Ns.M, "oMathPara"))
            {
                // A math paragraph is displayed on its own line.
                var blocks = new List<Block>();
                foreach (var tex in Omml.OmathParaToTex(child)) blocks.Add(new Block.Math(tex));
                PushBlocks(blocks);
                continue;
            }
            if (child.Is(Ns.M, "oMath"))
            {
                var tex = Omml.OmathToTex(child);
                if (tex.Length > 0) Push(new Inline.Math(tex));
                continue;
            }
            if (child.Ns != Ns.W) continue;
            switch (child.Local)
            {
                case "pPr":
                    break;
                case "r":
                    WalkRun(child);
                    break;
                case "hyperlink":
                {
                    var target = HyperlinkLinkTarget(child);
                    var inner = new InlineWalker(ctx, baseStyle);
                    inner.Walk(child);
                    HidAny |= inner.HidAny;
                    var (content, attachments) = Content.SplitPieces(inner.Finish());
                    // An empty label still keeps a resolved target: the
                    // renderer shows the URL as the link text.
                    if (target is { } t) Push(new Inline.Link(content, t));
                    else foreach (var inline in content) Push(inline);
                    PushBlocks(attachments);
                    break;
                }
                case "fldSimple":
                {
                    var instr = child.Attr(Ns.W, "instr") ?? "";
                    var inner = new InlineWalker(ctx, baseStyle);
                    inner.Walk(child);
                    HidAny |= inner.HidAny;
                    var (content, attachments) = Content.SplitPieces(inner.Finish());
                    PushFieldResult(instr, content);
                    PushBlocks(attachments);
                    break;
                }
                case "bookmarkStart":
                    if (child.Attr(Ns.W, "name") is { } name && name != "_GoBack")
                        Push(new Inline.Anchor(name));
                    break;
                case "sdt":
                    if (child.Find(Ns.W, "sdtContent") is { } sdtContent) Walk(sdtContent);
                    break;
                // moveTo is moved-in text - part of the final document;
                // customXml wraps ordinary run content.
                case "smartTag":
                case "ins":
                case "bdo":
                case "dir":
                case "moveTo":
                case "customXml":
                    Walk(child);
                    break;
                case "del":
                    if (ctx.Options.EmitDeletedChangeNotice && Content.HasNonEmptyDelText(child))
                        Interlocked.Increment(ref ctx.DeletedChangesCount);
                    break;
            }
        }
    }

    private LinkTarget? HyperlinkLinkTarget(XmlElement link)
    {
        if (link.AttrQualified(Ns.R, "id") is { } id && ctx.Rels.Get(id) is { } rel)
            return Fields.ClassifyRelTarget(rel.Mode == TargetMode.External, rel.Target);
        return link.Attr(Ns.W, "anchor") is { } anchor ? new LinkTarget.Anchor(anchor) : null;
    }

    /// True when this walker (or a nested one) left a hidden run out.
    public bool HidAny { get; private set; }

    private void WalkRun(XmlElement run)
    {
        var style = baseStyle;
        if (run.Find(Ns.W, "rPr") is { } rpr)
        {
            // w:vanish / w:specVanish: hidden text, left out like hidden sheets and slides.
            if (ctx.OmitHidden &&
                (Styles.OnOff(rpr, "vanish") == true || Styles.OnOff(rpr, "specVanish") == true))
            {
                HidAny = true;
                if (run.Find(Ns.W, "t") is not null) Interlocked.Increment(ref ctx.HiddenRuns[0]);
                return;
            }
            // Character-style chain: another toggle layer over the
            // paragraph-level value. Direct formatting is absolute.
            var charParity = rpr.Find(Ns.W, "rStyle")?.Attr(Ns.W, "val") is { } id
                ? ctx.Styles.RunToggles(id)
                : new Toggles();
            style = Styles.RprDelta(rpr).Apply(charParity.ApplyOver(baseStyle));
        }
        WalkRunContent(run, style);
    }

    private void WalkRunContent(XmlElement run, Style style)
    {
        var children = run.Children;
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i] is not XmlElement child) continue;
            if (child.Is(Ns.Mc, "AlternateContent"))
            {
                if (Ctx.AlternateBranch(child) is { } branch) WalkRunContent(branch, style);
                continue;
            }
            if (child.Ns != Ns.W) continue;
            switch (child.Local)
            {
                case "t":
                {
                    // Run edges carry the spacing between words in documents
                    // that never mark xml:space, and XML leaves unmarked
                    // whitespace to the application, so it is kept.
                    var text = Text.CleanText(child.Text());
                    if (text.Length > 0) Push(new Inline.Text(text, style));
                    break;
                }
                case "tab":
                case "ptab":
                    Push(Inline.Plain(" "));
                    break;
                // Markdown has no pages or columns, but every w:br still
                // separates the runs around it: dropping a page break outright
                // would join the words on either side. One left at the end of
                // a paragraph is trimmed when the block renders.
                case "br":
                case "cr":
                    Push(new Inline.LineBreak());
                    break;
                case "footnoteReference":
                    if (child.Attr(Ns.W, "id") is { } fnId) Push(new Inline.NoteRef($"fn{fnId}"));
                    break;
                case "endnoteReference":
                    if (child.Attr(Ns.W, "id") is { } enId) Push(new Inline.NoteRef($"en{enId}"));
                    break;
                case "commentReference":
                    if (ctx.Options.IncludeComments &&
                        child.Attr(Ns.W, "id") is { } cmId &&
                        ctx.CommentIds?.Contains(cmId) == true)
                    {
                        Push(new Inline.NoteRef($"comment:{cmId}"));
                    }
                    break;
                case "drawing":
                case "pict":
                case "object":
                    WalkDrawing(child);
                    break;
                case "fldChar":
                    switch (child.Attr(Ns.W, "fldCharType"))
                    {
                        case "begin":
                            (_fields ??= []).Add(new FieldFrame());
                            break;
                        case "separate":
                            if (_fields is { Count: > 0 }) _fields[^1].InResult = true;
                            break;
                        case "end":
                            if (_fields is { Count: > 0 })
                            {
                                var frame = _fields[^1];
                                _fields.RemoveAt(_fields.Count - 1);
                                PushFieldResult(frame.Instr, frame.Inlines);
                            }
                            break;
                    }
                    break;
                case "instrText":
                    if (_fields is { Count: > 0 }) _fields[^1].Instr += child.Text();
                    break;
            }
        }
    }

    /// Drawings, VML picts, and embedded objects: text boxes become block
    /// attachments at this position; images/charts/diagrams/objects resolve
    /// through relationships.
    private void WalkDrawing(XmlElement elem)
    {
        // Text boxes first: their content is the drawing's content.
        var boxes = new List<XmlElement>();
        Content.CollectTextBoxes(elem, boxes);
        if (boxes.Count > 0)
        {
            var blocks = new List<Block>();
            foreach (var tb in boxes) blocks.AddRange(Content.ParseBlocks(tb, ctx));
            PushBlocks(blocks);
            return;
        }

        var descr = elem.FirstDescendant(Ns.Wp, "docPr")?.Attr(Ns.Wp, "descr") is { } d ? Text.CleanText(d) : "";

        // Charts and SmartArt render their textual content.
        if (elem.FirstDescendant(Ns.Chart, "chart") is { } chartRef
            && chartRef.AttrQualified(Ns.R, "id") is { } chartId)
        {
            PushBlocks(ChartBlocks(chartId));
            return;
        }
        if (elem.FirstDescendant(Ns.Dgm, "relIds") is { } relIds && relIds.AttrQualified(Ns.R, "dm") is { } dmId)
        {
            PushBlocks(DiagramBlocks(dmId));
            return;
        }

        // Embedded OLE objects come before images: standard Word OLE markup
        // carries a VML preview image next to the o:OLEObject, and the object's
        // identity and payload must win over its preview.
        if (elem.FirstDescendant(Ns.OVml, "OLEObject") is { } ole)
        {
            var progId = ole.Attr(Ns.OVml, "ProgID") ?? "object";
            var alt = descr.Trim().Length == 0 ? $"Embedded object: {progId}" : descr;
            ImageSource? source = null;
            if (ole.AttrQualified(Ns.R, "id") is { } oleId && ctx.RelPart(oleId) is { } target)
                source = new ImageSource.Asset(
                    ctx.AddAsset("application/vnd.ms-ole-object", target.Path, target.Bytes));
            Push(new Inline.Image(alt, source ?? new ImageSource.Unavailable()));
            return;
        }

        // Bitmap images: DrawingML blip or VML imagedata.
        var imageRel = elem.FirstDescendant(Ns.A, "blip") is { } blip
            ? blip.AttrQualified(Ns.R, "embed") ?? blip.AttrQualified(Ns.R, "link")
            : null;
        imageRel ??= elem.FirstDescendant(Ns.Vml, "imagedata")?.AttrQualified(Ns.R, "id");
        if (imageRel is { } relId)
        {
            // External-mode targets (r:link) become external image sources;
            // embedded targets are retained as assets.
            var source = Assets.RelImageSource(ctx.Pkg, ctx.Rels, ctx.BasePart, ctx.Assets, relId);
            if (source is { } s) Push(new Inline.Image(descr, s));
            else if (descr.Trim().Length > 0) Push(new Inline.Image(descr, new ImageSource.Unavailable()));
            return;
        }

        if (descr.Trim().Length > 0) Push(new Inline.Image(descr, new ImageSource.Unavailable()));
    }

    /// Textual extraction of a chart part via Shared.DrawingML.
    private List<Block> ChartBlocks(string relId)
    {
        if (ctx.RelPart(relId) is not { } target) return [];
        try
        {
            var chartRoot = XmlParser.ParseXml(target.Bytes);
            return ctx.Options.Charts ? ChartExtractor.Blocks(chartRoot) : DrawingML.ChartBlocks(chartRoot);
        }
        catch (ConvertException e) when (!e.IsFatal)
        {
            Log.Warn($"skipping corrupt chart part {target.Path}: {e.Message}");
            return [];
        }
    }

    /// Textual extraction of a SmartArt data part via Shared.DrawingML.
    private List<Block> DiagramBlocks(string relId)
    {
        if (ctx.RelPart(relId) is not { } target) return [];
        try
        {
            return DrawingML.DiagramBlocks(XmlParser.ParseXml(target.Bytes));
        }
        catch (ConvertException e) when (!e.IsFatal)
        {
            Log.Warn($"skipping corrupt diagram part {target.Path}: {e.Message}");
            return [];
        }
    }

    private void PushFieldResult(string instr, List<Inline> content)
    {
        foreach (var inline in Fields.FieldResult(instr, content)) Push(inline);
    }

    public List<Piece> Finish()
    {
        while (_fields is { Count: > 0 })
        {
            var frame = _fields[^1];
            _fields.RemoveAt(_fields.Count - 1);
            foreach (var inline in frame.Inlines) Push(inline);
        }
        if (_current.Count > 0) _pieces.Add(new Piece.InlinePiece(_current));
        return _pieces;
    }
}

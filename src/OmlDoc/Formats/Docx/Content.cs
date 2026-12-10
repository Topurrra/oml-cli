using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Docx;

/// Block and inline walking for WordprocessingML parts.
internal sealed class Ctx
{
    public required Package.Package Pkg { get; init; }
    public required Relationships Rels { get; init; }
    public required string BasePart { get; init; }
    public required Styles Styles { get; init; }
    public required Numbering Numbering { get; init; }
    public required Counters Counters { get; init; }
    public required AssetSink Assets { get; init; }
    public ConvertOptions Options { get; init; } = ConvertOptions.Default;
    public HashSet<string>? CommentIds { get; init; }
    public int DeletedChangesCount;

    /// Hidden text runs left out (shared by every part's context): the count for the notice.
    public int[] HiddenRuns { get; init; } = new int[1];

    /// True when hidden text is omitted: the v3 default; --hidden and --anydoc-compat keep it.
    public bool OmitHidden => !Options.IncludeHidden && Options.EmitHiddenNotice;

    /// The same document-wide dependencies scoped to another package part
    /// (notes parts): only the relationships and base path change.
    public Ctx ForPart(Relationships rels, string basePart) => new()
    {
        Pkg = Pkg,
        Rels = rels,
        BasePart = basePart,
        Styles = Styles,
        Numbering = Numbering,
        Counters = Counters,
        Assets = Assets,
        Options = Options,
        CommentIds = CommentIds,
        HiddenRuns = HiddenRuns,
    };

    public (string Path, byte[] Bytes)? RelPart(string relId) =>
        Relationships.RelTargetBytes(Pkg, Rels, BasePart, relId);

    public AssetId AddAsset(string mediaType, string part, byte[] bytes) => Assets.Add(mediaType, part, bytes);

    public XmlElement? AlternateBranch(XmlElement alt) => Mc.AlternateBranch(alt, Content.SupportedNs);
}

internal abstract record ParaKind
{
    /// Label is the visible number of a numbered heading (with its trailing
    /// separator); Base is the heading style's own emphasis, subtracted from
    /// its runs.
    public sealed record Heading(byte Level, string? Label, Style Base) : ParaKind;

    public sealed record ListItem(int Ilvl, ListKey Key, ulong Number, string? Label) : ParaKind;

    /// A paragraph whose style names a block container.
    public sealed record Styled(BlockStyle Style) : ParaKind;

    public sealed record Plain() : ParaKind;

    /// A paragraph whose runs are all hidden text, left out whole (no empty bullet, no empty line).
    public sealed record Skipped() : ParaKind;
}

/// Block runs a following paragraph may extend: a list being built, and a
/// styled container. Only one is ever open, so starting either closes the
/// other.
internal sealed class Runs
{
    public List<ListEntry> Entries { get; } = [];
    public StyledRun Styled { get; } = new();

    public void Flush(List<Block> blocks)
    {
        Styled.Flush(blocks);
        ListAssembler.FlushList(blocks, Entries);
    }
}

/// A paragraph's content in source order: inline runs interleaved with block
/// attachments (text boxes, charts) at their anchor positions.
internal abstract record Piece
{
    public sealed record InlinePiece(List<Inline> Inlines) : Piece;
    public sealed record BlockPiece(List<Block> Blocks) : Piece;
}

internal static class Content
{
    /// Namespaces whose markup this frontend understands; mc:Choice branches
    /// requiring anything else fall back to mc:Fallback.
    internal static readonly string[] SupportedNs =
        [Ns.W, Ns.A, Ns.Pic, Ns.Wp, Ns.Mc, Ns.Chart, Ns.Dgm, Ns.Vml, Ns.OVml, Ns.Wps, Ns.Wpg];

    public static List<Block> ParseBlocks(XmlElement parent, Ctx ctx)
    {
        var blocks = new List<Block>();
        var runs = new Runs();
        CollectBlocks(parent, ctx, blocks, runs);
        runs.Flush(blocks);
        return blocks;
    }

    private static void CollectBlocks(XmlElement parent, Ctx ctx, List<Block> blocks, Runs runs)
    {
        var children = parent.Children;
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i] is not XmlElement child) continue;
            if (child.Is(Ns.Mc, "AlternateContent"))
            {
                if (ctx.AlternateBranch(child) is { } branch) CollectBlocks(branch, ctx, blocks, runs);
                continue;
            }
            if (child.Is(Ns.M, "oMathPara") || child.Is(Ns.M, "oMath"))
            {
                runs.Flush(blocks);
                foreach (var tex in Omml.OmathParaToTex(child)) blocks.Add(new Block.Math(tex));
                continue;
            }
            if (child.Ns != Ns.W) continue;
            switch (child.Local)
            {
                case "p":
                {
                    var (kind, pieces) = ParseParagraph(child, ctx);
                    EmitParagraph(kind, pieces, blocks, runs);
                    break;
                }
                case "tbl":
                    runs.Flush(blocks);
                    blocks.AddRange(ParseTable(child, ctx));
                    break;
                case "sdt":
                    if (child.Find(Ns.W, "sdtContent") is { } content) CollectBlocks(content, ctx, blocks, runs);
                    break;
                case "customXml":
                    CollectBlocks(child, ctx, blocks, runs);
                    break;
                case "del":
                    if (ctx.Options.EmitDeletedChangeNotice && HasNonEmptyDelText(child))
                        Interlocked.Increment(ref ctx.DeletedChangesCount);
                    break;
            }
        }
    }

    internal static bool HasNonEmptyDelText(XmlElement elem)
    {
        foreach (var d in elem.Descendants(Ns.W, "delText"))
        {
            if (!string.IsNullOrWhiteSpace(d.Text())) return true;
        }
        return false;
    }

    internal static void EmitParagraph(ParaKind kind, List<Piece> pieces, List<Block> blocks, Runs runs)
    {
        switch (kind)
        {
            case ParaKind.Skipped:
                break;
            case ParaKind.ListItem item:
            {
                runs.Styled.Flush(blocks);
                runs.Entries.Add(new ListEntry
                {
                    Level = item.Ilvl,
                    Key = item.Key,
                    Number = item.Number,
                    Label = item.Label,
                    Blocks = PiecesIntoBlocks(pieces),
                });
                break;
            }
            case ParaKind.Styled styled:
            {
                ListAssembler.FlushList(blocks, runs.Entries);
                foreach (var piece in pieces)
                {
                    switch (piece)
                    {
                        case Piece.InlinePiece inlines:
                            runs.Styled.Push(styled.Style, inlines.Inlines, blocks);
                            break;
                        case Piece.BlockPiece attachments:
                            runs.Styled.Flush(blocks);
                            blocks.AddRange(attachments.Blocks);
                            break;
                    }
                }
                break;
            }
            case ParaKind.Heading heading:
            {
                runs.Flush(blocks);
                string? label = heading.Label;
                bool emittedHeading = false;
                foreach (var piece in pieces)
                {
                    switch (piece)
                    {
                        case Piece.InlinePiece inlines when !Inline.AreEmpty(inlines.Inlines):
                        {
                            var content = inlines.Inlines;
                            Delta.RebaseEmphasis(content, heading.Base);
                            if (!emittedHeading)
                            {
                                if (label is { } text)
                                {
                                    content.Insert(0, Inline.Plain(text));
                                    label = null;
                                }
                                blocks.Add(new Block.Heading(heading.Level, null, content));
                                emittedHeading = true;
                            }
                            else
                            {
                                // Attachments cannot be nested in a heading, so
                                // subsequent text becomes a paragraph.
                                blocks.Add(new Block.Paragraph(content));
                            }
                            break;
                        }
                        case Piece.BlockPiece attachments:
                            blocks.AddRange(attachments.Blocks);
                            break;
                    }
                }
                break;
            }
            default:
                runs.Flush(blocks);
                blocks.AddRange(PiecesIntoBlocks(pieces));
                break;
        }
    }

    internal static (ParaKind Kind, List<Piece> Pieces) ParseParagraph(XmlElement p, Ctx ctx)
    {
        var ppr = p.Find(Ns.W, "pPr");
        var pstyleId = ppr?.Find(Ns.W, "pStyle")?.Attr(Ns.W, "val");

        // Direct paragraph properties overlay the style chain: an explicit
        // outlineLvl of 9 ("no outline level") turns a style heading off.
        HeadingSpec? directOutline = null;
        if (ppr?.Find(Ns.W, "outlineLvl")?.Attr(Ns.W, "val") is { } raw && byte.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var outline))
            directOutline = new HeadingSpec(outline < 9 ? (byte)(outline + 1) : null);
        var styleHeading = pstyleId is { } id ? ctx.Styles.HeadingLevel(id) : null;
        var heading = (directOutline ?? styleHeading)?.Level;
        var styleBlock = pstyleId is { } bid ? ctx.Styles.BlockStyleFor(bid) : null;

        // Numbering resolves independently of heading semantics: a numbered
        // heading advances its sequence and keeps its number visible.
        var numbering = ResolveNumbering(ppr, pstyleId, ctx);

        // Toggle properties: the paragraph style chain's true-parity flips the
        // docDefaults base. Headings use the same resolution as body text.
        var parity = pstyleId is { } tid ? ctx.Styles.RunToggles(tid) : new Toggles();
        var paragraphLevel = parity.ApplyOver(ctx.Styles.DocDefaults);

        ParaKind kind;
        if (heading is { } level)
        {
            string? label = null;
            if (numbering is { } n && n.Key.Marker.Ordered())
                label = (n.Label ?? n.Key.Marker.Label(n.Number)) + " ";
            kind = new ParaKind.Heading(level, label, paragraphLevel);
        }
        else if (numbering is { } n)
        {
            kind = new ParaKind.ListItem(n.Ilvl, n.Key, n.Number, n.Label);
        }
        else if (styleBlock is { } style)
        {
            kind = new ParaKind.Styled(style);
        }
        else
        {
            kind = new ParaKind.Plain();
        }

        var walker = new InlineWalker(ctx, paragraphLevel);
        walker.Walk(p);
        var pieces = walker.Finish();
        if (walker.HidAny && pieces.Count == 0) return (new ParaKind.Skipped(), pieces);
        return (kind, pieces);
    }

    /// Resolve a paragraph's effective numbering per ECMA-376: the direct
    /// numPr children are tri-state and merge property-by-property with the
    /// style-inherited numPr (a missing numId/ilvl inherits; an explicit numId
    /// of 0 suppresses). Returns the level, list identity, effective number,
    /// and composite label, advancing the instance counters.
    private static (int Ilvl, ListKey Key, ulong Number, string? Label)? ResolveNumbering(
        XmlElement? ppr, string? pstyleId, Ctx ctx)
    {
        var direct = ppr?.Find(Ns.W, "numPr");
        ulong? directNumId = direct?.Find(Ns.W, "numId")?.Attr(Ns.W, "val") is { } nv && ulong.TryParse(nv, System.Globalization.CultureInfo.InvariantCulture, out var nid)
            ? nid
            : null;
        int? directIlvl = direct?.Find(Ns.W, "ilvl")?.Attr(Ns.W, "val") is { } lv && ulong.TryParse(lv, System.Globalization.CultureInfo.InvariantCulture, out var il)
            ? (int)Math.Min(il, int.MaxValue)
            : null;

        var numId = directNumId ?? (pstyleId is { } id ? ctx.Styles.StyleNumPr(id) : null);
        // numId 0 is explicitly suppressed numbering.
        if (numId is not { } instanceId || instanceId == 0) return null;
        if (ctx.Numbering.GetInstance(instanceId) is not { } instance)
        {
            Log.Debug($"paragraph references undefined numbering instance {instanceId}");
            return null;
        }
        // Style-referenced numbering carries no usable ilvl (17.3.1.19); the
        // level comes from the abstract levels' pStyle bindings.
        int ilvl = directIlvl
            ?? (pstyleId is { } sid ? ctx.Styles.StyleNumberingLevel(sid, instance) : null)
            ?? 0;
        var def = instance.Levels[Math.Min(ilvl, Numbering.Levels - 1)];
        // A numFmt of "none" is explicitly suppressed numbering.
        if (def.Marker is not { } marker) return null;
        var (number, label) = marker.Ordered() ? ctx.Counters.Next(instanceId, ilvl, instance) : (0UL, (string?)null);
        return (ilvl, new ListKey(instanceId, marker), number, label);
    }

    internal static (List<Inline> Inlines, List<Block> Blocks) SplitPieces(List<Piece> pieces)
    {
        var inlines = new List<Inline>();
        var blocks = new List<Block>();
        foreach (var piece in pieces)
        {
            switch (piece)
            {
                case Piece.InlinePiece i:
                    inlines.AddRange(i.Inlines);
                    break;
                case Piece.BlockPiece b:
                    blocks.AddRange(b.Blocks);
                    break;
            }
        }
        return (inlines, blocks);
    }

    private static List<Block> PiecesIntoBlocks(List<Piece> pieces)
    {
        var blocks = new List<Block>();
        foreach (var piece in pieces)
        {
            switch (piece)
            {
                // Visually empty inlines still become a paragraph: a
                // bookmark-only one carries the anchor link resolution binds to.
                case Piece.InlinePiece i:
                    blocks.Add(new Block.Paragraph(i.Inlines));
                    break;
                case Piece.BlockPiece b:
                    blocks.AddRange(b.Blocks);
                    break;
            }
        }
        return blocks;
    }

    /// Find text-box content (w:txbxContent) in a drawing or VML pict, skipping
    /// mc:Fallback so AlternateContent shapes aren't collected twice.
    internal static void CollectTextBoxes(XmlElement elem, List<XmlElement> output)
    {
        var children = elem.Children;
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i] is not XmlElement child) continue;
            if (child.Is(Ns.Mc, "Fallback")) continue;
            if (child.Is(Ns.W, "txbxContent")) output.Add(child);
            else CollectTextBoxes(child, output);
        }
    }

    // -----------------------------------------------------------------------
    // Tables

    private sealed class TcInfo
    {
        public XmlElement? Elem;
        /// Legacy hMerge continuation cells folded into this origin.
        public readonly List<XmlElement> Merged = [];
        public int ColSpan = 1;
        public int RowSpan = 1;
        /// vMerge continuation: this position belongs to the origin above.
        public bool Covered;
    }

    /// A w:trPr grid filler count (gridBefore/gridAfter).
    private static int GridFiller(XmlElement? trpr, string name) =>
        trpr?.Find(Ns.W, name)?.Attr(Ns.W, "val") is { } v && ulong.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var n)
            ? (int)Math.Min(n, 1000)
            : 0;

    internal static List<Block> ParseTable(XmlElement tbl, Ctx ctx)
    {
        // Collect the raw cell matrix first so vertical merges can be resolved
        // into row spans before the grid is built. gridBefore/gridAfter filler
        // materializes as empty cells so every cell keeps its grid column.
        var matrix = new List<List<TcInfo>>();
        int headerRows = 0;
        bool countingHeader = true;
        var tblChildren = tbl.Children;
        for (int ri = 0; ri < tblChildren.Count; ri++)
        {
            if (tblChildren[ri] is not XmlElement tr || !tr.Is(Ns.W, "tr")) continue;
            var trpr = tr.Find(Ns.W, "trPr");
            // tblHeader is ST_OnOff: an explicit false value is not a header row.
            if (countingHeader)
            {
                if (trpr is not null && Styles.OnOff(trpr, "tblHeader") == true) headerRows++;
                else countingHeader = false;
            }
            var row = new List<TcInfo>();
            for (int i = GridFiller(trpr, "gridBefore"); i > 0; i--) row.Add(new TcInfo());
            CollectRowCells(tr, row);
            for (int i = GridFiller(trpr, "gridAfter"); i > 0; i--) row.Add(new TcInfo());
            matrix.Add(row);
        }
        // Active vertical-merge chains by grid column.
        var active = new Dictionary<int, (int Row, int Idx)>();
        for (int r = 0; r < matrix.Count; r++)
        {
            int col = 0;
            var nextActive = new Dictionary<int, (int Row, int Idx)>();
            for (int i = 0; i < matrix[r].Count; i++)
            {
                var (covered, span) = (matrix[r][i].Covered, matrix[r][i].ColSpan);
                if (covered)
                {
                    if (active.TryGetValue(col, out var origin))
                    {
                        matrix[origin.Row][origin.Idx].RowSpan++;
                        for (int c = col; c < col + span; c++) nextActive[c] = origin;
                    }
                    else
                    {
                        matrix[r][i].Covered = false; // stray continuation
                    }
                }
                else
                {
                    for (int c = col; c < col + span; c++) nextActive[c] = (r, i);
                }
                col += span;
            }
            active = nextActive;
        }

        var builder = new GridBuilder();
        foreach (var row in matrix)
        {
            builder.NextRow();
            foreach (var tc in row)
            {
                if (tc.Covered)
                {
                    for (int i = 0; i < tc.ColSpan; i++) builder.Covered();
                }
                else
                {
                    var blocks = tc.Elem is { } elem ? ParseBlocks(elem, ctx) : new List<Block>();
                    foreach (var merged in tc.Merged) blocks.AddRange(ParseBlocks(merged, ctx));
                    builder.Place(Cell.Spanning(blocks, (uint)tc.ColSpan, (uint)tc.RowSpan));
                }
            }
        }
        var table = builder.Finish(TableKind.Data);
        if (table.Grid.Count == 0) return [];
        table.HeaderRows = Header.ResolveHeaderRows(table, headerRows);
        return [new Block.TableBlock(table)];
    }

    private static void CollectRowCells(XmlElement parent, List<TcInfo> cells)
    {
        var children = parent.Children;
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i] is not XmlElement child || child.Ns != Ns.W) continue;
            switch (child.Local)
            {
                case "tc":
                {
                    var tcpr = child.Find(Ns.W, "tcPr");
                    bool covered = tcpr?.Find(Ns.W, "vMerge") is { } v && v.Attr(Ns.W, "val") != "restart";
                    int colSpan = tcpr?.Find(Ns.W, "gridSpan")?.Attr(Ns.W, "val") is { } gv && ulong.TryParse(gv, System.Globalization.CultureInfo.InvariantCulture, out var gs)
                        ? (int)Math.Clamp(gs, 1, 1000)
                        : 1;
                    // Legacy hMerge: a non-restart hMerge cell folds into the
                    // preceding origin, widening its span.
                    bool hmergeCont = tcpr?.Find(Ns.W, "hMerge") is { } h && h.Attr(Ns.W, "val") != "restart";
                    if (hmergeCont && cells.Count > 0 && !cells[^1].Covered)
                    {
                        cells[^1].ColSpan += colSpan;
                        cells[^1].Merged.Add(child);
                        continue;
                    }
                    cells.Add(new TcInfo { Elem = child, ColSpan = colSpan, Covered = covered });
                    break;
                }
                case "sdt":
                    if (child.Find(Ns.W, "sdtContent") is { } content) CollectRowCells(content, cells);
                    break;
                case "customXml":
                    CollectRowCells(child, cells);
                    break;
            }
        }
    }
}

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
                if (ctx.AlternateBranch(child) is { } branch) Walk(branch);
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
                if (ctx.AlternateBranch(child) is { } branch) WalkRunContent(branch, style);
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
        if (elem.FirstDescendant(Ns.Chart, "chart") is { } chartRef && chartRef.AttrQualified(Ns.R, "id") is { } chartId)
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
                source = new ImageSource.Asset(ctx.AddAsset("application/vnd.ms-ole-object", target.Path, target.Bytes));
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

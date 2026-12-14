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

    public static XmlElement? AlternateBranch(XmlElement alt) => Mc.AlternateBranch(alt, Content.SupportedNs);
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

    /// `progress` is called with the blocks so far between top-level elements; blocks are only ever
    /// appended, so those in the list at that point are final.
    public static List<Block> ParseBlocks(XmlElement parent, Ctx ctx, Action<List<Block>>? progress = null)
    {
        var blocks = new List<Block>();
        var runs = new Runs();
        CollectBlocks(parent, ctx, blocks, runs, progress);
        runs.Flush(blocks);
        return blocks;
    }

    private static void CollectBlocks(
        XmlElement parent, Ctx ctx, List<Block> blocks, Runs runs, Action<List<Block>>? progress = null)
    {
        var children = parent.Children;
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i] is not XmlElement child) continue;
            progress?.Invoke(blocks);
            if (child.Is(Ns.Mc, "AlternateContent"))
            {
                if (Ctx.AlternateBranch(child) is { } branch) CollectBlocks(branch, ctx, blocks, runs, progress);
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
                    if (child.Find(Ns.W, "sdtContent") is { } content)
                        CollectBlocks(content, ctx, blocks, runs, progress);
                    break;
                case "customXml":
                    CollectBlocks(child, ctx, blocks, runs, progress);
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
        if (ppr?.Find(Ns.W, "outlineLvl")?.Attr(Ns.W, "val") is { } raw
            && byte.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var outline))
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
        ulong? directNumId = direct?.Find(Ns.W, "numId")?.Attr(Ns.W, "val") is { } nv
            && ulong.TryParse(nv, System.Globalization.CultureInfo.InvariantCulture, out var nid)
            ? nid
            : null;
        int? directIlvl = direct?.Find(Ns.W, "ilvl")?.Attr(Ns.W, "val") is { } lv
            && ulong.TryParse(lv, System.Globalization.CultureInfo.InvariantCulture, out var il)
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
        trpr?.Find(Ns.W, name)?.Attr(Ns.W, "val") is { } v
            && ulong.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var n)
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
                    int colSpan = tcpr?.Find(Ns.W, "gridSpan")?.Attr(Ns.W, "val") is { } gv
                        && ulong.TryParse(gv, System.Globalization.CultureInfo.InvariantCulture, out var gs)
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

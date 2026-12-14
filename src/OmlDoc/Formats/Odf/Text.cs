using System.Globalization;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Odf;

using Package = OmlDoc.Package.Package;

/// Block and inline walking for ODF text content.
internal static class OdfText
{
    public static List<Block> ParseContainer(XmlElement parent, OdfCtx ctx)
    {
        var blocks = new List<Block>();
        var run = new StyledRun();
        foreach (var child in parent.ChildElems())
        {
            ParseBlockElem(child, ctx, blocks, run);
        }
        run.Flush(blocks);
        return blocks;
    }

    private static void ParseBlockElem(XmlElement elem, OdfCtx ctx, List<Block> blocks, StyledRun run)
    {
        if (elem.Ns == Ns.Text)
        {
            // Only a run of same-styled paragraphs continues a container.
            if (!elem.Is(Ns.Text, "p")) run.Flush(blocks);
            switch (elem.Local)
            {
                case "h" or "p" when ctx.OmitHidden && IsParagraphHidden(elem, ctx):
                    if (elem.Children.Count > 0) ctx.HiddenTextCount++;
                    return;
                case "h":
                {
                    byte level = ParseU8(elem.Attr(Ns.Text, "outline-level")) ?? 1;
                    var (inlines, boxes) = ParseInlineContent(elem, ctx);
                    if (!Inline.AreEmpty(inlines))
                    {
                        Delta.RebaseEmphasis(inlines, ParagraphBase(elem, ctx).Resolve());
                        // ODF outline links target headings by their text; carry
                        // it as the heading's anchor id (without the number).
                        string anchor = Inline.ToPlainText(inlines);
                        if (HeadingLabel(elem, level, ctx) is { } label)
                        {
                            inlines.Insert(0, new Inline.Text(label, Style.Plain));
                        }
                        blocks.Add(new Block.Heading(level, anchor, inlines));
                    }
                    blocks.AddRange(boxes);
                    return;
                }
                case "p":
                {
                    var (inlines, boxes) = ParseInlineContent(elem, ctx);
                    BlockStyle? style = elem.Attr(Ns.Text, "style-name") is { } name
                        ? ctx.Styles.BlockStyleOf(name)
                        : null;
                    if (style is { } blockStyle)
                    {
                        run.Push(blockStyle, inlines, blocks);
                    }
                    else
                    {
                        run.Flush(blocks);
                        blocks.Add(new Block.Paragraph(inlines));
                    }
                    if (boxes.Count != 0)
                    {
                        // A frame is not part of the container's text.
                        run.Flush(blocks);
                        blocks.AddRange(boxes);
                    }
                    return;
                }
                case "list":
                    blocks.AddRange(ParseList(elem, ctx, 0, null, []));
                    return;
                case "section":
                case "index-body":
                case "index-title":
                // The stored index body is real document text (the generated
                // entries are written into `text:index-body`).
                case "table-of-content":
                case "alphabetical-index":
                case "bibliography":
                case "illustration-index":
                    blocks.AddRange(ParseContainer(elem, ctx));
                    return;
                case "tracked-changes":
                    CountDeletions(elem, ctx);
                    return;
                default:
                    return;
            }
        }
        if (elem.Is(Ns.Table, "table"))
        {
            run.Flush(blocks);
            blocks.AddRange(OdfTable.ParseTable(elem, ctx));
        }
    }

    /// One `text:list` -> blocks: list headers render without markers (as
    /// plain blocks alongside the list), and every `text:start-value` restart
    /// after the first item splits the run into a new list with that start.
    /// `ancestors` carries the enclosing levels' current numbers so composite
    /// labels (`text:display-levels` > 1) render the full chain.
    private static List<Block> ParseList(
        XmlElement elem,
        OdfCtx ctx,
        int depth,
        string? inheritedStyle,
        IReadOnlyList<ulong> ancestors)
    {
        string? styleName = elem.Attr(Ns.Text, "style-name") ?? inheritedStyle;
        var level = ctx.Styles.Level(styleName ?? "", depth);
        bool ordered = level.Marker.Ordered();

        var counterKey = (Style: styleName ?? "", Depth: depth);
        ulong start = level.Start;
        if (ordered)
        {
            // Continuation identity: an explicit target list (`continue-list`
            // by xml:id) wins over the style-scoped `continue-numbering`.
            if (elem.Attr(Ns.Text, "continue-list") is { } target)
            {
                if (ctx.ListIds.TryGetValue(target, out ulong resumeById)) start = resumeById;
            }
            else if (elem.Attr(Ns.Text, "continue-numbering") == "true"
                && ctx.ListCounters.TryGetValue(counterKey, out ulong resumeByStyle))
            {
                start = resumeByStyle;
            }
        }

        var output = new List<Block>();
        var current = new List { Marker = level.Marker, Start = start };
        ulong next = start;
        bool firstItem = true;

        void Flush(ulong newStart)
        {
            var done = current;
            current = new List { Marker = done.Marker, Start = newStart };
            if (done.Items.Count != 0) output.Add(new Block.ListBlock(done));
        }

        foreach (var item in elem.ChildElems())
        {
            bool header = item.Is(Ns.Text, "list-header");
            if (!(header || item.Is(Ns.Text, "list-item"))) continue;
            // Establish this item's number before walking children: nested
            // lists render composite labels against the ancestor chain.
            if (!header && ordered
                && OdfStyles.ParseStart(item.Attr(Ns.Text, "start-value")) is { } sv)
            {
                if (firstItem) current.Start = sv;
                else Flush(sv);
            }
            ulong number = current.Start + (ulong)current.Items.Count;
            var chain = new List<ulong>(ancestors) { number };
            var itemBlocks = new List<Block>();
            var itemRun = new StyledRun();
            foreach (var child in item.ChildElems())
            {
                if (child.Is(Ns.Text, "list"))
                {
                    itemRun.Flush(itemBlocks);
                    itemBlocks.AddRange(ParseList(child, ctx, depth + 1, styleName, chain));
                }
                else
                {
                    ParseBlockElem(child, ctx, itemBlocks, itemRun);
                }
            }
            itemRun.Flush(itemBlocks);
            if (header)
            {
                // A list header has no marker: its blocks sit next to the list
                // and do not consume a number.
                Flush(next);
                output.AddRange(itemBlocks);
                continue;
            }
            firstItem = false;
            string? label = ItemLabel(ctx, styleName, depth, chain);
            current.Items.Add(new ListItem { Blocks = itemBlocks, MarkerLabel = label });
            next = current.Start + (ulong)current.Items.Count;
        }
        Flush(next);
        if (ordered && output.Count != 0)
        {
            ctx.ListCounters[counterKey] = next;
            if (elem.AttrQualified(Ns.Xml, "id") is { } id) ctx.ListIds[id] = next;
        }
        return output;
    }

    /// A list item's composite marker label (`num-prefix`/`num-suffix`/
    /// `display-levels`); null when the default `n.` label is faithful.
    private static string? ItemLabel(OdfCtx ctx, string? styleName, int depth, List<ulong> chain)
    {
        if (styleName is not { } name || ctx.Styles.Levels(name) is not { } levels) return null;
        depth = Math.Min(depth, OdfStyles.LevelCount - 1);
        var lvl = levels[depth];
        if (!lvl.Marker.Ordered()) return null;
        return Numbering.CompositeLabel(
            lvl.Pattern(depth),
            lvl.Marker,
            chain.Count != 0 ? chain[^1] : 1,
            l => levels[Math.Min(l, OdfStyles.LevelCount - 1)].Marker,
            l => l < chain.Count ? chain[l] : levels[Math.Min(l, OdfStyles.LevelCount - 1)].Start);
    }

    /// ODF heading numbering: the `text:outline-style` level formats with the
    /// heading's `restart-numbering`/`start-value`/`is-list-header` controls.
    /// Advances the outline sequence; null for unnumbered headings.
    private static string? HeadingLabel(XmlElement elem, byte level, OdfCtx ctx)
    {
        if (ctx.Styles.OutlineLevels() is not { } levels) return null;
        int idx = Math.Min(Math.Max(level, (byte)1) - 1, OdfStyles.LevelCount - 1);
        var lvl = levels[idx];
        if (!lvl.Marker.Ordered()) return null;
        // An unnumbered heading displays no number and consumes none.
        if (elem.Attr(Ns.Text, "is-list-header") == "true") return null;
        var values = ctx.HeadingValues;
        var started = ctx.HeadingStarted;
        bool restart = elem.Attr(Ns.Text, "restart-numbering") == "true";
        ulong? explicitStart = OdfStyles.ParseStart(elem.Attr(Ns.Text, "start-value"));
        ulong value = explicitStart
            ?? (started[idx] && !restart ? values[idx] + 1 : lvl.Start);
        values[idx] = value;
        started[idx] = true;
        for (int deeper = idx + 1; deeper < started.Length; deeper++) started[deeper] = false;
        string? label = Numbering.CompositeLabel(
            lvl.Pattern(idx),
            lvl.Marker,
            value,
            l => levels[Math.Min(l, OdfStyles.LevelCount - 1)].Marker,
            l =>
            {
                int i = Math.Min(l, OdfStyles.LevelCount - 1);
                return started[i] ? values[i] : levels[i].Start;
            });
        // Headings have no native numbering in the output, so the default label
        // is rendered too.
        return $"{label ?? lvl.Marker.Label(value)} ";
    }

    /// A paragraph or heading whose paragraph style sets `text:display="none"`.
    private static bool IsParagraphHidden(XmlElement elem, OdfCtx ctx) =>
        ctx.Styles.IsTextHidden("paragraph", elem.Attr(Ns.Text, "style-name"));

    /// Inline content of a paragraph plus block attachments (text boxes) that
    /// were anchored in it.
    private static (List<Inline> Inlines, List<Block> Boxes) ParseInlineContent(XmlElement elem, OdfCtx ctx)
    {
        var baseDelta = ParagraphBase(elem, ctx);
        var inlines = new List<Inline>();
        var boxes = new List<Block>();
        WalkInlines(elem, ctx, baseDelta, inlines, boxes);
        return (inlines, boxes);
    }

    /// The style a paragraph's runs cascade from. An unstyled paragraph still sits
    /// on the family's default style.
    private static StyleDelta ParagraphBase(XmlElement elem, OdfCtx ctx) =>
        ctx.Styles.Delta("paragraph", elem.Attr(Ns.Text, "style-name") ?? "");

    private static void WalkInlines(
        XmlElement elem,
        OdfCtx ctx,
        StyleDelta delta,
        List<Inline> output,
        List<Block> boxes)
    {
        var style = delta.Resolve();
        foreach (var node in elem.Children)
        {
            if (node is XmlText text)
            {
                string cleaned = Text.CollapseWs(Text.CleanText(text.Value));
                if (cleaned.Length != 0) output.Add(new Inline.Text(cleaned, style));
                continue;
            }
            if (node is not XmlElement child) continue;
            if (child.Ns == Ns.Text)
            {
                switch (child.Local)
                {
                    case "span":
                    {
                        if (ctx.OmitHidden && ctx.Styles.IsTextHidden("text", child.Attr(Ns.Text, "style-name")))
                        {
                            if (child.Children.Count > 0) ctx.HiddenTextCount++;
                            continue;
                        }
                        var merged = child.Attr(Ns.Text, "style-name") is { } name
                            ? delta.Merge(ctx.Styles.Delta("text", name))
                            : delta;
                        WalkInlines(child, ctx, merged, output, boxes);
                        continue;
                    }
                    case "a":
                    {
                        string href = child.Attr(Ns.Xlink, "href") ?? "";
                        var content = new List<Inline>();
                        WalkInlines(child, ctx, delta, content, boxes);
                        if (ClassifyHref(href) is { } target && !Inline.AreEmpty(content))
                        {
                            output.Add(new Inline.Link(content, target));
                        }
                        else
                        {
                            output.AddRange(content);
                        }
                        continue;
                    }
                    case "s":
                    {
                        int n = (int)Math.Min(ParseCount(child.Attr(Ns.Text, "c")) ?? 1, 20);
                        output.Add(new Inline.Text(new string(' ', n), Style.Plain));
                        continue;
                    }
                    case "tab":
                        output.Add(new Inline.Text(" ", Style.Plain));
                        continue;
                    case "line-break":
                        output.Add(new Inline.LineBreak());
                        continue;
                    case "bookmark":
                    case "bookmark-start":
                        if (child.Attr(Ns.Text, "name") is { } bookmark)
                        {
                            output.Add(new Inline.Anchor(bookmark));
                        }
                        continue;
                    case "note":
                    {
                        int idx = ctx.Notes.Count;
                        string id = child.Attr(Ns.Text, "id") ?? $"odt{idx}";
                        var kind = child.Attr(Ns.Text, "note-class") == "endnote"
                            ? NoteKind.Endnote
                            : NoteKind.Footnote;
                        List<Block> noteBlocks = child.Find(Ns.Text, "note-body") is { } body
                            ? ParseContainer(body, ctx)
                            : [];
                        ctx.Notes.Add(new Note { Id = id, Kind = kind, Blocks = noteBlocks });
                        output.Add(new Inline.NoteRef(id));
                        continue;
                    }
                    case "annotation":
                    case "tracked-changes":
                        if (child.Local == "tracked-changes") CountDeletions(child, ctx);
                        continue;
                    case "soft-page-break":
                        continue;
                }
            }
            if (child.Is(Ns.Office, "annotation"))
            {
                if (ctx.Options.IncludeComments && TryReadAnnotation(child, ctx) is { } noteId)
                {
                    output.Add(new Inline.NoteRef(noteId));
                }
                continue;
            }
            if (child.Is(Ns.Draw, "frame"))
            {
                WalkFrame(child, ctx, output, boxes);
                continue;
            }
            WalkInlines(child, ctx, delta, output, boxes);
        }
    }

    /// A draw:frame inline in text: an image (resolved into the asset store) or
    /// a text box (attached as blocks after the paragraph).
    public static void WalkFrame(XmlElement frame, OdfCtx ctx, List<Inline> output, List<Block> boxes)
    {
        if (frame.Find(Ns.Draw, "text-box") is { } textBox)
        {
            boxes.AddRange(ParseContainer(textBox, ctx));
            return;
        }
        if (frame.Find(Ns.Draw, "object") is { } obj && FormulaTex(ctx, obj) is { } tex)
        {
            output.Add(new Inline.Math(tex));
            return;
        }
        string alt = frame.FirstDescendant(Ns.SvgCompat, "title")?.Text()
            ?? frame.FirstDescendant(Ns.SvgCompat, "desc")?.Text()
            ?? "";
        alt = Text.CleanText(alt.Trim());
        if (frame.FirstDescendant(Ns.Draw, "image") is { } image)
        {
            string href = image.Attr(Ns.Xlink, "href") ?? "";
            var source = LoadImage(ctx, href);
            if (source is not null || alt.Length != 0)
            {
                output.Add(new Inline.Image(alt, source ?? new ImageSource.Unavailable()));
            }
            return;
        }
        if (alt.Length != 0) output.Add(new Inline.Image(alt, new ImageSource.Unavailable()));
    }

    /// The LaTeX of a `draw:object` holding a formula: MathML inline in the
    /// object, or in the `content.xml` of the object directory it links to.
    /// Null for any other embedded object.
    public static string? FormulaTex(OdfCtx ctx, XmlElement obj)
    {
        if (obj.Find(Ns.MathMl, "math") is { } inlineMath)
        {
            string tex = MathMl.ToTex(inlineMath);
            return tex.Length != 0 ? tex : null;
        }
        string href = obj.Attr(Ns.Xlink, "href") ?? "";
        if (href.Length == 0 || Uris.IsAbsoluteUri(href)) return null;
        Target target;
        try
        {
            target = PathResolver.Resolve("content.xml", $"{href}/content.xml");
        }
        catch (ConvertException e) when (!e.IsFatal)
        {
            Log.Warn($"skipping unresolvable object reference {PathResolver.DebugQuote(href)}: {e.Message}");
            return null;
        }
        if (ctx.Pkg.OptionalXmlPart(target.Path) is not { } tree) return null;
        if (tree.FirstDescendant(Ns.MathMl, "math") is not { } math) return null;
        string linked = MathMl.ToTex(math);
        return linked.Length != 0 ? linked : null;
    }

    /// Failures degrade (log + null) per the unified policy; resource-limit
    /// errors always propagate.
    private static ImageSource? LoadImage(OdfCtx ctx, string href)
    {
        if (href.Length == 0) return null;
        if (Uris.IsAbsoluteUri(href)) return new ImageSource.External(href);
        Target target;
        try
        {
            target = PathResolver.Resolve("content.xml", href);
        }
        catch (ConvertException e) when (!e.IsFatal)
        {
            Log.Warn($"skipping unresolvable image reference {PathResolver.DebugQuote(href)}: {e.Message}");
            return null;
        }
        if (ctx.Pkg.OptionalPart(target.Path) is { } bytes)
        {
            string media = Assets.MediaTypeFor(target.Path);
            var id = ctx.Assets.Add(media, target.Path, bytes);
            return new ImageSource.Asset(id);
        }
        Log.Warn($"image part {target.Path} is missing");
        return null;
    }

    /// ODF hrefs: external URLs, package-relative paths, or `#target` internal
    /// references (with `|outline`-style suffixes on generated links).
    public static LinkTarget? ClassifyHref(string href)
    {
        if (href.Length == 0) return null;
        if (href.StartsWith('#'))
        {
            string fragment = href[1..];
            string target = fragment.Split('|')[0];
            if (target.Length == 0) return null;
            return new LinkTarget.Anchor(PathResolver.DecodeFragment(target));
        }
        return Uris.IsAbsoluteUri(href)
            ? new LinkTarget.External(href)
            : new LinkTarget.Relative(href);
    }

    internal static void CountDeletions(XmlElement trackedChanges, OdfCtx ctx)
    {
        foreach (var child in trackedChanges.ChildElems())
        {
            if (child.Is(Ns.Text, "changed-region"))
            {
                if (child.Find(Ns.Text, "deletion") is not null) ctx.DeletedChangesCount++;
            }
            else if (child.Is(Ns.Text, "deletion"))
            {
                ctx.DeletedChangesCount++;
            }
        }
    }

    internal static string? TryReadAnnotation(XmlElement annotation, OdfCtx ctx)
    {
        string author = "";
        var bodyElems = new List<XmlElement>();
        foreach (var child in annotation.ChildElems())
        {
            if (child.Local == "creator" && (child.Ns == Metadata.Dc || child.Ns == Metadata.OdfMeta))
            {
                string a = Text.CleanText(child.Text()).Trim();
                if (a.Length > 0) author = a;
            }
            else if (child.Is(Ns.Text, "p") || child.Is(Ns.Text, "list"))
            {
                bodyElems.Add(child);
            }
        }
        var blocks = new List<Block>();
        var run = new StyledRun();
        foreach (var be in bodyElems) ParseBlockElem(be, ctx, blocks, run);
        run.Flush(blocks);
        if (blocks.Count == 0) return null;
        if (author.Length > 0 && blocks[0] is Block.Paragraph p)
        {
            var prefixed = new List<Inline>(p.Inlines.Count + 1) { Inline.Plain($"{author}: ") };
            prefixed.AddRange(p.Inlines);
            blocks[0] = new Block.Paragraph(prefixed);
        }
        string id = $"comment:odf:{ctx.Notes.Count}";
        ctx.Notes.Add(new Note { Id = id, Kind = NoteKind.Comment, Blocks = blocks });
        return id;
    }

    private static byte? ParseU8(string? v) =>
        v is { } s && byte.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out byte n)
            ? n
            : null;

    private static ulong? ParseCount(string? v) =>
        v is { } s && ulong.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ulong n)
            ? n
            : null;
}

internal sealed class OdfCtx(OdfStyles styles, Package pkg, AssetSink assets, ConvertOptions? options = null)
{
    public OdfStyles Styles { get; } = styles;
    public Package Pkg { get; } = pkg;
    public AssetSink Assets { get; } = assets;
    public ConvertOptions Options { get; } = options ?? ConvertOptions.Default;

    /// Takes each finished sheet of a spreadsheet as soon as it is built.
    public BlockSink? Sink { get; init; }
    public List<Note> Notes { get; } = [];
    public List<string> Notices { get; } = [];
    public int DeletedChangesCount { get; set; }

    /// Hidden text (`text:display="none"`) left out: the count for the notice.
    public int HiddenTextCount { get; set; }

    /// True when hidden text is omitted: the v3 default; --hidden and --anydoc-compat keep it.
    public bool OmitHidden => !Options.IncludeHidden && Options.EmitHiddenNotice;

    /// Continuation counters per (list style, depth): the next number a
    /// `text:continue-numbering` list resumes at.
    public Dictionary<(string Style, int Depth), ulong> ListCounters { get; } = new();

    /// Next number per list `xml:id`, resolved by `text:continue-list`.
    public Dictionary<string, ulong> ListIds { get; } = new();

    /// Heading numbering state for `text:outline-style`.
    public ulong[] HeadingValues { get; } = new ulong[OdfStyles.LevelCount];
    public bool[] HeadingStarted { get; } = new bool[OdfStyles.LevelCount];
}

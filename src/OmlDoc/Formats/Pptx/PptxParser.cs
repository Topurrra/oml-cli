using System.Globalization;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Pptx;

using Package = OmlDoc.Package.Package;

/// OOXML PresentationML (.pptx / .pptm / .ppsx): slides in sldIdLst order,
/// with the full text cascade - slide -> layout -> master placeholder /
/// txStyles -> presentation defaults. Speaker notes are included (fixed
/// policy), rendered as a quote after each slide's content.
internal static class PptxParser
{
    private const string LayoutRel =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout";
    private const string MasterRel =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster";
    private const string NotesRel =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/notesSlide";
    private const string SlideRel =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide";
    private const string CommentsRel =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/comments";

    /// Namespaces whose markup this frontend understands; mc:Choice branches
    /// requiring anything else fall back to mc:Fallback.
    private static readonly string[] SupportedNs = [Ns.P, Ns.A, Ns.R, Ns.Mc, Ns.A14];

    private sealed class LayoutInfo
    {
        public List<Placeholder> Placeholders { get; set; } = [];
        public string? MasterPath { get; set; }
    }

    private sealed class MasterInfo
    {
        public LevelStyle Title { get; set; } = new();
        public LevelStyle Body { get; set; } = new();
        public LevelStyle Other { get; set; } = new();
        public List<Placeholder> Placeholders { get; set; } = [];
    }

    private sealed class Counter
    {
        public ulong Value;
    }

    private sealed class PhInfo
    {
        public string PhType { get; set; } = "";
        public string? Idx { get; set; }
    }

    private sealed class SlideCtx
    {
        public required Package Pkg { get; init; }
        public required Relationships Rels { get; init; }
        public required string BasePart { get; init; }
        public required AssetSink Assets { get; init; }
        public required LevelStyle DefaultText { get; init; }
        public LayoutInfo? Layout { get; init; }
        public MasterInfo? Master { get; init; }
        public bool Charts { get; init; }

        /// True when shapes marked hidden (`cNvPr hidden="1"`) are left out; HiddenShapes[0] counts them.
        public bool OmitHidden { get; init; }
        public int[] HiddenShapes { get; init; } = new int[1];

        /// Per-text-body list instance ids, unique document-wide.
        public required Counter InstanceCounter { get; init; }

        /// Slide part path -> the slide's start anchor id, for internal
        /// slide-to-slide links.
        public required Dictionary<string, string> SlideAnchors { get; init; }

        /// Slide-to-slide relationships become anchor links to the target
        /// slide's start anchor; everything else classifies as usual.
        public LinkTarget LinkTarget(Relationship rel)
        {
            if (rel.Mode == TargetMode.Internal &&
                TryResolve(BasePart, rel.Target) is { } path &&
                SlideAnchors.TryGetValue(path, out var anchor))
            {
                return new LinkTarget.Anchor(anchor);
            }
            return Fields.ClassifyRelTarget(rel.Mode == TargetMode.External, rel.Target);
        }

        /// Fold the cascade for a paragraph, outermost first.
        public TextProps BaseProps(PhInfo? ph, LevelStyle shapeStyles, int lvl)
        {
            var props = DefaultText.Level(lvl);
            if (Master is { } master)
            {
                var classStyle = ph is null ? master.Other
                    : Cascade.TitleClassOf(ph.PhType) == TitleClass.Title ? master.Title
                    : master.Body;
                props = props.Merge(classStyle.Level(lvl));
                if (ph is not null &&
                    Cascade.MatchPlaceholder(master.Placeholders, ph.PhType, ph.Idx) is { } hit)
                {
                    props = props.Merge(hit.Styles.Level(lvl));
                }
            }
            if (Layout is { } layout && ph is not null &&
                Cascade.MatchPlaceholder(layout.Placeholders, ph.PhType, ph.Idx) is { } layoutHit)
            {
                props = props.Merge(layoutHit.Styles.Level(lvl));
            }
            return props.Merge(shapeStyles.Level(lvl));
        }

        /// Load an internal relationship target's bytes, resolved against this
        /// part. Failures degrade (log + null) per the unified policy;
        /// resource-limit errors always propagate.
        public (string Path, byte[] Bytes)? RelPart(string relId) =>
            Relationships.RelTargetBytes(Pkg, Rels, BasePart, relId);
    }

    public static Document Parse(byte[] bytes, Package? existingZip = null, ConvertOptions? options = null)
    {
        var opts = options ?? ConvertOptions.Default;
        Package pkg;
        if (existingZip is not null)
        {
            pkg = existingZip;
        }
        else
        {
            try
            {
                pkg = Package.Open(bytes);
            }
            catch (ConvertException e)
            {
                throw Package.ProbeOle(bytes) ?? e;
            }
        }

        using (pkg)
        {
            var meta = Metadata.ReadOoxmlCore(pkg);
            // OPC part discovery: the presentation part comes from the
            // package-level officeDocument relationship, with the conventional
            // path as fallback.
            var rootRels = Relationships.ReadRels(pkg, "_rels/.rels");
            string presPart = "ppt/presentation.xml";
            if (rootRels.FirstOfType(RelType.OfficeDocument) is { } presRel &&
                TryResolve("", presRel.Target) is { } resolved)
            {
                presPart = resolved;
            }
            var pres = pkg.RequiredXmlPart(presPart);
            var presRels = Relationships.ReadRels(pkg, Relationships.RelsPartFor(presPart));

            var defaultText = Cascade.ParseLevelStyles(pres.FirstDescendant(Ns.P, "defaultTextStyle"));

            var slidePaths = new List<string>();
            if (pres.FirstDescendant(Ns.P, "sldIdLst") is { } list)
            {
                foreach (var s in list.FindAll(Ns.P, "sldId"))
                {
                    if (s.AttrQualified(Ns.R, "id") is { } rid &&
                        presRels.InternalTarget(rid) is { } target &&
                        TryResolve(presPart, target) is { } path)
                    {
                        slidePaths.Add(path);
                    }
                }
            }
            if (slidePaths.Count == 0)
                throw ConvertException.MalformedPart(presPart, "presentation has no slide list");

            var assets = new AssetSink();
            var layouts = new Dictionary<string, LayoutInfo>(StringComparer.Ordinal);
            var masters = new Dictionary<string, MasterInfo>(StringComparer.Ordinal);
            var blocks = new List<Block>();
            var docNotes = new List<Note>();
            var commentAuthors = opts.IncludeComments ? ReadCommentAuthors(pkg) : [];
            int failed = 0;
            int hiddenSlides = 0;
            var instanceCounter = new Counter();

            // Every slide has a start anchor id so internal slide-to-slide
            // links resolve after concatenation; the anchor node is emitted
            // only on slides some link actually targets.
            var slideAnchors = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < slidePaths.Count; i++)
                slideAnchors[slidePaths[i]] = $"slide-{i + 1}";

            var allRels = new List<Relationships>(slidePaths.Count);
            foreach (var p in slidePaths)
                allRels.Add(Relationships.ReadRels(pkg, Relationships.RelsPartFor(p)));

            var targeted = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < slidePaths.Count; i++)
            {
                foreach (var (_, r) in allRels[i].Iter())
                {
                    if (r.RelType != SlideRel || r.Mode != TargetMode.Internal) continue;
                    if (TryResolve(slidePaths[i], r.Target) is { } t && slideAnchors.ContainsKey(t))
                        targeted.Add(t);
                }
            }

            bool checkHidden = opts.IncludeHidden || opts.EmitHiddenNotice;
            var hiddenShapes = new int[1];
            for (int slideIndex = 0; slideIndex < slidePaths.Count; slideIndex++)
            {
                string slidePath = slidePaths[slideIndex];
                var tree = pkg.OptionalXmlPart(slidePath);
                if (tree is null)
                {
                    Log.Warn($"skipping unusable slide {slidePath}");
                    failed++;
                    continue;
                }
                var sldElem = tree.Find(Ns.P, "sld");
                var spTree = sldElem?.Find(Ns.P, "cSld")?.Find(Ns.P, "spTree");
                if (spTree is null)
                {
                    Log.Warn($"skipping slide {slidePath}: no shape tree");
                    failed++;
                    continue;
                }
                bool isHidden = checkHidden && sldElem?.AttrUnqualified("show") is "0" or "false";
                if (isHidden && !opts.IncludeHidden)
                {
                    hiddenSlides++;
                    continue;
                }

                var slideRels = allRels[slideIndex];

                var layoutPath = RelTargetOfType(slideRels, slidePath, LayoutRel);
                if (layoutPath is not null && !layouts.ContainsKey(layoutPath))
                {
                    var info = LoadLayout(pkg, layoutPath);
                    if (info.MasterPath is { } mp && !masters.ContainsKey(mp))
                        masters[mp] = LoadMaster(pkg, mp);
                    layouts[layoutPath] = info;
                }
                var layout = layoutPath is null ? null : layouts.GetValueOrDefault(layoutPath);
                var master = layout?.MasterPath is null ? null : masters.GetValueOrDefault(layout.MasterPath);

                var ctx = new SlideCtx
                {
                    Pkg = pkg,
                    Rels = slideRels,
                    BasePart = slidePath,
                    Assets = assets,
                    DefaultText = defaultText,
                    Layout = layout,
                    Master = master,
                    Charts = opts.Charts,
                    OmitHidden = !opts.IncludeHidden && opts.EmitHiddenNotice,
                    HiddenShapes = hiddenShapes,
                    InstanceCounter = instanceCounter,
                    SlideAnchors = slideAnchors,
                };
                int slideFirst = blocks.Count;
                if (targeted.Contains(slidePath) && slideAnchors.TryGetValue(slidePath, out var anchor))
                    blocks.Add(new Block.Paragraph([new Inline.Anchor(anchor)]));
                if (isHidden)
                    blocks.Add(new Block.Paragraph([new Inline.Text("(Hidden slide)", new Style(false, true, false, false))]));
                int slideBlocksStart = blocks.Count;
                List<int>? shapeStarts = opts.Provenance ? new List<int>() : null;
                ParseShapes(spTree, ctx, blocks, shapeStarts);
                if (shapeStarts is not null)
                    StampSlide(blocks, slideBlocksStart, shapeStarts, slidePath, slideIndex + 1);

                // Speaker notes, set off as a quote (fixed policy: included).
                if (RelTargetOfType(slideRels, slidePath, NotesRel) is { } notesPath &&
                    pkg.OptionalXmlPart(notesPath) is { } notesTree)
                {
                    var notesRels = Relationships.ReadRels(pkg, Relationships.RelsPartFor(notesPath));
                    var notesCtx = new SlideCtx
                    {
                        Pkg = pkg,
                        Rels = notesRels,
                        BasePart = notesPath,
                        Assets = assets,
                        DefaultText = defaultText,
                        Layout = null,
                        Master = null,
                        InstanceCounter = instanceCounter,
                        SlideAnchors = slideAnchors,
                    };
                    var notesBlocks = new List<Block>();
                    foreach (var sp in notesTree.Descendants(Ns.P, "sp"))
                    {
                        // Keep note text bodies (real producers use a body
                        // placeholder; LibreOffice writes plain text boxes) but
                        // skip the slide-image and chrome placeholders.
                        if (PlaceholderType(sp) is "sldImg" or "sldNum" or "hdr" or "ftr" or "dt")
                            continue;
                        if (sp.Find(Ns.P, "txBody") is { } tx)
                            ParseTextBody(tx, notesCtx, null, notesBlocks);
                    }
                    if (notesBlocks.Count != 0)
                    {
                        var quote = new Block.BlockQuote(notesBlocks);
                        if (opts.Provenance)
                            quote.Source = new Provenance { Part = notesPath, Page = slideIndex + 1 };
                        blocks.Add(quote);
                    }
                }

                if (opts.IncludeComments &&
                    RelTargetOfType(slideRels, slidePath, CommentsRel) is { } cmPath &&
                    pkg.OptionalXmlPart(cmPath) is { } cmTree)
                {
                    AppendSlideComments(cmTree, slideIndex + 1, commentAuthors, blocks, docNotes);
                }
                if (opts.Provenance)
                {
                    for (int b = slideFirst; b < blocks.Count; b++)
                        blocks[b].Source ??= new Provenance { Part = slidePath, Page = slideIndex + 1 };
                }
            }
            if (failed == slidePaths.Count)
                throw ConvertException.Malformed("no slide in the presentation could be read");

            var doc = new Document { Metadata = meta, Blocks = blocks, Notes = docNotes, Assets = assets.Assets };
            if (hiddenSlides > 0 && !opts.IncludeHidden && opts.EmitHiddenNotice)
            {
                doc.Notices.Add($"{hiddenSlides} hidden slide(s) omitted; pass --hidden to include.");
            }
            if (hiddenShapes[0] > 0)
            {
                doc.Notices.Add($"{hiddenShapes[0]} hidden shape(s) omitted; pass --hidden to include.");
            }
            return doc;
        }
    }

    private static Dictionary<string, string> ReadCommentAuthors(Package pkg)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!pkg.HasPart("ppt/commentAuthors.xml")) return map;
        var root = pkg.OptionalXmlPart("ppt/commentAuthors.xml");
        if (root is null) return map;
        foreach (var author in root.Descendants(Ns.P, "cmAuthor"))
        {
            if (author.AttrUnqualified("id") is { } id && author.AttrUnqualified("name") is { } name)
            {
                string cleaned = Text.CleanText(name).Trim();
                if (cleaned.Length > 0) map[id] = cleaned;
            }
        }
        return map;
    }

    private static void AppendSlideComments(
        XmlElement cmTree,
        int slideNumber,
        Dictionary<string, string> authors,
        List<Block> blocks,
        List<Note> docNotes)
    {
        var refs = new List<Inline>();
        int idx = 0;
        foreach (var cm in cmTree.Descendants(Ns.P, "cm"))
        {
            string? text = cm.Find(Ns.P, "text")?.Text();
            if (string.IsNullOrWhiteSpace(text)) continue;
            string cleaned = Text.CleanText(text).Trim();
            if (cleaned.Length == 0) continue;
            string? authorId = cm.AttrUnqualified("authorId");
            string author = authorId is not null && authors.TryGetValue(authorId, out var a) ? a : "";
            string label = author.Length > 0 ? $"Slide {slideNumber} ({author}): {cleaned}" : $"Slide {slideNumber}: {cleaned}";
            string noteId = $"comment:pptx:{slideNumber}:{idx++}";
            docNotes.Add(new Note
            {
                Id = noteId,
                Kind = NoteKind.Comment,
                Blocks = [new Block.Paragraph([Inline.Plain(label)])],
            });
            refs.Add(new Inline.NoteRef(noteId));
        }
        if (refs.Count > 0)
        {
            blocks.Add(new Block.Paragraph(refs));
        }
    }

    private static string? TryResolve(string basePart, string reference)
    {
        try
        {
            return PathResolver.Resolve(basePart, reference).Path;
        }
        catch (ConvertException)
        {
            return null;
        }
    }

    private static string? RelTargetOfType(Relationships rels, string basePart, string relType) =>
        // FirstOfType picks the lowest id, so duplicate relationships resolve
        // deterministically.
        rels.FirstOfType(relType) is { } rel ? TryResolve(basePart, rel.Target) : null;

    private static LayoutInfo LoadLayout(Package pkg, string layoutPath)
    {
        var placeholders = pkg.OptionalXmlPart(layoutPath)?.FirstDescendant(Ns.P, "spTree") is { } spTree
            ? Cascade.CollectPlaceholders(spTree)
            : [];
        var rels = Relationships.ReadRels(pkg, Relationships.RelsPartFor(layoutPath));
        return new LayoutInfo
        {
            Placeholders = placeholders,
            MasterPath = RelTargetOfType(rels, layoutPath, MasterRel),
        };
    }

    private static MasterInfo LoadMaster(Package pkg, string masterPath)
    {
        var info = new MasterInfo();
        if (pkg.OptionalXmlPart(masterPath) is { } tree)
        {
            if (tree.FirstDescendant(Ns.P, "txStyles") is { } txStyles)
            {
                info.Title = Cascade.ParseLevelStyles(txStyles.Find(Ns.P, "titleStyle"));
                info.Body = Cascade.ParseLevelStyles(txStyles.Find(Ns.P, "bodyStyle"));
                info.Other = Cascade.ParseLevelStyles(txStyles.Find(Ns.P, "otherStyle"));
            }
            if (tree.FirstDescendant(Ns.P, "spTree") is { } spTree)
                info.Placeholders = Cascade.CollectPlaceholders(spTree);
        }
        return info;
    }

    private static string? PlaceholderType(XmlElement sp) =>
        sp.FirstDescendant(Ns.P, "ph") is { } ph ? ph.Attr(Ns.P, "type") ?? "body" : null;

    /// Provenance only: blocks[start..] belong to the slide; shapeStarts[i] is the block count
    /// before the i-th child element of the shape tree was parsed.
    private static void StampSlide(List<Block> blocks, int start, List<int> shapeStarts, string part, int page)
    {
        int s = start;
        for (; s < blocks.Count && (shapeStarts.Count == 0 || s < shapeStarts[0]); s++)
            blocks[s].Source = new Provenance { Part = part, Page = page };
        for (int i = 0; i < shapeStarts.Count; i++)
        {
            int end = i + 1 < shapeStarts.Count ? shapeStarts[i + 1] : blocks.Count;
            for (int b = shapeStarts[i]; b < end; b++)
                blocks[b].Source = new Provenance { Part = part, Page = page, Index = i };
        }
    }

    /// A shape whose non-visual properties (`p:nvSpPr/p:cNvPr` and its siblings) say hidden="1".
    private static bool IsHiddenShape(XmlElement shape)
    {
        foreach (var nv in shape.ChildElems())
        {
            return nv.Ns == Ns.P && nv.Find(Ns.P, "cNvPr")?.AttrUnqualified("hidden") is "1" or "true";
        }
        return false;
    }

    private static void ParseShapes(XmlElement parent, SlideCtx ctx, List<Block> blocks, List<int>? shapeStarts = null)
    {
        foreach (var child in parent.ChildElems())
        {
            shapeStarts?.Add(blocks.Count);
            if (child.Is(Ns.Mc, "AlternateContent"))
            {
                if (Mc.AlternateBranch(child, SupportedNs) is { } branch)
                    ParseShapes(branch, ctx, blocks);
                continue;
            }
            if (child.Ns != Ns.P) continue;
            if (ctx.OmitHidden && child.Local is "sp" or "cxnSp" or "grpSp" or "graphicFrame" or "pic" && IsHiddenShape(child))
            {
                Interlocked.Increment(ref ctx.HiddenShapes[0]);
                continue;
            }
            switch (child.Local)
            {
                // Connector shapes carry the same p:txBody as plain shapes.
                case "sp" or "cxnSp":
                    ParseShape(child, ctx, blocks);
                    break;
                case "grpSp":
                    ParseShapes(child, ctx, blocks);
                    break;
                case "graphicFrame":
                    ParseGraphicFrame(child, ctx, blocks);
                    break;
                case "pic":
                {
                    string descr = child.FirstDescendant(Ns.P, "cNvPr")?.Attr(Ns.P, "descr") is { } d
                        ? Text.CleanText(d)
                        : "";
                    var rid = child.FirstDescendant(Ns.A, "blip") is { } blip
                        ? blip.AttrQualified(Ns.R, "embed") ?? blip.AttrQualified(Ns.R, "link")
                        : null;
                    // External-mode targets (r:link) become external image
                    // sources; embedded targets are retained as assets.
                    var source = rid is null
                        ? null
                        : Assets.RelImageSource(ctx.Pkg, ctx.Rels, ctx.BasePart, ctx.Assets, rid);
                    if (source is not null || descr.Trim().Length != 0)
                    {
                        blocks.Add(new Block.Paragraph([
                            new Inline.Image(descr, source ?? new ImageSource.Unavailable()),
                        ]));
                    }
                    break;
                }
            }
        }
    }

    private static void ParseShape(XmlElement sp, SlideCtx ctx, List<Block> blocks)
    {
        var ph = sp.FirstDescendant(Ns.P, "ph") is { } p
            ? new PhInfo { PhType = p.Attr(Ns.P, "type") ?? "body", Idx = p.Attr(Ns.P, "idx") }
            : null;
        if (ph is not null && ph.PhType is "sldNum" or "dt" or "ftr") return;
        if (sp.Find(Ns.P, "txBody") is not { } tx) return;
        // Titles get heading semantics but keep their shape-order position.
        if (ph is not null && Cascade.TitleClassOf(ph.PhType) == TitleClass.Title)
            PushTitleHeading(tx, ctx, ph, blocks);
        else
            ParseTextBody(tx, ctx, ph, blocks);
    }

    /// Collapse a title placeholder's paragraphs into one slide heading. Runs
    /// resolve through the full cascade like body text.
    private static void PushTitleHeading(XmlElement tx, SlideCtx ctx, PhInfo? ph, List<Block> blocks)
    {
        var shapeStyles = Cascade.ParseLevelStyles(tx.Find(Ns.A, "lstStyle"));
        var inlines = new List<Inline>();
        foreach (var p in tx.FindAll(Ns.A, "p"))
        {
            var ppr = p.Find(Ns.A, "pPr");
            int lvl = ParseLevel(ppr?.Attr(Ns.A, "lvl"));
            var props = ctx.BaseProps(ph, shapeStyles, lvl);
            if (ppr is not null) props = props.Merge(Cascade.ParagraphProps(ppr));
            var baseStyle = props.Delta.Resolve();
            var para = ParseParaInlines(p, ctx, baseStyle);
            if (Inline.AreEmpty(para)) continue;
            Delta.RebaseEmphasis(para, baseStyle);
            if (inlines.Count != 0) inlines.Add(new Inline.LineBreak());
            inlines.AddRange(para);
        }
        if (!Inline.AreEmpty(inlines))
        {
            string anchor = Inline.ToPlainText(inlines);
            blocks.Add(new Block.Heading(2, anchor, inlines));
        }
    }

    private static void ParseTextBody(XmlElement tx, SlideCtx ctx, PhInfo? ph, List<Block> blocks)
    {
        var shapeStyles = Cascade.ParseLevelStyles(tx.Find(Ns.A, "lstStyle"));
        ulong instance = ++ctx.InstanceCounter.Value;
        var counters = new ulong[Cascade.Levels];
        var started = new bool[Cascade.Levels];
        var listRun = new List<ListEntry>();

        foreach (var p in tx.FindAll(Ns.A, "p"))
        {
            var ppr = p.Find(Ns.A, "pPr");
            int lvl = ParseLevel(ppr?.Attr(Ns.A, "lvl"));
            var props = ctx.BaseProps(ph, shapeStyles, lvl);
            if (ppr is not null) props = props.Merge(Cascade.ParagraphProps(ppr));
            var baseStyle = props.Delta.Resolve();
            var inlines = ParseParaInlines(p, ctx, baseStyle);
            if (Inline.AreEmpty(inlines))
            {
                ListAssembler.FlushList(blocks, listRun);
                continue;
            }
            switch (props.Bullet)
            {
                case Bullet.AutoNum auto:
                {
                    int lvlIdx = Math.Min(lvl, Cascade.Levels - 1);
                    ulong number;
                    if (started[lvlIdx])
                    {
                        number = counters[lvlIdx] == ulong.MaxValue ? ulong.MaxValue : counters[lvlIdx] + 1;
                    }
                    else
                    {
                        started[lvlIdx] = true;
                        number = auto.Start;
                    }
                    counters[lvlIdx] = number;
                    for (int deeper = lvlIdx + 1; deeper < Cascade.Levels; deeper++)
                        started[deeper] = false;
                    listRun.Add(new ListEntry
                    {
                        Level = lvl,
                        Key = new ListKey(instance, auto.Marker),
                        Number = number,
                        Label = auto.Wrap.Label(auto.Marker, number),
                        Blocks = [new Block.Paragraph(inlines)],
                    });
                    break;
                }
                case Bullet.CharBullet:
                    listRun.Add(new ListEntry
                    {
                        Level = lvl,
                        Key = new ListKey(instance, MarkerKind.Bullet),
                        Number = 0,
                        Label = null,
                        Blocks = [new Block.Paragraph(inlines)],
                    });
                    break;
                default:
                    ListAssembler.FlushList(blocks, listRun);
                    if (MathUtil.MathLines(inlines) is { } lines)
                        blocks.AddRange(lines.Select(t => (Block)new Block.Math(t)));
                    else
                        blocks.Add(new Block.Paragraph(inlines));
                    break;
            }
        }
        ListAssembler.FlushList(blocks, listRun);
    }

    private static List<Inline> ParseParaInlines(XmlElement p, SlideCtx ctx, Style baseStyle)
    {
        var outp = new List<Inline>();
        AddParaInlines(p, ctx, baseStyle, outp);
        return outp;
    }

    private static void AddParaInlines(XmlElement p, SlideCtx ctx, Style baseStyle, List<Inline> outp)
    {
        foreach (var child in p.ChildElems())
        {
            // PowerPoint stores equations as a14:m inside mc:AlternateContent/Choice (the Fallback is a picture).
            if (child.Is(Ns.Mc, "AlternateContent"))
            {
                if (Mc.AlternateBranch(child, SupportedNs) is { } branch)
                    AddParaInlines(branch, ctx, baseStyle, outp);
                continue;
            }
            if (child.Is(Ns.A14, "m"))
            {
                var para = child.Find(Ns.M, "oMathPara") ?? child;
                var texs = Omml.OmathParaToTex(para);
                for (int i = 0; i < texs.Count; i++)
                {
                    if (i > 0) outp.Add(new Inline.LineBreak());
                    outp.Add(new Inline.Math(texs[i]));
                }
                continue;
            }
            if (child.Ns != Ns.A) continue;
            switch (child.Local)
            {
                case "r" or "fld":
                {
                    var rpr = child.Find(Ns.A, "rPr");
                    string text = Text.CleanText(child.Find(Ns.A, "t")?.Text() ?? "");
                    if (text.Length == 0) continue;
                    var style = rpr is null ? baseStyle : Cascade.RprDelta(rpr).Apply(baseStyle);
                    Inline inline = new Inline.Text(text, style);
                    var target = rpr?.Find(Ns.A, "hlinkClick")?.AttrQualified(Ns.R, "id") is { } rid &&
                                 ctx.Rels.Get(rid) is { } rel
                        ? ctx.LinkTarget(rel)
                        : null;
                    outp.Add(target is null ? inline : new Inline.Link([inline], target));
                    break;
                }
                case "br":
                    outp.Add(new Inline.LineBreak());
                    break;
            }
        }
    }

    private static void ParseGraphicFrame(XmlElement frame, SlideCtx ctx, List<Block> blocks)
    {
        if (frame.FirstDescendant(Ns.A, "tbl") is { } tbl)
        {
            ParseTable(tbl, ctx, blocks);
            return;
        }
        // Embedded OLE objects: retain identity, media type, and payload.
        if (frame.FirstDescendant(Ns.P, "oleObj") is { } ole)
        {
            string progId = ole.Attr(Ns.P, "progId") ?? "object";
            string name = (ole.Attr(Ns.P, "name") ?? "").Trim();
            string alt = name.Length == 0 ? $"Embedded object: {progId}" : name;
            ImageSource? source = null;
            if (ole.AttrQualified(Ns.R, "id") is { } rid && ctx.RelPart(rid) is { } target)
                source = new ImageSource.Asset(
                    ctx.Assets.Add("application/vnd.ms-ole-object", target.Path, target.Bytes));
            blocks.Add(new Block.Paragraph([new Inline.Image(alt, source ?? new ImageSource.Unavailable())]));
            return;
        }
        if (frame.FirstDescendant(Ns.Chart, "chart") is { } chartRef &&
            chartRef.AttrQualified(Ns.R, "id") is { } chartRid &&
            ctx.RelPart(chartRid) is { } chartPart)
        {
            try
            {
                var chartRoot = XmlParser.ParseXml(chartPart.Bytes);
                blocks.AddRange(ctx.Charts ? ChartExtractor.Blocks(chartRoot) : DrawingML.ChartBlocks(chartRoot));
            }
            catch (ConvertException e) when (!e.IsFatal)
            {
                Log.Warn($"skipping corrupt chart part {chartPart.Path}: {e.Message}");
            }
            return;
        }
        if (frame.FirstDescendant(Ns.Dgm, "relIds") is { } relIds &&
            relIds.AttrQualified(Ns.R, "dm") is { } dmRid &&
            ctx.RelPart(dmRid) is { } dgmPart)
        {
            try
            {
                blocks.AddRange(DrawingML.DiagramBlocks(XmlParser.ParseXml(dgmPart.Bytes)));
            }
            catch (ConvertException e) when (!e.IsFatal)
            {
                Log.Warn($"skipping corrupt diagram part {dgmPart.Path}: {e.Message}");
            }
        }
    }

    /// DrawingML slide table: origins carry gridSpan/rowSpan; merged
    /// continuation cells (hMerge/vMerge) consume covered positions.
    private static void ParseTable(XmlElement tbl, SlideCtx ctx, List<Block> blocks)
    {
        int headerRows = tbl.Find(Ns.A, "tblPr")?.Attr(Ns.A, "firstRow") is "1" or "true" ? 1 : 0;
        var builder = new GridBuilder();
        foreach (var tr in tbl.FindAll(Ns.A, "tr"))
        {
            builder.NextRow();
            foreach (var tc in tr.FindAll(Ns.A, "tc"))
            {
                bool merged = tc.Attr(Ns.A, "hMerge") is "1" or "true" ||
                              tc.Attr(Ns.A, "vMerge") is "1" or "true";
                if (merged)
                {
                    builder.Covered();
                    continue;
                }
                uint colSpan = Math.Max(ParseU32(tc.Attr(Ns.A, "gridSpan")), 1u);
                uint rowSpan = Math.Max(ParseU32(tc.Attr(Ns.A, "rowSpan")), 1u);
                var cellBlocks = new List<Block>();
                if (tc.Find(Ns.A, "txBody") is { } tx)
                    ParseTextBody(tx, ctx, null, cellBlocks);
                builder.Place(Cell.Spanning(cellBlocks, colSpan, rowSpan));
            }
        }
        var table = builder.Finish(TableKind.Data);
        if (table.Grid.Count == 0) return;
        table.HeaderRows = Header.ResolveHeaderRows(table, headerRows);
        blocks.Add(new Block.TableBlock(table));
    }

    private static int ParseLevel(string? v)
    {
        if (v is null) return 0;
        var s = v.StartsWith('+') ? v[1..] : v;
        return ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? (int)Math.Min(n, int.MaxValue)
            : 0;
    }

    private static uint ParseU32(string? v)
    {
        if (v is null) return 1;
        var s = v.StartsWith('+') ? v[1..] : v;
        return uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 1;
    }
}

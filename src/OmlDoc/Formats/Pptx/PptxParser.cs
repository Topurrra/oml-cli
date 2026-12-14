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
internal static partial class PptxParser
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

    public static Document Parse(
        byte[] bytes, Package? existingZip = null, ConvertOptions? options = null, BlockSink? sink = null)
    {
        var opts = options ?? ConvertOptions.Default;
        var pkg = existingZip ?? Package.OpenDocument(bytes);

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

            var slidePaths = ReadSlidePaths(pres, presRels, presPart);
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

            var targeted = SlidesTargetedByLinks(slidePaths, allRels, slideAnchors);

            bool checkHidden = opts.IncludeHidden || opts.EmitHiddenNotice;
            var hiddenShapes = new int[1];
            sink?.Begin(meta);
            int released = 0; // blocks the sink has written for good, dropped from the list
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

                var (layout, master) = ResolveLayout(pkg, slideRels, slidePath, layouts, masters);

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
                    blocks.Add(new Block.Paragraph(
                        [new Inline.Text("(Hidden slide)", new Style(false, true, false, false))]));
                int slideBlocksStart = blocks.Count;
                List<int>? shapeStarts = opts.Provenance ? new List<int>() : null;
                ParseShapes(spTree, ctx, blocks, shapeStarts);
                if (shapeStarts is not null)
                    StampSlide(blocks, slideBlocksStart, shapeStarts, slidePath, slideIndex + 1);

                AppendNotesOfSlide(ctx, slideRels, slidePath, opts.Provenance ? slideIndex + 1 : null, blocks);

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
                // Blocks are only appended and the slide's are all in place: they will not change again.
                if (sink is not null)
                {
                    sink.Commit(blocks, blocks.Count);
                    released = sink.Release(blocks, released);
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

    /// The slide's layout and master, loaded once and cached by part path.
    private static (LayoutInfo? Layout, MasterInfo? Master) ResolveLayout(
        Package pkg, Relationships slideRels, string slidePath,
        Dictionary<string, LayoutInfo> layouts, Dictionary<string, MasterInfo> masters)
    {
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
        return (layout, master);
    }

    /// Speaker notes, set off as a quote (fixed policy: included).
    private static void AppendNotesOfSlide(
        SlideCtx slideCtx, Relationships slideRels, string slidePath, int? slideNumber, List<Block> blocks)
    {
        if (RelTargetOfType(slideRels, slidePath, NotesRel) is not { } notesPath ||
            slideCtx.Pkg.OptionalXmlPart(notesPath) is not { } notesTree)
            return;
        var notesCtx = new SlideCtx
        {
            Pkg = slideCtx.Pkg,
            Rels = Relationships.ReadRels(slideCtx.Pkg, Relationships.RelsPartFor(notesPath)),
            BasePart = notesPath,
            Assets = slideCtx.Assets,
            DefaultText = slideCtx.DefaultText,
            Layout = null,
            Master = null,
            InstanceCounter = slideCtx.InstanceCounter,
            SlideAnchors = slideCtx.SlideAnchors,
        };
        AppendSpeakerNotes(notesTree, notesCtx, slideNumber, blocks);
    }

    private static List<string> ReadSlidePaths(XmlElement pres, Relationships presRels, string presPart)
    {
        var slidePaths = new List<string>();
        if (pres.FirstDescendant(Ns.P, "sldIdLst") is not { } list) return slidePaths;
        foreach (var s in list.FindAll(Ns.P, "sldId"))
        {
            if (s.AttrQualified(Ns.R, "id") is { } rid &&
                presRels.InternalTarget(rid) is { } target &&
                TryResolve(presPart, target) is { } path)
            {
                slidePaths.Add(path);
            }
        }
        return slidePaths;
    }

    /// Slides that another slide links to: only these get an anchor node.
    private static HashSet<string> SlidesTargetedByLinks(
        List<string> slidePaths, List<Relationships> allRels, Dictionary<string, string> slideAnchors)
    {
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
        return targeted;
    }

    /// Adds the notes page's text as one quote block; `page` is set only when provenance is on.
    private static void AppendSpeakerNotes(XmlElement notesTree, SlideCtx notesCtx, int? page, List<Block> blocks)
    {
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
        if (notesBlocks.Count == 0) return;
        var quote = new Block.BlockQuote(notesBlocks);
        if (page is { } p)
            quote.Source = new Provenance { Part = notesCtx.BasePart, Page = p };
        blocks.Add(quote);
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
            string label = author.Length > 0
                ? $"Slide {slideNumber} ({author}): {cleaned}"
                : $"Slide {slideNumber}: {cleaned}";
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
}

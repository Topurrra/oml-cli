using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Docx;

using Package = OmlDoc.Package.Package;

/// OOXML WordprocessingML (.docx / .docm).
///
/// Resolution pipeline: package parts -> style/numbering models ->
/// spec-order property resolution -> document model.
internal static class DocxParser
{
    private const string CommentsRel =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/comments";
    private const string HeaderRel =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/header";
    private const string FooterRel =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/footer";

    public static Document Parse(
        byte[] bytes, Package? existingZip = null, ConvertOptions? options = null, BlockSink? sink = null)
    {
        var opts = options ?? ConvertOptions.Default;
        var pkg = existingZip ?? Package.OpenDocument(bytes);

        using (pkg)
        {
            var meta = Metadata.ReadOoxmlCore(pkg);
            // OPC part discovery: the main part comes from the package-level
            // officeDocument relationship; its own parts (styles, numbering,
            // notes) from the main part's typed relationships. Conventional
            // paths are the fallback for packages with missing or unusable rels.
            string mainPart = ResolveMainPart(pkg);
            var docRels = Relationships.ReadRels(pkg, Relationships.RelsPartFor(mainPart));

            var stylesPart = TypedPartPath(docRels, mainPart, RelType.Styles, "styles.xml");
            var styles = Styles.ParseOpt(pkg.OptionalXmlPart(stylesPart)?.Find(Ns.W, "styles"));

            var numberingPart = TypedPartPath(docRels, mainPart, RelType.Numbering, "numbering.xml");
            var numbering = pkg.OptionalXmlPart(numberingPart)?.Find(Ns.W, "numbering") is { } numberingRoot
                ? Numbering.Parse(numberingRoot, styles.DirectNumId)
                : new Numbering();

            var mainBytes = pkg.RequiredPart(mainPart);
            pkg.ReleasePart(mainPart);

            var commentIds = opts.IncludeComments ? new HashSet<string>(StringComparer.Ordinal) : null;
            var notes = new List<Note>();
            var baseCtx = new Ctx
            {
                Pkg = pkg,
                Rels = docRels,
                BasePart = mainPart,
                Styles = styles,
                Numbering = numbering,
                Counters = new Counters(),
                Assets = new AssetSink(),
                Options = opts,
                CommentIds = commentIds,
            };

            if (opts.IncludeComments) AppendComments(pkg, docRels, mainPart, baseCtx, commentIds!, notes);

            sink?.Begin(meta);
            var committer = sink is null ? null : new BodyCommitter(sink, opts.Provenance, mainPart);
            var blocks = DocxFast.ParseDocumentBody(mainBytes, mainPart, baseCtx, committer);
            if (opts.Provenance) ProvenanceFill.Ordinals(blocks, mainPart, committer?.Stamped ?? 0);

            AppendFootnotesAndEndnotes(pkg, docRels, mainPart, baseCtx, notes);

            List<Block> headersAndFooters = opts.IncludeHeadersAndFooters
                ? ReadHeadersAndFooters(pkg, docRels, mainPart, baseCtx, opts)
                : [];

            var doc = new Document
            {
                Metadata = meta,
                Blocks = blocks,
                HeadersAndFooters = headersAndFooters,
                Notes = notes,
                Assets = baseCtx.Assets.Assets,
            };
            if (opts.EmitDeletedChangeNotice && baseCtx.DeletedChangesCount > 0)
            {
                doc.Notices.Add($"{baseCtx.DeletedChangesCount} deleted tracked change(s) omitted.");
            }
            if (baseCtx.OmitHidden && baseCtx.HiddenRuns[0] > 0)
            {
                doc.Notices.Add($"{baseCtx.HiddenRuns[0]} hidden text run(s) omitted; pass --hidden to include.");
            }
            return doc;
        }
    }

    /// The main part comes from the package-level officeDocument relationship; the conventional path is the fallback
    /// for packages with missing or unusable rels.
    private static string ResolveMainPart(Package pkg)
    {
        var rootRels = Relationships.ReadRels(pkg, "_rels/.rels");
        if (rootRels.FirstOfType(RelType.OfficeDocument) is not { } mainRel) return "word/document.xml";
        try
        {
            return PathResolver.Resolve("", mainRel.Target).Path;
        }
        catch (ConvertException)
        {
            return "word/document.xml";
        }
    }

    /// Comments become notes; `commentIds` collects the ids the body's comment anchors may link to.
    private static void AppendComments(
        Package pkg, Relationships docRels, string mainPart, Ctx baseCtx, HashSet<string> commentIds, List<Note> notes)
    {
        if (docRels.FirstOfType(CommentsRel) is not { } cmRel ||
            TryResolve(mainPart, cmRel.Target) is not { } commentsPart ||
            pkg.OptionalXmlPart(commentsPart)?.Find(Ns.W, "comments") is not { } commentsRoot)
        {
            return;
        }
        var cmRels = Relationships.ReadRels(pkg, Relationships.RelsPartFor(commentsPart));
        var cmCtx = baseCtx.ForPart(cmRels, commentsPart);
        foreach (var cm in commentsRoot.FindAll(Ns.W, "comment"))
        {
            if (cm.Attr(Ns.W, "id") is not { } id) continue;
            var cmBlocks = Content.ParseBlocks(cm, cmCtx);
            if (cmBlocks.Count == 0) continue;
            string author = cm.Attr(Ns.W, "author") is { } rawAuth ? Text.CleanText(rawAuth).Trim() : "";
            if (author.Length > 0 && cmBlocks[0] is Block.Paragraph pFirst)
            {
                var prefixed = new List<Inline>(pFirst.Inlines.Count + 1) { Inline.Plain($"{author}: ") };
                prefixed.AddRange(pFirst.Inlines);
                cmBlocks[0] = new Block.Paragraph(prefixed);
            }
            commentIds.Add(id);
            notes.Add(new Note
            {
                Id = $"comment:{id}",
                Kind = NoteKind.Comment,
                Blocks = cmBlocks,
            });
        }
    }

    private static void AppendFootnotesAndEndnotes(
        Package pkg, Relationships docRels, string mainPart, Ctx baseCtx, List<Note> notes)
    {
        var footnotesPart = TypedPartPath(docRels, mainPart, RelType.Footnotes, "footnotes.xml");
        var endnotesPart = TypedPartPath(docRels, mainPart, RelType.Endnotes, "endnotes.xml");

        (string Part, string RootName, string ElemName, string Prefix, NoteKind Kind)[] noteParts =
        [
            (footnotesPart, "footnotes", "footnote", "fn", NoteKind.Footnote),
            (endnotesPart, "endnotes", "endnote", "en", NoteKind.Endnote),
        ];
        foreach (var (part, rootName, elemName, prefix, kind) in noteParts)
        {
            if (pkg.OptionalXmlPart(part)?.Find(Ns.W, rootName) is not { } root) continue;
            var noteRels = Relationships.ReadRels(pkg, Relationships.RelsPartFor(part));
            var noteCtx = baseCtx.ForPart(noteRels, part);
            foreach (var note in root.FindAll(Ns.W, elemName))
            {
                if (note.Attr(Ns.W, "type") is "separator" or "continuationSeparator" or "continuationNotice")
                    continue;
                if (note.Attr(Ns.W, "id") is not { } id) continue;
                notes.Add(new Note
                {
                    Id = $"{prefix}{id}",
                    Kind = kind,
                    Blocks = Content.ParseBlocks(note, noteCtx),
                });
            }
        }
    }

    private static List<Block> ReadHeadersAndFooters(
        Package pkg, Relationships docRels, string mainPart, Ctx baseCtx, ConvertOptions opts)
    {
        var hfSections = new List<IReadOnlyList<Block>>();
        foreach (var (_, r) in docRels.Iter())
        {
            if (r.Mode != TargetMode.Internal) continue;
            string? rootLocal = r.RelType == HeaderRel ? "hdr" : r.RelType == FooterRel ? "ftr" : null;
            if (rootLocal is null) continue;
            if (TryResolve(mainPart, r.Target) is not { } hfPart) continue;
            if (pkg.OptionalXmlPart(hfPart)?.Find(Ns.W, rootLocal) is not { } hfRoot) continue;
            var hfRels = Relationships.ReadRels(pkg, Relationships.RelsPartFor(hfPart));
            var hfCtx = baseCtx.ForPart(hfRels, hfPart);
            var hfBlocks = Content.ParseBlocks(hfRoot, hfCtx);
            if (hfBlocks.Count > 0) hfSections.Add(hfBlocks);
        }
        return hfSections.Count > 0 ? HeadersFooters.Deduplicate(hfSections, opts) : [];
    }

    private static string? TryResolve(string basePart, string target)
    {
        try { return PathResolver.Resolve(basePart, target).Path; }
        catch (ConvertException) { return null; }
    }

    /// Path of a typed related part, resolved against the main part; falls back
    /// to the conventional sibling name when the relationship is absent.
    private static string TypedPartPath(Relationships rels, string basePart, string relType, string fallback)
    {
        var reference = rels.FirstOfType(relType)?.Target ?? fallback;
        try
        {
            return PathResolver.Resolve(basePart, reference).Path;
        }
        catch (ConvertException e)
        {
            Log.Warn($"skipping unresolvable related-part target {PathResolver.DebugQuote(reference)}: {e.Message}");
            try
            {
                return PathResolver.Resolve(basePart, fallback).Path;
            }
            catch (ConvertException)
            {
                return fallback;
            }
        }
    }
}

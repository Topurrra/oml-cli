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
    public static Document Parse(byte[] bytes)
    {
        Package pkg;
        try
        {
            pkg = Package.Open(bytes);
        }
        catch (ConvertException e)
        {
            throw Package.ProbeOle(bytes) ?? e;
        }

        using (pkg)
        {
            // OPC part discovery: the main part comes from the package-level
            // officeDocument relationship; its own parts (styles, numbering,
            // notes) from the main part's typed relationships. Conventional
            // paths are the fallback for packages with missing or unusable rels.
            var rootRels = Relationships.ReadRels(pkg, "_rels/.rels");
            string mainPart = "word/document.xml";
            if (rootRels.FirstOfType(RelType.OfficeDocument) is { } mainRel)
            {
                try
                {
                    mainPart = PathResolver.Resolve("", mainRel.Target).Path;
                }
                catch (ConvertException)
                {
                    // Keep the conventional path.
                }
            }
            var docRels = Relationships.ReadRels(pkg, Relationships.RelsPartFor(mainPart));

            var stylesPart = TypedPartPath(docRels, mainPart, RelType.Styles, "styles.xml");
            var styles = Styles.ParseOpt(pkg.OptionalXmlPart(stylesPart)?.Find(Ns.W, "styles"));

            var numberingPart = TypedPartPath(docRels, mainPart, RelType.Numbering, "numbering.xml");
            var numbering = pkg.OptionalXmlPart(numberingPart)?.Find(Ns.W, "numbering") is { } numberingRoot
                ? Numbering.Parse(numberingRoot, styles.DirectNumId)
                : new Numbering();

            var docTree = pkg.RequiredXmlPart(mainPart);
            var body = docTree.Find(Ns.W, "document")?.Find(Ns.W, "body")
                ?? throw ConvertException.MalformedPart(mainPart, "no document body");

            var ctx = new Ctx
            {
                Pkg = pkg,
                Rels = docRels,
                BasePart = mainPart,
                Styles = styles,
                Numbering = numbering,
                Counters = new Counters(),
                Assets = new AssetSink(),
            };
            var blocks = Content.ParseBlocks(body, ctx);

            var footnotesPart = TypedPartPath(docRels, mainPart, RelType.Footnotes, "footnotes.xml");
            var endnotesPart = TypedPartPath(docRels, mainPart, RelType.Endnotes, "endnotes.xml");

            var notes = new List<Note>();
            (string Part, string RootName, string ElemName, string Prefix, NoteKind Kind)[] noteParts =
            [
                (footnotesPart, "footnotes", "footnote", "fn", NoteKind.Footnote),
                (endnotesPart, "endnotes", "endnote", "en", NoteKind.Endnote),
            ];
            foreach (var (part, rootName, elemName, prefix, kind) in noteParts)
            {
                if (pkg.OptionalXmlPart(part)?.Find(Ns.W, rootName) is not { } root) continue;
                var noteRels = Relationships.ReadRels(pkg, Relationships.RelsPartFor(part));
                var noteCtx = ctx.ForPart(noteRels, part);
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

            return new Document { Blocks = blocks, Notes = notes, Assets = ctx.Assets.Assets };
        }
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

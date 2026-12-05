using System.Text;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Epub;

using Package = OmlDoc.Package.Package;

/// EPUB: XHTML chapters in spine order, concatenated into one document with
/// chapter-scoped anchors so intra-book navigation survives.
internal static class EpubParser
{
    public static Document Parse(byte[] bytes, Package? existingZip = null, ConvertOptions? options = null)
    {
        _ = options;
        using var pkg = existingZip ?? Package.Open(bytes);

        var container = pkg.RequiredXmlPart("META-INF/container.xml");
        string opfPath = container.DescendantsAny("rootfile").FirstOrDefault()?.AttrAny("full-path")
            ?? throw ConvertException.MalformedPart("META-INF/container.xml", "no rootfile entry");

        var opf = pkg.RequiredXmlPart(opfPath);

        var doc = new Document
        {
            Metadata = Metadata.ReadEpubMetadata(opf.DescendantsAny("metadata").FirstOrDefault()),
        };
        if (opf.DescendantsAny("title").FirstOrDefault()?.Text() is { } rawTitle)
        {
            string title = rawTitle.Trim();
            if (title.Length > 0)
            {
                doc.Blocks.Add(Block.HeadingBlock(1, [Inline.Plain(title)]));
            }
        }

        var manifest = new Dictionary<string, string>();
        foreach (var item in opf.DescendantsAny("item"))
        {
            if (item.AttrAny("id") is { } id && item.AttrAny("href") is { } href)
            {
                manifest[id] = href;
            }
        }

        // Every spine part in spine order, each read once: a part holds one
        // position in a reading order, and each repeat would cost another
        // parse of it and another copy of its anchor.
        int spineEntries = 0;
        var spinePaths = new List<string>();
        var spineParts = new HashSet<string>();
        foreach (var itemref in opf.DescendantsAny("itemref"))
        {
            if (itemref.AttrAny("idref") is not { } idref || !manifest.TryGetValue(idref, out string? href))
            {
                continue;
            }
            spineEntries++;
            Target target;
            try
            {
                target = PathResolver.Resolve(opfPath, href);
            }
            catch (ConvertException e) when (!e.IsFatal)
            {
                Log.Warn($"skipping chapter with unresolvable href {PathResolver.DebugQuote(href)}: {e.Message}");
                continue;
            }
            if (spineParts.Add(target.Path))
            {
                spinePaths.Add(target.Path);
            }
        }

        var assets = new AssetSink();
        var cssCache = new Dictionary<string, string?>();
        int converted = 0;
        foreach (var chapterPath in spinePaths)
        {
            if (pkg.OptionalXmlPart(chapterPath) is not { } tree)
            {
                Log.Warn($"skipping unusable chapter {chapterPath}");
                continue;
            }
            var body = tree.ChildElems().FirstOrDefault(e => e.Local == "html")
                ?.ChildElems().FirstOrDefault(e => e.Local == "body");
            if (body is null)
            {
                Log.Warn($"skipping chapter {chapterPath}: no body element");
                continue;
            }
            var css = ChapterStylesheet(tree, chapterPath, pkg, cssCache);
            var ctx = new ChapterCtx(pkg, assets, chapterPath, spineParts);
            // Chapter-start anchor: renders only when a link targets this chapter.
            int chapterFirst = doc.Blocks.Count;
            doc.Blocks.Add(new Block.Paragraph([new Inline.Anchor(chapterPath)]));
            doc.Blocks.AddRange(Html.ToBlocks(body, css, ctx));
            if (options?.Provenance == true)
            {
                for (int b = chapterFirst; b < doc.Blocks.Count; b++)
                    doc.Blocks[b].Source = new Provenance { Part = chapterPath, Index = b - chapterFirst };
            }
            converted++;
        }
        if (spineEntries > 0 && converted == 0)
        {
            throw ConvertException.Malformed("no chapter in the book could be read");
        }

        doc.Assets = assets.Assets;
        return doc;
    }

    /// A chapter's CSS cascade: its linked stylesheets and inline `<style>`
    /// blocks, in document order. Stylesheet parts are cached across chapters.
    private static Stylesheet ChapterStylesheet(
        XmlElement tree,
        string chapterPath,
        Package pkg,
        Dictionary<string, string?> cache)
    {
        var css = new Stylesheet();
        var stack = new List<XmlElement>(tree.ChildElems());
        stack.Reverse();
        while (stack.Count > 0)
        {
            var elem = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            switch (elem.Local)
            {
                case "link":
                {
                    string rel = elem.AttrAny("rel") ?? "";
                    bool isSheet = rel.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                        .Any(r => r.Equals("stylesheet", StringComparison.OrdinalIgnoreCase));
                    if (isSheet && elem.AttrAny("href") is { } href && TryResolve(chapterPath, href) is { } target)
                    {
                        if (!cache.ContainsKey(target.Path))
                        {
                            cache[target.Path] = pkg.OptionalPart(target.Path) is { } bytes
                                ? Encoding.UTF8.GetString(bytes)
                                : null;
                        }
                        if (cache.TryGetValue(target.Path, out string? text) && text is not null)
                        {
                            css.Add(text);
                        }
                    }
                    break;
                }
                case "style":
                    css.Add(elem.Text());
                    break;
                default:
                {
                    int start = stack.Count;
                    stack.AddRange(elem.ChildElems());
                    stack.Reverse(start, stack.Count - start);
                    break;
                }
            }
        }
        return css;
    }

    private static Target? TryResolve(string basePart, string reference)
    {
        try
        {
            return PathResolver.Resolve(basePart, reference);
        }
        catch (ConvertException e) when (!e.IsFatal)
        {
            return null;
        }
    }

    /// Chapter-scoped anchor id: the chapter path itself targets the chapter
    /// start; `path#fragment` targets an element inside it.
    private static string Scoped(string chapterPath, string? fragment) =>
        fragment is { Length: > 0 } f ? $"{chapterPath}#{f}" : chapterPath;

    private sealed class ChapterCtx(Package pkg, AssetSink assets, string chapterPath, HashSet<string> spineParts)
        : IHtmlCtx
    {
        public LinkTarget? ResolveLink(string href)
        {
            if (href.Length == 0)
            {
                return null;
            }
            if (href.StartsWith('#'))
            {
                string fragment = PathResolver.DecodeFragment(href[1..]);
                return new LinkTarget.Anchor(Scoped(chapterPath, fragment));
            }
            if (Uris.IsAbsoluteUri(href))
            {
                return new LinkTarget.External(href);
            }
            // Anchors only for converted spine documents; links to any other
            // package resource keep their relative form.
            if (TryResolve(chapterPath, href) is { } target && spineParts.Contains(target.Path))
            {
                return new LinkTarget.Anchor(Scoped(target.Path, target.Fragment));
            }
            return new LinkTarget.Relative(href);
        }

        public ImageSource? ResolveImage(string src)
        {
            if (src.Length == 0)
            {
                return null;
            }
            if (Uris.IsAbsoluteUri(src))
            {
                return new ImageSource.External(src);
            }
            if (TryResolve(chapterPath, src) is not { } target)
            {
                return null;
            }
            if (pkg.OptionalPart(target.Path) is not { } bytes)
            {
                return null;
            }
            var id = assets.Add(Assets.MediaTypeFor(target.Path), target.Path, bytes);
            return new ImageSource.Asset(id);
        }

        public string AnchorId(string raw) => Scoped(chapterPath, raw);
    }
}

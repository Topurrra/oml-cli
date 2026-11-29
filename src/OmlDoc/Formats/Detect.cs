using System.Text;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats;

using Package = OmlDoc.Package.Package;

/// Content-based format detection (port of formats/detect.rs). Identifies the
/// format from each specification's container identity, never from heuristics
/// over document content. Detection never errors: any unreadable or ambiguous
/// container yields null and the caller's extension fallback applies.
internal static class Detect
{
    private static readonly byte[] OleMagic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
    private static readonly byte[] RtfMagic = [(byte)'{', (byte)'\\', (byte)'r', (byte)'t', (byte)'f'];
    private static readonly byte[] ZipMagic = [(byte)'P', (byte)'K', 3, 4];
    private static readonly byte[] PdfMagic = [(byte)'%', (byte)'P', (byte)'D', (byte)'F', (byte)'-'];
    private const string CtNs = "http://schemas.openxmlformats.org/package/2006/content-types";

    public static Format? FromBytes(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith(RtfMagic)) return Format.Rtf;
        if (bytes.AsSpan().StartsWith(OleMagic)) return DetectOle(bytes);
        if (bytes.AsSpan().StartsWith(ZipMagic)) return DetectZip(bytes);
        int window = Math.Min(bytes.Length, 1024);
        if (bytes.AsSpan(0, window).IndexOf(PdfMagic) >= 0) return Format.Pdf;
        return null;
    }

    /// Classify an OLE compound file by its mandated content stream. Encrypted
    /// OOXML packages stay null: the inner format is unknowable.
    private static Format? DetectOle(byte[] bytes)
    {
        try
        {
            using var cfb = OpenMcdf.RootStorage.Open(new MemoryStream(bytes, writable: false));
            foreach (var entry in cfb.EnumerateEntries())
            {
                string name = entry.Name;
                if (name.Equals("WordDocument", StringComparison.OrdinalIgnoreCase)) return Format.Doc;
                if (name.Equals("PowerPoint Document", StringComparison.OrdinalIgnoreCase)) return Format.Ppt;
                if (name.Equals("Workbook", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Book", StringComparison.OrdinalIgnoreCase)) return Format.Excel;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static Format? DetectZip(byte[] bytes)
    {
        try
        {
            using var pkg = Package.Open(bytes);

            // ODF and EPUB designate the mimetype part as the package identity.
            if (pkg.OptionalPart("mimetype") is { } mimeBytes)
            {
                string mime;
                try { mime = new UTF8Encoding(false, true).GetString(mimeBytes).Trim(); }
                catch (DecoderFallbackException) { return null; }
                return MimetypeFormat(mime);
            }

            // OPC: the package-level officeDocument relationship designates the
            // main part; its content type names the document kind.
            var rels = Relationships.ReadRels(pkg, "_rels/.rels");
            if (rels.FirstOfType(RelType.OfficeDocument) is { } rel &&
                TryResolve(rel.Target) is { } target)
            {
                if (pkg.OptionalXmlPart("[Content_Types].xml") is { } types &&
                    ContentTypeOf(types, target.Path) is { } ct &&
                    OpcFormat(ct) is { } byType)
                {
                    return byType;
                }
                // Stale or generic content types: the main part's mandated root
                // element is the next authority.
                if (pkg.OptionalXmlPart(target.Path) is { } tree &&
                    tree.ChildElems().FirstOrDefault() is { } root &&
                    RootElementFormat(root) is { } byRoot)
                {
                    return byRoot;
                }
                // Binary main parts and unreadable ones: conventional locations.
                return OpcFormatByPath(target.Path);
            }

            // Packages with no usable rels: conventional main-part locations.
            if (pkg.HasPart("word/document.xml")) return Format.Docx;
            if (pkg.HasPart("ppt/presentation.xml")) return Format.Pptx;
            if (pkg.HasPart("xl/workbook.xml")) return Format.Excel;
            if (pkg.HasPart("xl/workbook.bin")) return Format.Excel;

            // ODF without its mandatory mimetype: the manifest's root file entry.
            if (pkg.OptionalXmlPart("META-INF/manifest.xml") is { } manifest &&
                manifest.Descendants(Ns.Manifest, "file-entry")
                    .FirstOrDefault(e => e.Attr(Ns.Manifest, "full-path") == "/") is { } rootEntry &&
                rootEntry.Attr(Ns.Manifest, "media-type") is { } mediaType)
            {
                return MimetypeFormat(mediaType.Trim());
            }

            // EPUB without its mandatory mimetype: the OCF container descriptor.
            if (pkg.HasPart("META-INF/container.xml")) return Format.Epub;

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static Target? TryResolve(string reference)
    {
        try { return PathResolver.Resolve("", reference); }
        catch (ConvertException) { return null; }
    }

    private static Format? MimetypeFormat(string mime)
    {
        // -template variants share the base format's parser.
        if (mime.EndsWith("-template", StringComparison.Ordinal)) mime = mime[..^9];
        return mime switch
        {
            "application/epub+zip" => Format.Epub,
            "application/vnd.oasis.opendocument.text" => Format.Odt,
            "application/vnd.oasis.opendocument.spreadsheet" => Format.Ods,
            "application/vnd.oasis.opendocument.presentation" => Format.Odp,
            _ => null,
        };
    }

    /// Resolve a part's content type per OPC: an Override for the exact part
    /// name wins, else the Default for its extension.
    private static string? ContentTypeOf(XmlElement types, string part)
    {
        string partName = "/" + part;
        var ov = types.Descendants(CtNs, "Override").FirstOrDefault(e =>
            e.AttrAny("PartName") is { } pn && pn.Equals(partName, StringComparison.OrdinalIgnoreCase));
        if (ov?.AttrAny("ContentType") is { } ct) return ct;

        int dot = part.LastIndexOf('.');
        if (dot < 0) return null;
        string ext = part[(dot + 1)..];
        var def = types.Descendants(CtNs, "Default").FirstOrDefault(e =>
            e.AttrAny("Extension") is { } x && x.Equals(ext, StringComparison.OrdinalIgnoreCase));
        return def?.AttrAny("ContentType");
    }

    private static Format? OpcFormat(string contentType)
    {
        string ct = contentType.ToLowerAscii();
        if (ct.Contains("wordprocessingml")) return Format.Docx;
        if (ct.Contains("presentationml")) return Format.Pptx;
        if (ct.Contains("spreadsheetml") || ct.Contains("ms-excel")) return Format.Excel;
        return null;
    }

    private static Format? RootElementFormat(XmlElement root) => root.Ns switch
    {
        Ns.W => Format.Docx,
        Ns.P => Format.Pptx,
        Ns.Sml => Format.Excel,
        _ => null,
    };

    private static Format? OpcFormatByPath(string part)
    {
        if (part.StartsWith("word/", StringComparison.Ordinal)) return Format.Docx;
        if (part.StartsWith("ppt/", StringComparison.Ordinal)) return Format.Pptx;
        if (part.StartsWith("xl/", StringComparison.Ordinal)) return Format.Excel;
        return null;
    }
}

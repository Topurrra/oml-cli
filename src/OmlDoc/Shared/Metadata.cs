using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;

namespace OmlDoc.Shared;

/// Shared document metadata extractors and normalizers.
internal static class Metadata
{
    public const string CorePropsRel =
        "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties";

    public const string Dc = "http://purl.org/dc/elements/1.1/";
    public const string DcTerms = "http://purl.org/dc/terms/";
    public const string OdfMeta = "urn:oasis:names:tc:opendocument:xmlns:meta:1.0";

    public static DocumentMetadata? ReadOoxmlCore(Package.Package pkg)
    {
        string part = "docProps/core.xml";
        if (pkg.HasPart("_rels/.rels"))
        {
            var rels = Relationships.ReadRels(pkg, "_rels/.rels");
            if (rels.FirstOfType(CorePropsRel) is { } r)
            {
                string candidate = r.Target.TrimStart('/');
                if (candidate.Length > 0) part = candidate;
            }
        }
        var root = pkg.OptionalXmlPart(part);
        if (root is null) return null;

        string? title = FindText(root, Dc, "title");
        string? author = FindText(root, Dc, "creator");
        string? subject = FindText(root, Dc, "subject");
        string? created = FindText(root, DcTerms, "created");
        string? modified = FindText(root, DcTerms, "modified");
        return FromFields(title, author, subject, created, modified);
    }

    public static DocumentMetadata? ReadOdfMeta(Package.Package pkg)
    {
        var root = pkg.OptionalXmlPart("meta.xml");
        if (root is null) return null;
        var meta = root.Find(Ns.Office, "meta") ?? root;

        string? title = FindText(meta, Dc, "title");
        string? author = FindText(meta, Dc, "creator") ?? FindText(meta, OdfMeta, "initial-creator");
        string? subject = FindText(meta, Dc, "subject");
        string? created = FindText(meta, OdfMeta, "creation-date");
        string? modified = FindText(meta, Dc, "date");
        return FromFields(title, author, subject, created, modified);
    }

    public static DocumentMetadata? ReadEpubMetadata(XmlElement? opfMetadata)
    {
        if (opfMetadata is null) return null;
        string? title = FindText(opfMetadata, Dc, "title");
        string? author = FindText(opfMetadata, Dc, "creator");
        string? subject = FindText(opfMetadata, Dc, "subject");
        string? created = FindText(opfMetadata, Dc, "date");
        return FromFields(title, author, subject, created, null);
    }

    public static DocumentMetadata? FromPdfInfo(
        string? title,
        string? author,
        string? subject,
        string? creationDate,
        string? modDate) =>
        FromFields(
            title,
            author,
            subject,
            NormalizePdfDate(creationDate),
            NormalizePdfDate(modDate));

    public static DocumentMetadata? FromFields(
        string? title,
        string? author,
        string? subject,
        string? created,
        string? modified)
    {
        var meta = new DocumentMetadata
        {
            Title = CleanField(title),
            Author = CleanField(author),
            Subject = CleanField(subject),
            Created = CleanField(created),
            Modified = CleanField(modified),
        };
        return meta.IsEmpty ? null : meta;
    }

    private static string? CleanField(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string cleaned = Text.CleanText(value).Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    private static string? FindText(XmlElement root, string ns, string local)
    {
        foreach (var e in root.DescendantElems())
        {
            if (e.Local == local && (e.Ns == ns || string.IsNullOrEmpty(e.Ns)))
            {
                string txt = e.Text();
                if (!string.IsNullOrWhiteSpace(txt)) return txt;
            }
        }
        return null;
    }

    internal static string? NormalizePdfDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (s.StartsWith("D:", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        if (s.Length < 4 || !IsDigits(s.AsSpan(0, 4))) return s;

        string year = s[..4];
        if (s.Length < 6 || !IsDigits(s.AsSpan(4, 2))) return year;
        string month = s[4..6];
        if (s.Length < 8 || !IsDigits(s.AsSpan(6, 2))) return $"{year}-{month}";
        string day = s[6..8];
        if (s.Length < 10 || !IsDigits(s.AsSpan(8, 2))) return $"{year}-{month}-{day}";
        string hour = s[8..10];
        string min = s.Length >= 12 && IsDigits(s.AsSpan(10, 2)) ? s[10..12] : "00";
        string sec = s.Length >= 14 && IsDigits(s.AsSpan(12, 2)) ? s[12..14] : "00";
        return $"{year}-{month}-{day}T{hour}:{min}:{sec}Z";
    }

    private static bool IsDigits(ReadOnlySpan<char> span)
    {
        foreach (char c in span)
            if (c < '0' || c > '9') return false;
        return true;
    }
}

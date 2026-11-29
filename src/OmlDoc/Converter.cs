using OmlDoc.Formats;
using OmlDoc.Model;
using OmlDoc.Render.Markdown;

namespace OmlDoc;

/// Public facade: convert documents to GitHub-Flavored Markdown.
public static class Converter
{
    /// Convert a document file to Markdown. Format detected from content;
    /// extension is the fallback for signature-less formats (CSV).
    public static string ToMarkdown(string path)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (IOException e) { throw ConvertException.Io(e.Message); }
        catch (UnauthorizedAccessException e) { throw ConvertException.Io(e.Message); }
        var format = FormatInfo.FromBytes(bytes) ?? FormatInfo.FromPath(path);
        if (format is null)
        {
            throw ConvertException.Unsupported($"unrecognized file content and extension: {path}");
        }
        return ToMarkdownBytes(bytes, format);
    }

    /// Convert an in-memory document to Markdown. Pass a Format to select the
    /// parser, or null to detect it from the content.
    public static string ToMarkdownBytes(byte[] bytes, Format? format)
    {
        var f = ResolveFormat(bytes, format);
        if (f == Format.Pdf)
        {
            throw ConvertException.Unsupported("PDF conversion is not supported in this port");
        }
        return MarkdownRenderer.Render(ToDocument(bytes, f));
    }

    /// Parse an in-memory document into the document model.
    public static Document ToDocument(byte[] bytes, Format? format) =>
        FormatDispatcher.Parse(bytes, ResolveFormat(bytes, format));

    private static Format ResolveFormat(byte[] bytes, Format? format) =>
        format ?? FormatInfo.FromBytes(bytes)
        ?? throw ConvertException.Unsupported("unrecognized file content: name the format explicitly");
}

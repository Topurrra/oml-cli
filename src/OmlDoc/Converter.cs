using OmlDoc.Formats;
using OmlDoc.Model;
using OmlDoc.Render.Markdown;

namespace OmlDoc;

/// Result of a single-pass document conversion holding both the parsed model (assets) and Markdown.
public readonly record struct ConversionResult(Document Document, string Markdown);

/// Public facade: convert in-memory documents to GitHub-Flavored Markdown.
public static class Converter
{
    /// Bump whenever the default output of any format can change (minor for fidelity changes and new opt-in output,
    /// major for breaking changes), so hosts that cache by version invalidate.
    public const string ParserVersion = "3.19.0";

    /// Convert an in-memory document to Markdown. Pass a Format to select the
    /// parser, or null to detect it from the content.
    public static string ToMarkdownBytes(byte[] bytes, Format? format) =>
        ToMarkdownBytes(bytes, format, null);

    public static string ToMarkdownBytes(byte[] bytes, Format? format, ConvertOptions? options)
    {
        try
        {
            var opts = options ?? ConvertOptions.Default;
            opts.Cancel.ThrowIfCancellationRequested();
            var (f, zip) = ResolveFormat(bytes, format);
            var markdown = ToMarkdownWithPackage(bytes, f, zip, opts);
            opts.Cancel.ThrowIfCancellationRequested();
            return markdown;
        }
        catch (Exception ex) when (ex is not (ConvertException or OperationCanceledException
            or OutOfMemoryException or StackOverflowException))
        {
            throw ConvertException.Malformed($"unexpected parser error: {ex.Message}");
        }
    }

    /// Parse and render an in-memory document to Markdown in a single pass.
    public static ConversionResult Convert(byte[] bytes, Format? format, ConvertOptions? options)
    {
        try
        {
            var opts = options ?? ConvertOptions.Default;
            opts.Cancel.ThrowIfCancellationRequested();
            var (f, zip) = ResolveFormat(bytes, format);
            var doc = FormatDispatcher.Parse(bytes, f, zip, opts);
            opts.Cancel.ThrowIfCancellationRequested();
            var markdown = MarkdownRenderer.Render(doc, opts);
            opts.Cancel.ThrowIfCancellationRequested();
            return new ConversionResult(doc, markdown);
        }
        catch (Exception ex) when (ex is not (ConvertException or OperationCanceledException
            or OutOfMemoryException or StackOverflowException))
        {
            throw ConvertException.Malformed($"unexpected parser error: {ex.Message}");
        }
    }

    private static string ToMarkdownWithPackage(byte[] bytes, Format f, Package.Package? zip, ConvertOptions opts)
    {
        if (f == Format.Csv)
        {
            zip?.Dispose();
            return Formats.Csv.CsvParser.ToMarkdown(bytes, cancel: opts.Cancel);
        }
        if (f == Format.Tsv)
        {
            zip?.Dispose();
            return Formats.Csv.CsvParser.ToMarkdown(bytes, '\t', opts.Cancel);
        }
        if (f == Format.Markdown)
        {
            zip?.Dispose();
            return Formats.PlainText.PlainTextParser.ToMarkdown(bytes, isMarkdown: true);
        }
        if (f == Format.Text)
        {
            zip?.Dispose();
            return Formats.PlainText.PlainTextParser.ToMarkdown(bytes, isMarkdown: false);
        }
        if (f == Format.Excel)
        {
            return Formats.Sheet.SheetParser.ToMarkdown(bytes, zip, opts);
        }
        if (f == Format.Ods)
        {
            return Formats.Odf.OdfParser.ToMarkdown(bytes, zip, opts);
        }
        return MarkdownRenderer.Render(FormatDispatcher.Parse(bytes, f, zip, opts), opts);
    }

    private static (Format Format, Package.Package? Zip) ResolveFormat(byte[] bytes, Format? format)
    {
        if (format is { } explicitFormat) return (explicitFormat, null);
        var (detected, zip) = Detect.FromBytesWithPackage(bytes);
        if (detected is { } found) return (found, zip);
        zip?.Dispose();
        if (Package.Package.ProbeOle(bytes) is { Code: "encrypted" } enc) throw enc;
        throw ConvertException.Unsupported("unrecognized file content: name the format explicitly");
    }
}

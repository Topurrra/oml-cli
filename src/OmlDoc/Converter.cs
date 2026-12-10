using OmlDoc.Formats;
using OmlDoc.Model;
using OmlDoc.Render.Chunking;
using OmlDoc.Render.Json;
using OmlDoc.Render.Markdown;

namespace OmlDoc;

/// Result of a single-pass document conversion holding both the parsed model (assets) and Markdown.
public readonly record struct ConversionResult(Document Document, string Markdown);

/// Public facade: convert documents to GitHub-Flavored Markdown or structured JSON.
public static class Converter
{
    /// Bump whenever the default output of any format can change (minor for fidelity changes and new opt-in output,
    /// major for breaking changes), and record it in OUTPUT-CHANGES.md, so hosts that cache by version invalidate.
    public const string ParserVersion = "3.10.0";

    /// Convert a document file to Markdown. Format detected from content;
    /// extension is the fallback for signature-less formats (CSV).
    public static string ToMarkdown(string path) => ToMarkdown(path, null, null);

    /// Convert a document file to Markdown with explicit extraction/rendering options.
    public static string ToMarkdown(string path, ConvertOptions? options) => ToMarkdown(path, null, options);

    /// Convert a document file to Markdown with optional format override and options in a single file open.
    public static string ToMarkdown(string path, Format? format, ConvertOptions? options = null)
    {
        try
        {
            var (bytes, f, zip) = ResolveFileFormat(path, format);
            return ToMarkdownWithPackage(bytes, f, zip, options ?? ConvertOptions.Default);
        }
        catch (Exception ex) when (ex is not (ConvertException or OutOfMemoryException or StackOverflowException))
        {
            throw ConvertException.Malformed($"unexpected parser error: {ex.Message}");
        }
    }

    /// Parse and convert a document file to both Document model and Markdown in a single file/archive open.
    public static ConversionResult Convert(string path, Format? format = null, ConvertOptions? options = null)
    {
        try
        {
            var opts = options ?? ConvertOptions.Default;
            var (bytes, f, zip) = ResolveFileFormat(path, format);
            var doc = FormatDispatcher.Parse(bytes, f, zip, opts);
            return new ConversionResult(doc, MarkdownRenderer.Render(doc, opts));
        }
        catch (Exception ex) when (ex is not (ConvertException or OutOfMemoryException or StackOverflowException))
        {
            throw ConvertException.Malformed($"unexpected parser error: {ex.Message}");
        }
    }

    /// Parse a file and render its Markdown with piece offsets; Provenance is forced on. The Markdown is
    /// the same as ToMarkdown gives for the same options.
    public static (Document Document, RenderMap Map) ConvertMapped(
        string path, Format? format = null, ConvertOptions? options = null)
    {
        try
        {
            var opts = (options ?? ConvertOptions.Default) with { Provenance = true };
            var (bytes, f, zip) = ResolveFileFormat(path, format);
            var doc = FormatDispatcher.Parse(bytes, f, zip, opts);
            return (doc, MarkdownRenderer.RenderMapped(doc, opts));
        }
        catch (Exception ex) when (ex is not (ConvertException or OutOfMemoryException or StackOverflowException))
        {
            throw ConvertException.Malformed($"unexpected parser error: {ex.Message}");
        }
    }

    /// In-memory variant of <see cref="ConvertMapped(string, Format?, ConvertOptions?)"/>.
    public static (Document Document, RenderMap Map) ConvertMapped(
        byte[] bytes, Format? format, ConvertOptions? options = null)
    {
        try
        {
            var opts = (options ?? ConvertOptions.Default) with { Provenance = true };
            var (f, zip) = ResolveFormat(bytes, format);
            var doc = FormatDispatcher.Parse(bytes, f, zip, opts);
            return (doc, MarkdownRenderer.RenderMapped(doc, opts));
        }
        catch (Exception ex) when (ex is not (ConvertException or OutOfMemoryException or StackOverflowException))
        {
            throw ConvertException.Malformed($"unexpected parser error: {ex.Message}");
        }
    }

    /// Chunked JSON (see Chunker for the rules).
    public static string ToChunksJson(string path, int maxTokens, Format? format = null, ConvertOptions? options = null) =>
        StructuredOutput.ChunksJson(ConvertMapped(path, format, options).Map, maxTokens);

    /// NDJSON: one object per Markdown piece, or per chunk when chunkTokens is given.
    public static void WriteNdjson(string path, TextWriter writer, int? chunkTokens = null,
        Format? format = null, ConvertOptions? options = null) =>
        StructuredOutput.WriteNdjson(ConvertMapped(path, format, options).Map, chunkTokens, writer);

    /// Parse and render a document file to structured NativeAOT-safe JSON in a single file/archive open.
    /// With options.Provenance the top-level blocks also carry `source` and `span`.
    public static string ToJson(string path, Format? format = null, ConvertOptions? options = null)
    {
        try
        {
            var opts = options ?? ConvertOptions.Default;
            var (bytes, f, zip) = ResolveFileFormat(path, format);
            var doc = FormatDispatcher.Parse(bytes, f, zip, opts);
            return opts.Provenance
                ? JsonRenderer.Render(doc, MarkdownRenderer.RenderMapped(doc, opts))
                : JsonRenderer.Render(doc);
        }
        catch (Exception ex) when (ex is not (ConvertException or OutOfMemoryException or StackOverflowException))
        {
            throw ConvertException.Malformed($"unexpected parser error: {ex.Message}");
        }
    }

    private static (byte[] Bytes, Format Format, Package.Package? Zip) ResolveFileFormat(string path, Format? explicitFormat)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (IOException e) { throw ConvertException.Io(e.Message); }
        catch (UnauthorizedAccessException e) { throw ConvertException.Io(e.Message); }

        if (explicitFormat is { } forced) return (bytes, forced, null);

        var (detected, zip) = Detect.FromBytesWithPackage(bytes);
        var format = detected ?? FormatInfo.FromPath(path);
        if (format is null)
        {
            zip?.Dispose();
            if (Package.Package.ProbeOle(bytes) is { Code: "encrypted" } enc) throw enc;
            throw ConvertException.Unsupported($"unrecognized file content and extension: {path}");
        }
        return (bytes, format.Value, zip);
    }

    /// Convert an in-memory document to Markdown. Pass a Format to select the
    /// parser, or null to detect it from the content.
    public static string ToMarkdownBytes(byte[] bytes, Format? format) =>
        ToMarkdownBytes(bytes, format, null);

    public static string ToMarkdownBytes(byte[] bytes, Format? format, ConvertOptions? options)
    {
        try
        {
            var opts = options ?? ConvertOptions.Default;
            var (f, zip) = ResolveFormat(bytes, format);
            return ToMarkdownWithPackage(bytes, f, zip, opts);
        }
        catch (Exception ex) when (ex is not (ConvertException or OutOfMemoryException or StackOverflowException))
        {
            throw ConvertException.Malformed($"unexpected parser error: {ex.Message}");
        }
    }

    /// Parse an in-memory document into the document model.
    public static Document ToDocument(byte[] bytes, Format? format) =>
        ToDocument(bytes, format, null);

    public static Document ToDocument(byte[] bytes, Format? format, ConvertOptions? options)
    {
        try
        {
            var opts = options ?? ConvertOptions.Default;
            var (f, zip) = ResolveFormat(bytes, format);
            return FormatDispatcher.Parse(bytes, f, zip, opts);
        }
        catch (Exception ex) when (ex is not (ConvertException or OutOfMemoryException or StackOverflowException))
        {
            throw ConvertException.Malformed($"unexpected parser error: {ex.Message}");
        }
    }

    /// Parse and render an in-memory document to Markdown in a single pass.
    public static ConversionResult Convert(byte[] bytes, Format? format) =>
        Convert(bytes, format, null);

    public static ConversionResult Convert(byte[] bytes, Format? format, ConvertOptions? options)
    {
        try
        {
            var opts = options ?? ConvertOptions.Default;
            var (f, zip) = ResolveFormat(bytes, format);
            var doc = FormatDispatcher.Parse(bytes, f, zip, opts);
            return new ConversionResult(doc, MarkdownRenderer.Render(doc, opts));
        }
        catch (Exception ex) when (ex is not (ConvertException or OutOfMemoryException or StackOverflowException))
        {
            throw ConvertException.Malformed($"unexpected parser error: {ex.Message}");
        }
    }

    /// Parse and render an in-memory document to structured NativeAOT-safe JSON.
    public static string ToJson(byte[] bytes, Format? format, ConvertOptions? options = null)
    {
        var doc = ToDocument(bytes, format, options);
        return options is { Provenance: true }
            ? JsonRenderer.Render(doc, MarkdownRenderer.RenderMapped(doc, options))
            : JsonRenderer.Render(doc);
    }

    private static string ToMarkdownWithPackage(byte[] bytes, Format f, Package.Package? zip, ConvertOptions opts)
    {
        if (f == Format.Csv)
        {
            zip?.Dispose();
            return Formats.Csv.CsvParser.ToMarkdown(bytes);
        }
        if (f == Format.Tsv)
        {
            zip?.Dispose();
            return Formats.Csv.CsvParser.ToMarkdown(bytes, '\t');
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

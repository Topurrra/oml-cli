using OmlDoc.Formats.Csv;
using OmlDoc.Formats.Docx;
using OmlDoc.Formats.Email;
using OmlDoc.Formats.HtmlDoc;
using OmlDoc.Formats.PlainText;
using OmlDoc.Model;

namespace OmlDoc.Formats;

/// Routes a detected format to its parser (port of formats/mod.rs::parse).
/// Formats not yet ported degrade to Unsupported.
internal static class FormatDispatcher
{
    /// A sink gets the top-level blocks of this document only, never those of documents nested
    /// in it, and only from parsers that know when blocks are final (Word, Excel, PowerPoint, ODS, PDF).
    public static Document Parse(
        byte[] bytes, Format format, Package.Package? existingZip = null, ConvertOptions? options = null,
        BlockSink? sink = null)
    {
        var doc = ParseCore(bytes, format, existingZip, options, sink);
        if (options is { Provenance: true })
        {
            // Formats with no richer provenance still report the block ordinal. The blocks a sink took
            // were stamped the same way when it took them. The part and page of the blocks inside a
            // table, list or quote are for JSON; a sink writes lines that name top-level blocks only.
            int stamped = sink?.Stamped ?? 0;
            ProvenanceFill.Ordinals(doc.Blocks, null, stamped);
            if (sink is null)
                foreach (var b in doc.Blocks) ProvenanceFill.Nested(b);
        }
        return doc;
    }

    private static Document ParseCore(
        byte[] bytes, Format format, Package.Package? existingZip, ConvertOptions? options, BlockSink? sink)
    {
        switch (format)
        {
            case Format.Csv:
                existingZip?.Dispose();
                return CsvParser.Parse(bytes, cancel: options?.Cancel ?? default);
            case Format.Tsv:
                existingZip?.Dispose();
                return CsvParser.Parse(bytes, '\t', options?.Cancel ?? default);
            case Format.Html:
                existingZip?.Dispose();
                return HtmlFormatParser.Parse(bytes, options);
            case Format.Eml:
                existingZip?.Dispose();
                return EmlParser.Parse(bytes, options);
            case Format.Msg:
                existingZip?.Dispose();
                return MsgParser.Parse(bytes, options);
            case Format.Markdown:
                existingZip?.Dispose();
                return PlainTextParser.Parse(bytes, isMarkdown: true, options);
            case Format.Text:
                existingZip?.Dispose();
                return PlainTextParser.Parse(bytes, isMarkdown: false, options);
            case Format.Docx:
                return DocxParser.Parse(bytes, existingZip, options, sink);
            case Format.Excel:
                return Sheet.SheetParser.Parse(bytes, existingZip, options, sink);
            case Format.Pptx:
                return Pptx.PptxParser.Parse(bytes, existingZip, options, sink);
            case Format.Ppt:
                existingZip?.Dispose();
                return Ppt.PptParser.Parse(bytes);
            case Format.Odt or Format.Ods or Format.Odp:
                return Odf.OdfParser.Parse(bytes, existingZip, options, sink);
            case Format.Rtf:
                existingZip?.Dispose();
                return Rtf.RtfParser.Parse(bytes, options);
            case Format.Epub:
                return Epub.EpubParser.Parse(bytes, existingZip, options);
            // Producers occasionally ship RTF bytes under a .doc name.
            case Format.Doc when bytes.AsSpan().StartsWith("{\\rtf"u8):
                existingZip?.Dispose();
                return Rtf.RtfParser.Parse(bytes, options);
            case Format.Doc:
                existingZip?.Dispose();
                return Doc.DocParser.Parse(bytes, options);
            case Format.Pdf:
                existingZip?.Dispose();
                return Pdf.PdfParser.Parse(bytes, options, sink);
            default:
                existingZip?.Dispose();
                throw ConvertException.Unsupported($"format not yet ported: {format}");
        }
    }
}

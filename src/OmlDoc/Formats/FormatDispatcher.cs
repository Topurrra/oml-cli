using OmlDoc.Formats.Csv;
using OmlDoc.Formats.Docx;
using OmlDoc.Model;

namespace OmlDoc.Formats;

/// Routes a detected format to its parser (port of formats/mod.rs::parse).
/// Formats not yet ported degrade to Unsupported.
internal static class FormatDispatcher
{
    public static Document Parse(byte[] bytes, Format format) => format switch
    {
        Format.Csv => CsvParser.Parse(bytes),
        Format.Docx => DocxParser.Parse(bytes),
        Format.Excel => Sheet.SheetParser.Parse(bytes),
        Format.Pptx => Pptx.PptxParser.Parse(bytes),
        Format.Odt or Format.Ods or Format.Odp => Odf.OdfParser.Parse(bytes),
        Format.Rtf => Rtf.RtfParser.Parse(bytes),
        Format.Epub => Epub.EpubParser.Parse(bytes),
        // Producers occasionally ship RTF bytes under a .doc name.
        Format.Doc when bytes.AsSpan().StartsWith("{\\rtf"u8) => Rtf.RtfParser.Parse(bytes),
        Format.Doc => Doc.DocParser.Parse(bytes),
        _ => throw ConvertException.Unsupported($"format not yet ported: {format}"),
    };
}

using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Pdf;

/// Pure managed PDF text-layer parser: xref/XRef streams, bounded filters,
/// ToUnicode & glyph encodings, intra-file parallel page extraction,
/// OCR-need detection, and structural Markdown layout recovery.
internal static class PdfParser
{
    public static Document Parse(byte[] bytes, ConvertOptions? options = null)
    {
        _ = options;
        var doc = PdfDocument.Open(bytes);
        var meta = ReadInfoMetadata(doc);
        var pages = doc.ReadPages();
        if (pages.Count == 0)
            throw ConvertException.Malformed("PDF contains no pages");

        var extracted = new PdfPageExtract[pages.Count];
        if (pages.Count >= 4 && ParallelContext.Depth == 0)
        {
            Parallel.For(0, pages.Count, i =>
            {
                ParallelContext.Depth++;
                try
                {
                    extracted[i] = PdfContentInterpreter.ExtractPage(doc, pages[i]);
                }
                finally
                {
                    ParallelContext.Depth--;
                }
            });
        }
        else
        {
            for (int i = 0; i < pages.Count; i++)
                extracted[i] = PdfContentInterpreter.ExtractPage(doc, pages[i]);
        }

        var ocrPages = new List<uint>();
        bool anyText = false;
        for (int i = 0; i < extracted.Length; i++)
        {
            if (HasNonWhitespaceText(extracted[i].Runs))
            {
                anyText = true;
            }
            else if (extracted[i].HasImages)
            {
                ocrPages.Add((uint)(i + 1));
            }
        }

        if (ocrPages.Count > 0)
            throw ConvertException.NeedsOcr(ocrPages, (uint)extracted.Length);

        if (!anyText)
            throw ConvertException.Unsupported($"PDF has no extractable text ({extracted.Length} pages)");

        var outDoc = PdfLayout.Assemble(extracted);
        outDoc.Metadata = meta;
        return outDoc;
    }

    private static DocumentMetadata? ReadInfoMetadata(PdfDocument doc)
    {
        var info = doc.Resolve(doc.Trailer.DictGet("Info"));
        if (info is null || info.Kind is not (PdfKind.Dict or PdfKind.Stream)) return null;
        string? Str(string key) =>
            doc.Resolve(info.DictGet(key)) is { Kind: PdfKind.Bytes, BytesVal: var b } && b.Length > 0
                ? PdfContentInterpreter.DecodePdfTextString(b)
                : null;
        return Metadata.FromPdfInfo(
            Str("Title"),
            Str("Author"),
            Str("Subject"),
            Str("CreationDate"),
            Str("ModDate"));
    }

    private static bool HasNonWhitespaceText(List<PdfTextRun> runs)
    {
        for (int i = 0; i < runs.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(runs[i].Text)) return true;
        }
        return false;
    }
}

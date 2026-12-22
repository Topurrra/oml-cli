using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Pdf;

/// Pure managed PDF text-layer parser: xref/XRef streams, bounded filters,
/// ToUnicode & glyph encodings, intra-file parallel page extraction,
/// OCR-need detection, and structural Markdown layout recovery.
internal static class PdfParser
{
    public static Document Parse(byte[] bytes, ConvertOptions? options = null, BlockSink? sink = null)
    {
        var cancel = options?.Cancel ?? default;
        bool provenance = options?.Provenance == true;
        var doc = PdfDocument.Open(bytes);
        var meta = ReadInfoMetadata(doc);
        var pages = doc.ReadPages();
        if (pages.Count == 0)
            throw ConvertException.Malformed("PDF contains no pages");

        var extracted = new PdfPageExtract[pages.Count];
        if (pages.Count >= 4 && ParallelContext.Depth == 0)
        {
            Parallel.For(0, pages.Count, new ParallelOptions { CancellationToken = cancel }, i =>
            {
                ParallelContext.Depth++;
                try
                {
                    extracted[i] = PdfContentInterpreter.ExtractPage(doc, pages[i], provenance);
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
            {
                cancel.ThrowIfCancellationRequested();
                extracted[i] = PdfContentInterpreter.ExtractPage(doc, pages[i], provenance);
            }
        }

        var ocrPages = new List<uint>();
        bool anyText = false;
        for (int i = 0; i < extracted.Length; i++)
        {
            cancel.ThrowIfCancellationRequested();
            if (IsOutlinedTextPage(extracted[i]))
            {
                // Text drawn as glyph outlines: the few real characters left would be a silent loss.
                ocrPages.Add((uint)(i + 1));
            }
            else if (HasNonWhitespaceText(extracted[i].Runs))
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

        sink?.Begin(meta);
        var outDoc = PdfLayout.Assemble(extracted, provenance, options?.StripPageHeaders == true,
            legacyTables: options?.PdfTables == false, htmlTables: options?.HtmlTables == true,
            tableModel: options?.TableModel == true, sink: sink);
        outDoc.PageCount = pages.Count;
        for (int i = 0; i < extracted.Length; i++)
        {
            var page = extracted[i];
            if (page.IncompleteText is { } gap)
                outDoc.ExtractionWarnings.Add(new(i + 1, "low-confidence-text",
                    Region(page, gap[0], gap[1], gap[2], gap[3]), true));
            else if (!HasNonWhitespaceText(page.Runs))
                outDoc.ExtractionWarnings.Add(new(i + 1, "blank-page"));
        }
        outDoc.Metadata = meta;
        return outDoc;
    }

    private static float[]? Region(PdfPageExtract page, double x0, double y0, double x1, double y1)
    {
        var frame = page.CropBox ?? page.MediaBox;
        double x = frame is null ? 0 : Math.Min(frame[0], frame[2]);
        double y = frame is null ? 0 : Math.Min(frame[1], frame[3]);
        float[] result = [(float)(x0 - x), (float)(y0 - y), (float)(x1 - x), (float)(y1 - y)];
        return result.All(float.IsFinite) && result[2] > result[0] && result[3] > result[1] ? result : null;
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

    /// Thousands of curved filled paths with fewer than 50 characters of text: a poster or slide whose text was
    /// converted to outlines. (Across the ODL pages the next highest count is under 200.)
    internal static bool IsOutlinedTextPage(PdfPageExtract page)
    {
        if (page.CurvedFills < 500) return false;
        int chars = 0;
        foreach (var r in page.Runs)
        {
            foreach (char c in r.Text)
            {
                if (!char.IsWhiteSpace(c) && ++chars >= 50) return false;
            }
        }
        return true;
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

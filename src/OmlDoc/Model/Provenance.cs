namespace OmlDoc.Model;

/// Where a top-level block came from in the source document. Filled only when
/// <see cref="ConvertOptions.Provenance"/> is on; null otherwise (the default path allocates nothing).
public sealed class Provenance
{
    /// Source part: an OPC part path ("word/document.xml", "ppt/slides/slide3.xml",
    /// "xl/worksheets/sheet2.xml", "content.xml", an EPUB chapter) or null when the format has no parts.
    public string? Part { get; init; }

    /// 1-based page (PDF) or slide/sheet number where it is natural; 0 when not applicable.
    public int Page { get; init; }

    /// PDF only: [x0, y0, x1, y1] in PDF default user space: points (1/72 inch), origin at the
    /// bottom-left of the page's unrotated crop box, y grows upward, x0 &lt; x1 and y0 &lt; y1.
    public float[]? Bbox { get; init; }

    /// Spreadsheets only: A1-style cell range of the block ("A1:C10").
    public string? Range { get; init; }

    /// Zero-based element index inside <see cref="Part"/> (paragraph / shape / body-block order); -1 unknown.
    public int Index { get; init; } = -1;
}

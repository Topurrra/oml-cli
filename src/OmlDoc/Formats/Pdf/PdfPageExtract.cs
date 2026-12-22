namespace OmlDoc.Formats.Pdf;

internal readonly record struct PdfTextRun(
    double X,
    double Y,
    double EndX,
    double FontSize,
    bool Bold,
    bool Italic,
    bool Struck,
    string Text,
    double SpaceEm,
    double[]? CharXs = null,
    byte Dir = 0,
    double EndY = 0,
    // Provenance only: 1-based index into PdfPageExtract.Boxes (the run's user-space box before any direction
    // rewrite in PdfLayout); 0 = none. An int sits in the struct's existing padding, so the size is unchanged.
    int Box = 0);

internal readonly record struct PdfLinkBox(
    double X0,
    double Y0,
    double X1,
    double Y1,
    string Url);

/// An axis-aligned ruling line in page space: horizontal when Y0 == Y1, vertical when X0 == X1.
internal readonly record struct PdfRule(double X0, double Y0, double X1, double Y1)
{
    public bool Horizontal => Y1 - Y0 < X1 - X0;
}

internal sealed class PdfPageExtract
{
    public readonly List<PdfTextRun> Runs = [];
    public readonly List<PdfLinkBox> Links = [];
    public readonly List<PdfRule> Rules = [];
    public bool HasImages;
    /// Page MediaBox [x0 y0 x1 y1], when the page tree gives one.
    public double[]? MediaBox;
    /// Page CropBox (inherited through /Parent) for provenance and extraction warnings.
    public double[]? CropBox;
    /// Provenance only (null otherwise): original run boxes [x0, y0, x1, y1], indexed by PdfTextRun.Box - 1.
    public List<double[]>? Boxes;
    /// Union of text operator bounds where the font decoder dropped or replaced a glyph.
    public double[]? IncompleteText;
    /// Filled paths with curves: many of them on a page with almost no text means the text was drawn as outlines.
    public int CurvedFills;
}

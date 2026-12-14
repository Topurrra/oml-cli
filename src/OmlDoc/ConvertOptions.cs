namespace OmlDoc;

/// Options controlling extraction fidelity and rendering output.
public sealed record ConvertOptions
{
    public static readonly ConvertOptions Default = new();

    /// Compatibility preset matching Firecrawl anydoc 0.2.5 snapshot output.
    public static readonly ConvertOptions AnydocCompat = new()
    {
        EmitSpanMarkers = false,
        IncludeHidden = false,
        EmitHiddenNotice = false,
        IncludeComments = false,
        IncludeHeadersAndFooters = false,
        IncludeFormulas = false,
        EmitDeletedChangeNotice = false,
        IncludeFrontMatter = false,
        Charts = false,
        OrderedDecimalLists = false,
        StripPageHeaders = false,
        PdfTables = false,
        HtmlTables = false,
        TableModel = false,
    };

    /// Append [colspan=N] / [rowspan=M] markers on spanning GFM cells.
    public bool EmitSpanMarkers { get; init; } = true;

    /// Include hidden sheets, rows, columns, and slides instead of omitting them.
    public bool IncludeHidden { get; init; }

    /// Emit a one-line notice naming omitted hidden content and how to include it.
    public bool EmitHiddenNotice { get; init; } = true;

    /// Extract DOCX, XLSX, ODF, and PPTX comments as document notes.
    public bool IncludeComments { get; init; } = true;

    /// Extract and deduplicate headers and footers into a trailing section.
    public bool IncludeHeadersAndFooters { get; init; } = true;

    /// Include raw formula expressions alongside cached spreadsheet values.
    public bool IncludeFormulas { get; init; }

    /// Emit a notice when deleted tracked changes (w:del / text:deletion) are omitted.
    public bool EmitDeletedChangeNotice { get; init; } = true;

    /// Emit YAML front matter when document metadata is present.
    public bool IncludeFrontMatter { get; init; } = true;

    /// A decimal list whose source number text is only the number ("1", "1)") is written as a Markdown ordered
    /// list ("1."), not as bullets that carry the label. Letters, romans and composite numbers ("1.1") keep
    /// their label either way.
    public bool OrderedDecimalLists { get; init; } = true;

    /// Record Block.Source (part, page, bbox, range, index) on top-level blocks. Off by default;
    /// the Markdown is identical either way.
    public bool Provenance { get; init; }

    /// Complete chart extraction (all plot types, scatter, index-aligned cached points, XLSX chart parts).
    /// On by default since parser 3.16.0 (chart cached values are data in the file); off in AnydocCompat.
    public bool Charts { get; init; } = true;

    /// PDF only. Also drop a running header or footer that occurs on one page only: 1 to 3 rows at body size or smaller
    /// in the outer 9% of the page, set apart from the body by more than 1.9 line pitches. Position alone cannot tell
    /// such a block from content (a one-page document's title), so this is off by default and off in AnydocCompat.
    public bool StripPageHeaders { get; init; }

    /// PDF only. Table and column analysis: borderless tables from whitespace rivers, rules stacked per table,
    /// contents lists, line-number margins and prose columns kept out of tables, columns found beside a few spanning
    /// lines. On by default; off in AnydocCompat, which keeps the output of before it.
    public bool PdfTables { get; init; } = true;

    /// Write a table that has merged cells as an HTML table with colspan and rowspan (a pipe table cannot say it). For
    /// PDF, a merged cell of a ruled table is a missing internal rule, found only with this option. Off by default
    /// and in AnydocCompat: tables without merged cells stay pipe tables either way.
    public bool HtmlTables { get; init; }

    /// PDF only. A small trained model (gradient-boosted trees over the text layer; no image, no download) decides
    /// which lines of a table without rules carry on the cell above instead of starting a row. Needs PdfTables.
    public bool TableModel { get; init; }

    /// PDF only. A block of up to 3 rows at the page edge whose text says what it is (a cite-this or download notice,
    /// a copyright line, a DOI, ISSN or journal citation) is a running line and is dropped. Off by default, so the
    /// output stays what it was before this rule; needs PdfTables.
    public bool SignedLines { get; init; }
}

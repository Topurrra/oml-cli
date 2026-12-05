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
        OrderedDecimalLists = false,
    };

    /// Append [colspan=N] / [rowspan=M] markers on spanning GFM cells.
    public bool EmitSpanMarkers { get; init; } = true;

    /// Include hidden sheets, rows, columns, and slides instead of omitting them.
    public bool IncludeHidden { get; init; } = false;

    /// Emit a one-line notice naming omitted hidden content and how to include it.
    public bool EmitHiddenNotice { get; init; } = true;

    /// Extract DOCX, XLSX, ODF, and PPTX comments as document notes.
    public bool IncludeComments { get; init; } = true;

    /// Extract and deduplicate headers and footers into a trailing section.
    public bool IncludeHeadersAndFooters { get; init; } = true;

    /// Include raw formula expressions alongside cached spreadsheet values.
    public bool IncludeFormulas { get; init; } = false;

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
    public bool Provenance { get; init; } = false;

    /// Opt-in complete chart extraction (all plot types, scatter, index-aligned cached points,
    /// XLSX chart parts). Off by default so default output stays byte-identical.
    public bool Charts { get; init; } = false;
}

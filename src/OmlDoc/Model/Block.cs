namespace OmlDoc.Model;

/// One block-level piece of a document body.
public abstract record Block
{
    /// Source location of a top-level block; only set when ConvertOptions.Provenance is on.
    public Provenance? Source { get; set; }

    public sealed record Heading(byte Level, string? Anchor, IReadOnlyList<Inline> Content) : Block;
    public sealed record Paragraph(IReadOnlyList<Inline> Inlines) : Block;
    public sealed record ListBlock(List List) : Block;
    public sealed record TableBlock(Table Table) : Block
    {
        /// The first row repeats the previous page's header. Keep it in the physical grid
        /// for page-level inspection and omit it when rendering the continuous table.
        public bool ContinuesPrevious { get; internal set; }
    }
    public sealed record BlockQuote(IReadOnlyList<Block> Blocks) : Block;
    public sealed record CodeBlock(string? Lang, string Text) : Block;
    public sealed record Rule() : Block;
    public sealed record Math(string Tex) : Block;

    /// A heading with no anchor (the common case).
    public static Block HeadingBlock(byte level, IReadOnlyList<Inline> content) =>
        new Heading(level, null, content);
}

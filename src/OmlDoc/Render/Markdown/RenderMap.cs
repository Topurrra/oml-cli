using OmlDoc.Model;

namespace OmlDoc.Render.Markdown;

/// One piece of the Markdown output. Kind is frontMatter, block (a top-level body block),
/// headersFooters, note or notice. Start and End are UTF-16 offsets into the Markdown (End exclusive).
public sealed record RenderPiece(string Kind, Block? Block, int Start, int End);

/// The Markdown plus where each piece of it sits. Joining the pieces' text with "\n\n" and a final
/// "\n" gives back <see cref="Markdown"/> exactly.
public sealed record RenderMap(string Markdown, IReadOnlyList<RenderPiece> Pieces)
{
    public string TextOf(RenderPiece p) => Markdown.Substring(p.Start, p.End - p.Start);
}

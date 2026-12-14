using OmlDoc.Model;

namespace OmlDoc.Formats;

/// Takes a document's top-level blocks while its parser is still running. A parser that can tell
/// when its leading blocks are final calls Begin once its metadata is known, then Commit with the
/// list that becomes Document.Blocks whenever blocks[..end] will not change again.
internal abstract class BlockSink
{
    public abstract void Begin(DocumentMetadata? metadata);

    public abstract void Commit(List<Block> blocks, int end);

    /// Same as Commit, for a parser that commits every few blocks (a Word body): the sink need not
    /// push each batch to its reader at once.
    public virtual void Progress(List<Block> blocks, int end) => Commit(blocks, end);

    /// How many leading blocks the sink has already stamped with their provenance ordinal, so the
    /// parse's final pass can leave them alone. (The part and page of blocks nested in a table, list
    /// or quote are not stamped for a sink: it writes top-level blocks only.)
    public virtual int Stamped => 0;

    /// How many leading blocks the sink has rendered and written for good. Nothing reads those
    /// blocks again (each rendered alone, so it adds nothing to what later blocks need), so a
    /// parser that wants the memory back may replace them with Released.
    public virtual int Written => 0;

    /// What a parser leaves in place of a block the sink has written.
    public static readonly Block Released = new Block.Paragraph([]);

    /// Drops the blocks the sink has written, from `from` on, and returns where the next call starts.
    /// Blocks with a heading in them stay: a link to a heading that comes later is resolved against
    /// the headings of the whole document (their order gives each its fragment).
    public int Release(List<Block> blocks, int from)
    {
        int end = Math.Min(Written, blocks.Count);
        for (; from < end; from++)
            if (!Render.Markdown.Anchors.HoldsHeading(blocks[from])) blocks[from] = Released;
        return from;
    }
}

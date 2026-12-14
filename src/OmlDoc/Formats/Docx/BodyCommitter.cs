using OmlDoc.Model;

namespace OmlDoc.Formats.Docx;

/// Hands the main part's top-level blocks to a sink while the body is read. Body blocks are only ever
/// appended (a list or styled run still open sits outside the list until it closes), so everything in
/// the list at the time of a call is final. The first blocks go out at once; later ones in batches.
/// Blocks the sink has written are dropped from the list, so a long body is not held whole.
internal sealed class BodyCommitter(BlockSink sink, bool provenance, string part)
{
    private const int Batch = 64;
    private int _stamped;
    private int _sent;
    private int _released;

    /// Blocks stamped with their ordinal so far (the final pass starts after them).
    public int Stamped => _stamped;

    public void Commit(List<Block> blocks)
    {
        int n = blocks.Count;
        if (n == _sent || (_sent != 0 && n - _sent < Batch)) return;
        if (provenance)
        {
            // The same ordinals ProvenanceFill.Ordinals gives the finished list.
            for (; _stamped < n; _stamped++)
                blocks[_stamped].Source ??= new Provenance { Part = part, Index = _stamped };
        }
        sink.Progress(blocks, n);
        _sent = n;
        _released = sink.Release(blocks, _released);
    }
}

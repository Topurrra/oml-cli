using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Rtf;

/// RTF table assembly: cell properties captured at `\cellx` time, per-depth
/// row accumulation (nested tables live at `\itap` depth); the canonical
/// grid construction is the shared edge-based assembly.
internal sealed class TableState
{
    private sealed class RowBuild
    {
        public List<(List<Block> Blocks, CellProp Prop)> Cells = [];
        public bool Header;
    }

    private sealed class TableBuild
    {
        public List<RowBuild> Rows = [];
        /// Props declared by the current `\trowd ... \cellx` run.
        public List<CellProp> RowProps = [];
        public int PropCursor;
        public CellProp PendingProp = new();
        public RowBuild Row = new();
        public bool RowHeader;
    }

    private readonly List<TableBuild> _tables = [];
    private readonly List<List<Block>> _cellBlocks = [[]];
    private readonly List<StyledRun> _cellRuns = [new()];

    /// Deepest depth with a builder allocated.
    public int Depth() => _tables.Count;

    private TableBuild TableAt(int depth)
    {
        while (_tables.Count < depth) _tables.Add(new TableBuild());
        EnsureCellDepth(depth);
        return _tables[depth - 1];
    }

    private void EnsureCellDepth(int depth)
    {
        while (_cellBlocks.Count < depth) _cellBlocks.Add([]);
        while (_cellRuns.Count < depth) _cellRuns.Add(new StyledRun());
    }

    private List<Block> CellBlockAt(int depth)
    {
        EnsureCellDepth(depth);
        return _cellBlocks[depth - 1];
    }

    private void FlushCellRun(int depth)
    {
        EnsureCellDepth(depth);
        _cellRuns[depth - 1].Flush(_cellBlocks[depth - 1]);
    }

    /// `\trowd`: reset the row's declared properties.
    public void BeginRow(int depth)
    {
        var t = TableAt(depth);
        t.RowProps.Clear();
        t.PropCursor = 0;
        t.PendingProp = new CellProp();
        t.RowHeader = false;
    }

    /// `\trhdr`: the row repeats as a header.
    public void MarkHeaderRow(int depth) => TableAt(depth).RowHeader = true;

    /// The property slot the next `\cellx` will seal.
    public CellProp PendingProp(int depth) => TableAt(depth).PendingProp;

    /// `\cellxN`: seal the pending properties with the right boundary.
    public void DeclareCell(int depth, long right)
    {
        var t = TableAt(depth);
        var prop = t.PendingProp;
        t.PendingProp = new CellProp();
        prop.Right = right;
        t.RowProps.Add(prop);
    }

    /// A paragraph ended inside a cell at `depth`.
    public void PushCellParagraph(int depth, BlockStyle? style, List<Inline> inlines)
    {
        EnsureCellDepth(depth);
        var blocks = _cellBlocks[depth - 1];
        var run = _cellRuns[depth - 1];
        if (style is { } s) run.Push(s, inlines, blocks);
        else
        {
            run.Flush(blocks);
            if (!Inline.AreEmpty(inlines)) blocks.Add(new Block.Paragraph(inlines));
        }
    }

    /// Whether unfinished cell content is pending at `depth`.
    public bool HasPendingCell(int depth)
    {
        FlushCellRun(depth);
        return CellBlockAt(depth).Count > 0;
    }

    /// Whether a row at `depth` is partially built (pending cell content or
    /// already-closed cells awaiting their `\row`).
    public bool HasPartialRow(int depth) =>
        HasPendingCell(depth) || (depth >= 1 && depth <= _tables.Count && _tables[depth - 1].Row.Cells.Count > 0);

    /// `\cell` / `\nestcell`: close the cell, folding in any completed
    /// deeper table.
    public void EndCell(int depth, BlockStyle? style, List<Inline> inlines)
    {
        PushCellParagraph(depth, style, inlines);
        FlushCellRun(depth);
        // A deeper completed table belongs inside this cell.
        FlushIntoCell(depth + 1, depth);
        var blocks = CellBlockAt(depth);
        _cellBlocks[depth - 1] = [];
        var t = TableAt(depth);
        var prop = t.PropCursor < t.RowProps.Count ? CopyProp(t.RowProps[t.PropCursor]) : new CellProp();
        t.PropCursor++;
        t.Row.Cells.Add((blocks, prop));
    }

    /// `\row` / `\nestrow`: close the row (its last cell must already be
    /// closed by the caller).
    public void EndRow(int depth)
    {
        var t = TableAt(depth);
        var row = t.Row;
        t.Row = new RowBuild();
        row.Header = t.RowHeader;
        t.PropCursor = 0;
        if (row.Cells.Count > 0) t.Rows.Add(row);
    }

    /// Take the finished table at `depth` as a block, if it has any rows.
    public Block? TakeTable(int depth)
    {
        if (_tables.Count < depth || _tables[depth - 1].Rows.Count == 0) return null;
        var t = _tables[depth - 1];
        _tables[depth - 1] = new TableBuild();
        var rows = t.Rows.Select(r => new GridRow { Cells = r.Cells, Header = r.Header }).ToList();
        return Grid.BuildEdgeTable(rows);
    }

    /// Build a finished table at `depth` into cell blocks one level up.
    private void FlushIntoCell(int depth, int into)
    {
        if (TakeTable(depth) is { } block)
        {
            FlushCellRun(into);
            CellBlockAt(into).Add(block);
        }
    }

    /// Collapse any dangling nested tables outward into their parent cells.
    public void CollapseNested()
    {
        for (int depth = _tables.Count; depth >= 2; depth--) FlushIntoCell(depth, depth - 1);
    }

    private static CellProp CopyProp(CellProp p) => new()
    {
        MergeFirst = p.MergeFirst,
        MergeCont = p.MergeCont,
        VmergeFirst = p.VmergeFirst,
        VmergeCont = p.VmergeCont,
        Right = p.Right,
    };
}

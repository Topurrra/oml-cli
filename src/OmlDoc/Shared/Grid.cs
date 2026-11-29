using OmlDoc.Model;

namespace OmlDoc.Shared;

/// Merge/boundary properties of one cell.
public sealed class CellProp
{
    /// First cell of a horizontally merged set.
    public bool MergeFirst { get; set; }

    /// Horizontal continuation: folds into the preceding first cell.
    public bool MergeCont { get; set; }

    /// First cell of a vertically merged chain.
    public bool VmergeFirst { get; set; }

    /// Vertical continuation: covered by the chain's origin above.
    public bool VmergeCont { get; set; }

    /// The cell's right boundary in twips - vertical merge chains match on
    /// actual boundaries, not cell ordinals.
    public long Right { get; set; }
}

/// One logical row: its cells with their properties, and whether the row is
/// a header row.
public sealed class GridRow
{
    public List<(List<Block> Blocks, CellProp Prop)> Cells { get; set; } = [];
    public bool Header { get; set; }
}

/// Edge-based table assembly shared by RTF (cellx boundaries) and binary
/// DOC (TAP rgdxaCenter boundaries): grid columns come from the clustered
/// union of every row's cell edges, horizontal merges collapse into column
/// spans, and vertical chains start at an explicit restart flag and are
/// continued by continuation cells whose boundaries match the chain's.
public static class Grid
{
    private sealed class Origin
    {
        public List<Block> Blocks = [];
        public int ColL;
        public int ColR;
        public uint RowSpan = 1;
        public bool VmergeFirst;
        public bool Covered;
    }

    /// Assemble logical rows into the canonical grid.
    public static Block? BuildEdgeTable(List<GridRow> rows)
    {
        // Producer boundary jitter under this threshold clusters into one edge.
        const long edgeTolerance = 10;
        int headerRows = rows.TakeWhile(r => r.Header).Count();

        // Normalize each row's right edges to be strictly increasing (cells
        // past the declared boundaries get synthetic edges), then cluster
        // the union into the global column-edge list.
        var rowsEdged = new List<List<(List<Block> Blocks, CellProp Prop)>>();
        foreach (var row in rows)
        {
            long last = long.MinValue;
            var cells = new List<(List<Block>, CellProp)>();
            foreach (var (blocks, prop) in row.Cells)
            {
                if (prop.Right <= last) prop.Right = last + 1;
                last = prop.Right;
                cells.Add((blocks, prop));
            }
            rowsEdged.Add(cells);
        }
        var edges = rowsEdged.SelectMany(r => r).Select(c => c.Prop.Right).ToList();
        edges.Sort();
        var clusters = new List<long>();
        foreach (var e in edges)
        {
            if (clusters.Count == 0 || e - clusters[^1] > edgeTolerance) clusters.Add(e);
        }
        int ColOf(long x)
        {
            int lo = 0, hi = clusters.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (clusters[mid] < x - edgeTolerance) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        var originRows = new List<List<Origin>>();
        foreach (var row in rowsEdged)
        {
            var outRow = new List<Origin>();
            int col = 0;
            int idx = 0;
            while (idx < row.Count)
            {
                var (blocks, prop) = row[idx++];
                var merged = blocks;
                long right = prop.Right;
                if (prop.MergeFirst)
                {
                    while (idx < row.Count && row[idx].Prop.MergeCont)
                    {
                        var (b, p) = row[idx++];
                        merged.AddRange(b);
                        right = p.Right;
                    }
                }
                int colR = Math.Max(ColOf(right) + 1, col + 1);
                outRow.Add(new Origin
                {
                    Blocks = merged,
                    ColL = col,
                    ColR = colR,
                    VmergeFirst = prop.VmergeFirst,
                    Covered = prop.VmergeCont,
                });
                col = colR;
            }
            originRows.Add(outRow);
        }

        // Vertical chains keyed by the origin's exact column range.
        var active = new Dictionary<(int, int), (int Row, int Idx)>();
        for (int r = 0; r < originRows.Count; r++)
        {
            var nextActive = new Dictionary<(int, int), (int, int)>();
            for (int i = 0; i < originRows[r].Count; i++)
            {
                var origin = originRows[r][i];
                var range = (origin.ColL, origin.ColR);
                if (origin.Covered)
                {
                    if (active.TryGetValue(range, out var chain))
                    {
                        originRows[chain.Row][chain.Idx].RowSpan++;
                        nextActive[range] = chain;
                        continue;
                    }
                    // Continuation without a matching chain: keep it visible.
                    origin.Covered = false;
                }
                if (origin.VmergeFirst) nextActive[range] = (r, i);
            }
            active = nextActive;
        }

        var builder = new GridBuilder();
        foreach (var row in originRows)
        {
            builder.NextRow();
            foreach (var origin in row)
            {
                uint span = (uint)(origin.ColR - origin.ColL);
                if (origin.Covered)
                {
                    for (int s = 0; s < span; s++) builder.Covered();
                }
                else
                {
                    builder.Place(Cell.Spanning(origin.Blocks, span, origin.RowSpan));
                }
            }
        }
        var table = builder.Finish(TableKind.Data);
        if (table.Grid.Count == 0) return null;
        table.HeaderRows = Header.ResolveHeaderRows(table, headerRows);
        return new Block.TableBlock(table);
    }
}

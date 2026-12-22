using OmlDoc.Package;

namespace OmlDoc.Model;

/// What a table is for.
public enum TableKind
{
    Data,
    Layout,
}

/// One position in a Table grid: either a cell or the shadow of one.
public abstract record CellSlot
{
    public sealed record Origin(Cell Cell) : CellSlot;
    public sealed record Covered(int OriginRow, int OriginCol) : CellSlot;
}

/// A table cell and the extent it spans.
public sealed class Cell
{
    public IReadOnlyList<Block> Blocks { get; set; }
    public uint ColSpan { get; set; }
    public uint RowSpan { get; set; }

    public Cell(IReadOnlyList<Block> blocks, uint colSpan = 1, uint rowSpan = 1)
    {
        Blocks = blocks;
        ColSpan = colSpan;
        RowSpan = rowSpan;
    }

    public static Cell FromInlines(IReadOnlyList<Inline> inlines) =>
        new([new Block.Paragraph(inlines)]);

    public static Cell Spanning(IReadOnlyList<Block> blocks, uint colSpan, uint rowSpan) =>
        new(blocks, Math.Max(colSpan, 1u), Math.Max(rowSpan, 1u));

    /// True when the cell holds nothing that would render: only paragraphs
    /// count toward emptiness, so a cell with a table or list is never empty.
    public bool IsEmpty()
    {
        foreach (var b in Blocks)
        {
            if (b is Block.Paragraph p)
            {
                if (!Inline.AreEmpty(p.Inlines)) return false;
            }
            else return false;
        }
        return true;
    }
}

/// Canonical table grid. Invariant: every logical grid position appears exactly
/// once - content/spans only on the origin slot, each spanned position holds a
/// Covered marker pointing back at its origin.
public sealed class Table
{
    public List<List<CellSlot>> Grid { get; set; } = [];
    public int HeaderRows { get; set; }
    public TableKind Kind { get; set; }
    internal bool IsPlainTextOnly { get; set; }

    /// A plain-text table whose cells hold links (xlsx cell hyperlinks): anchor targets in it count.
    internal bool HasLinks { get; set; }

    /// Spreadsheet cell range of the grid ("A1:D20"); set only when Provenance is on.
    internal string? SourceRange { get; set; }


    /// Spreadsheet provenance. Maps visible grid indices to zero-based source positions.
    /// An omitted axis map means that axis is contiguous and starts at zero.
    public string? SheetName { get; internal set; }
    public IReadOnlyList<uint>? SourceRows { get; internal set; }
    public IReadOnlyList<uint>? SourceColumns { get; internal set; }
    /// Build a plain span-less table from rows of cells (spreadsheets, CSV).
    public static Table FromRows(List<List<Cell>> rows, int headerRows, TableKind kind)
    {
        var b = new GridBuilder();
        foreach (var row in rows)
        {
            b.NextRow();
            foreach (var cell in row)
            {
                b.Place(new Cell(cell.Blocks, 1, 1));
            }
        }
        var table = b.Finish(kind);
        table.HeaderRows = headerRows;
        return table;
    }

    public bool IsSingleCell() =>
        Grid.Count == 1 && Grid[0].Count == 1 && Grid[0][0] is CellSlot.Origin;
}

/// Sole constructor for Table grids. Enforces the exactly-once invariant.
public sealed class GridBuilder
{
    private readonly List<List<CellSlot>> _grid = [];
    private readonly Dictionary<(int Row, int Col), (int OriginRow, int OriginCol)> _pending = [];
    private ulong _expansion;
    private bool _keepCoveredTail;

    public void NextRow() => _grid.Add([]);

    /// Treat covered positions as content when trimming trailing rows.
    public void KeepCoveredTail() => _keepCoveredTail = true;

    private int RowIndex()
    {
        if (_grid.Count == 0) _grid.Add([]);
        return _grid.Count - 1;
    }

    private void SkipPending(int row)
    {
        while (_pending.Remove((row, _grid[row].Count), out var origin))
        {
            _grid[row].Add(new CellSlot.Covered(origin.OriginRow, origin.OriginCol));
        }
    }

    /// Place a cell at the next free position of the current row.
    public void Place(Cell cell)
    {
        ulong area = (ulong)Math.Max(cell.ColSpan, 1u) * Math.Max(cell.RowSpan, 1u);
        _expansion = SaturatingAdd(_expansion, area - 1);
        if (_expansion > Limits.MaxExpansion)
        {
            throw ConvertException.ResourceLimit("max_expansion", "table span expansion exceeds the content budget");
        }
        int row = RowIndex();
        SkipPending(row);
        int col = _grid[row].Count;
        int colSpan = (int)Math.Max(cell.ColSpan, 1u);
        int rowSpan = (int)Math.Max(cell.RowSpan, 1u);
        for (int dc = 1; dc < colSpan; dc++)
        {
            if (_pending.ContainsKey((row, col + dc))) { colSpan = dc; break; }
        }
        bool broken = false;
        for (int dr = 1; dr < rowSpan && !broken; dr++)
        {
            for (int dc = 0; dc < colSpan; dc++)
            {
                if (_pending.ContainsKey((row + dr, col + dc))) { rowSpan = dr; broken = true; break; }
            }
        }
        Cell stored = (colSpan == (int)cell.ColSpan && rowSpan == (int)cell.RowSpan)
            ? cell
            : new Cell(cell.Blocks, (uint)colSpan, (uint)rowSpan);
        _grid[row].Add(new CellSlot.Origin(stored));
        for (int dr = 0; dr < rowSpan; dr++)
        {
            for (int dc = 0; dc < colSpan; dc++)
            {
                if (dr == 0 && dc == 0) continue;
                _pending[(row + dr, col + dc)] = (row, col);
            }
        }
    }

    /// Consume one explicitly-written covered position (ODF). Returns false
    /// when no span accounts for it - the stray marker becomes an empty cell.
    public bool Covered()
    {
        int row = RowIndex();
        int col = _grid[row].Count;
        if (_pending.Remove((row, col), out var origin))
        {
            _grid[row].Add(new CellSlot.Covered(origin.OriginRow, origin.OriginCol));
            return true;
        }
        _grid[row].Add(new CellSlot.Origin(new Cell([])));
        return false;
    }

    public Table Finish(TableKind kind)
    {
        var byRow = new Dictionary<int, List<int>>();
        foreach (var (row, col) in _pending.Keys)
        {
            if (row < _grid.Count)
            {
                if (!byRow.TryGetValue(row, out var cols)) { cols = []; byRow[row] = cols; }
                cols.Add(col);
            }
        }
        foreach (var (row, cols) in byRow)
        {
            cols.Sort();
            foreach (int col in cols)
            {
                while (_grid[row].Count < col) _grid[row].Add(new CellSlot.Origin(new Cell([])));
                var origin = _pending[(row, col)];
                _pending.Remove((row, col));
                _grid[row].Add(new CellSlot.Covered(origin.OriginRow, origin.OriginCol));
            }
        }
        // Drop trailing all-empty rows.
        while (_grid.Count > 0 && _grid[^1].All(s => s switch
        {
            CellSlot.Origin c => c.Cell.IsEmpty(),
            CellSlot.Covered => !_keepCoveredTail,
            _ => true,
        }))
        {
            _grid.RemoveAt(_grid.Count - 1);
        }
        // Clamp stored spans to the surviving grid.
        int rows = _grid.Count;
        for (int r = 0; r < rows; r++)
        {
            int width = _grid[r].Count;
            for (int c = 0; c < width; c++)
            {
                if (_grid[r][c] is CellSlot.Origin origin)
                {
                    origin.Cell.RowSpan = Math.Min(origin.Cell.RowSpan, (uint)(rows - r));
                    origin.Cell.ColSpan = Math.Min(origin.Cell.ColSpan, (uint)(width - c));
                }
            }
        }
        return new Table { Grid = _grid, HeaderRows = 0, Kind = kind };
    }

    private static ulong SaturatingAdd(ulong a, ulong b)
    {
        ulong sum = a + b;
        return sum < a ? ulong.MaxValue : sum;
    }
}

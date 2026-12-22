// ODF tables: canonical grid construction with covered-cell consumption,
// repeats honored in every container, a hard expansion budget for repeat
// expansion, and typed value-attribute fallback for cells without display
// text.
//
// Empty filler runs inside the used range materialize fully so every later
// cell keeps its source coordinates; only trailing filler (empty rows at the
// end, empty cells at a row's end) is elided. All materialization is charged
// against the fixed expansion budget.

using System.Text;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Odf;

internal static partial class OdfTable
{
    public static List<Block> ParseTable(XmlElement elem, OdfCtx ctx) => ParseTable(elem, ctx, sheet: false);

    private static List<Block> ParseTable(XmlElement elem, OdfCtx ctx, bool sheet, TableState? streamed = null)
    {
        var state = streamed;
        if (state is null)
        {
            state = new TableState { Checkboxes = ReadCheckboxes(elem), Sheet = sheet };
            CollectHiddenCols(elem, state);
            WalkRows(elem, ctx, state, true);
        }
        else
        {
            EndHeaderRegion(state);
        }
        var table = state.Builder.Finish(TableKind.Data);
        if (state.HiddenRowsOmitted > 0 || state.HiddenColsOmitted.Count > 0)
        {
            ctx.Notices.AddRange(Sheet.Xlsx.BuildHiddenNotices(
                [], state.HiddenRowsOmitted, state.HiddenColsOmitted.Count, ctx.Options));
        }
        if (table.Grid.Count == 0) return [];
        if (sheet && ctx.Options.Provenance)
        {
            table.SheetName = elem.Attr(Ns.Table, "name") ?? "";
            if (state.HiddenRowGaps.Count > 0)
            {
                var rows = new uint[table.Grid.Count];
                ulong offset = 0;
                for (int i = 0; i < rows.Length; i++)
                {
                    offset = SatAdd(offset, state.HiddenRowGaps.GetValueOrDefault((ulong)i));
                    if (offset >= (ulong)(int.MaxValue - i))
                        throw ConvertException.ResourceLimit("max_rows", "sheet coordinates exceed the row limit");
                    rows[i] = (uint)i + (uint)offset;
                }
                table.SourceRows = rows;
            }
            if (state.HiddenColsOmitted.Count > 0)
            {
                int width = table.Grid.Max(r => r.Count);
                table.SourceColumns = Enumerable.Range(0, width + state.HiddenColsOmitted.Count)
                    .Where(c => !state.HiddenColsOmitted.Contains(c)).Take(width).Select(c => (uint)c).ToArray();
            }
        }
        table.HeaderRows = Header.ResolveHeaderRows(table, state.HeaderRows);
        return [new Block.TableBlock(table)];
    }

    /// One sheet of a spreadsheet body. With a row sink the parser already handed every row of
    /// the sheets to it, and the tables are finished from what it built.
    public static List<Block> ParseSpreadsheet(XmlElement sheet, OdfCtx ctx, SheetRowSink? rows = null)
    {
        var allTables = sheet.ChildElems().Where(e => e.Is(Ns.Table, "table")).ToList();
        bool checkHiddenSheet = ctx.Options.IncludeHidden || ctx.Options.EmitHiddenNotice;
        var selected = new List<(XmlElement Elem, string Name, bool IsHidden)>(allTables.Count);
        var hiddenNames = new List<string>();
        foreach (var t in allTables)
        {
            string name = t.Attr(Ns.Table, "name") ?? "";
            bool isHidden = checkHiddenSheet && ctx.Styles.IsTableHidden(t.Attr(Ns.Table, "style-name"));
            if (isHidden && !ctx.Options.IncludeHidden)
            {
                hiddenNames.Add(name);
                continue;
            }
            selected.Add((t, name, isHidden));
        }

        bool multiSheet = selected.Count > 1;
        var blocks = new List<Block>();
        int sheetNo = 0;
        foreach (var (table, name, isHidden) in selected)
        {
            sheetNo++;
            var content = ParseTable(table, ctx, sheet: true, rows?.Take(table));
            if (content.Count == 0) continue;
            int sheetFirstBlock = blocks.Count;
            if (multiSheet || isHidden)
            {
                string heading = isHidden ? $"{name} (hidden)" : name;
                blocks.Add(Block.HeadingBlock(2, [Inline.Plain(heading)]));
            }
            blocks.AddRange(content);
            if (ctx.Options.Provenance) ProvenanceFill.Sheet(blocks, sheetFirstBlock, "content.xml", sheetNo);
            ctx.Sink?.Commit(blocks, blocks.Count);
        }
        if (hiddenNames.Count > 0 && !ctx.Options.IncludeHidden && ctx.Options.EmitHiddenNotice)
        {
            ctx.Notices.AddRange(Sheet.Xlsx.BuildHiddenNotices(hiddenNames, 0, 0, ctx.Options));
        }
        return blocks;
    }

    private static void EndHeaderRegion(TableState state)
    {
        if (state.HeaderRegion is null) return;
        if (state.HeaderRows == 0) state.HeaderRows = state.RowsEmitted - state.HeaderRegionStart;
        state.HeaderRegion = null;
    }

    internal sealed class TableState
    {
        /// The open top-level table-header-rows while its rows are streamed, and RowsEmitted
        /// when it began.
        public XmlElement? HeaderRegion;
        public int HeaderRegionStart;

        public GridBuilder Builder { get; } = new();

        /// Grid slots produced by expansion, checked against the fixed budget.
        public ulong Expansion;

        /// Text bytes duplicated by expansion, checked against their own budget.
        public ulong ExpansionBytes;
        public ulong PendingRows;

        /// Spreadsheet grid: a cell whose content is blank (an empty or
        /// whitespace-only paragraph) is an empty cell, and a row of them is
        /// an empty row, the same as the streaming reader that renders the
        /// default Markdown sees them.
        public bool Sheet;
        public int HeaderRows;
        public int RowsEmitted;
        public int HiddenRowsOmitted;
        public Dictionary<ulong, ulong> HiddenRowGaps { get; } = [];
        public List<(int Start, int EndExclusive)> HiddenColRanges { get; } = [];
        public HashSet<int> HiddenColsOmitted { get; } = [];

        public bool IsHiddenCol(int col)
        {
            foreach (var (s, e) in HiddenColRanges)
                if (col >= s && col < e) return true;
            return false;
        }

        /// The sheet's form checkboxes by control id, as the inlines a
        /// `draw:control` in a cell expands to.
        public Dictionary<string, List<Inline>> Checkboxes { get; set; } = new();

        public void Charge(ulong cells)
        {
            Expansion = SatAdd(Expansion, cells);
            if (Expansion > Limits.MaxExpansion)
            {
                throw ConvertException.ResourceLimit(
                    "max_expansion", "table repeat expansion exceeds the content budget");
            }
        }

        /// Charge text bytes that repeat expansion duplicates: the slot budget
        /// bounds positions, this bounds the amplified content itself.
        public void ChargeBytes(ulong bytes)
        {
            ExpansionBytes = SatAdd(ExpansionBytes, bytes);
            if (ExpansionBytes > Limits.MaxExpansionTextBytes)
            {
                throw ConvertException.ResourceLimit(
                    "max_expansion_text_bytes",
                    "table repeat expansion duplicates more text than the budget");
            }
        }
    }

    /// Checkbox controls declared in the table's `office:forms`. The mixed
    /// ("unknown") state has no token and is left out.
    private static Dictionary<string, List<Inline>> ReadCheckboxes(XmlElement table)
    {
        var output = new Dictionary<string, List<Inline>>();
        foreach (var forms in table.FindAll(Ns.Office, "forms"))
        {
            foreach (var cb in forms.Descendants(Ns.Form, "checkbox"))
            {
                if ((cb.AttrQualified(Ns.Xml, "id") ?? cb.Attr(Ns.Form, "id")) is not { } id) continue;
                string? state = cb.Attr(Ns.Form, "current-state") ?? cb.Attr(Ns.Form, "state");
                bool checkedState;
                switch (state)
                {
                    case "checked": checkedState = true; break;
                    case "unchecked" or null: checkedState = false; break;
                    default: continue;
                }
                var inlines = new List<Inline> { new Inline.Checkbox(checkedState) };
                string label = cb.Attr(Ns.Form, "label") is { } raw ? Text.CleanText(raw) : "";
                if (label.Length != 0) inlines.Add(Inline.Plain($" {label}"));
                output[id] = inlines;
            }
        }
        return output;
    }

    /// Append the checkboxes anchored in a cell after its content, on the same
    /// line. Controls under `table:shapes` are anchored to the page by
    /// coordinates alone, so they are not placed.
    private static void AppendCellCheckboxes(
        XmlElement cell, Dictionary<string, List<Inline>> checkboxes, List<Block> blocks)
    {
        foreach (var control in cell.FindAll(Ns.Draw, "control"))
        {
            if (control.Attr(Ns.Draw, "control") is not { } id ||
                !checkboxes.TryGetValue(id, out var found)) continue;
            if (blocks.Count > 0 && blocks[^1] is Block.Paragraph para)
            {
                var merged = new List<Inline>(para.Inlines) { Inline.Plain(" ") };
                merged.AddRange(found);
                blocks[^1] = new Block.Paragraph(merged);
            }
            else
            {
                blocks.Add(new Block.Paragraph(found));
            }
        }
    }

    /// One parsed cell of a row template, reused across row repeats.
    private abstract record RowCell
    {
        public sealed record Covered(ulong Repeat) : RowCell;
        public sealed record Cell(ulong Repeat, uint ColSpan, uint RowSpan, List<Block> Blocks, ulong Bytes) : RowCell;
    }

    private static void WalkRows(XmlElement container, OdfCtx ctx, TableState state, bool top)
    {
        foreach (var child in container.ChildElems())
        {
            if (child.Ns != Ns.Table) continue;
            switch (child.Local)
            {
                case "table-header-rows":
                {
                    int before = state.RowsEmitted;
                    WalkRows(child, ctx, state, false);
                    if (top && state.HeaderRows == 0) state.HeaderRows = state.RowsEmitted - before;
                    break;
                }
                case "table-rows":
                case "table-row-group":
                    WalkRows(child, ctx, state, false);
                    break;
                case "table-row":
                    WalkRow(child, ctx, state);
                    break;
            }
        }
    }

    private static void WalkRow(XmlElement row, OdfCtx ctx, TableState state)
    {
        ulong repeat = Math.Max(ParseU64(row.Attr(Ns.Table, "number-rows-repeated")) ?? 1ul, 1ul);
        if (!ctx.Options.IncludeHidden && ctx.Options.EmitHiddenNotice &&
            row.Attr(Ns.Table, "visibility") is "collapse" or "filter")
        {
            if (state.Sheet && ctx.Options.Provenance)
            {
                ulong at = SatAdd((ulong)state.RowsEmitted, state.PendingRows);
                state.HiddenRowGaps[at] = SatAdd(state.HiddenRowGaps.GetValueOrDefault(at), repeat);
            }
            if (!RowIsEmpty(row))
            {
                state.HiddenRowsOmitted += (int)Math.Min(repeat, int.MaxValue);
            }
            return;
        }
        EmitRow(row, ctx, state, repeat);
    }

    private static void CollectHiddenCols(XmlElement table, TableState state)
    {
        int col = 0;
        foreach (var child in table.ChildElems())
        {
            if (child.Is(Ns.Table, "table-columns") || child.Is(Ns.Table, "table-header-columns")
                || child.Is(Ns.Table, "table-column-group"))
            {
                foreach (var sub in child.Descendants(Ns.Table, "table-column"))
                {
                    int rep = (int)Math.Min(
                        Math.Max(ParseU64(sub.Attr(Ns.Table, "number-columns-repeated")) ?? 1ul, 1ul), 100_000ul);
                    if (sub.Attr(Ns.Table, "visibility") is "collapse" or "filter")
                        state.HiddenColRanges.Add((col, col + rep));
                    col += rep;
                }
            }
            else if (child.Is(Ns.Table, "table-column"))
            {
                int rep = (int)Math.Min(
                    Math.Max(ParseU64(child.Attr(Ns.Table, "number-columns-repeated")) ?? 1ul, 1ul), 100_000ul);
                if (child.Attr(Ns.Table, "visibility") is "collapse" or "filter")
                    state.HiddenColRanges.Add((col, col + rep));
                col += rep;
            }
        }
    }

    private static void EmitRow(XmlElement row, OdfCtx ctx, TableState state, ulong repeat)
    {
        if (RowIsEmpty(row))
        {
            state.PendingRows = SatAdd(state.PendingRows, repeat);
            return;
        }
        // Parse the row template exactly once: repeated rows clone the parsed
        // cells instead of reparsing, so per-parse side effects (notes, assets)
        // happen once and the duplicated text bytes are charged up front.
        var cells = ParseRowCells(row, ctx, state);
        if (state.Sheet && TemplateIsEmpty(cells))
        {
            state.PendingRows = SatAdd(state.PendingRows, repeat);
            return;
        }
        // Materialize any buffered empty gap first, in full: rows after the gap
        // keep their source coordinates. The rows are charged so a pathological
        // gap hits the budget instead of memory.
        if (state.PendingRows > 0)
        {
            state.Charge(state.PendingRows);
            for (ulong i = 0; i < state.PendingRows; i++)
            {
                state.Builder.NextRow();
                state.RowsEmitted++;
            }
            state.PendingRows = 0;
        }
        state.Charge(repeat == 0 ? 0 : repeat - 1);
        foreach (var cell in cells)
        {
            if (cell is RowCell.Cell parsed)
            {
                ulong copies = SatMul(repeat, parsed.Repeat);
                state.ChargeBytes(SatMul(parsed.Bytes, copies == 0 ? 0 : copies - 1));
            }
        }
        for (ulong i = 0; i < repeat; i++)
        {
            state.Builder.NextRow();
            state.RowsEmitted++;
            EmitParsedCells(cells, state);
        }
    }

    /// Parse one row's cells into the reusable template.
    private static List<RowCell> ParseRowCells(
        XmlElement row, OdfCtx ctx, TableState state)
    {
        var output = new List<RowCell>();
        bool omitHiddenCols = !ctx.Options.IncludeHidden && ctx.Options.EmitHiddenNotice
            && state.HiddenColRanges.Count > 0;
        int colCursor = 0;
        foreach (var cell in row.ChildElems())
        {
            ulong repeat = Math.Max(ParseU64(cell.Attr(Ns.Table, "number-columns-repeated")) ?? 1ul, 1ul);
            if (cell.Is(Ns.Table, "covered-table-cell"))
            {
                if (omitHiddenCols)
                {
                    ulong visibleRep = 0;
                    for (ulong i = 0; i < repeat; i++)
                    {
                        if (state.IsHiddenCol(colCursor)) state.HiddenColsOmitted.Add(colCursor);
                        else visibleRep++;
                        colCursor++;
                    }
                    if (visibleRep > 0) output.Add(new RowCell.Covered(visibleRep));
                }
                else
                {
                    output.Add(new RowCell.Covered(repeat));
                    colCursor += (int)Math.Min(repeat, 100_000ul);
                }
                continue;
            }
            if (!cell.Is(Ns.Table, "table-cell")) continue;
            if (omitHiddenCols)
            {
                ulong visibleRep = 0;
                ulong checkedRep = Math.Min(repeat, 100_000ul);
                for (ulong i = 0; i < checkedRep; i++)
                {
                    if (state.IsHiddenCol(colCursor)) state.HiddenColsOmitted.Add(colCursor);
                    else visibleRep++;
                    colCursor++;
                }
                if (repeat > checkedRep) visibleRep += repeat - checkedRep;
                if (visibleRep == 0) continue;
                repeat = visibleRep;
            }
            else
            {
                colCursor += (int)Math.Min(repeat, 100_000ul);
            }
            uint colSpan = Math.Max(ParseU32(cell.Attr(Ns.Table, "number-columns-spanned")) ?? 1u, 1u);
            uint rowSpan = Math.Max(ParseU32(cell.Attr(Ns.Table, "number-rows-spanned")) ?? 1u, 1u);
            var blocks = CellBlocks(cell, ctx);
            if (state.Sheet && BlocksAreBlank(blocks)) blocks = [];
            AppendCellCheckboxes(cell, state.Checkboxes, blocks);
            output.Add(new RowCell.Cell(repeat, colSpan, rowSpan, blocks, BlockBytes(blocks)));
        }
        return output;
    }

    private static bool TemplateIsEmpty(List<RowCell> cells)
    {
        foreach (var cell in cells)
        {
            if (cell is not RowCell.Cell { Blocks.Count: 0, ColSpan: 1, RowSpan: 1 }) return false;
        }
        return true;
    }

    private static bool BlocksAreBlank(List<Block> blocks)
    {
        foreach (var b in blocks)
        {
            if (b is not Block.Paragraph p || !Inline.AreEmpty(p.Inlines)) return false;
        }
        return true;
    }

    private static void EmitParsedCells(List<RowCell> cells, TableState state)
    {
        ulong pendingCells = 0;
        foreach (var cell in cells)
        {
            switch (cell)
            {
                case RowCell.Covered covered:
                {
                    FlushGap(state, ref pendingCells);
                    // One explicitly written covered position each; a stray one
                    // (no span accounts for it) becomes an empty cell inside
                    // Covered().
                    state.Charge(covered.Repeat);
                    for (ulong i = 0; i < covered.Repeat; i++)
                    {
                        if (!state.Builder.Covered())
                        {
                            Log.Debug("covered table cell without a spanning origin");
                        }
                    }
                    break;
                }
                case RowCell.Cell parsed:
                {
                    if (parsed.Blocks.Count == 0 && parsed.ColSpan == 1 && parsed.RowSpan == 1)
                    {
                        pendingCells = SatAdd(pendingCells, parsed.Repeat);
                        continue;
                    }
                    FlushGap(state, ref pendingCells);
                    state.Charge(SatMul(parsed.Repeat, parsed.ColSpan));
                    for (ulong i = 0; i < parsed.Repeat; i++)
                    {
                        state.Builder.Place(Cell.Spanning(parsed.Blocks, parsed.ColSpan, parsed.RowSpan));
                    }
                    break;
                }
            }
        }
    }

    /// Materialize a buffered empty-cell run in full so the next cell lands on
    /// its source column. Trailing runs are never flushed and stay elided.
    private static void FlushGap(TableState state, ref ulong pending)
    {
        if (pending == 0) return;
        state.Charge(pending);
        for (ulong i = 0; i < pending; i++) state.Builder.Place(new Cell([]));
        pending = 0;
    }

    /// A cell's blocks: its text content, or a typed value-attribute fallback
    /// when the producer wrote no display text.
    private static List<Block> CellBlocks(XmlElement cell, OdfCtx ctx)
    {
        var blocks = OdfText.ParseContainer(cell, ctx);
        bool hasContent = blocks.Any(b => b switch
        {
            Block.Paragraph p => !Inline.AreEmpty(p.Inlines),
            _ => true,
        });
        if (!hasContent && ValueText(cell) is { } text)
        {
            blocks = [new Block.Paragraph([Inline.Plain(text)])];
            hasContent = true;
        }
        if (ctx.Options.IncludeFormulas && cell.Attr(Ns.Table, "formula") is { } rawFormula)
        {
            string f = rawFormula.Trim();
            if (f.StartsWith("of:", StringComparison.Ordinal)) f = f[3..];
            else if (f.StartsWith("oooc:", StringComparison.Ordinal)) f = f[5..];
            if (f.Length > 0)
            {
                string expr = f.StartsWith('=') ? f : "=" + f;
                if (hasContent && blocks[^1] is Block.Paragraph pLast)
                {
                    var updated = new List<Inline>(pLast.Inlines) { Inline.Plain($" (formula: {expr})") };
                    blocks[^1] = new Block.Paragraph(updated);
                }
                else
                {
                    blocks = [new Block.Paragraph([Inline.Plain(expr)])];
                    hasContent = true;
                }
            }
        }
        if (ctx.Options.IncludeComments)
        {
            foreach (var child in cell.ChildElems())
            {
                if (!child.Is(Ns.Office, "annotation")) continue;
                if (OdfText.TryReadAnnotation(child, ctx) is { } noteId)
                {
                    if (blocks.Count > 0 && blocks[^1] is Block.Paragraph pLast)
                    {
                        var updated = new List<Inline>(pLast.Inlines) { new Inline.NoteRef(noteId) };
                        blocks[^1] = new Block.Paragraph(updated);
                    }
                    else
                    {
                        blocks.Add(new Block.Paragraph([new Inline.NoteRef(noteId)]));
                    }
                }
            }
        }
        return blocks;
    }

    private static bool RowIsEmpty(XmlElement row)
    {
        foreach (var cell in row.ChildElems())
        {
            if (cell.Is(Ns.Table, "covered-table-cell")) return false; // structural: belongs to a span
            if (!cell.Is(Ns.Table, "table-cell")) continue;
            if (cell.Attr(Ns.Table, "number-columns-spanned") is null
                && cell.Attr(Ns.Table, "number-rows-spanned") is null
                && cell.Attr(Ns.Office, "value-type") is null
                && cell.Children.Count == 0) continue;
            return false;
        }
        return true;
    }
}

// ODF tables: canonical grid construction with covered-cell consumption,
// repeats honored in every container, a hard expansion budget for repeat
// expansion, and typed value-attribute fallback for cells without display
// text.
//
// Empty filler runs inside the used range materialize fully so every later
// cell keeps its source coordinates; only trailing filler (empty rows at the
// end, empty cells at a row's end) is elided. All materialization is charged
// against the fixed expansion budget.

using System.Globalization;
using System.Text;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Odf;

internal static class OdfTable
{
    public static List<Block> ParseTable(XmlElement elem, OdfCtx ctx)
    {
        var state = new TableState { Checkboxes = ReadCheckboxes(elem) };
        CollectHiddenCols(elem, state);
        WalkRows(elem, ctx, state, true);
        var table = state.Builder.Finish(TableKind.Data);
        if (state.HiddenRowsOmitted > 0 || state.HiddenColsOmitted.Count > 0)
        {
            ctx.Notices.AddRange(Sheet.Xlsx.BuildHiddenNotices(
                [], state.HiddenRowsOmitted, state.HiddenColsOmitted.Count, ctx.Options));
        }
        if (table.Grid.Count == 0) return [];
        table.HeaderRows = Header.ResolveHeaderRows(table, state.HeaderRows);
        return [new Block.TableBlock(table)];
    }

    /// One sheet of a spreadsheet body.
    public static List<Block> ParseSpreadsheet(XmlElement sheet, OdfCtx ctx)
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
            var content = ParseTable(table, ctx);
            if (content.Count == 0) continue;
            int sheetFirstBlock = blocks.Count;
            if (multiSheet || isHidden)
            {
                string heading = isHidden ? $"{name} (hidden)" : name;
                blocks.Add(Block.HeadingBlock(2, [Inline.Plain(heading)]));
            }
            blocks.AddRange(content);
            if (ctx.Options.Provenance) ProvenanceFill.Sheet(blocks, sheetFirstBlock, "content.xml", sheetNo);
        }
        if (hiddenNames.Count > 0 && !ctx.Options.IncludeHidden && ctx.Options.EmitHiddenNotice)
        {
            ctx.Notices.AddRange(Sheet.Xlsx.BuildHiddenNotices(hiddenNames, 0, 0, ctx.Options));
        }
        return blocks;
    }

    private sealed class TableState
    {
        public GridBuilder Builder { get; } = new();

        /// Grid slots produced by expansion, checked against the fixed budget.
        public ulong Expansion;

        /// Text bytes duplicated by expansion, checked against their own budget.
        public ulong ExpansionBytes;
        public ulong PendingRows;
        public int HeaderRows;
        public int RowsEmitted;
        public int HiddenRowsOmitted;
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

    /// Approximate retained text bytes of parsed cell content.
    private static ulong BlockBytes(IReadOnlyList<Block> blocks)
    {
        ulong total = 0;
        foreach (var b in blocks)
        {
            total += b switch
            {
                Block.Paragraph p => InlineBytes(p.Inlines),
                Block.Heading h => InlineBytes(h.Content),
                Block.Math m => Bytes(m.Tex),
                Block.ListBlock l => ListBytes(l.List),
                Block.TableBlock t => TableBytes(t.Table),
                Block.BlockQuote q => BlockBytes(q.Blocks),
                Block.CodeBlock c => Bytes(c.Text),
                _ => 0ul,
            };
        }
        return total;
    }

    private static ulong ListBytes(Model.List list)
    {
        ulong total = 0;
        foreach (var item in list.Items) total += BlockBytes(item.Blocks);
        return total;
    }

    private static ulong TableBytes(Table table)
    {
        ulong total = 0;
        foreach (var row in table.Grid)
        {
            foreach (var slot in row)
            {
                if (slot is CellSlot.Origin origin) total += BlockBytes(origin.Cell.Blocks);
            }
        }
        return total;
    }

    private static ulong InlineBytes(IReadOnlyList<Inline> inlines)
    {
        ulong total = 0;
        foreach (var i in inlines)
        {
            total += i switch
            {
                Inline.Text t => Bytes(t.Value),
                Inline.Link l => InlineBytes(l.Content) + Bytes(l.Target.Value),
                Inline.Image img => Bytes(img.Alt),
                Inline.Math m => Bytes(m.Tex),
                Inline.Anchor a => Bytes(a.Id),
                Inline.NoteRef n => Bytes(n.Id),
                Inline.Checkbox => 3ul,
                Inline.LineBreak => 1ul,
                _ => 0ul,
            };
        }
        return total;
    }

    private static ulong Bytes(string s) => (ulong)Encoding.UTF8.GetByteCount(s);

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
                {
                    ulong repeat = Math.Max(ParseU64(child.Attr(Ns.Table, "number-rows-repeated")) ?? 1ul, 1ul);
                    if (!ctx.Options.IncludeHidden && ctx.Options.EmitHiddenNotice &&
                        child.Attr(Ns.Table, "visibility") is "collapse" or "filter")
                    {
                        if (!RowIsEmpty(child))
                        {
                            state.HiddenRowsOmitted += (int)Math.Min(repeat, int.MaxValue);
                        }
                        break;
                    }
                    EmitRow(child, ctx, state, repeat);
                    break;
                }
            }
        }
    }

    private static void CollectHiddenCols(XmlElement table, TableState state)
    {
        int col = 0;
        foreach (var child in table.ChildElems())
        {
            if (child.Is(Ns.Table, "table-columns") || child.Is(Ns.Table, "table-header-columns") || child.Is(Ns.Table, "table-column-group"))
            {
                foreach (var sub in child.Descendants(Ns.Table, "table-column"))
                {
                    int rep = (int)Math.Min(Math.Max(ParseU64(sub.Attr(Ns.Table, "number-columns-repeated")) ?? 1ul, 1ul), 100_000ul);
                    if (sub.Attr(Ns.Table, "visibility") is "collapse" or "filter")
                        state.HiddenColRanges.Add((col, col + rep));
                    col += rep;
                }
            }
            else if (child.Is(Ns.Table, "table-column"))
            {
                int rep = (int)Math.Min(Math.Max(ParseU64(child.Attr(Ns.Table, "number-columns-repeated")) ?? 1ul, 1ul), 100_000ul);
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
        // Parse the row template exactly once: repeated rows clone the parsed
        // cells instead of reparsing, so per-parse side effects (notes, assets)
        // happen once and the duplicated text bytes are charged up front.
        var cells = ParseRowCells(row, ctx, state);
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
        bool omitHiddenCols = !ctx.Options.IncludeHidden && ctx.Options.EmitHiddenNotice && state.HiddenColRanges.Count > 0;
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
            AppendCellCheckboxes(cell, state.Checkboxes, blocks);
            output.Add(new RowCell.Cell(repeat, colSpan, rowSpan, blocks, BlockBytes(blocks)));
        }
        return output;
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

    private static string? ValueText(XmlElement cell)
    {
        if (cell.Attr(Ns.Office, "value-type") is not { } valueType) return null;
        switch (valueType)
        {
            case "percentage":
            {
                if (ParseF64(cell.Attr(Ns.Office, "value")) is not { } v) return null;
                return Floats.Display(v * 100.0) + "%";
            }
            case "currency":
            {
                if (ParseF64(cell.Attr(Ns.Office, "value")) is not { } v) return null;
                string cur = cell.Attr(Ns.Office, "currency") ?? "";
                return cur.Length == 0 ? Floats.Display(v) : $"{Floats.Display(v)} {cur}";
            }
            case "float":
                return ParseF64(cell.Attr(Ns.Office, "value")) is { } f ? Floats.Display(f) : null;
            case "date":
                return cell.Attr(Ns.Office, "date-value");
            case "time":
                return cell.Attr(Ns.Office, "time-value") is { } iso ? DurationText(iso) : null;
            case "boolean":
                return cell.Attr(Ns.Office, "boolean-value") is { } b ? (b == "true" ? "TRUE" : "FALSE") : null;
            case "string":
                return cell.Attr(Ns.Office, "string-value");
            default:
                return null;
        }
    }

    /// Full ISO 8601 duration -> clock text: `P1DT2H` -> `26:00:00`,
    /// `PT26H30M15S` -> `26:30:15`, weeks are 7 days, and fractional values are
    /// valid on any component (`PT1.5H` -> `1:30:00`). Year/month components
    /// have no fixed length, and unrepresentably large values overflow the
    /// clock format, so both keep their raw ISO text.
    private static string DurationText(string iso)
    {
        double total = 0.0; // seconds
        var number = new StringBuilder();
        bool inTime = false;
        bool negative = false;
        foreach (char c in iso)
        {
            switch (c)
            {
                case '-' when total == 0.0 && number.Length == 0:
                    negative = true;
                    break;
                case 'P':
                    break;
                case 'T':
                    inTime = true;
                    number.Clear();
                    break;
                case 'Y' or 'M' when !inTime:
                    if (ParseF64(number.ToString()) is { } n && n != 0.0) return iso;
                    number.Clear();
                    break;
                case 'W' or 'D' when !inTime:
                    total += (ParseF64(number.ToString()) ?? 0.0) * (c == 'W' ? 604800.0 : 86400.0);
                    number.Clear();
                    break;
                case 'H' or 'M' or 'S' when inTime:
                    total += (ParseF64(number.ToString()) ?? 0.0) * (c == 'H' ? 3600.0 : c == 'M' ? 60.0 : 1.0);
                    number.Clear();
                    break;
                default:
                    if (c is >= '0' and <= '9' or '.') number.Append(c);
                    else number.Clear();
                    break;
            }
        }
        // Round to milliseconds; a value the clock format cannot represent
        // exactly keeps its source text instead of silently degrading.
        double rounded = Math.Round(total * 1000.0, MidpointRounding.AwayFromZero);
        if (!(rounded >= 0.0 && rounded < 1e18)) return iso;
        ulong totalMs = (ulong)rounded;
        string sign = negative ? "-" : "";
        ulong hours = totalMs / 3_600_000;
        ulong rest = totalMs % 3_600_000;
        ulong minutes = rest / 60_000;
        ulong ms = rest % 60_000;
        return ms % 1000 != 0
            ? $"{sign}{hours}:{minutes:D2}:{(ms / 1000.0).ToString("00.000", CultureInfo.InvariantCulture)}"
            : $"{sign}{hours}:{minutes:D2}:{ms / 1000:D2}";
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

    private static ulong? ParseU64(string? v) =>
        ulong.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ulong n) ? n : null;

    private static uint? ParseU32(string? v) =>
        uint.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out uint n) ? n : null;

    private static double? ParseF64(string? v) =>
        double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : null;

    private static ulong SatAdd(ulong a, ulong b)
    {
        ulong sum = a + b;
        return sum < a ? ulong.MaxValue : sum;
    }

    private static ulong SatMul(ulong a, ulong b)
    {
        UInt128 product = (UInt128)a * b;
        return product > ulong.MaxValue ? ulong.MaxValue : (ulong)product;
    }
}

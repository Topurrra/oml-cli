using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Sheet;

internal static partial class Xlsx
{
    /// Refuses a large sheet extent that is almost all empty (<see cref="Limits.MaxSparseGridSlots"/>). The message
    /// says the one thing to do: shrink the sheet's range in Excel.
    internal static void CheckSparseGrid(ulong extent, ulong filled)
    {
        if (extent > Limits.MaxSparseGridSlots && filled < extent / Limits.MinGridFill)
        {
            throw ConvertException.ResourceLimit(
                "max_sparse_grid",
                $"the sheet's range covers {extent} cells but only {filled} hold a value, so it would print as a huge "
                + "empty table. Open the file in Excel, delete the empty rows and columns that stretch the range "
                + "(press Ctrl+End to find the far corner, select the empty rows and columns, right-click, Delete), "
                + "save it, and read it again");
        }
    }

    /// Materialize a sheet's grid: visibility filtering, the populated extent
    /// widened to cover intersecting merge regions, and merges remapped onto
    /// the surviving rows and columns.
    internal static Table? BuildTable(
        SheetContent sheet,
        ConvertOptions opts,
        int sheetIdx,
        List<Note> notesOut,
        ref ulong slots,
        out int hiddenRowCount,
        out int hiddenColCount)
    {
        hiddenRowCount = 0;
        hiddenColCount = 0;

        var hiddenRows = sheet.HiddenRows.ToList();
        hiddenRows.Sort();
        var hiddenCols = ExpandRanges(sheet.HiddenCols);
        bool HiddenRow(uint r) => !opts.IncludeHidden && hiddenRows.BinarySearch(r) >= 0;
        bool HiddenCol(uint c) => !opts.IncludeHidden && hiddenCols.BinarySearch(c) >= 0;

        if (!opts.IncludeHidden && opts.EmitHiddenNotice && (hiddenRows.Count > 0 || hiddenCols.Count > 0))
        {
            uint dataR1 = uint.MaxValue, dataR2 = 0, dataC1 = uint.MaxValue, dataC2 = 0;
            var popRows = new HashSet<uint>();
            var popCols = new HashSet<uint>();
            foreach (var (r, c) in sheet.Cells.Keys)
            {
                dataR1 = Math.Min(dataR1, r); dataR2 = Math.Max(dataR2, r);
                dataC1 = Math.Min(dataC1, c); dataC2 = Math.Max(dataC2, c);
                popRows.Add(r);
                popCols.Add(c);
            }
            if (dataR1 <= dataR2)
            {
                foreach (uint r in hiddenRows)
                {
                    if (popRows.Contains(r) || (r >= dataR1 && r <= dataR2)) hiddenRowCount++;
                }
                foreach (uint c in hiddenCols)
                {
                    if (popCols.Contains(c) || (c >= dataC1 && c <= dataC2)) hiddenColCount++;
                }
            }
        }

        var cells = new Dictionary<(uint Row, uint Col), List<Inline>>();
        foreach (var (at, boxes) in sheet.Checkboxes)
        {
            if (at.Row < MaxRows && at.Col < MaxCols)
            {
                sheet.Cells.Remove(at, out string? text);
                cells[at] = Controls.CellInlines(text, boxes);
            }
        }
        foreach (var (at, text) in sheet.Cells) cells[at] = [Inline.Plain(text)];

        // Cell hyperlinks wrap the cell's content; a comment marker added below stays outside the link.
        bool linked = false;
        foreach (var link in sheet.Links)
        {
            if (link.R1 == link.R2 && link.C1 == link.C2)
            {
                if (cells.TryGetValue((link.R1, link.C1), out var one) && !Inline.AreEmpty(one))
                {
                    cells[(link.R1, link.C1)] = [new Inline.Link(one, link.Target)];
                    linked = true;
                }
                continue;
            }
            foreach (var at in cells.Keys.ToList())
            {
                if (at.Row < link.R1 || at.Row > link.R2 || at.Col < link.C1 || at.Col > link.C2) continue;
                if (cells[at] is { } inl && !Inline.AreEmpty(inl) && !(inl.Count == 1 && inl[0] is Inline.Link))
                {
                    cells[at] = [new Inline.Link(inl, link.Target)];
                    linked = true;
                }
            }
        }

        if (opts.IncludeComments && sheet.Comments.Count > 0)
        {
            for (int ci = 0; ci < sheet.Comments.Count; ci++)
            {
                var cm = sheet.Comments[ci];
                if (HiddenRow(cm.Row) || HiddenCol(cm.Col)) continue;
                string noteId = $"comment:{sheetIdx}:{ci}";
                string prefix = string.IsNullOrEmpty(cm.Author) ? cm.CellRef : $"{cm.CellRef} ({cm.Author})";
                notesOut.Add(new Note
                {
                    Id = noteId,
                    Kind = NoteKind.Comment,
                    Blocks = [new Block.Paragraph([Inline.Plain($"{prefix}: {cm.Text}")])],
                });
                if (cells.TryGetValue((cm.Row, cm.Col), out var existing))
                {
                    existing.Add(new Inline.NoteRef(noteId));
                }
                else
                {
                    cells[(cm.Row, cm.Col)] = [new Inline.NoteRef(noteId)];
                }
            }
        }

        // A merge with no surviving row or column disappears with its content.
        // One whose origin is hidden keeps its content at the first surviving
        // position it covers.
        var merges = new List<(uint R1, uint C1, uint R2, uint C2)>();
        foreach (var (r1, c1, r2, c2) in sheet.Merges)
        {
            uint? vr = opts.IncludeHidden ? r1 : FirstVisible(hiddenRows, r1, r2);
            if (vr is null) continue;
            uint? vc = opts.IncludeHidden ? c1 : FirstVisible(hiddenCols, c1, c2);
            if (vc is null) continue;
            if ((vr.Value, vc.Value) != (r1, c1) && cells.Remove((r1, c1), out var moved))
                cells[(vr.Value, vc.Value)] = moved;
            merges.Add((r1, c1, r2, c2));
        }

        uint br1 = 0, bc1 = 0, br2 = 0, bc2 = 0;
        bool any = false;
        foreach (var (r, c) in cells.Keys)
        {
            if (HiddenRow(r) || HiddenCol(c)) continue;
            if (!any) { br1 = br2 = r; bc1 = bc2 = c; any = true; }
            else
            {
                br1 = Math.Min(br1, r); bc1 = Math.Min(bc1, c);
                br2 = Math.Max(br2, r); bc2 = Math.Max(bc2, c);
            }
        }
        if (!any) return null;

        merges = merges.FindAll(m => m.R1 <= br2 && m.R2 >= br1 && m.C1 <= bc2 && m.C2 >= bc1);
        foreach (var (mr1, mc1, mr2, mc2) in merges)
        {
            br1 = Math.Min(br1, mr1); bc1 = Math.Min(bc1, mc1);
            br2 = Math.Max(br2, mr2); bc2 = Math.Max(bc2, mc2);
        }

        var rowMap = new List<uint>();
        for (uint r = br1; r <= br2; r++) if (!HiddenRow(r)) rowMap.Add(r);
        var colMap = new List<uint>();
        for (uint c = bc1; c <= bc2; c++) if (!HiddenCol(c)) colMap.Add(c);
        if (rowMap.Count == 0 || colMap.Count == 0) return null;

        ulong extent = (ulong)rowMap.Count * (ulong)colMap.Count;
        slots = SaturatingAdd(slots, extent);
        if (slots > Limits.MaxGridSlots)
        {
            throw ConvertException.ResourceLimit("max_grid_slots", $"workbook extent covers {slots} grid positions");
        }
        CheckSparseGrid(extent, (ulong)cells.Count);

        var origins = new Dictionary<(int Row, int Col), (uint ColSpan, uint RowSpan)>();
        var covered = new HashSet<(int Row, int Col)>();
        ulong expansion = 0;
        foreach (var (mr1, mc1, mr2, mc2) in merges)
        {
            (int r0, int rn) = VisibleSpan(rowMap, mr1, mr2);
            (int c0, int cn) = VisibleSpan(colMap, mc1, mc2);
            if (rn * cn <= 1) continue;
            expansion = SaturatingAdd(expansion, (ulong)rn * (ulong)cn - 1);
            if (expansion > Limits.MaxExpansion)
            {
                throw ConvertException.ResourceLimit(
                    "max_expansion", "merge region expansion exceeds the content budget");
            }
            origins[(r0, c0)] = ((uint)cn, (uint)rn);
            for (int r = r0; r < r0 + rn; r++)
            {
                for (int c = c0; c < c0 + cn; c++)
                {
                    if ((r, c) != (r0, c0)) covered.Add((r, c));
                }
            }
        }

        var builder = new GridBuilder();
        builder.KeepCoveredTail();
        for (int ri = 0; ri < rowMap.Count; ri++)
        {
            builder.NextRow();
            for (int ci = 0; ci < colMap.Count; ci++)
            {
                if (covered.Contains((ri, ci))) { builder.Covered(); continue; }
                var cell = cells.Remove((rowMap[ri], colMap[ci]), out var inlines)
                    ? Cell.FromInlines(inlines)
                    : new Cell([]);
                if (origins.TryGetValue((ri, ci), out var span))
                {
                    builder.Place(Cell.Spanning(cell.Blocks, span.ColSpan, span.RowSpan));
                }
                else builder.Place(cell);
            }
        }
        var table = builder.Finish(TableKind.Data);
        if (table.Grid.Count == 0) return null;
        table.IsPlainTextOnly = true;
        table.HasLinks = linked;
        if (opts.Provenance)
        {
            table.SourceRange = ProvenanceFill.A1Range(br1, bc1, br2, bc2);
            table.SourceRows = rowMap;
            table.SourceColumns = colMap;
        }
        table.HeaderRows = Header.ResolveHeaderRows(table, 0);
        return table;
    }
}

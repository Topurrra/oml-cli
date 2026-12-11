using System.Text;
using OmlDoc.Package;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Odf;

internal static partial class OdfSheetFast
{
    private static bool TryParseSpreadsheetTables(byte[] bytes, int pos, out List<FastOdsTable> tables)
    {
        tables = [];
        ReadOnlySpan<byte> span = bytes;
        int n = span.Length;
        int nodes = 0;
        int depth = 0;

        int ssRel = span[pos..].IndexOf("<office:spreadsheet"u8);
        if (ssRel < 0) return false;
        int ssStart = pos + ssRel;
        int cur = ssStart + "<office:spreadsheet".Length;
        bool ssSc = false;
        if (!SkipAttrs(span, n, ref cur, ref ssSc)) return false;
        if (ssSc) return true;

        int ssCloseRel = span[cur..].IndexOf("</office:spreadsheet>"u8);
        if (ssCloseRel < 0) return false;
        int ssEnd = cur + ssCloseRel;

        // Parse each top-level <table:table> inside <office:spreadsheet>
        pos = cur;
        while (pos < ssEnd)
        {
            if (span[pos] != (byte)'<')
            {
                int relLt = span.Slice(pos, ssEnd - pos).IndexOf((byte)'<');
                int tEnd = relLt < 0 ? ssEnd : pos + relLt;
                BumpTextNodes(span.Slice(pos, tEnd - pos), ref nodes);
                pos = tEnd;
                continue;
            }
            if (pos + 1 < ssEnd && (span[pos + 1] == (byte)'?' || span[pos + 1] == (byte)'!'))
            {
                if (span[pos + 1] == (byte)'!') return false;
                int relQ = span.Slice(pos + 2, ssEnd - (pos + 2)).IndexOf("?>"u8);
                pos = relQ < 0 ? ssEnd : pos + 2 + relQ + 2;
                continue;
            }
            if (pos + 1 < ssEnd && span[pos + 1] == (byte)'/') return false;

            pos++;
            int tStart = pos;
            while (pos < ssEnd && !IsWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
            ReadOnlySpan<byte> tagName = span.Slice(tStart, pos - tStart);
            if (!tagName.SequenceEqual("table:table"u8))
            {
                bool sc = false;
                if (!SkipAttrs(span, ssEnd, ref pos, ref sc)) return false;
                BumpNodes(ref nodes);
                if (!sc && !SkipTagBody(span, ssEnd, tagName, ref pos, ref nodes)) return false;
                continue;
            }

            string tableName = "";
            bool tableSc = false;
            if (!ParseTableNameAttr(span, ssEnd, ref pos, ref tableSc, out tableName)) return false;
            BumpNodes(ref nodes);
            if (tableSc) continue;

            // Locate matching </table:table> (no nested <table:table> is allowed here)
            int bodyStart = pos;
            int relClose = span.Slice(pos, ssEnd - pos).IndexOf("</table:table>"u8);
            if (relClose < 0) return false;
            int bodyEnd = pos + relClose;
            if (span.Slice(bodyStart, bodyEnd - bodyStart).IndexOf("<table:table "u8) >= 0 ||
                span.Slice(bodyStart, bodyEnd - bodyStart).IndexOf("<table:table>"u8) >= 0)
                return false;

            var tbl = new FastOdsTable { Name = tableName };
            if (!ParseTableBody(bytes, bodyStart, bodyEnd, tbl, ref nodes))
                return false;

            tables.Add(tbl);
            pos = bodyEnd + "</table:table>".Length;
        }

        _ = depth;
        return true;
    }

    private static bool ParseTableBody(byte[] bytes, int start, int end, FastOdsTable tbl, ref int nodes)
    {
        ReadOnlySpan<byte> span = bytes;
        int pos = start;
        bool inHeaderRows = false;
        int headerStartIdx = 0;

        while (pos < end)
        {
            if (span[pos] != (byte)'<')
            {
                int relLt = span.Slice(pos, end - pos).IndexOf((byte)'<');
                int tEnd = relLt < 0 ? end : pos + relLt;
                BumpTextNodes(span.Slice(pos, tEnd - pos), ref nodes);
                pos = tEnd;
                continue;
            }
            if (pos + 1 < end && span[pos + 1] == (byte)'/')
            {
                pos += 2;
                int cs = pos;
                while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'>') pos++;
                ReadOnlySpan<byte> cname = span.Slice(cs, pos - cs);
                while (pos < end && span[pos] != (byte)'>') pos++;
                if (pos >= end) return false;
                pos++;
                if (inHeaderRows && cname.SequenceEqual("table:table-header-rows"u8))
                {
                    if (tbl.DeclaredHeaderRows == 0)
                        tbl.DeclaredHeaderRows = tbl.Rows.Count - headerStartIdx;
                    inHeaderRows = false;
                }
                continue;
            }
            if (pos + 1 < end && (span[pos + 1] == (byte)'?' || span[pos + 1] == (byte)'!')) return false;

            pos++;
            int ts = pos;
            while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
            ReadOnlySpan<byte> tname = span.Slice(ts, pos - ts);

            if (tname.SequenceEqual("table:table-header-rows"u8))
            {
                bool sc = false;
                if (!SkipAttrs(span, end, ref pos, ref sc)) return false;
                BumpNodes(ref nodes);
                if (!sc) { inHeaderRows = true; headerStartIdx = tbl.Rows.Count; }
                continue;
            }
            if (tname.SequenceEqual("table:table-rows"u8) || tname.SequenceEqual("table:table-row-group"u8))
            {
                bool sc = false;
                if (!SkipAttrs(span, end, ref pos, ref sc)) return false;
                BumpNodes(ref nodes);
                continue;
            }
            if (!tname.SequenceEqual("table:table-row"u8))
            {
                bool sc = false;
                if (!SkipAttrs(span, end, ref pos, ref sc)) return false;
                BumpNodes(ref nodes);
                if (!sc && !SkipTagBody(span, end, tname, ref pos, ref nodes)) return false;
                continue;
            }

            // Can we run chunked parallel over a big block of <table:table-row> outside header/group?
            if (!inHeaderRows && (end - pos) >= ChunkByteThreshold && ParallelContext.Depth == 0
                && tbl.Rows.Count == 0 && tbl.PendingLeadingOrInteriorEmptyRows == 0)
            {
                int rowBlockStart = pos - 1 - tname.Length; // start at '<'
                // Verify remainder contains only table-row elements cleanly (or until end)
                if (span.Slice(rowBlockStart, end - rowBlockStart).IndexOf("<table:table-header-rows"u8) < 0 &&
                    span.Slice(rowBlockStart, end - rowBlockStart).IndexOf("<table:table-rows"u8) < 0 &&
                    span.Slice(rowBlockStart, end - rowBlockStart).IndexOf("<table:table-row-group"u8) < 0)
                {
                    if (TryParseRowsParallel(bytes, rowBlockStart, end, tbl, ref nodes))
                        return true;
                }
            }

            if (!ParseOneRow(span, end, ref pos, tbl, ref nodes)) return false;
        }
        return true;
    }

    private sealed class OdsChunkResult
    {
        public bool Ok;
        public int Nodes;
        public ulong Expansion;
        public ulong ExpansionBytes;
        public readonly List<(bool IsEmpty, ulong Repeat, FastOdsRow? Row)> Entries = new(256);
    }

    private static bool TryParseRowsParallel(byte[] bytes, int start, int end, FastOdsTable tbl, ref int nodes)
    {
        ReadOnlySpan<byte> span = bytes;
        int len = end - start;
        int maxChunks = Math.Clamp(Environment.ProcessorCount, 2, 16);
        int targetBytes = Math.Max(ChunkByteThreshold, (len + maxChunks - 1) / maxChunks);
        var bounds = new List<(int S, int E)>(maxChunks + 1);
        int cur = start;
        int nextTarget = start + targetBytes;
        while (nextTarget < end)
        {
            int rel = span.Slice(nextTarget, end - nextTarget).IndexOf("</table:table-row>"u8);
            if (rel < 0) break;
            int cut = nextTarget + rel + "</table:table-row>".Length;
            if (cut >= end) break;
            bounds.Add((cur, cut));
            cur = cut;
            nextTarget = cur + targetBytes;
        }
        if (cur < end) bounds.Add((cur, end));
        if (bounds.Count <= 1) return false;

        var results = new OdsChunkResult[bounds.Count];
        Parallel.For(0, bounds.Count, cIdx =>
        {
            results[cIdx] = ParseRowChunk(bytes, bounds[cIdx].S, bounds[cIdx].E);
        });

        ulong exp = tbl.Expansion;
        ulong expBytes = tbl.ExpansionBytes;
        int totalNodes = nodes;
        for (int cIdx = 0; cIdx < results.Length; cIdx++)
        {
            var r = results[cIdx];
            if (!r.Ok) return false;
            totalNodes += r.Nodes;
            if (totalNodes > Limits.MaxStreamNodes)
                throw ConvertException.ResourceLimit(
                    "max_xml_nodes", $"part exceeds {Limits.MaxStreamNodes} xml nodes");
            exp = SatAdd(exp, r.Expansion);
            expBytes = SatAdd(expBytes, r.ExpansionBytes);
        }
        nodes = totalNodes;

        // Materialize leading/interior empty rows & emit rows in exact sequential order
        ulong pending = tbl.PendingLeadingOrInteriorEmptyRows;
        for (int cIdx = 0; cIdx < results.Length; cIdx++)
        {
            var entries = results[cIdx].Entries;
            for (int eIdx = 0; eIdx < entries.Count; eIdx++)
            {
                var entry = entries[eIdx];
                if (entry.IsEmpty)
                {
                    pending = SatAdd(pending, entry.Repeat);
                    continue;
                }
                if (pending > 0)
                {
                    exp = SatAdd(exp, pending);
                    if (exp > Limits.MaxExpansion)
                        throw ConvertException.ResourceLimit(
                            "max_expansion", "table repeat expansion exceeds the content budget");
                    for (ulong p = 0; p < pending; p++) tbl.Rows.Add(new FastOdsRow());
                    pending = 0;
                }
                var row = entry.Row!;
                if (entry.Repeat > 1)
                {
                    exp = SatAdd(exp, entry.Repeat - 1);
                    if (exp > Limits.MaxExpansion)
                        throw ConvertException.ResourceLimit(
                            "max_expansion", "table repeat expansion exceeds the content budget");
                }
                exp = SatAdd(exp, row.EmptyCellExpansionCharge);
                if (exp > Limits.MaxExpansion)
                    throw ConvertException.ResourceLimit(
                        "max_expansion", "table repeat expansion exceeds the content budget");

                for (ulong rep = 0; rep < entry.Repeat; rep++)
                {
                    tbl.Rows.Add(row);
                    if (row.MaxCol >= 0)
                    {
                        tbl.LastNonEmptyRow = tbl.Rows.Count - 1;
                        if (row.MaxCol + 1 > tbl.MaxWidth) tbl.MaxWidth = row.MaxCol + 1;
                    }
                }
            }
        }
        tbl.Expansion = exp;
        tbl.ExpansionBytes = expBytes;
        tbl.PendingLeadingOrInteriorEmptyRows = pending;
        return true;
    }

    private static OdsChunkResult ParseRowChunk(byte[] bytes, int start, int end)
    {
        var res = new OdsChunkResult();
        ReadOnlySpan<byte> span = bytes;
        int pos = start;
        var dummyTbl = new FastOdsTable();

        while (pos < end)
        {
            if (span[pos] != (byte)'<')
            {
                int relLt = span.Slice(pos, end - pos).IndexOf((byte)'<');
                int tEnd = relLt < 0 ? end : pos + relLt;
                BumpTextNodes(span.Slice(pos, tEnd - pos), ref res.Nodes);
                pos = tEnd;
                continue;
            }
            if (pos + 1 < end
                && (span[pos + 1] == (byte)'?' || span[pos + 1] == (byte)'!' || span[pos + 1] == (byte)'/'))
                return res;

            pos++;
            int ts = pos;
            while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
            ReadOnlySpan<byte> tname = span.Slice(ts, pos - ts);
            if (!tname.SequenceEqual("table:table-row"u8)) return res;

            int beforeRows = dummyTbl.Rows.Count;
            ulong beforePending = dummyTbl.PendingLeadingOrInteriorEmptyRows;
            if (!ParseOneRowForChunk(
                    span, end, ref pos, out bool isEmpty, out ulong repeat, out var parsedRow,
                    ref res.Nodes, ref res.Expansion, ref res.ExpansionBytes))
                return res;
            if (res.Expansion > Limits.MaxExpansion)
                throw ConvertException.ResourceLimit(
                    "max_expansion", "table repeat expansion exceeds the content budget");
            if (res.ExpansionBytes > Limits.MaxExpansionTextBytes)
                throw ConvertException.ResourceLimit(
                    "max_expansion_text_bytes", "table repeat expansion duplicates more text than the budget");
            res.Entries.Add((isEmpty, repeat, parsedRow));
            _ = beforeRows; _ = beforePending;
        }
        res.Ok = true;
        return res;
    }

    private static bool ParseOneRow(ReadOnlySpan<byte> span, int end, ref int pos, FastOdsTable tbl, ref int nodes)
    {
        ulong exp = tbl.Expansion, expBytes = tbl.ExpansionBytes;
        if (!ParseOneRowForChunk(
                span, end, ref pos, out bool isEmpty, out ulong repeat, out var row, ref nodes, ref exp, ref expBytes))
            return false;

        if (isEmpty)
        {
            tbl.PendingLeadingOrInteriorEmptyRows = SatAdd(tbl.PendingLeadingOrInteriorEmptyRows, repeat);
            return true;
        }
        if (tbl.PendingLeadingOrInteriorEmptyRows > 0)
        {
            exp = SatAdd(exp, tbl.PendingLeadingOrInteriorEmptyRows);
            if (exp > Limits.MaxExpansion)
                throw ConvertException.ResourceLimit(
                    "max_expansion", "table repeat expansion exceeds the content budget");
            for (ulong p = 0; p < tbl.PendingLeadingOrInteriorEmptyRows; p++) tbl.Rows.Add(new FastOdsRow());
            tbl.PendingLeadingOrInteriorEmptyRows = 0;
        }
        if (repeat > 1)
        {
            exp = SatAdd(exp, repeat - 1);
            if (exp > Limits.MaxExpansion)
                throw ConvertException.ResourceLimit(
                    "max_expansion", "table repeat expansion exceeds the content budget");
        }
        exp = SatAdd(exp, row!.EmptyCellExpansionCharge);
        if (exp > Limits.MaxExpansion)
            throw ConvertException.ResourceLimit("max_expansion", "table repeat expansion exceeds the content budget");
        if (expBytes > Limits.MaxExpansionTextBytes)
            throw ConvertException.ResourceLimit(
                "max_expansion_text_bytes", "table repeat expansion duplicates more text than the budget");

        tbl.Expansion = exp;
        tbl.ExpansionBytes = expBytes;

        for (ulong r = 0; r < repeat; r++)
        {
            tbl.Rows.Add(row);
            if (row.MaxCol >= 0)
            {
                tbl.LastNonEmptyRow = tbl.Rows.Count - 1;
                if (row.MaxCol + 1 > tbl.MaxWidth) tbl.MaxWidth = row.MaxCol + 1;
            }
        }
        return true;
    }

    private static bool ParseOneRowForChunk(
        ReadOnlySpan<byte> span,
        int end,
        ref int pos,
        out bool isEmptyRow,
        out ulong repeat,
        out FastOdsRow? rowOut,
        ref int nodes,
        ref ulong exp,
        ref ulong expBytes)
    {
        isEmptyRow = true;
        repeat = 1;
        rowOut = null;

        bool rowSc = false;
        if (!ParseRepeatAttr(span, end, ref pos, ref rowSc, "table:number-rows-repeated"u8, out ulong rowRep))
            return false;
        repeat = Math.Max(rowRep, 1ul);
        BumpNodes(ref nodes);
        if (rowSc) return true;

        var row = new FastOdsRow();
        int col = 0;
        ulong pendingEmptyCells = 0;

        while (pos < end)
        {
            if (span[pos] != (byte)'<')
            {
                int relLt = span.Slice(pos, end - pos).IndexOf((byte)'<');
                int tEnd = relLt < 0 ? end : pos + relLt;
                BumpTextNodes(span.Slice(pos, tEnd - pos), ref nodes);
                pos = tEnd;
                continue;
            }
            if (pos + 1 < end && span[pos + 1] == (byte)'/')
            {
                pos += 2;
                int cs = pos;
                while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'>') pos++;
                ReadOnlySpan<byte> cname = span.Slice(cs, pos - cs);
                while (pos < end && span[pos] != (byte)'>') pos++;
                if (pos >= end || !cname.SequenceEqual("table:table-row"u8)) return false;
                pos++;
                break;
            }
            if (pos + 1 < end && (span[pos + 1] == (byte)'?' || span[pos + 1] == (byte)'!')) return false;

            pos++;
            int ts = pos;
            while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
            ReadOnlySpan<byte> cnameTag = span.Slice(ts, pos - ts);
            if (!cnameTag.SequenceEqual("table:table-cell"u8))
            {
                bool sc = false;
                if (!SkipAttrs(span, end, ref pos, ref sc)) return false;
                BumpNodes(ref nodes);
                if (!sc && !SkipTagBody(span, end, cnameTag, ref pos, ref nodes)) return false;
                continue;
            }

            if (!ParseCellAttrsAndBody(span, end, ref pos, out ulong cellRep, out string? cellText, ref nodes))
                return false;

            if (cellText is null || cellText.Length == 0)
            {
                // Same as OdfTable.ParseRowCells: an empty cell only extends the pending empty run, so trailing
                // empty cells are never emitted and a row of nothing else stays empty.
                pendingEmptyCells = SatAdd(pendingEmptyCells, cellRep);
                col += (int)Math.Min(cellRep, int.MaxValue - (ulong)col);
                continue;
            }

            isEmptyRow = false;
            if (pendingEmptyCells > 0)
            {
                row.EmptyCellExpansionCharge = SatAdd(row.EmptyCellExpansionCharge, pendingEmptyCells);
                pendingEmptyCells = 0;
            }

            exp = SatAdd(exp, cellRep);
            ulong copies = SatMul(repeat, cellRep);
            if (copies > 1)
            {
                ulong b = (ulong)Encoding.UTF8.GetByteCount(cellText);
                expBytes = SatAdd(expBytes, SatMul(b, copies - 1));
            }

            for (ulong c = 0; c < cellRep; c++)
            {
                row.Cells.Add((col, cellText));
                row.MaxCol = col;
                col++;
            }
        }

        if (!isEmptyRow) rowOut = row;
        return true;
    }
}

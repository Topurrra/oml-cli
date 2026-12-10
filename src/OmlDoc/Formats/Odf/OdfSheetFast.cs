using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Unicode;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Render.Markdown;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Odf;

using Package = OmlDoc.Package.Package;

/// Streaming UTF-8 reader and direct Markdown fast path for OpenDocument
/// Spreadsheets (.ods). Any rich styles, forms, notes, links, covered cells,
/// spans, or malformed markup cleanly returns false so DOM OdfParser handles it.
internal static class OdfSheetFast
{
    private const int ChunkByteThreshold = 128 * 1024;
    private const int ParallelRowRenderThreshold = 4000;
    private const int RenderChunkRows = 2048;

    private readonly record struct FastOdsCell(string Text);

    private sealed class FastOdsRow
    {
        public readonly List<(int Col, string Text)> Cells = new(8);
        public int MaxCol = -1;
        public ulong EmptyCellExpansionCharge;
    }

    private sealed class FastOdsTable
    {
        public string Name = "";
        public int DeclaredHeaderRows;
        public ulong PendingLeadingOrInteriorEmptyRows;
        public ulong Expansion;
        public ulong ExpansionBytes;
        public readonly List<FastOdsRow> Rows = [];
        public int LastNonEmptyRow = -1;
        public int MaxWidth;
    }

    public static bool TryToMarkdown(Package pkg, out string markdown)
    {
        markdown = "";
        byte[]? contentBytes = pkg.OptionalPart("content.xml");
        if (contentBytes is null) return false;
        if (!IsPlainUtf8OdsContent(contentBytes, out int startPos)) return false;

        // Reject complex styles (any paragraph/text bold/italic/code/strike style could affect cells)
        byte[]? stylesBytes = pkg.OptionalPart("styles.xml");
        if (stylesBytes is not null && HasStyleFormatting(stylesBytes)) return false;
        if (HasStyleFormatting(contentBytes)) return false;

        if (!TryParseSpreadsheetTables(contentBytes, startPos, out var tables))
            return false;

        pkg.ReleasePart("content.xml");

        if (tables.Count == 0)
        {
            markdown = "";
            return true;
        }

        bool multiSheet = tables.Count > 1;
        var rc = new Ctx([], AnchorMap.Empty);
        var renderedTables = new StringBuilder?[tables.Count];

        if (multiSheet && ParallelContext.Depth == 0)
        {
            Parallel.For(0, tables.Count, i =>
            {
                ParallelContext.Depth++;
                try
                {
                    renderedTables[i] = RenderTableDirect(tables[i], rc);
                }
                finally
                {
                    ParallelContext.Depth--;
                }
            });
        }
        else
        {
            for (int i = 0; i < tables.Count; i++)
            {
                renderedTables[i] = RenderTableDirect(tables[i], rc);
            }
        }

        int totalCap = 0;
        for (int i = 0; i < tables.Count; i++)
        {
            if (renderedTables[i] is { } sb) totalCap += sb.Length + 128;
        }
        if (totalCap == 0)
        {
            markdown = "";
            return true;
        }

        var outSb = new StringBuilder(totalCap);
        bool any = false;
        for (int i = 0; i < tables.Count; i++)
        {
            if (renderedTables[i] is not { Length: > 0 } sb) continue;
            if (multiSheet)
            {
                string heading = InlineRenderer.RenderInlines([Inline.Plain(tables[i].Name)], InlineContext.Heading, rc).Trim();
                if (heading.Length != 0)
                {
                    if (any) outSb.Append("\n\n");
                    outSb.Append("## ").Append(heading);
                    any = true;
                }
            }
            if (any) outSb.Append("\n\n");
            outSb.Append(sb);
            any = true;
        }

        if (!any) { markdown = ""; return true; }
        outSb.Append('\n');
        markdown = outSb.ToString();
        return true;
    }

    private static StringBuilder? RenderTableDirect(FastOdsTable t, Ctx rc)
    {
        if (t.Rows.Count == 0 || t.MaxWidth == 0) return null;
        int effectiveRows = Math.Max(1, t.LastNonEmptyRow + 1);
        int width = t.MaxWidth;

        int headerRows;
        if (t.DeclaredHeaderRows > 0)
        {
            headerRows = Math.Min(t.DeclaredHeaderRows, effectiveRows);
        }
        else if (effectiveRows < 2)
        {
            headerRows = 0;
        }
        else
        {
            int sampleCount = Math.Min(effectiveRows, 51);
            var builder = new GridBuilder();
            for (int r = 0; r < sampleCount; r++)
            {
                builder.NextRow();
                var row = t.Rows[r];
                int cPtr = 0;
                for (int c = 0; c <= row.MaxCol; c++)
                {
                    if (cPtr < row.Cells.Count && row.Cells[cPtr].Col == c)
                    {
                        builder.Place(Cell.FromInlines([Inline.Plain(row.Cells[cPtr].Text)]));
                        cPtr++;
                    }
                    else
                    {
                        builder.Place(new Cell([]));
                    }
                }
            }
            var mini = builder.Finish(TableKind.Data);
            headerRows = Header.ResolveHeaderRows(mini, 0);
        }

        var outSb = new StringBuilder(Math.Min(effectiveRows * width * 10 + 32, 32 * 1024 * 1024));
        if (headerRows >= 1)
            AppendRow(outSb, t.Rows[0], width, leadingNewline: false);
        else
            AppendEmptyRow(outSb, width, leadingNewline: false);

        outSb.Append("\n|");
        for (int c = 0; c < width; c++) outSb.Append(" --- |");

        int bodyStart = headerRows >= 1 ? 1 : 0;
        if (bodyStart < effectiveRows)
        {
            int bodyCount = effectiveRows - bodyStart;
            if (bodyCount >= ParallelRowRenderThreshold && ParallelContext.Depth == 0)
            {
                int bodyChunks = (bodyCount + RenderChunkRows - 1) / RenderChunkRows;
                var builders = new StringBuilder[bodyChunks];
                Parallel.For(0, bodyChunks, bIdx =>
                {
                    int start = bodyStart + bIdx * RenderChunkRows;
                    int end = Math.Min(start + RenderChunkRows, effectiveRows);
                    var localSb = new StringBuilder((end - start) * width * 10);
                    for (int r = start; r < end; r++)
                        AppendRow(localSb, t.Rows[r], width, leadingNewline: true);
                    builders[bIdx] = localSb;
                });
                int addCap = 0;
                for (int b = 0; b < bodyChunks; b++) addCap += builders[b].Length;
                outSb.EnsureCapacity(outSb.Length + addCap);
                for (int b = 0; b < bodyChunks; b++) outSb.Append(builders[b]);
            }
            else
            {
                for (int r = bodyStart; r < effectiveRows; r++)
                    AppendRow(outSb, t.Rows[r], width, leadingNewline: true);
            }
        }
        return outSb;
    }

    private static void AppendRow(StringBuilder sb, FastOdsRow row, int width, bool leadingNewline)
    {
        sb.Append(leadingNewline ? "\n|" : "|");
        int cPtr = 0;
        var cells = row.Cells;
        for (int c = 0; c < width; c++)
        {
            if (cPtr < cells.Count && cells[cPtr].Col == c)
            {
                sb.Append(' ');
                string txt = cells[cPtr].Text;
                if (Escaper.CanPassVerbatim(txt.AsSpan(), InlineContext.TableCell, default))
                    sb.Append(txt.AsSpan().Trim());
                else
                    sb.Append(Escaper.EscapeText(txt, InlineContext.TableCell, default).AsSpan().Trim());
                sb.Append(" |");
                cPtr++;
            }
            else
            {
                sb.Append("  |");
            }
        }
    }

    private static void AppendEmptyRow(StringBuilder sb, int width, bool leadingNewline)
    {
        sb.Append(leadingNewline ? "\n|" : "|");
        for (int c = 0; c < width; c++) sb.Append("  |");
    }

    private static bool HasStyleFormatting(byte[] xmlBytes)
    {
        ReadOnlySpan<byte> span = xmlBytes;
        return span.IndexOf("text-properties"u8) >= 0 || span.IndexOf("paragraph-properties"u8) >= 0;
    }

    private static bool IsPlainUtf8OdsContent(byte[] bytes, out int offset)
    {
        offset = 0;
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
            return false;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            offset = 3;

        ReadOnlySpan<byte> body = bytes.AsSpan(offset);
        if (body.IsEmpty) return false;
        if (body.IndexOf("<!"u8) >= 0) return false;
        if (body.IndexOf("<office:forms"u8) >= 0) return false;
        if (body.IndexOf("<draw:"u8) >= 0) return false;
        if (body.IndexOf("<office:annotation"u8) >= 0) return false;
        if (body.IndexOf("<table:covered-table-cell"u8) >= 0) return false;
        if (body.IndexOf("number-columns-spanned"u8) >= 0) return false;
        if (body.IndexOf("number-rows-spanned"u8) >= 0) return false;
        if (body.IndexOf("<text:span"u8) >= 0 || body.IndexOf("<text:a"u8) >= 0 ||
            body.IndexOf("<text:note"u8) >= 0 || body.IndexOf("<text:list"u8) >= 0 ||
            body.IndexOf("<text:s"u8) >= 0 || body.IndexOf("<text:tab"u8) >= 0 ||
            body.IndexOf("<text:line-break"u8) >= 0 || body.IndexOf("<text:bookmark"u8) >= 0)
            return false;
        if (body.IndexOf("<office:spreadsheet"u8) < 0) return false;

        int headLen = Math.Min(body.Length, 200);
        ReadOnlySpan<byte> head = body[..headLen];
        int encIdx = head.IndexOf("encoding"u8);
        if (encIdx >= 0)
        {
            ReadOnlySpan<byte> rest = TrimWs(head[(encIdx + 8)..]);
            if (rest.Length >= 2 && rest[0] == (byte)'=')
            {
                rest = TrimWs(rest[1..]);
                if (rest.Length >= 2 && (rest[0] == (byte)'"' || rest[0] == (byte)'\''))
                {
                    byte q = rest[0];
                    rest = rest[1..];
                    int endQ = rest.IndexOf(q);
                    if (endQ >= 0 && !AsciiEqualsIgnoreCase(rest[..endQ], "utf-8"))
                        return false;
                }
            }
        }
        return Utf8.IsValid(body);
    }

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
            if (!inHeaderRows && (end - pos) >= ChunkByteThreshold && ParallelContext.Depth == 0 && tbl.Rows.Count == 0 && tbl.PendingLeadingOrInteriorEmptyRows == 0)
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
                throw ConvertException.ResourceLimit("max_xml_nodes", $"part exceeds {Limits.MaxStreamNodes} xml nodes");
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
                    if (exp > Limits.MaxExpansion) throw ConvertException.ResourceLimit("max_expansion", "table repeat expansion exceeds the content budget");
                    for (ulong p = 0; p < pending; p++) tbl.Rows.Add(new FastOdsRow());
                    pending = 0;
                }
                var row = entry.Row!;
                if (entry.Repeat > 1)
                {
                    exp = SatAdd(exp, entry.Repeat - 1);
                    if (exp > Limits.MaxExpansion) throw ConvertException.ResourceLimit("max_expansion", "table repeat expansion exceeds the content budget");
                }
                exp = SatAdd(exp, row.EmptyCellExpansionCharge);
                if (exp > Limits.MaxExpansion) throw ConvertException.ResourceLimit("max_expansion", "table repeat expansion exceeds the content budget");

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
            if (pos + 1 < end && (span[pos + 1] == (byte)'?' || span[pos + 1] == (byte)'!' || span[pos + 1] == (byte)'/'))
                return res;

            pos++;
            int ts = pos;
            while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
            ReadOnlySpan<byte> tname = span.Slice(ts, pos - ts);
            if (!tname.SequenceEqual("table:table-row"u8)) return res;

            int beforeRows = dummyTbl.Rows.Count;
            ulong beforePending = dummyTbl.PendingLeadingOrInteriorEmptyRows;
            if (!ParseOneRowForChunk(span, end, ref pos, out bool isEmpty, out ulong repeat, out var parsedRow, ref res.Nodes, ref res.Expansion, ref res.ExpansionBytes))
                return res;
            if (res.Expansion > Limits.MaxExpansion)
                throw ConvertException.ResourceLimit("max_expansion", "table repeat expansion exceeds the content budget");
            if (res.ExpansionBytes > Limits.MaxExpansionTextBytes)
                throw ConvertException.ResourceLimit("max_expansion_text_bytes", "table repeat expansion duplicates more text than the budget");
            res.Entries.Add((isEmpty, repeat, parsedRow));
            _ = beforeRows; _ = beforePending;
        }
        res.Ok = true;
        return res;
    }

    private static bool ParseOneRow(ReadOnlySpan<byte> span, int end, ref int pos, FastOdsTable tbl, ref int nodes)
    {
        ulong exp = tbl.Expansion, expBytes = tbl.ExpansionBytes;
        if (!ParseOneRowForChunk(span, end, ref pos, out bool isEmpty, out ulong repeat, out var row, ref nodes, ref exp, ref expBytes))
            return false;

        if (isEmpty)
        {
            tbl.PendingLeadingOrInteriorEmptyRows = SatAdd(tbl.PendingLeadingOrInteriorEmptyRows, repeat);
            return true;
        }
        if (tbl.PendingLeadingOrInteriorEmptyRows > 0)
        {
            exp = SatAdd(exp, tbl.PendingLeadingOrInteriorEmptyRows);
            if (exp > Limits.MaxExpansion) throw ConvertException.ResourceLimit("max_expansion", "table repeat expansion exceeds the content budget");
            for (ulong p = 0; p < tbl.PendingLeadingOrInteriorEmptyRows; p++) tbl.Rows.Add(new FastOdsRow());
            tbl.PendingLeadingOrInteriorEmptyRows = 0;
        }
        if (repeat > 1)
        {
            exp = SatAdd(exp, repeat - 1);
            if (exp > Limits.MaxExpansion) throw ConvertException.ResourceLimit("max_expansion", "table repeat expansion exceeds the content budget");
        }
        exp = SatAdd(exp, row!.EmptyCellExpansionCharge);
        if (exp > Limits.MaxExpansion) throw ConvertException.ResourceLimit("max_expansion", "table repeat expansion exceeds the content budget");
        if (expBytes > Limits.MaxExpansionTextBytes) throw ConvertException.ResourceLimit("max_expansion_text_bytes", "table repeat expansion duplicates more text than the budget");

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
                // Keep exact OdfTable behavior: RowIsEmpty only treated childless/valueless cells as RowIsEmpty,
                // whereas ParseRowCells skips emitting trailing empty cell runs!
                // Note: if cell had empty <text:p/>, RowIsEmpty returned false, Wait: rowOut is empty-content if no non-empty cells!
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

    private static bool ParseCellAttrsAndBody(
        ReadOnlySpan<byte> span,
        int end,
        ref int pos,
        out ulong repeat,
        out string? text,
        ref int nodes)
    {
        repeat = 1;
        text = null;
        bool cellSc = false;
        int vtS = 0, vtL = 0, valS = 0, valL = 0, curS = 0, curL = 0, dateS = 0, dateL = 0, timeS = 0, timeL = 0, boolS = 0, boolL = 0, strS = 0, strL = 0;

        while (pos < end)
        {
            while (pos < end && IsWs(span[pos])) pos++;
            if (pos >= end) return false;
            if (span[pos] == (byte)'>') { pos++; break; }
            if (span[pos] == (byte)'/')
            {
                cellSc = true; pos++;
                while (pos < end && span[pos] != (byte)'>') pos++;
                if (pos >= end) return false;
                pos++; break;
            }
            if (!ReadAttrRanges(span, end, ref pos, out int anS, out int anL, out int avS, out int avL, out bool hv)) return false;
            if (!hv) continue;
            ReadOnlySpan<byte> an = span.Slice(anS, anL);
            if (an.SequenceEqual("table:number-columns-repeated"u8) && TryParseU64(span.Slice(avS, avL), out ulong r)) repeat = Math.Max(r, 1ul);
            else if (an.SequenceEqual("office:value-type"u8)) { vtS = avS; vtL = avL; }
            else if (an.SequenceEqual("office:value"u8)) { valS = avS; valL = avL; }
            else if (an.SequenceEqual("office:currency"u8)) { curS = avS; curL = avL; }
            else if (an.SequenceEqual("office:date-value"u8)) { dateS = avS; dateL = avL; }
            else if (an.SequenceEqual("office:time-value"u8)) { timeS = avS; timeL = avL; }
            else if (an.SequenceEqual("office:boolean-value"u8)) { boolS = avS; boolL = avL; }
            else if (an.SequenceEqual("office:string-value"u8)) { strS = avS; strL = avL; }
        }
        BumpNodes(ref nodes);

        string? pText = null;
        int pCount = 0;
        if (!cellSc)
        {
            int cDepth = 1;
            bool inP = false;
            StringBuilder? pSb = null;
            while (pos < end && cDepth > 0)
            {
                if (span[pos] != (byte)'<')
                {
                    int relLt = span.Slice(pos, end - pos).IndexOf((byte)'<');
                    int tEnd = relLt < 0 ? end : pos + relLt;
                    ReadOnlySpan<byte> ts = span.Slice(pos, tEnd - pos);
                    if (inP && cDepth == 2)
                    {
                        BumpTextNodes(ts, ref nodes);
                        pSb ??= new StringBuilder();
                        DecodeAndAppend(ts, pSb);
                    }
                    else
                    {
                        BumpTextNodes(ts, ref nodes);
                    }
                    pos = tEnd;
                    continue;
                }
                if (pos + 1 < end && span[pos + 1] == (byte)'/')
                {
                    pos += 2;
                    int cs = pos;
                    while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'>') pos++;
                    ReadOnlySpan<byte> cl = span.Slice(cs, pos - cs);
                    while (pos < end && span[pos] != (byte)'>') pos++;
                    if (pos >= end) return false;
                    pos++;
                    cDepth--;
                    if (cDepth == 0)
                    {
                        if (!cl.SequenceEqual("table:table-cell"u8)) return false;
                        break;
                    }
                    if (inP && cDepth == 1) inP = false;
                    continue;
                }
                if (pos + 1 < end && (span[pos + 1] == (byte)'?' || span[pos + 1] == (byte)'!')) return false;
                pos++;
                int tsStart = pos;
                while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
                ReadOnlySpan<byte> chTag = span.Slice(tsStart, pos - tsStart);
                bool sc = false;
                if (!SkipAttrs(span, end, ref pos, ref sc)) return false;
                BumpNodes(ref nodes);
                if (!sc)
                {
                    cDepth++;
                    if (cDepth == 2 && chTag.SequenceEqual("text:p"u8))
                    {
                        pCount++;
                        if (pCount > 1) return false; // multiple paragraphs -> DOM handles multiline <br>
                        inP = true;
                    }
                    else
                    {
                        return false; // unknown element inside cell -> DOM fallback
                    }
                }
            }
            if (pSb is { Length: > 0 })
            {
                string collapsed = Text.CollapseWs(Text.CleanText(pSb.ToString()));
                if (!string.IsNullOrWhiteSpace(collapsed)) pText = collapsed;
            }
        }

        if (pText is not null)
        {
            text = pText;
            return true;
        }
        if (vtL == 0)
        {
            text = null;
            return true;
        }

        ReadOnlySpan<byte> valueType = span.Slice(vtS, vtL);
        ReadOnlySpan<byte> valAttr = span.Slice(valS, valL);

        // Value-type fallback identical to OdfTable.ValueText
        if (valueType.SequenceEqual("percentage"u8))
        {
            if (TryParseF64(valAttr, out double v)) text = Floats.Display(v * 100.0) + "%";
        }
        else if (valueType.SequenceEqual("currency"u8))
        {
            if (TryParseF64(valAttr, out double v))
            {
                string cur = curL == 0 ? "" : Encoding.UTF8.GetString(span.Slice(curS, curL));
                text = cur.Length == 0 ? Floats.Display(v) : $"{Floats.Display(v)} {cur}";
            }
        }
        else if (valueType.SequenceEqual("float"u8))
        {
            if (TryParseF64(valAttr, out double v)) text = Floats.Display(v);
        }
        else if (valueType.SequenceEqual("date"u8) && dateL > 0)
        {
            text = Encoding.UTF8.GetString(span.Slice(dateS, dateL));
        }
        else if (valueType.SequenceEqual("boolean"u8) && boolL > 0)
        {
            text = span.Slice(boolS, boolL).SequenceEqual("true"u8) ? "TRUE" : "FALSE";
        }
        else if (valueType.SequenceEqual("string"u8) && strL > 0)
        {
            text = Encoding.UTF8.GetString(span.Slice(strS, strL));
        }
        else if (valueType.SequenceEqual("time"u8) && timeL > 0)
        {
            return false; // duration parser fallback
        }
        return true;
    }

    private static void DecodeAndAppend(ReadOnlySpan<byte> span, StringBuilder sb)
    {
        if (span.IndexOf((byte)'&') < 0)
        {
            sb.Append(Encoding.UTF8.GetString(span));
            return;
        }
        string raw = Encoding.UTF8.GetString(span);
        int i = 0;
        while (i < raw.Length)
        {
            if (raw[i] == '&')
            {
                int semi = raw.IndexOf(';', i + 1);
                if (semi > 0)
                {
                    string ent = raw.Substring(i + 1, semi - (i + 1));
                    string? rep = ent switch
                    {
                        "amp" => "&",
                        "lt" => "<",
                        "gt" => ">",
                        "apos" => "'",
                        "quot" => "\"",
                        "nbsp" => "\u00a0",
                        _ => null
                    };
                    if (rep is not null) { sb.Append(rep); i = semi + 1; continue; }
                }
            }
            sb.Append(raw[i++]);
        }
    }

    private static void BumpNodes(ref int nodes)
    {
        nodes++;
        if (nodes > Limits.MaxStreamNodes)
            throw ConvertException.ResourceLimit("max_xml_nodes", $"part exceeds {Limits.MaxStreamNodes} xml nodes");
    }

    private static void BumpTextNodes(ReadOnlySpan<byte> span, ref int nodes)
    {
        if (span.IsEmpty) return;
        BumpNodes(ref nodes);
    }

    private static bool SkipAttrs(ReadOnlySpan<byte> span, int end, ref int pos, ref bool sc)
    {
        while (pos < end)
        {
            while (pos < end && IsWs(span[pos])) pos++;
            if (pos >= end) return false;
            if (span[pos] == (byte)'>') { pos++; return true; }
            if (span[pos] == (byte)'/')
            {
                sc = true; pos++;
                while (pos < end && span[pos] != (byte)'>') pos++;
                if (pos >= end) return false;
                pos++; return true;
            }
            if (!ReadAttr(span, end, ref pos, out _, out _, out _)) return false;
        }
        return false;
    }

    private static bool ParseTableNameAttr(ReadOnlySpan<byte> span, int end, ref int pos, ref bool sc, out string name)
    {
        name = "";
        while (pos < end)
        {
            while (pos < end && IsWs(span[pos])) pos++;
            if (pos >= end) return false;
            if (span[pos] == (byte)'>') { pos++; return true; }
            if (span[pos] == (byte)'/')
            {
                sc = true; pos++;
                while (pos < end && span[pos] != (byte)'>') pos++;
                if (pos >= end) return false;
                pos++; return true;
            }
            if (!ReadAttr(span, end, ref pos, out var an, out var av, out bool hv)) return false;
            if (hv && an.SequenceEqual("table:name"u8))
            {
                if (av.IndexOf((byte)'&') < 0) name = Encoding.UTF8.GetString(av);
                else { var sb = new StringBuilder(av.Length); DecodeAndAppend(av, sb); name = sb.ToString(); }
            }
        }
        return false;
    }

    private static bool ParseRepeatAttr(ReadOnlySpan<byte> span, int end, ref int pos, ref bool sc, ReadOnlySpan<byte> target, out ulong rep)
    {
        rep = 1;
        while (pos < end)
        {
            while (pos < end && IsWs(span[pos])) pos++;
            if (pos >= end) return false;
            if (span[pos] == (byte)'>') { pos++; return true; }
            if (span[pos] == (byte)'/')
            {
                sc = true; pos++;
                while (pos < end && span[pos] != (byte)'>') pos++;
                if (pos >= end) return false;
                pos++; return true;
            }
            if (!ReadAttr(span, end, ref pos, out var an, out var av, out bool hv)) return false;
            if (hv && an.SequenceEqual(target) && TryParseU64(av, out ulong v)) rep = v;
        }
        return false;
    }

    private static bool SkipTagBody(ReadOnlySpan<byte> span, int end, ReadOnlySpan<byte> tag, ref int pos, ref int nodes)
    {
        int depth = 1;
        while (pos < end && depth > 0)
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
                ReadOnlySpan<byte> cl = span.Slice(cs, pos - cs);
                while (pos < end && span[pos] != (byte)'>') pos++;
                if (pos >= end) return false;
                pos++;
                depth--;
                if (depth == 0) return cl.SequenceEqual(tag);
                continue;
            }
            if (pos + 1 < end && (span[pos + 1] == (byte)'?' || span[pos + 1] == (byte)'!')) return false;
            pos++;
            while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
            bool sc = false;
            if (!SkipAttrs(span, end, ref pos, ref sc)) return false;
            BumpNodes(ref nodes);
            if (!sc) depth++;
        }
        return depth == 0;
    }

    private static bool ReadAttrRanges(
        ReadOnlySpan<byte> span, int end, ref int pos,
        out int anS, out int anL, out int avS, out int avL, out bool hv)
    {
        anS = pos;
        while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'=' && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
        anL = pos - anS;
        avS = 0;
        avL = 0;
        hv = false;
        while (pos < end && IsWs(span[pos])) pos++;
        if (pos < end && span[pos] == (byte)'=')
        {
            hv = true; pos++;
            while (pos < end && IsWs(span[pos])) pos++;
            if (pos < end && (span[pos] == (byte)'"' || span[pos] == (byte)'\''))
            {
                byte q = span[pos++];
                avS = pos;
                int rq = span.Slice(pos, end - pos).IndexOf(q);
                if (rq < 0) return false;
                avL = rq;
                pos += rq + 1;
            }
            else
            {
                avS = pos;
                while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
                avL = pos - avS;
            }
        }
        return anL > 0;
    }

    private static bool ReadAttr(ReadOnlySpan<byte> span, int end, ref int pos, out ReadOnlySpan<byte> an, out ReadOnlySpan<byte> av, out bool hv)
    {
        int ns = pos;
        while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'=' && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
        an = span.Slice(ns, pos - ns);
        av = default;
        hv = false;
        while (pos < end && IsWs(span[pos])) pos++;
        if (pos < end && span[pos] == (byte)'=')
        {
            hv = true; pos++;
            while (pos < end && IsWs(span[pos])) pos++;
            if (pos < end && (span[pos] == (byte)'"' || span[pos] == (byte)'\''))
            {
                byte q = span[pos++];
                int vs = pos;
                int rq = span.Slice(pos, end - pos).IndexOf(q);
                if (rq < 0) return false;
                av = span.Slice(vs, rq);
                pos += rq + 1;
            }
            else
            {
                int vs = pos;
                while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
                av = span.Slice(vs, pos - vs);
            }
        }
        return !an.IsEmpty;
    }

    private static bool TryParseU64(ReadOnlySpan<byte> s, out ulong v)
    {
        v = 0;
        if (s.Length > 0 && s[0] == (byte)'+') s = s[1..];
        return Utf8Parser.TryParse(s, out v, out int c) && c == s.Length;
    }

    private static bool TryParseF64(ReadOnlySpan<byte> s, out double v) =>
        double.TryParse(TrimWs(s), NumberStyles.Float, CultureInfo.InvariantCulture, out v);

    private static bool IsWs(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private static ReadOnlySpan<byte> TrimWs(ReadOnlySpan<byte> s)
    {
        int i = 0, j = s.Length - 1;
        while (i <= j && IsWs(s[i])) i++;
        while (j >= i && IsWs(s[j])) j--;
        return i <= j ? s.Slice(i, j - i + 1) : ReadOnlySpan<byte>.Empty;
    }

    private static bool AsciiEqualsIgnoreCase(ReadOnlySpan<byte> b, string ascii)
    {
        if (b.Length != ascii.Length) return false;
        for (int i = 0; i < b.Length; i++)
        {
            byte x = b[i];
            if (x is >= (byte)'A' and <= (byte)'Z') x += 32;
            char y = ascii[i];
            if (y is >= 'A' and <= 'Z') y = (char)(y + 32);
            if (x != (byte)y) return false;
        }
        return true;
    }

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

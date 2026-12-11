using System.Text;
using System.Text.Unicode;
using OmlDoc.Model;
using OmlDoc.Render.Markdown;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Odf;

using Package = OmlDoc.Package.Package;

/// Streaming UTF-8 reader and direct Markdown fast path for OpenDocument
/// Spreadsheets (.ods). Any rich styles, forms, notes, links, covered cells,
/// spans, or malformed markup cleanly returns false so DOM OdfParser handles it.
internal static partial class OdfSheetFast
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
                string heading = InlineRenderer.RenderInlines(
                    [Inline.Plain(tables[i].Name)], InlineContext.Heading, rc).Trim();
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
}

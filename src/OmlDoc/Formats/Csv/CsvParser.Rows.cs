using System.Buffers;
using System.Text;
using OmlDoc.Render.Markdown;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Csv;

internal static partial class CsvParser
{
    private static bool FieldSliceHasRenderedContent(ReadOnlySpan<char> slice)
    {
        if (slice.IsEmpty) return false;
        for (int i = 0; i < slice.Length; i++)
        {
            char c = slice[i];
            if ((uint)(c - ' ') < 95u)
            {
                if (c != ' ') return true;
                continue;
            }
            return StringHasRenderedContent(slice.ToString());
        }
        return false;
    }

    private static bool StringHasRenderedContent(string raw)
    {
        if (raw.Length == 0) return false;
        string cleaned = Text.CleanText(raw);
        return !cleaned.AsSpan().Trim().IsEmpty;
    }

    private static void AppendChunkRows(
        ReadOnlySpan<char> span,
        char delimiter,
        SearchValues<char> scanSet,
        int width,
        bool skipFirstRow,
        int maxRowsToEmit,
        StringBuilder sb,
        CancellationToken cancel)
    {
        if (maxRowsToEmit <= 0 || span.IsEmpty) return;
        int emittedRows = 0;
        int state = 0;
        int fieldStart = 0;
        int colIdx = 0;
        int i = 0;
        int n = span.Length;
        bool suppressingRow = skipFirstRow;
        StringBuilder? quotedSb = null;

        void BeginRowIfNeeded()
        {
            if (colIdx == 0 && !suppressingRow) sb.Append("\n|");
        }

        void EmitFieldSpan(ReadOnlySpan<char> rawSpan)
        {
            if (suppressingRow || colIdx >= width) { colIdx++; return; }
            BeginRowIfNeeded();
            sb.Append(' ');
            AppendFormattedFieldSpan(rawSpan, sb);
            sb.Append(" |");
            colIdx++;
        }

        void EmitQuotedField()
        {
            if (suppressingRow || colIdx >= width) { quotedSb?.Clear(); colIdx++; return; }
            BeginRowIfNeeded();
            sb.Append(' ');
            if (quotedSb is { Length: > 0 })
            {
                AppendFormattedFieldString(quotedSb.ToString(), sb);
                quotedSb.Clear();
            }
            sb.Append(" |");
            colIdx++;
        }

        bool EndRow()
        {
            if (!suppressingRow)
            {
                BeginRowIfNeeded();
                for (int c = colIdx; c < width; c++) sb.Append("  |");
            }
            emittedRows++;
            colIdx = 0;
            suppressingRow = false;
            return emittedRows < maxRowsToEmit;
        }

        int checkedAt = 0;
        while (i < n)
        {
            if (i - checkedAt >= 256 * 1024)
            {
                cancel.ThrowIfCancellationRequested();
                checkedAt = i;
            }
            int rel = span[i..].IndexOfAny(scanSet);
            if (rel < 0)
            {
                if (state == 0) { fieldStart = i; state = 1; }
                else if (state == 3) { quotedSb ??= new StringBuilder(); quotedSb.Append(span[i..]); state = 1; }
                else if (state == 2 && quotedSb is not null) { quotedSb.Append(span[i..]); }
                i = n;
                break;
            }
            if (rel > 0)
            {
                if (state == 0) { fieldStart = i; state = 1; }
                else if (state == 3)
                {
                    quotedSb ??= new StringBuilder();
                    quotedSb.Append(span.Slice(i, rel));
                    state = 1;
                }
                else if (state == 2)
                {
                    if (quotedSb is null)
                    {
                        // Nothing to copy yet: the field is still a slice of the input.
                    }
                    else
                    {
                        quotedSb.Append(span.Slice(i, rel));
                    }
                }
                i += rel;
                continue;
            }

            char c = span[i];
            switch (state)
            {
                case 0:
                    if (c == '"') { state = 2; i++; quotedSb?.Clear(); fieldStart = i; }
                    else if (c == delimiter)
                    {
                        EmitFieldSpan(ReadOnlySpan<char>.Empty);
                        i++;
                    }
                    else
                    {
                        EmitFieldSpan(ReadOnlySpan<char>.Empty);
                        if (!EndRow()) return;
                        i++;
                        if (c == '\r' && i < n && span[i] == '\n') i++;
                    }
                    break;
                case 1:
                    if (c == delimiter)
                    {
                        EmitFieldSpan(span.Slice(fieldStart, i - fieldStart));
                        state = 0;
                        i++;
                    }
                    else if (c == '"')
                    {
                        i++;
                    }
                    else
                    {
                        EmitFieldSpan(span.Slice(fieldStart, i - fieldStart));
                        if (!EndRow()) return;
                        state = 0;
                        i++;
                        if (c == '\r' && i < n && span[i] == '\n') i++;
                    }
                    break;
                case 2:
                    if (c == '"')
                    {
                        if (quotedSb is null && i > fieldStart)
                        {
                            // The field was a pure slice so far: copy only once a quote shows up inside it.
                            quotedSb = new StringBuilder();
                            quotedSb.Append(span.Slice(fieldStart, i - fieldStart));
                        }
                        state = 3;
                        i++;
                    }
                    else
                    {
                        quotedSb ??= new StringBuilder();
                        if (quotedSb.Length == 0 && i > fieldStart)
                            quotedSb.Append(span.Slice(fieldStart, i - fieldStart));
                        quotedSb.Append(c);
                        i++;
                    }
                    break;
                case 3:
                    if (c == '"')
                    {
                        quotedSb ??= new StringBuilder();
                        quotedSb.Append('"');
                        state = 2;
                        i++;
                    }
                    else if (c == delimiter)
                    {
                        EmitQuotedField();
                        state = 0;
                        i++;
                    }
                    else
                    {
                        EmitQuotedField();
                        if (!EndRow()) return;
                        state = 0;
                        i++;
                        if (c == '\r' && i < n && span[i] == '\n') i++;
                    }
                    break;
            }
        }

        if (emittedRows < maxRowsToEmit && (state != 0 || colIdx > 0 || (quotedSb is { Length: > 0 })))
        {
            if (state == 1)
                EmitFieldSpan(span[fieldStart..]);
            else if (state is 2 or 3)
            {
                if (state == 2 && quotedSb is null && n > fieldStart)
                    EmitFieldSpan(span[fieldStart..]);
                else
                    EmitQuotedField();
            }
            else
                EmitFieldSpan(ReadOnlySpan<char>.Empty);
            EndRow();
        }
    }

    private static void AppendFormattedFieldSpan(ReadOnlySpan<char> rawSpan, StringBuilder sb)
    {
        if (rawSpan.IsEmpty) return;
        for (int i = 0; i < rawSpan.Length; i++)
        {
            char c = rawSpan[i];
            if ((uint)(c - ' ') >= 95u && c != '\t')
            {
                AppendFormattedFieldString(rawSpan.ToString(), sb);
                return;
            }
        }
        if (rawSpan.IndexOfAny(SpecialMarkdownChars) < 0)
        {
            sb.Append(rawSpan.Trim());
            return;
        }
        AppendFormattedFieldString(rawSpan.ToString(), sb);
    }

    private static void AppendFormattedFieldString(string raw, StringBuilder sb)
    {
        string cleaned = Text.CleanText(raw);
        if (cleaned.AsSpan().Trim().IsEmpty) return;
        string escaped = Escaper.EscapeText(cleaned, InlineContext.TableCell, default);
        sb.Append(escaped.AsSpan().Trim());
    }

    private static void AppendHeaderFromStrings(StringBuilder sb, string[] fields, int width)
    {
        sb.Append('|');
        int limit = Math.Min(width, fields.Length);
        for (int c = 0; c < limit; c++)
        {
            sb.Append(' ');
            AppendFormattedFieldString(fields[c], sb);
            sb.Append(" |");
        }
        for (int c = limit; c < width; c++) sb.Append("  |");
    }

    private static void AppendEmptyHeaderRow(StringBuilder sb, int width)
    {
        sb.Append('|');
        for (int c = 0; c < width; c++) sb.Append("  |");
    }

    private static void AppendSeparatorRow(StringBuilder sb, int width)
    {
        sb.Append("\n|");
        for (int c = 0; c < width; c++) sb.Append(" --- |");
    }
}

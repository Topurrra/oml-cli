using System.Buffers;
using System.Text;

namespace OmlDoc.Formats.Csv;

internal static partial class CsvParser
{
    /// Split text into chunks ending at exact RFC 4180 record boundaries (outside quotes).
    private static List<(int Start, int End)> PartitionIntoRecordChunks(
        string text, char delimiter, SearchValues<char> scanSet, CancellationToken cancel)
    {
        int maxChunks = Math.Clamp(Environment.ProcessorCount, 2, 16);
        int chunkTarget = Math.Max(TargetChunkChars, (text.Length + maxChunks - 1) / maxChunks);
        var chunks = new List<(int Start, int End)>(maxChunks + 1);

        ReadOnlySpan<char> span = text.AsSpan();
        int n = span.Length;
        int chunkStart = 0;
        int nextTarget = chunkTarget;
        int state = 0; // 0=fieldStart, 1=unquoted, 2=quoted, 3=quoteInQuoted
        int i = 0;

        int checkedAt = 0;
        while (i < n)
        {
            if (i - checkedAt >= 256 * 1024)
            {
                cancel.ThrowIfCancellationRequested();
                checkedAt = i;
            }
            int rel = span[i..].IndexOfAny(scanSet);
            if (rel < 0) break;
            if (rel > 0)
            {
                if (state == 0) state = 1;
                else if (state == 3) state = 1;
                i += rel;
                continue;
            }

            char c = span[i];
            switch (state)
            {
                case 0:
                    if (c == '"') { state = 2; i++; }
                    else if (c == delimiter) { i++; }
                    else
                    {
                        // A line break; CRLF counts once.
                        i++;
                        if (c == '\r' && i < n && span[i] == '\n') i++;
                        if (i >= nextTarget && i < n)
                        {
                            chunks.Add((chunkStart, i));
                            chunkStart = i;
                            nextTarget = i + chunkTarget;
                        }
                    }
                    break;
                case 1:
                    if (c == delimiter) { state = 0; i++; }
                    else if (c == '"') { i++; }
                    else
                    {
                        state = 0;
                        i++;
                        if (c == '\r' && i < n && span[i] == '\n') i++;
                        if (i >= nextTarget && i < n)
                        {
                            chunks.Add((chunkStart, i));
                            chunkStart = i;
                            nextTarget = i + chunkTarget;
                        }
                    }
                    break;
                case 2:
                    if (c == '"') { state = 3; i++; }
                    else i++;
                    break;
                case 3:
                    if (c == '"') { state = 2; i++; }
                    else if (c == delimiter) { state = 0; i++; }
                    else
                    {
                        state = 0;
                        i++;
                        if (c == '\r' && i < n && span[i] == '\n') i++;
                        if (i >= nextTarget && i < n)
                        {
                            chunks.Add((chunkStart, i));
                            chunkStart = i;
                            nextTarget = i + chunkTarget;
                        }
                    }
                    break;
            }
        }

        if (chunkStart < n) chunks.Add((chunkStart, n));
        return chunks;
    }

    private static void ScanChunkStats(
        ReadOnlySpan<char> span,
        char delimiter,
        SearchValues<char> scanSet,
        CancellationToken cancel,
        out int rowCount,
        out int lastNonEmptyRow,
        out int maxWidth)
    {
        rowCount = 0;
        lastNonEmptyRow = -1;
        maxWidth = 0;
        if (span.IsEmpty) return;

        int state = 0;
        int fieldStart = 0;
        int colIdx = 0;
        int rowLastNonEmptyCol = -1;
        bool fieldHasContent = false;
        int i = 0;
        int n = span.Length;
        StringBuilder? quotedSb = null;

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
                if (state == 0) state = 1;
                else if (state == 3) state = 1;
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
                    quotedSb ??= new StringBuilder();
                    quotedSb.Append(span.Slice(i, rel));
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
                        colIdx++;
                        i++;
                    }
                    else
                    {
                        if (rowLastNonEmptyCol >= 0)
                        {
                            lastNonEmptyRow = rowCount;
                            if (rowLastNonEmptyCol + 1 > maxWidth) maxWidth = rowLastNonEmptyCol + 1;
                        }
                        rowCount++;
                        colIdx = 0;
                        rowLastNonEmptyCol = -1;
                        i++;
                        if (c == '\r' && i < n && span[i] == '\n') i++;
                    }
                    break;
                case 1:
                    if (c == delimiter)
                    {
                        if (FieldSliceHasRenderedContent(span.Slice(fieldStart, i - fieldStart)))
                            rowLastNonEmptyCol = colIdx;
                        colIdx++;
                        state = 0;
                        i++;
                    }
                    else if (c == '"')
                    {
                        i++;
                    }
                    else
                    {
                        if (FieldSliceHasRenderedContent(span.Slice(fieldStart, i - fieldStart)))
                            rowLastNonEmptyCol = colIdx;
                        if (rowLastNonEmptyCol >= 0)
                        {
                            lastNonEmptyRow = rowCount;
                            if (rowLastNonEmptyCol + 1 > maxWidth) maxWidth = rowLastNonEmptyCol + 1;
                        }
                        rowCount++;
                        colIdx = 0;
                        rowLastNonEmptyCol = -1;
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
                        bool nonEmpty = quotedSb is { Length: > 0 }
                            ? StringHasRenderedContent(quotedSb.ToString())
                            : false;
                        if (nonEmpty) rowLastNonEmptyCol = colIdx;
                        quotedSb?.Clear();
                        colIdx++;
                        state = 0;
                        i++;
                    }
                    else
                    {
                        bool nonEmpty = quotedSb is { Length: > 0 }
                            ? StringHasRenderedContent(quotedSb.ToString())
                            : false;
                        if (nonEmpty) rowLastNonEmptyCol = colIdx;
                        quotedSb?.Clear();
                        if (rowLastNonEmptyCol >= 0)
                        {
                            lastNonEmptyRow = rowCount;
                            if (rowLastNonEmptyCol + 1 > maxWidth) maxWidth = rowLastNonEmptyCol + 1;
                        }
                        rowCount++;
                        colIdx = 0;
                        rowLastNonEmptyCol = -1;
                        state = 0;
                        i++;
                        if (c == '\r' && i < n && span[i] == '\n') i++;
                    }
                    break;
            }
            _ = fieldHasContent;
        }

        if (state != 0 || colIdx > 0 || (quotedSb is { Length: > 0 }))
        {
            if (state == 1)
            {
                if (FieldSliceHasRenderedContent(span[fieldStart..]))
                    rowLastNonEmptyCol = colIdx;
            }
            else if (state is 2 or 3)
            {
                string val = quotedSb is { Length: > 0 } ? quotedSb.ToString() : "";
                if (state == 2 && val.Length == 0 && n > fieldStart)
                    val = span[fieldStart..].ToString();
                if (StringHasRenderedContent(val))
                    rowLastNonEmptyCol = colIdx;
            }
            if (rowLastNonEmptyCol >= 0)
            {
                lastNonEmptyRow = rowCount;
                if (rowLastNonEmptyCol + 1 > maxWidth) maxWidth = rowLastNonEmptyCol + 1;
            }
            rowCount++;
        }
    }
}

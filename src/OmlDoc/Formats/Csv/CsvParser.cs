using System.Buffers;
using System.Text;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Csv;

/// CSV and friends (semicolon, tab, pipe delimited). Port of formats/csv.rs.
/// Field content is preserved as written (RFC 4180: spaces are part of the
/// field); only control characters are cleaned. Encoding is detected from the
/// BOM (UTF-8, UTF-16LE/BE), then UTF-8, then Windows-1252. The delimiter is
/// chosen by trial-parsing candidates and scoring record consistency, so
/// delimiters inside quoted fields don't skew the choice. The format marks no
/// header row, so the shape of the data decides whether the first record is one.
internal static partial class CsvParser
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly SearchValues<char> SpecialMarkdownChars = SearchValues.Create("\\$]`*_~[<!|#-+>=&\n\r");
    private const int ParallelCharThreshold = 256 * 1024;
    private const int TargetChunkChars = 512 * 1024;

    public static Document Parse(byte[] bytes, char? fixedDelimiter = null, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        string text = Decode(bytes);
        char delimiter = fixedDelimiter ?? SniffDelimiter(text);

        var rows = new List<List<Cell>>();
        foreach (var record in ReadRecords(text, delimiter))
        {
            if ((rows.Count & 2047) == 0) cancel.ThrowIfCancellationRequested();
            var cells = new List<Cell>(record.Count);
            foreach (var field in record)
                cells.Add(Cell.FromInlines([Inline.Plain(Text.CleanText(field))]));
            rows.Add(cells);
        }

        var doc = new Document();
        var table = Table.FromRows(rows, 0, TableKind.Data);
        table.IsPlainTextOnly = true;
        table.HeaderRows = Header.ResolveHeaderRows(table, 0);
        if (table.Grid.Count > 0) doc.Blocks.Add(new Block.TableBlock(table));
        return doc;
    }

    /// Direct streaming & chunked-parallel CSV -> GFM Markdown path.
    /// Produces byte-identical output to Parse + MarkdownRenderer.Render without
    /// allocating intermediate Cell/Block/Inline trees or strings for clean cells.
    public static string ToMarkdown(
        byte[] bytes, char? fixedDelimiter = null, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        string text = Decode(bytes);
        if (text.Length == 0) return "";
        char delimiter = fixedDelimiter ?? SniffDelimiter(text);

        SearchValues<char> scanSet = SearchValues.Create(['"', delimiter, '\r', '\n']);

        bool useParallel = text.Length >= ParallelCharThreshold && ParallelContext.Depth == 0;
        List<(int Start, int End)> chunks = useParallel
            ? PartitionIntoRecordChunks(text, delimiter, scanSet, cancel)
            : [(0, text.Length)];

        int chunkCount = chunks.Count;
        var chunkRowCounts = new int[chunkCount];
        var chunkLastNonEmpty = new int[chunkCount];
        var chunkMaxWidths = new int[chunkCount];

        if (chunkCount > 1)
        {
            Parallel.For(0, chunkCount, new ParallelOptions { CancellationToken = cancel }, c =>
            {
                ScanChunkStats(text.AsSpan(chunks[c].Start, chunks[c].End - chunks[c].Start),
                    delimiter, scanSet, cancel,
                    out chunkRowCounts[c], out chunkLastNonEmpty[c], out chunkMaxWidths[c]);
            });
        }
        else
        {
            ScanChunkStats(text.AsSpan(chunks[0].Start, chunks[0].End - chunks[0].Start),
                delimiter, scanSet, cancel,
                out chunkRowCounts[0], out chunkLastNonEmpty[0], out chunkMaxWidths[0]);
        }

        int totalRows = 0;
        int globalWidth = 0;
        int lastNonEmptyGlobal = -1;
        for (int c = 0; c < chunkCount; c++)
        {
            if (chunkMaxWidths[c] > globalWidth) globalWidth = chunkMaxWidths[c];
            if (chunkLastNonEmpty[c] >= 0) lastNonEmptyGlobal = totalRows + chunkLastNonEmpty[c];
            totalRows += chunkRowCounts[c];
        }

        if (totalRows == 0 || globalWidth == 0) return "";
        int effectiveRows = Math.Max(1, lastNonEmptyGlobal + 1);

        int headerRows = 0;
        string[]? firstRowFields = null;
        if (effectiveRows >= 2)
        {
            int sampleLimit = Math.Min(effectiveRows, 51);
            var sampleRows = new List<List<Cell>>(sampleLimit);
            foreach (var rec in ReadRecords(text, delimiter))
            {
                var rowCells = new List<Cell>(rec.Count);
                foreach (var f in rec) rowCells.Add(Cell.FromInlines([Inline.Plain(Text.CleanText(f))]));
                sampleRows.Add(rowCells);
                if (sampleRows.Count == sampleLimit) break;
            }
            var miniTable = Table.FromRows(sampleRows, 0, TableKind.Data);
            headerRows = Header.ResolveHeaderRows(miniTable, 0);
        }

        if (headerRows >= 1)
        {
            foreach (var rec in ReadRecords(text, delimiter))
            {
                firstRowFields = rec.ToArray();
                break;
            }
        }

        if (chunkCount == 1)
        {
            int estCap = Math.Min(text.Length + effectiveRows * (globalWidth * 3 + 4), 64 * 1024 * 1024);
            var sb = new StringBuilder(estCap);
            if (headerRows >= 1 && firstRowFields is not null)
                AppendHeaderFromStrings(sb, firstRowFields, globalWidth);
            else
                AppendEmptyHeaderRow(sb, globalWidth);
            AppendSeparatorRow(sb, globalWidth);

            AppendChunkRows(text.AsSpan(), delimiter, scanSet, globalWidth,
                skipFirstRow: headerRows >= 1, maxRowsToEmit: effectiveRows, sb, cancel);
            sb.Append('\n');
            return sb.ToString();
        }
        else
        {
            // Map effectiveRows onto each chunk and pre-compute body chunks in parallel.
            var chunkStartRow = new int[chunkCount];
            var chunkEmitLimit = new int[chunkCount];
            int runningRow = 0;
            int activeChunks = 0;
            for (int c = 0; c < chunkCount; c++)
            {
                chunkStartRow[c] = runningRow;
                int avail = chunkRowCounts[c];
                int remaining = effectiveRows - runningRow;
                if (remaining > 0 && avail > 0)
                {
                    chunkEmitLimit[c] = Math.Min(avail, remaining);
                    activeChunks = c + 1;
                }
                runningRow += avail;
            }

            var builders = new StringBuilder[activeChunks];
            Parallel.For(0, activeChunks, new ParallelOptions { CancellationToken = cancel }, c =>
            {
                int start = chunks[c].Start;
                int len = chunks[c].End - start;
                var localSb = new StringBuilder(Math.Max(64, len + chunkEmitLimit[c] * 12));
                AppendChunkRows(text.AsSpan(start, len), delimiter, scanSet, globalWidth,
                    skipFirstRow: c == 0 && headerRows >= 1, maxRowsToEmit: chunkEmitLimit[c], localSb, cancel);
                builders[c] = localSb;
            });

            int totalChars = globalWidth * 12 + 32;
            for (int c = 0; c < activeChunks; c++) totalChars += builders[c].Length;

            var outSb = new StringBuilder(totalChars);
            if (headerRows >= 1 && firstRowFields is not null)
                AppendHeaderFromStrings(outSb, firstRowFields, globalWidth);
            else
                AppendEmptyHeaderRow(outSb, globalWidth);
            AppendSeparatorRow(outSb, globalWidth);
            for (int c = 0; c < activeChunks; c++) outSb.Append(builders[c]);
            outSb.Append('\n');
            return outSb.ToString();
        }
    }

    internal static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        int offset = (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) ? 3 : 0;
        int count = bytes.Length - offset;
        try
        {
            return StrictUtf8.GetString(bytes, offset, count);
        }
        catch (DecoderFallbackException)
        {
            return CodePages.Win1252.GetString(bytes, offset, count);
        }
    }

    /// Trial-parse each candidate over the leading records and score by field
    /// consistency; comma wins ties.
    internal static char SniffDelimiter(string text)
    {
        char[] candidates = [',', ';', '\t', '|'];
        char best = ',';
        int bestScore = 0;
        foreach (char d in candidates)
        {
            var counts = new List<int>();
            foreach (var record in ReadRecords(text, d))
            {
                counts.Add(record.Count);
                if (counts.Count == 20) break;
            }
            if (counts.Count == 0) continue;

            var tally = new Dictionary<int, int>();
            foreach (int c in counts) tally[c] = tally.GetValueOrDefault(c) + 1;
            // Frequency ties break toward the wider record shape so the choice
            // never depends on hash-map iteration order.
            int modal = 0, freq = -1;
            foreach (var (count, f) in tally)
            {
                if (f > freq || (f == freq && count > modal)) { modal = count; freq = f; }
            }
            if (modal < 2) continue; // a delimiter that never splits carries no signal
            int score = freq * 1000 + Math.Min(modal, 500);
            if (score > bestScore) { best = d; bestScore = score; }
        }
        return best;
    }

    /// RFC 4180 reader: quoted fields may contain delimiters, newlines, and
    /// doubled quotes; unquoted fields keep their padding. Flexible records
    /// (varying field counts) are yielded without error. Streaming so the
    /// sniffer reads only as much input as its sample spans.
    internal static IEnumerable<List<string>> ReadRecords(string text, char delimiter)
    {
        var record = new List<string>();
        var field = new StringBuilder();
        // 0 = field start, 1 = unquoted, 2 = quoted, 3 = quote inside quoted.
        int state = 0;
        int i = 0;
        int n = text.Length;
        while (i < n)
        {
            char c = text[i];
            switch (state)
            {
                case 0:
                    if (c == '"') { state = 2; i++; }
                    else if (c == delimiter) { record.Add(field.ToString()); field.Clear(); i++; }
                    else if (c is '\n' or '\r')
                    {
                        record.Add(field.ToString()); field.Clear();
                        yield return record; record = [];
                        i++; if (c == '\r' && i < n && text[i] == '\n') i++;
                    }
                    else { field.Append(c); state = 1; i++; }
                    break;
                case 1:
                    if (c == delimiter) { record.Add(field.ToString()); field.Clear(); state = 0; i++; }
                    else if (c is '\n' or '\r')
                    {
                        record.Add(field.ToString()); field.Clear();
                        yield return record; record = [];
                        state = 0; i++; if (c == '\r' && i < n && text[i] == '\n') i++;
                    }
                    else { field.Append(c); i++; }
                    break;
                case 2:
                    if (c == '"') { state = 3; i++; }
                    else { field.Append(c); i++; }
                    break;
                case 3:
                    if (c == '"') { field.Append('"'); state = 2; i++; }
                    else if (c == delimiter) { record.Add(field.ToString()); field.Clear(); state = 0; i++; }
                    else if (c is '\n' or '\r')
                    {
                        record.Add(field.ToString()); field.Clear();
                        yield return record; record = [];
                        state = 0; i++; if (c == '\r' && i < n && text[i] == '\n') i++;
                    }
                    else { field.Append(c); state = 1; i++; }
                    break;
            }
        }
        if (state != 0 || field.Length > 0 || record.Count > 0)
        {
            record.Add(field.ToString());
            yield return record;
        }
    }
}

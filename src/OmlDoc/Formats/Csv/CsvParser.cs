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
internal static class CsvParser
{
    static CsvParser() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static Document Parse(byte[] bytes)
    {
        string text = Decode(bytes);
        char delimiter = SniffDelimiter(text);

        var rows = new List<List<Cell>>();
        foreach (var record in ReadRecords(text, delimiter))
        {
            var cells = new List<Cell>(record.Count);
            foreach (var field in record)
                cells.Add(Cell.FromInlines([Inline.Plain(Text.CleanText(field))]));
            rows.Add(cells);
        }

        var doc = new Document();
        var table = Table.FromRows(rows, 0, TableKind.Data);
        table.HeaderRows = Header.ResolveHeaderRows(table, 0);
        if (table.Grid.Count > 0) doc.Blocks.Add(new Block.TableBlock(table));
        return doc;
    }

    internal static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        byte[] body = bytes;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            body = bytes[3..];
        try
        {
            return new UTF8Encoding(false, true).GetString(body);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(1252).GetString(body);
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

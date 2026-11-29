using System.Globalization;
using System.Text;
using OmlDoc.Model;

namespace OmlDoc.Shared;

/// Header-row detection for grids whose format designates no header row.
/// CSV and spreadsheets have no notion of one; Word, RTF, and DrawingML
/// carry only pagination and table-style flags, none of which means "this
/// row labels the columns". The first row is a header when the columns
/// below it are consistently typed and the row itself is not: a label sits
/// above a column of numbers, dates or booleans without being one of them.
public static class Header
{
    /// Body rows the column types are read from. A header shows in the
    /// first screenful of data, so a full pass over a million-row export
    /// buys nothing.
    private const int SampleRows = 50;

    /// Share of a column's non-empty body cells that must agree on one type
    /// before the column votes (9/10). Stray N/A and footnote markers are
    /// common enough that exact agreement would silence otherwise obvious
    /// columns.
    private const int DominanceNum = 9;
    private const int DominanceDen = 10;

    /// Longest a label can be when nothing else distinguishes the first
    /// row. Beyond this the text reads as prose, which is data.
    private const int MaxLabel = 64;

    /// What a cell value looks like, at the granularity the vote needs.
    internal enum Kind { Number, Bool, Date, Text }

    /// A grid's header row count: what the format declared, or - when it
    /// declared none - 1 if the first row labels the columns and 0
    /// otherwise. Only the first row is ever considered, since that is
    /// where labels go.
    public static int ResolveHeaderRows(Table table, int declared)
    {
        if (declared > 0) return Math.Min(declared, table.Grid.Count);
        var grid = table.Grid;
        if (grid.Count < 2) return 0;
        // A span in the first row means grouped columns or a merged title,
        // not one label per column.
        if (grid[0].Any(s => s is not CellSlot.Origin { Cell: { ColSpan: 1, RowSpan: 1 } })) return 0;
        int sampleEnd = Math.Min(grid.Count, SampleRows + 1);
        var sample = grid.GetRange(1, sampleEnd - 1);
        // A first row that does not have the body's field count is a title
        // line or a stray fragment, not a header.
        if (grid[0].Count != ModalWidth(sample)) return 0;

        var head = grid[0].Select(SlotText).ToList();
        var body = sample.Select(row => row.Select(SlotText).ToList()).ToList();
        // Columns past the last one holding content never render, so they
        // take no part in the checks below.
        int ContentWidth(List<string> row)
        {
            for (int i = row.Count - 1; i >= 0; i--)
            {
                if (row[i].Trim().Length > 0) return i + 1;
            }
            return 0;
        }
        int width = Math.Max(ContentWidth(head), body.Count > 0 ? body.Max(ContentWidth) : 0);
        // Content past the last label is an unlabelled column, same as a
        // blank label between two filled ones.
        if (width == 0 || width > head.Count) return 0;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int c = 0; c < width; c++)
        {
            var value = head[c];
            // Every column carries a label, with one exception: the unnamed
            // index column that pandas and R write as a leading empty field.
            if (value.Trim().Length == 0)
            {
                if (c == 0) continue;
                return 0;
            }
            // A label is one line; a cell holding several is data.
            if (value.Contains('\n')) return 0;
            // Repeated values are what a data row looks like, not a header.
            if (!seen.Add(Fold(value))) return 0;
        }

        int headerVotes = 0, dataVotes = 0;
        // Columns whose first-row value recurs below. Kept apart from the
        // type votes: one body cell that happens to repeat its label is
        // weaker evidence than a column of numbers under a text label.
        int repeatVotes = 0;
        for (int c = 0; c < width; c++)
        {
            var values = body
                .Where(row => c < row.Count)
                .Select(row => row[c].Trim())
                .Where(v => v.Length > 0)
                .ToList();
            if (values.Count == 0) continue;
            var label = head[c].Trim();
            var dominant = DominantKind(values);
            if (dominant is { } kind && kind != Kind.Text)
            {
                // A column of numbers, dates or booleans under a label that
                // is none of those: the label does not belong to its own
                // column.
                if (Classify(label) == Kind.Text) headerVotes++;
                else dataVotes++;
            }
            else
            {
                // Text columns carry no type signal, but a first-row value
                // that recurs below is plainly a value of the column, not
                // its label.
                if (values.Any(v => Fold(v) == Fold(label))) repeatVotes++;
            }
        }

        // Type evidence decides whenever there is any; a repeated value
        // only settles tables that have none.
        if (headerVotes > 0 || dataVotes > 0) return headerVotes > dataVotes ? 1 : 0;
        if (repeatVotes > 0) return 0;
        // Text above text, with no value repeated: only the shape of the
        // row is left to go on. Short single-line entries read as labels.
        bool labelled = head.Take(width).All(v => v.EnumerateRunes().Count() <= MaxLabel);
        return labelled ? 1 : 0;
    }

    /// The field count most sampled body rows agree on. Frequency ties
    /// break toward the wider shape so the result never depends on
    /// hash-map iteration order.
    private static int ModalWidth(List<List<CellSlot>> rows)
    {
        var tally = new Dictionary<int, int>();
        foreach (var row in rows) tally[row.Count] = tally.GetValueOrDefault(row.Count) + 1;
        int bestWidth = 0, bestCount = -1;
        foreach (var (w, n) in tally)
        {
            if (n > bestCount || (n == bestCount && w > bestWidth))
            {
                bestWidth = w;
                bestCount = n;
            }
        }
        return bestWidth;
    }

    /// A slot's text. Covered positions and cells holding anything but
    /// paragraphs yield nothing: neither is a plain value, and both then
    /// read as empty.
    private static string SlotText(CellSlot slot)
    {
        if (slot is not CellSlot.Origin origin) return "";
        var sb = new StringBuilder();
        foreach (var block in origin.Cell.Blocks)
        {
            if (block is not Block.Paragraph p) return "";
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(Inline.ToPlainText(p.Inlines));
        }
        return sb.ToString();
    }

    /// Case- and padding-insensitive form used to compare a label against
    /// the values below it.
    private static string Fold(string value) => value.Trim().ToLowerInvariant();

    /// The kind at least 9/10 of the values share, if any. Values are
    /// non-empty, so they all classify.
    private static Kind? DominantKind(List<string> values)
    {
        foreach (var kind in new[] { Kind.Number, Kind.Bool, Kind.Date, Kind.Text })
        {
            int n = values.Count(v => Classify(v) == kind);
            if (n * DominanceDen >= values.Count * DominanceNum) return kind;
        }
        return null;
    }

    /// Classify one value; null when it is blank and carries no type at
    /// all.
    internal static Kind? Classify(string value)
    {
        value = value.Trim();
        if (value.Length == 0) return null;
        if (IsNumber(value)) return Kind.Number;
        if (Fold(value) is "true" or "false" or "yes" or "no") return Kind.Bool;
        if (IsTemporal(value)) return Kind.Date;
        return Kind.Text;
    }

    /// A numeric literal as data files write them: sign, digit grouping,
    /// either decimal convention, exponent, and a percent suffix. Which
    /// convention a value uses does not matter here, only that it is a
    /// number.
    private static bool IsNumber(string value)
    {
        if (value.EndsWith('%')) value = value[..^1];
        var cleaned = new string(value.Where(c => c is not (',' or ' ' or '_' or '\u00a0')).ToArray());
        // double.TryParse also accepts Infinity and NaN; a number here has
        // digits in it.
        return cleaned.Any(Str.IsAsciiDigit) &&
            double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    }

    /// A numeric date triple in any field order, optionally followed by a
    /// time, or a bare clock time. Month names stay Text: a column of them
    /// is a column of labels, and it would cast the same vote either way.
    private static bool IsTemporal(string value)
    {
        int sep = value.IndexOfAny(['T', ' ']);
        string date = sep >= 0 ? value[..sep] : value;
        string time = sep >= 0 ? value[(sep + 1)..] : "";
        // Fractional seconds and a trailing zone marker are not part of
        // the shape.
        time = time.TrimEnd('Z');
        int dot = time.IndexOf('.');
        if (dot >= 0) time = time[..dot];
        bool IsClock(string t) => DigitGroups(t, [':']) is 2 or 3;
        if (DigitGroups(date, ['-', '/', '.']) == 3) return time.Length == 0 || IsClock(time);
        return time.Length == 0 && IsClock(date);
    }

    /// How many components value has when split on the first of seps it
    /// contains, or 0 unless every component is a short digit run.
    private static int DigitGroups(string value, char[] seps)
    {
        char? sep = null;
        foreach (var s in seps)
        {
            if (value.Contains(s))
            {
                sep = s;
                break;
            }
        }
        if (sep is null) return 0;
        var parts = value.Split(sep.Value);
        foreach (var p in parts)
        {
            if (p.Length is < 1 or > 4 || !p.All(Str.IsAsciiDigit)) return 0;
        }
        return parts.Length;
    }
}

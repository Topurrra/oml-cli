using System.Text;
using System.Text.Json.Nodes;
using OmlCli.Shared.Checks;

namespace OmlCli.Shared.Terminal;

// Renders a command's JSON as readable terminal text. It only runs when a person asks for it (--human, output.format
// human, the menu): machine output keeps its exact JSON bytes. Text stays readable without color: color marks, never
// carries meaning. Lines fit Console.WindowWidth (fallback 100); long values wrap; nothing is cut. Nested lists are
// indented; arrays of objects become tables; error/hint/warning/attention fields come first and are highlighted. A key
// whose value is null shows as "null" (machine JSON drops empty values, so a null that is left is meant: layout's width
// and height); a text's line breaks stay line breaks (a comment's lines), each line wrapped on its own and keeping its
// leading indentation (code, indented comments), its wrapped lines two columns further right so a wrap never reads as a
// line break.
internal static partial class TerminalRender
{
    internal const int Indent = 2;
    const int KeyCap = 24;

    // The column a "key: value" line's value starts at, where its wrapped and later lines continue (a key longer than
    // KeyCap continues at KeyCap, so the value keeps room). The key is plain text: Bold's escapes are not counted.
    static int ValueAt(string key, int indent) => indent + Math.Min(key.Length, KeyCap) + 2;

    static int Width => ConsoleFacts.Width;
    static bool Unicode => ConsoleFacts.Unicode ?? OwnUnicode;
    static readonly bool OwnUnicode = ConsoleFacts.OwnUnicode();
    internal static string Bar => Unicode ? "─" : "-";
    internal static string Bullet => Unicode ? "•" : "-";
    static string Ellipsis => Unicode ? "…" : "...";

    static readonly (string field, string color)[] Specials =
    [
        ("error", TerminalColors.Red),
        ("warning", TerminalColors.Yellow),
        ("attention", TerminalColors.Magenta),
        ("hint", TerminalColors.Cyan),
    ];

    public static string Human(string json)
    {
        var node = JsonNode.Parse(json);
        var sb = new StringBuilder();
        RenderRoot(sb, node);
        return sb.ToString().TrimEnd();
    }

    static void RenderRoot(StringBuilder sb, JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                if (TerminalOutput.Command is { } cmd && Tailored.TryGetValue(cmd, out var view)) view(sb, obj);
                else RenderObject(sb, obj, 0, section: true);
                break;
            case JsonArray array:
                RenderArray(sb, "Results", array, 0);
                break;
            default:
                sb.AppendLine(Scalar(node));
                break;
        }
    }

    // section=true: every key becomes its own titled block. section=false: a record-like key/value block.
    static void RenderObject(StringBuilder sb, JsonObject obj, int indent, bool section)
    {
        for (var s = 0; s < Specials.Length; s++)
            if (obj.TryGetPropertyValue(Specials[s].field, out var special) && special is not null && !IsEmpty(special))
                RenderSpecial(sb, Specials[s].field, Specials[s].color, special, indent);

        foreach (var (key, value) in obj)
        {
            if (IsSpecial(key) || value is not null && IsEmpty(value)) continue;
            if (value is null) Line(sb, indent, Bold(key) + ": " + Tone("null"), Width - indent, ValueAt(key, indent));
            else if (section) RenderField(sb, key, value, indent);
            else RenderBlockLine(sb, key, value, indent);
        }
    }

    static bool IsSpecial(string key) => Specials.Any(s => s.field == key);
    static bool IsEmpty(JsonNode node) => node is JsonArray { Count: 0 } || (node is JsonObject o && o.Count == 0);

    // A titled block for one key.
    static void RenderField(StringBuilder sb, string key, JsonNode value, int indent)
    {
        if (value is JsonObject obj)
        {
            if (RecordLike(obj, indent))
            {
                Title(sb, key, indent);
                RenderObject(sb, obj, indent + Indent, section: false);
            }
            else
            {
                Title(sb, key, indent);
                RenderObject(sb, obj, indent + Indent, section: true);
            }
            return;
        }
        if (value is JsonArray array)
        {
            RenderArray(sb, key, array, indent);
            return;
        }
        Line(sb, indent, Bold(key) + ": " + Tone(Scalar(value)), Width - indent, ValueAt(key, indent));
    }

    static void RenderBlockLine(StringBuilder sb, string key, JsonNode value, int indent)
    {
        if (value is JsonObject obj && !RecordLike(obj, indent))
        {
            RenderField(sb, key, obj, indent);
            return;
        }
        if (value is JsonArray { Count: > 0 } array && array.Any(a => a is JsonObject))
        {
            RenderArray(sb, key, array, indent);
            return;
        }
        var label = Bold(key) + ": ";
        var text = value is JsonArray a ? string.Join("; ", a.Select(Scalar)) : Scalar(value);
        Line(sb, indent, label + text, Width - indent, ValueAt(key, indent));
    }

    // A small flat object (summary, a record, a settings block) renders as aligned key/value lines.
    static bool RecordLike(JsonObject obj, int indent)
    {
        if (obj.Count == 0 || obj.Count > 12) return false;
        return obj.All(p => p.Value is null || p.Value is JsonValue || p.Value is JsonArray { Count: 0 });
    }

    static void RenderSpecial(StringBuilder sb, string field, string color, JsonNode value, int indent)
    {
        var list = value is JsonArray a ? a.Select(Scalar) : new[] { Scalar(value) };
        foreach (var text in list)
        {
            var colored =
                TerminalColors.Paint(field + ": " + text, color + (TerminalColors.Enabled ? TerminalColors.Bold : ""));
            Line(sb, indent, colored, Width - indent, indent + field.Length + 2);
        }
        if (list.Any()) sb.AppendLine();
    }

    static void Title(StringBuilder sb, string title, int indent)
    {
        var t = Words(title);
        var line = TerminalColors.Paint(t, TerminalColors.Bold + (TerminalColors.Enabled ? TerminalColors.Cyan : ""));
        sb.Append(' ', indent).AppendLine(line);
        var width = Width - indent;
        sb.Append(' ', indent).AppendLine(Repeat(Bar, Math.Max(3, width)));
    }

    static void RenderArray(StringBuilder sb, string key, JsonArray array, int indent)
    {
        if (array.Count == 0) return;
        if (array.All(a => a is JsonObject))
        {
            var rows = array.OfType<JsonObject>().ToArray();
            Title(sb, key, indent);
            RenderRows(sb, rows, indent + Indent);
            return;
        }
        Title(sb, key, indent);
        foreach (var item in array)
        {
            if (item is JsonObject o) RenderObject(sb, o, indent + Indent, section: true);
            else Line(sb, indent + Indent, Bullet + " " + Scalar(item), Width - indent - Indent, indent + Indent + 2);
        }
    }

    // Rows as a table when every cell fits its column in full; otherwise each row as its own block of key: value lines.
    static void RenderRows(StringBuilder sb, JsonObject[] rows, int indent)
    {
        if (TableFits(rows, indent)) RenderTable(sb, rows, indent);
        else
            for (var i = 0; i < rows.Length; i++)
            {
                if (i > 0) sb.AppendLine();
                RenderObject(sb, rows[i], indent, section: true);
            }
    }

    // A table only when every cell fits its column in full, no cell holds a nested list or object (warning samples) and
    // no text has a line break (its lines would be joined).
    static bool TableFits(JsonObject[] rows, int indent)
    {
        if (rows.Any(r => r.Any(p => p.Value is JsonArray { Count: > 0 } or JsonObject { Count: > 0 }))) return false;
        var columns = Columns(rows);
        if (columns.Count == 0) return true;
        var cells = rows.Select(r => columns.Select(c => Cell(r, c)).ToArray()).ToArray();
        if (cells.Any(row => row.Any(cell => cell.Contains('\n')))) return false;
        var widths = ColumnWidths(columns, cells, indent);
        return cells.All(row => row.Select((cell, c) => cell.Length <= widths[c]).All(ok => ok));
    }

    // Columns come from the first row's keys, then any key later rows add. A column no row has a value for (absent, or
    // an empty list) is hidden; a key that is null shows "null", a row without the key "-". A cell is never cut (a
    // table that cannot fit is stacked blocks).
    static void RenderTable(StringBuilder sb, JsonObject[] rows, int indent)
    {
        var columns = Columns(rows);
        if (columns.Count == 0) return;

        var cells = rows.Select(r => columns.Select(c => Cell(r, c)).ToArray()).ToArray();
        var widths = ColumnWidths(columns, cells, indent);

        var header = new StringBuilder();
        header.Append(' ', indent);
        for (var c = 0; c < columns.Count; c++)
        {
            header.Append(TerminalColors.Paint(Pad(Words(columns[c]), widths[c]), TerminalColors.Bold));
            if (c < columns.Count - 1) header.Append("  ");
        }
        sb.AppendLine(header.ToString());

        var rule = new StringBuilder();
        rule.Append(' ', indent);
        for (var c = 0; c < columns.Count; c++)
        {
            rule.Append(Repeat(Bar, widths[c]));
            if (c < columns.Count - 1) rule.Append("  ");
        }
        sb.AppendLine(rule.ToString());

        foreach (var row in cells)
        {
            var line = new StringBuilder();
            line.Append(' ', indent);
            for (var c = 0; c < columns.Count; c++)
            {
                line.Append(Tone(Pad(row[c], widths[c])));
                if (c < columns.Count - 1) line.Append("  ");
            }
            sb.AppendLine(line.ToString().TrimEnd());
        }
    }

    static int[] ColumnWidths(List<string> columns, string[][] cells, int indent)
    {
        var n = columns.Count;
        var avail = Width - indent - (n - 1) * 2;
        var maxW = Math.Max(12, avail / Math.Max(1, n)) + 20;
        var lens = new int[n];
        for (var c = 0; c < n; c++)
        {
            lens[c] = columns[c].Length;
            foreach (var row in cells) lens[c] = Math.Max(lens[c], row[c].Length);
        }
        var widths = new int[n];
        for (var c = 0; c < n; c++) widths[c] = Math.Clamp(lens[c], 5, maxW);
        var total = widths.Sum();
        if (total > avail)
        {
            var overshoot = total - avail;
            while (overshoot > 0)
            {
                var widest = 0;
                for (var c = 1; c < n; c++) if (widths[c] > widths[widest]) widest = c;
                if (widths[widest] <= 5) break;
                widths[widest]--;
                overshoot--;
            }
        }
        else if (avail - total > 0)
        {
            var left = avail - total;
            var order = Enumerable.Range(0, n).OrderByDescending(c => lens[c]).ToArray();
            foreach (var c in order)
            {
                if (left <= 0) break;
                var grow = Math.Min(left, maxW - widths[c]);
                widths[c] += grow;
                left -= grow;
            }
        }
        return widths;
    }

    static List<string> Columns(JsonObject[] rows)
    {
        var columns = new List<string>();
        foreach (var row in rows)
            foreach (var (key, _) in row)
                if (!columns.Contains(key)) columns.Add(key);
        columns.RemoveAll(c => rows.All(r => !r.TryGetPropertyValue(c, out var v) || v is not null && IsEmpty(v)));
        return columns;
    }

    static string Cell(JsonObject row, string column) =>
        !row.TryGetPropertyValue(column, out var node) ? "-" : node switch
        {
            null => "null",
            JsonValue v => Scalar(v),
            JsonArray a => $"{a.Count} item{(a.Count == 1 ? "" : "s")}",
            JsonObject => "{}",
            _ => "-",
        };

    static string Scalar(JsonNode? node)
    {
        if (node is null) return "-";
        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s.Length == 0 ? "-" : Lines(s);
            if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
            if (v.TryGetValue<long>(out var l)) return l.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (v.TryGetValue<double>(out var d))
                return d.ToString("0.############", System.Globalization.CultureInfo.InvariantCulture);
            return Flat(v.ToString());
        }
        return Flat(node.ToJsonString());
    }

    // A scalar as one line: runs of whitespace become one space.
    internal static string Flat(string text) =>
        string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // A text with its line breaks kept ('\n' between lines, a blank line kept blank). Each line keeps its leading
    // indentation (a tab is four spaces), so code and indented comments keep their shape; runs of whitespace inside the
    // line become one space.
    static string Lines(string text) => text.Contains('\n') || text.Contains('\r')
        ? string.Join("\n", text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(Indented)).Trim('\n')
        : Flat(text);

    static string Indented(string line)
    {
        var lead = 0;
        var at = 0;
        for (; at < line.Length && (line[at] == ' ' || line[at] == '\t'); at++) lead += line[at] == '\t' ? 4 : 1;
        var rest = Flat(line[at..]);
        return rest.Length == 0 ? "" : new string(' ', lead) + rest;
    }

    // Wrap a line at `width` (the columns from `indent` to the window's edge), with continuation indent `next`; a
    // continuation line has the columns from `next` to the same edge. The text may contain ANSI codes: the visible
    // length is used, and padding must not count escape bytes. A line break in the text starts a new line at `next` (a
    // blank line stays blank); each part wraps on its own, and its wrapped lines continue Indent columns further right
    // than the text's lines start (than the part's own indentation, for an indented line), so a wrap never looks like
    // one of the text's own line breaks.
    internal static void Line(StringBuilder sb, int indent, string text, int width, int next)
    {
        if (text.Contains('\n'))
        {
            var parts = text.Split('\n');
            var hang = next + Indent;
            // The first part (after a key, say) continues right of every one of the text's other lines: at their
            // largest indentation plus Indent (an indented first part adds its own indentation below, so only the rest
            // of it here). At their least, it landed on the column of the deeper lines (code under "javascript:") and
            // read as one of them.
            static int Lead(string p) => p.Length - p.TrimStart(' ').Length;
            var most =
                parts.Skip(1).Select(StripAnsi).Where(p => p.Trim().Length > 0).Select(Lead).DefaultIfEmpty(0).Max();
            var firstHang = hang + Math.Max(0, Math.Min(most, Math.Max(0, width / 2)) - Lead(StripAnsi(parts[0])));
            for (var i = 0; i < parts.Length; i++)
            {
                if (i > 0 && StripAnsi(parts[i]).Length == 0) { sb.AppendLine(); continue; }
                var at = i == 0 ? indent : next;
                Line(sb, at, parts[i], Math.Max(1, width + indent - at), i == 0 ? firstHang : hang);
            }
            return;
        }
        // A line of a multi-line text that starts indented keeps its indentation, on its continuation lines too.
        if (text.Length > 0 && text[0] == ' ')
        {
            var lead = text.Length - text.TrimStart(' ').Length;
            var shift = Math.Min(lead, Math.Max(0, width - 1));
            Line(sb, indent + shift, text[lead..], Math.Max(1, width - shift), next + shift);
            return;
        }
        var plain = StripAnsi(text);
        if (plain.Length <= width)
        {
            sb.Append(' ', indent).AppendLine(text);
            return;
        }
        sb.Append(' ', indent);
        var written = 0;
        var room = width;
        foreach (var word in plain.Split(' '))
        {
            var w = word.Length;
            if (written > 0 && written + 1 + w > room)
            {
                sb.AppendLine();
                sb.Append(' ', next);
                written = 0;
                room = Math.Max(1, width + indent - next);   // a continuation line ends at the same edge as the first
            }
            else if (written > 0)
            {
                sb.Append(' ');
                written++;
            }
            if (w > room)
            {
                sb.Append(word); // a path or command stays whole, so it can be copied; the console wraps it
                written = room;
            }
            else
            {
                sb.Append(word);
                written += w;
            }
        }
        sb.AppendLine();
    }

    internal static string StripAnsi(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\x1b') { while (i + 1 < text.Length && text[i + 1] != 'm') i++; i++; }
            else sb.Append(text[i]);
        }
        return sb.ToString();
    }

    static string Pad(string text, int width) =>
        text.Length >= width ? text : text + new string(' ', width - text.Length);
    internal static string Clip(string text, int width) =>
        text.Length <= width ? text : text[..Math.Max(0, width - 1)] + Ellipsis;
    static string Repeat(string s, int n) => string.Concat(Enumerable.Repeat(s, Math.Max(0, n)));
    static string Bold(string text) => TerminalColors.Paint(text, TerminalColors.Bold);

    // A value's colour by what it says, so a person sees at a glance what passed, what needs a look and what failed;
    // an oml command to run is cyan. The text itself never changes (padding included), so tables stay aligned.
    static readonly HashSet<string> Good = new(StringComparer.OrdinalIgnoreCase)
        {
            "ok",
            "done",
            "passed",
            "pass",
            "true",
            "saved",
            "opened",
            "installed",
            "published",
            "alreadyOpen",
            "ready",
            "valid",
            "yes",
            "on"
        };
    static readonly HashSet<string> Look = new(StringComparer.OrdinalIgnoreCase)
        {
            "warn",
            "warning",
            "attention",
            "skipped",
            "skip",
            "pending",
            "opening",
            "partial",
            "stale",
            "changed",
            "unknown"
        };
    static readonly HashSet<string> Bad = new(StringComparer.OrdinalIgnoreCase)
        { "fail", "failed", "error", "notOpened", "refused", "invalid", "missing", "broken", "denied" };
    internal static string Tone(string text)
    {
        if (!TerminalColors.Enabled) return text;
        var word = text.Trim();
        if (Good.Contains(word)) return TerminalColors.Paint(text, TerminalColors.Green);
        if (Look.Contains(word)) return TerminalColors.Paint(text, TerminalColors.Yellow);
        if (Bad.Contains(word)) return TerminalColors.Paint(text, TerminalColors.Red + TerminalColors.Bold);
        if (word is "false" or "-" or "no" or "off" or "none") return TerminalColors.Paint(text, TerminalColors.Dim);
        if (word.StartsWith("oml ", StringComparison.Ordinal)) return TerminalColors.Paint(text, TerminalColors.Cyan);
        return text;
    }

    // camelCase / snake_case to words, first letter capital: "serverActions" -> "Server actions".
    static string Words(string name)
    {
        if (name.Length == 0) return name;
        var sb = new StringBuilder();
        var prevLower = false;
        var prevDigit = false;
        foreach (var ch in name)
        {
            if (ch is '_' or '-') { sb.Append(' '); prevLower = false; prevDigit = false; continue; }
            var upper = char.IsUpper(ch);
            if (sb.Length > 0 && (upper && (prevLower || (prevDigit && char.IsLetter(ch)))))
                sb.Append(' ');
            sb.Append(ch);
            prevLower = char.IsLower(ch);
            prevDigit = char.IsDigit(ch);
        }
        var words = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length; i++)
        {
            var w = words[i];
            if (w.Length > 1 && w.All(char.IsUpper)) continue; // acronym stays
            words[i] = char.ToUpperInvariant(w[0]) + w[1..];
        }
        return string.Join(" ", words);
    }
}

using System.Text;
using System.Text.Json.Nodes;

namespace OmlCli;

// Renders a command's JSON as readable terminal text. It only runs when a person asks for it (--human, output.format human,
// the menu): machine output keeps its exact JSON bytes. Text stays readable without color: color marks, never
// carries meaning. Lines fit Console.WindowWidth (fallback 100); long values wrap; nothing is cut. Nested lists are
// indented; arrays of objects become tables; error/hint/warning/attention fields come first and are highlighted. A key
// whose value is null shows as "null" (machine JSON drops empty values, so a null that is left is meant: layout's width and
// height); a text's line breaks stay line breaks (a comment's lines), each line wrapped on its own and keeping its leading
// indentation (code, indented comments), its wrapped lines two columns further right so a wrap never reads as a line break.
internal static class TerminalRender
{
    const int Indent = 2;
    const int KeyCap = 24;

    // The column a "key: value" line's value starts at, where its wrapped and later lines continue (a key longer than KeyCap
    // continues at KeyCap, so the value keeps room). The key is plain text: Bold's escapes are not counted.
    static int ValueAt(string key, int indent) => indent + Math.Min(key.Length, KeyCap) + 2;

    static int Width => ConsoleFacts.Width;
    static bool Unicode => ConsoleFacts.Unicode ?? OwnUnicode;
    static readonly bool OwnUnicode = ConsoleFacts.OwnUnicode();
    static string Bar => Unicode ? "─" : "-";
    static string Bullet => Unicode ? "•" : "-";
    static string Ellipsis => Unicode ? "…" : "...";

    static readonly (string field, string color)[] Specials =
    [
        ("error", TerminalColors.Red),
        ("warning", TerminalColors.Yellow),
        ("attention", TerminalColors.Magenta),
        ("hint", TerminalColors.Cyan),
    ];

    // ------------------------------------------------------------------ entry points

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

    // ------------------------------------------------------------- generic object/section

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
            var colored = TerminalColors.Paint(field + ": " + text, color + (TerminalColors.Enabled ? TerminalColors.Bold : ""));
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

    // ---------------------------------------------------------------- arrays and tables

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

    // A table only when every cell fits its column in full, no cell holds a nested list or object (warning samples) and no
    // text has a line break (its lines would be joined).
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

    // Columns come from the first row's keys, then any key later rows add. A column no row has a value for (absent, or an
    // empty list) is hidden; a key that is null shows "null", a row without the key "-". A cell is never cut (a table that
    // cannot fit is stacked blocks).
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

    static string Cell(JsonObject row, string column) => !row.TryGetPropertyValue(column, out var node) ? "-" : node switch
    {
        null => "null",
        JsonValue v => Scalar(v),
        JsonArray a => $"{a.Count} item{(a.Count == 1 ? "" : "s")}",
        JsonObject => "{}",
        _ => "-",
    };

    // ---------------------------------------------------------------- scalar formatting

    static string Scalar(JsonNode? node)
    {
        if (node is null) return "-";
        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s.Length == 0 ? "-" : Lines(s);
            if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
            if (v.TryGetValue<long>(out var l)) return l.ToString();
            if (v.TryGetValue<double>(out var d)) return d.ToString("0.############");
            return Flat(v.ToString());
        }
        return Flat(node.ToJsonString());
    }

    // A scalar as one line: runs of whitespace become one space.
    static string Flat(string text) => string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // A text with its line breaks kept ('\n' between lines, a blank line kept blank). Each line keeps its leading indentation
    // (a tab is four spaces), so code and indented comments keep their shape; runs of whitespace inside the line become one space.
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

    // ---------------------------------------------------------------- text helpers

    // Wrap a line at `width` (the columns from `indent` to the window's edge), with continuation indent `next`; a continuation
    // line has the columns from `next` to the same edge. The text may contain ANSI codes: the visible length is used, and
    // padding must not count escape bytes. A line break in the text starts a new line at `next` (a blank line stays blank);
    // each part wraps on its own, and its wrapped lines continue Indent columns further right than the text's lines start
    // (than the part's own indentation, for an indented line), so a wrap never looks like one of the text's own line breaks.
    static void Line(StringBuilder sb, int indent, string text, int width, int next)
    {
        if (text.Contains('\n'))
        {
            var parts = text.Split('\n');
            var hang = next + Indent;
            // The first part (after a key, say) continues right of every one of the text's other lines: at their largest
            // indentation plus Indent (an indented first part adds its own indentation below, so only the rest of it here).
            // At their least, it landed on the column of the deeper lines (code under "javascript:") and read as one of them.
            static int Lead(string p) => p.Length - p.TrimStart(' ').Length;
            var most = parts.Skip(1).Select(StripAnsi).Where(p => p.Trim().Length > 0).Select(Lead).DefaultIfEmpty(0).Max();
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

    static string StripAnsi(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\x1b') { while (i + 1 < text.Length && text[i + 1] != 'm') i++; i++; }
            else sb.Append(text[i]);
        }
        return sb.ToString();
    }

    static string Pad(string text, int width) => text.Length >= width ? text : text + new string(' ', width - text.Length);
    internal static string Clip(string text, int width) => text.Length <= width ? text : text[..Math.Max(0, width - 1)] + Ellipsis;
    static string Repeat(string s, int n) => string.Concat(Enumerable.Repeat(s, Math.Max(0, n)));
    static string Bold(string text) => TerminalColors.Paint(text, TerminalColors.Bold);

    // A value's colour by what it says, so a person sees at a glance what passed, what needs a look and what failed;
    // an oml command to run is cyan. The text itself never changes (padding included), so tables stay aligned.
    static readonly HashSet<string> Good = new(StringComparer.OrdinalIgnoreCase)
        { "ok", "done", "passed", "pass", "true", "saved", "opened", "installed", "published", "alreadyOpen", "ready", "valid", "yes", "on" };
    static readonly HashSet<string> Look = new(StringComparer.OrdinalIgnoreCase)
        { "warn", "warning", "attention", "skipped", "skip", "pending", "opening", "partial", "stale", "changed", "unknown" };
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

    // ------------------------------------------------------------------ help

    // The usage lines under the areas of CliUsage.Text (its "Area:" headings are not repeated as notes).
    public static string Help(string usage, string? command)
    {
        var lines = usage.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var sb = new StringBuilder();
        var byArea = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var notes = new List<string>();

        foreach (var line in lines)
        {
            if (line.StartsWith("oml ", StringComparison.Ordinal))
            {
                var cmd = line.Length > 4 ? line[4..].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "" : "";
                var area = CliUsage.AreaOf(cmd) ?? "Other";
                if (!byArea.TryGetValue(area, out var areaLines)) { areaLines = new List<string>(); byArea[area] = areaLines; }
                areaLines.Add(line);
            }
            else if (line.Trim().Length > 0 && !CliUsage.IsArea(line)) notes.Add(line);
        }

        foreach (var area in CliUsage.Areas.Select(a => a.Area).Append("Other"))
        {
            if (!byArea.TryGetValue(area, out var areaLines) || areaLines.Count == 0) continue;
            sb.AppendLine(TerminalColors.Paint(area, TerminalColors.Bold + (TerminalColors.Enabled ? TerminalColors.Blue : "")));
            foreach (var line in areaLines)
            {
                // "oml <cmd> <rest>": the command name stands out.
                var space = line.IndexOf(' ', 4);
                var head = space > 0 ? line[..space] : line;
                var rest = space > 0 ? line[space..] : "";
                Line(sb, Indent, Bold(head) + rest, Width - Indent, Indent + 4);
            }
            sb.AppendLine();
        }
        foreach (var note in notes) Line(sb, 0, note, Width, 0);
        return sb.ToString().TrimEnd();
    }

    // ------------------------------------------------------------------ tailored views

    static readonly Dictionary<string, Action<StringBuilder, JsonObject>> Tailored = new(StringComparer.Ordinal)
    {
        ["validate"] = ValidateView,
        ["apply"] = ApplyView,
        ["check"] = CheckView,
        ["review"] = ReviewView,
        ["doctor"] = DoctorView,
        ["header"] = MetaView,
        ["expression"] = ExprView,
        ["find"] = FindView,
        ["doc"] = DocView,
        ["stats"] = CensusView,
        ["version"] = VersionView,
        ["outsystems-docs"] = LibraryView,
        ["team-rules"] = SkillsView,
    };

    static string Text(JsonObject o, string key) => o.TryGetPropertyValue(key, out var v) ? Scalar(v) : "";

    // A shallow copy of an object without the keys a tailored view already rendered, so the generic pass shows the rest.
    static JsonObject Without(JsonObject obj, params string[] keys)
    {
        var copy = new JsonObject();
        foreach (var (key, value) in obj)
            if (!keys.Contains(key)) copy[key] = value?.DeepClone();
        return copy;
    }

    static void ValidateView(StringBuilder sb, JsonObject root)
    {
        if (root["summary"] is JsonObject summary)
            sb.AppendLine(TerminalColors.Paint(
                $"Module {Words(Text(summary, "module"))}: {Text(summary, "errors")} errors, {Text(summary, "warnings")} warnings",
                TerminalColors.Bold));
        RenderObject(sb, Without(root, "summary"), 0, section: true);
    }

    static void ApplyView(StringBuilder sb, JsonObject root)
    {
        var saved = root["summary"] is JsonObject s && s["saved"]?.GetValue<bool>() == true;
        var staged = root["staged"]?.GetValue<string>();
        var installed = root["installed"]?.GetValue<string>();   // in place: the module itself, after a backup
        sb.AppendLine(TerminalColors.Paint(!saved ? "Not saved" : installed is not null ? "Changed " + installed : "Saved " + (staged ?? ""), TerminalColors.Bold));
        var handled = new List<string> { "summary", "staged", "installed" };
        if (root["summary"] is JsonObject summary)
        {
            var parts = new List<string>();
            foreach (var key in new[] { "newErrors", "reopenNewErrors", "newWarnings", "problems", "needsApproval", "breaking" })
            {
                var value = summary[key]?.GetValue<int>();
                if (value is > 0) parts.Add($"{Words(key)} {value}");
            }
            if (parts.Count > 0) sb.AppendLine(string.Join(", ", parts));
        }
        RenderObject(sb, Without(root, handled.ToArray()), 0, section: true);
    }

    static void CheckView(StringBuilder sb, JsonObject root)
    {
        // By rule (the default) or flat: the view is the same, with each finding's title in its row.
        root = CheckShape.Flat(root);
        // `check --diff`: fixed and introduced findings per rule.
        if (root["summary"] is JsonObject diff && diff["fixed"] is not null && root["rules"] is JsonArray changed)
        {
            sb.AppendLine(TerminalColors.Paint($"Fixed {Text(diff, "fixed")}, introduced {Text(diff, "introduced")}, unchanged {Text(diff, "unchanged")}", TerminalColors.Bold));
            if (changed.Count > 0) BuildTable(sb, changed.OfType<JsonObject>().ToArray(), new[] { "rule", "fixed", "introduced" }, 0);
            RenderObject(sb, Without(root, "summary", "rules"), 0, section: true);
            return;
        }
        var handled = new List<string> { "summary" };
        if (root["summary"] is JsonObject summary)
        {
            var head = $"Findings {Text(summary, "findings")}";
            foreach (var sev in new[] { "high", "medium", "low" })
                if (summary[sev] is { } n && n.GetValue<int>() > 0) head += $", {sev} {n}";
            if (summary["new"] is { } nw) head += $"; {nw} new, {Text(summary, "existing")} existing";
            if (summary["ignored"] is { } ig && ig.GetValue<int>() > 0) head += $"; {ig} ignored";
            sb.AppendLine(TerminalColors.Paint(head, TerminalColors.Bold));
        }
        if (root["findings"] is JsonArray findings)
        {
            var rows = findings.OfType<JsonObject>().ToArray();
            if (rows.Length > 0)
            {
                Title(sb, "Findings", 0);
                var cols = new[] { "severity", "status", "rule", "module", "element", "title" };
                BuildTable(sb, rows, cols, Indent);
            }
            handled.Add("findings");
            foreach (var key in new[] { "warnings", "skipped" })
                if (root[key] is JsonArray { Count: > 0 } arr) { RenderArray(sb, key, arr, 0); handled.Add(key); }
        }
        RenderObject(sb, Without(root, handled.ToArray()), 0, section: true);
    }

    static void ReviewView(StringBuilder sb, JsonObject root)
    {
        var handled = new List<string> { "summary" };
        if (root["summary"] is JsonObject summary)
        {
            var head = $"Review of {Words(Text(root, "module"))}";
            foreach (var key in new[] { "added", "removed", "recreated", "renamed", "changed", "risks", "info", "newFindings", "resolvedFindings" })
                if (summary[key] is { } v && v.GetValue<int>() > 0) head += $", {key} {v}";
            sb.AppendLine(TerminalColors.Paint(head, TerminalColors.Bold));
        }
        if (root["risks"] is JsonArray risks && risks.Count > 0)
        {
            Title(sb, "Risks", 0);
            BuildTable(sb, risks.OfType<JsonObject>().ToArray(), new[] { "rule", "element", "text" }, Indent);
            handled.Add("risks");
        }
        if (root["changes"] is JsonArray changes && changes.Count > 0)
        {
            Title(sb, "Changes", 0);
            foreach (var change in changes.OfType<JsonObject>())
            {
                var what = Text(change, "change");
                var kind = Text(change, "kind");
                var name = Text(change, "name");
                Line(sb, Indent, $"{what} {kind} {name}", Width - Indent, Indent + 4);
                if (change["details"] is JsonArray details)
                    foreach (var d in details)
                        Line(sb, Indent * 2, Bullet + " " + Scalar(d), Width - Indent * 2, Indent * 2 + 2);
            }
            handled.Add("changes");
        }
        if (root["newFindings"] is JsonArray fresh && fresh.Count > 0)
        {
            Title(sb, "New findings", 0);
            BuildTable(sb, fresh.OfType<JsonObject>().ToArray(), new[] { "severity", "rule", "element", "title" }, Indent);
            handled.Add("newFindings");
        }
        RenderObject(sb, Without(root, handled.ToArray()), 0, section: true);
    }

    static void DoctorView(StringBuilder sb, JsonObject root)
    {
        if (root["checks"] is JsonArray checks)
        {
            var rows = checks.OfType<JsonObject>().ToArray();
            var fails = rows.Count(r => Text(r, "status") == "fail");
            sb.AppendLine(TerminalColors.Paint($"{rows.Length} checks, {fails} failed", TerminalColors.Bold));
            BuildTable(sb, rows, new[] { "name", "status", "detail", "fix" }, 0);
            RenderObject(sb, Without(root, "checks"), 0, section: true);
            return;
        }
        RenderObject(sb, root, 0, section: true);
    }

    static void MetaView(StringBuilder sb, JsonObject root)
    {
        if (root["same"]?.GetValue<bool>() == true)
        {
            sb.AppendLine(TerminalColors.Paint("Same module: no header field differs", TerminalColors.Bold));
            return;
        }
        if (root["differing"] is JsonArray differing && differing.Count > 0)
        {
            sb.AppendLine(TerminalColors.Paint($"{differing.Count} header field(s) differ", TerminalColors.Bold));
            BuildTable(sb, differing.OfType<JsonObject>().ToArray(), new[] { "field", "left", "right" }, 0);
            return;
        }
        RenderObject(sb, root, 0, section: true);
    }

    static void ExprView(StringBuilder sb, JsonObject root)
    {
        if (root["ok"]?.GetValue<bool>() == true)
            sb.AppendLine(TerminalColors.Paint("OK: " + Text(root, "canonical"), TerminalColors.Green));
        else
            sb.AppendLine(TerminalColors.Paint("error: " + Text(root, "error"), TerminalColors.Red));
    }

    static void FindView(StringBuilder sb, JsonObject root)
    {
        var handled = new List<string>();
        if (root["matches"] is JsonArray matches)
        {
            Title(sb, "Matches for " + Text(root, "name"), 0);
            BuildTable(sb, matches.OfType<JsonObject>().ToArray(), new[] { "module", "name", "qualified", "kind", "source", "file" }, Indent);
            handled.Add("matches");
        }
        if (root["problems"] is JsonArray { Count: > 0 } problems) { RenderArray(sb, "Problems", problems, 0); handled.Add("problems"); }
        RenderObject(sb, Without(root, handled.ToArray()), 0, section: true);
    }

    static void DocView(StringBuilder sb, JsonObject root)
    {
        var handled = new List<string>();
        if (root["hits"] is JsonArray hits)
        {
            Title(sb, "Hits for " + Text(root, "query"), 0);
            BuildTable(sb, hits.OfType<JsonObject>().ToArray(), new[] { "kind", "title", "open", "score", "snippet" }, Indent);
            handled.Add("hits");
        }
        RenderObject(sb, Without(root, handled.ToArray()), 0, section: true);
    }

    static void CensusView(StringBuilder sb, JsonObject root)
    {
        if (root["byType"] is JsonObject byType)
        {
            var rows = byType.Select(p => new JsonObject { ["type"] = p.Key, ["count"] = p.Value?.DeepClone() }).OfType<JsonObject>().ToArray();
            sb.AppendLine(TerminalColors.Paint($"Total: {Text(root, "total")} objects", TerminalColors.Bold));
            BuildTable(sb, rows, new[] { "type", "count" }, 0);
            return;
        }
        RenderObject(sb, root, 0, section: true);
    }

    static void VersionView(StringBuilder sb, JsonObject root)
    {
        var rows = root.Select(p => new JsonObject { ["key"] = p.Key, ["value"] = p.Value?.DeepClone() }).OfType<JsonObject>().ToArray();
        BuildTable(sb, rows, new[] { "key", "value" }, 0);
    }

    static void LibraryView(StringBuilder sb, JsonObject root)
    {
        var handled = new List<string>();
        if (root["sources"] is JsonArray sources)
        {
            Title(sb, "Library sources", 0);
            BuildTable(sb, sources.OfType<JsonObject>().ToArray(), new[] { "source", "repo", "commit", "files", "kb", "seconds", "error" }, Indent);
            handled.Add("sources");
        }
        RenderObject(sb, Without(root, handled.ToArray()), 0, section: true);
    }

    static void SkillsView(StringBuilder sb, JsonObject root)
    {
        var handled = new List<string>();
        if (root["skills"] is JsonArray skills)
        {
            Title(sb, "Company skills", 0);
            BuildTable(sb, skills.OfType<JsonObject>().ToArray(), new[] { "name", "description", "tokens", "open" }, Indent);
            handled.Add("skills");
        }
        RenderObject(sb, Without(root, handled.ToArray()), 0, section: true);
    }

    // A table built from a fixed column list (tailored views), reusing the shared width logic. When a cell does not fit
    // its column in full (or holds a nested value) each row is a block of key: value lines instead: nothing is cut.
    static void BuildTable(StringBuilder sb, JsonObject[] rows, string[] columns, int indent)
    {
        var present = columns.Where(c => rows.Any(r => r[c] is not null && !IsEmpty(r[c]!))).ToArray();
        if (present.Length == 0) return;
        var shown = rows.Select(r =>
        {
            var copy = new JsonObject();
            foreach (var c in present) if (r[c] is { } v) copy[c] = v.DeepClone();
            return copy;
        }).ToArray();
        RenderRows(sb, shown, indent);
    }

    // ------------------------------------------------------------------ self-tests

    // Unit-style self-tests of the renderer, run by `oml terminal-test`: they need no console. They feed JSON and
    // compare the rendered text, including the color on/off paths (NO_COLOR gives no escape sequences).
    public static string SelfTest()
    {
        var failures = new List<string>();
        void Check(string name, Func<bool> ok)
        {
            try { if (!ok()) failures.Add(name); }
            catch (Exception e) { failures.Add($"{name}: {e.Message}"); }
        }

        var objectJson = """{"name":"Reg","kind":"CrossDevice","hidden":null,"attrs":[{"name":"Id","type":"Long Integer"},{"name":"Label","type":"Text"}]}""";
        Check("object lines", () =>
        {
            var text = Human(objectJson);
            return text.Contains("name: Reg") && text.Contains("kind: CrossDevice");
        });
        // A null that reaches the human view is meant (machine JSON drops empty values): it shows as null, in a block and in a table.
        Check("a null value is shown as null", () => Human(objectJson).Contains("hidden: null"));
        Check("an empty list is left out", () => !Human("""{"name":"x","items":[]}""").Contains("Items"));
        Check("a null cell shows null, a missing one -", () =>
        {
            var text = Human("""{"nodes":[{"name":"a","width":null},{"name":"b"}]}""");
            return text.Contains("Width") && text.Contains("null") && System.Text.RegularExpressions.Regex.IsMatch(text, @"(?m)^\s*b\s+-\s*$");
        });
        // A text's line breaks stay line breaks (they were joined into one line); a blank line stays blank.
        Check("line breaks are kept", () =>
        {
            var text = Human("""{"text":"This runs when ready.\n\nDo:\n- Initialize components;"}""");
            var lines = text.Split('\n').Select(l => l.TrimEnd()).ToArray();
            return lines.Any(l => l.EndsWith("text: This runs when ready.", StringComparison.Ordinal)) && lines.Contains("") && lines.Any(l => l.Trim() == "Do:")
                && lines.Any(l => l.Trim() == "- Initialize components;") && !text.Contains("ready. Do:");
        });
        // Each line kept its breaks but lost its leading indentation (code and indented comments were flattened to the left).
        Check("a multi-line text keeps each line's indentation", () =>
        {
            var lines = Human("""{"code":"function f() {\n    if (x) {\n\ty();\n    }\n}"}""").Split('\n');
            static int Lead(string l) => l.Length - l.TrimStart(' ').Length;
            var open = lines.FirstOrDefault(l => l.Trim() == "if (x) {");
            var call = lines.FirstOrDefault(l => l.Trim() == "y();");
            var close = lines.LastOrDefault(l => l.Trim() == "}");
            return open != null && call != null && close != null && Lead(call) - Lead(open) == 0 && Lead(open) - Lead(close) == 4;
        });
        // An indented line that wraps keeps its indentation, and its wrapped lines continue Indent further right, so a wrap
        // never reads as one of the text's own lines (they started at the same column, and five lines read as three).
        Check("an indented line that wraps keeps its indentation, its wraps two further", () =>
        {
            var words = string.Join(" ", Enumerable.Range(0, 60).Select(i => $"w{i}"));
            var lines = Human("{\"code\":\"top\\n        " + words + "\"}").Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Contains("w")).ToArray();
            static int Lead(string l) => l.Length - l.TrimStart(' ').Length;
            var lead = lines.Length > 0 ? Lead(lines[0]) : 0;
            return lead >= 8 && lines.Length > 1 && lines.Skip(1).All(l => Lead(l) == lead + Indent) && string.Join(" ", lines.Select(l => l.Trim())) == words;
        });
        Check("a wrapped line of a multi-line text continues right of the text's lines, inside the width", () =>
        {
            var sb = new StringBuilder();
            const string first = "javascript: var shown = callSomething(alpha, beta, gamma, delta, epsilon);";
            const string second = "if (wait) { first(); } else { second(); third(); fourth(); fifth(); }";
            Line(sb, 0, first + "\n    " + second + "\n    done();", 40, 4);
            var lines = sb.ToString().Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            static int Lead(string l) => l.Length - l.TrimStart(' ').Length;
            var real = lines.Where(l => l.TrimStart().StartsWith("if (wait)", StringComparison.Ordinal) || l.Trim() == "done();").ToArray();
            var wraps = lines.Skip(1).Except(real).ToArray();
            var words = string.Join(" ", lines.Select(l => l.Trim()));
            return real.Length == 2 && real.All(l => Lead(l) == 8) && wraps.Length >= 2 && wraps.All(l => Lead(l) == 10)
                && lines.All(l => l.Length <= 40) && words == first + " " + second + " done();";
        });
        Check("a cell with a line break makes the rows blocks", () =>
        {
            var text = Human("""{"comments":[{"id":"c1","text":"one\ntwo"}]}""");
            return text.Split('\n').Any(l => l.Trim() == "two") && !text.Contains("one two");
        });
        Check("table header and rows", () =>
        {
            var text = Human(objectJson);
            return text.Contains("Attrs") && text.Contains("Id") && text.Contains("Long Integer");
        });
        Check("special fields first", () =>
        {
            var text = Human("""{"name":"x","error":"boom","hint":"fix it"}""");
            var error = text.IndexOf("error:", StringComparison.Ordinal);
            var hint = text.IndexOf("hint:", StringComparison.Ordinal);
            var name = text.IndexOf("name:", StringComparison.Ordinal);
            return error >= 0 && hint > error && name > hint;
        });
        Check("a table that would cut a cell becomes stacked blocks", () =>
            Human("""{"items":[{"name":"a","path":"C:\\a\\very\\long\\path\\that\\does\\not\\fit\\in\\any\\column\\of\\a\\console\\table\\at\\all\\because\\it\\is\\long\\really\\long.oml"}]}""")
                .Contains("C:\\a\\very\\long\\path\\that\\does\\not\\fit\\in\\any\\column\\of\\a\\console\\table\\at\\all\\because\\it\\is\\long\\really\\long.oml"));
        Check("nested samples are shown, not counted", () =>
            Human("""{"warnings":[{"id":"X","count":1,"samples":[{"owner":"Order_Save","message":"Unused"}]}]}""").Contains("Order_Save"));        Check("a long list is shown whole", () =>
        {
            var items = string.Join(",", Enumerable.Range(0, 400).Select(i => $"{{\"name\":\"item{i}\"}}"));
            var text = Human("{\"items\":[" + items + "]}");
            return text.Contains("item399") && !text.Contains("more");
        });
        Check("a long table cell is shown whole", () =>
        {
            var detail = string.Join(" ", Enumerable.Repeat("word", 60)) + " END";
            return Flat(Human("{\"checks\":[{\"name\":\"a\",\"status\":\"ok\",\"detail\":\"" + detail + "\"}]}")).Contains(detail);
        });
        Check("a deeply nested value is shown", () =>
            Human("{\"a\":{\"b\":{\"c\":{\"d\":{\"e\":{\"f\":{\"g\":{\"h\":[[1,2],[3]]}}}}}}}}").Contains("[3]"));
        Check("no color gives no escapes", () =>
        {
            var previous = TerminalColors.Enabled;
            try
            {
                TerminalColors.Enabled = false;
                var text = Human(objectJson);
                return !text.Contains('\x1b');
            }
            finally { TerminalColors.Enabled = previous; }
        });
        Check("color highlights error", () =>
        {
            var previous = TerminalColors.Enabled;
            try
            {
                TerminalColors.Enabled = true;
                var text = Human("""{"error":"boom"}""");
                return text.Contains('\x1b');
            }
            finally { TerminalColors.Enabled = previous; }
        });
        Check("bars render", () => Bar.Length > 0 && Bullet.Length > 0);
        // A wrapped value continued at a fixed column 26 (28 inside a record) whatever its key, not under the value
        // (live: "detail:" and "next:" of oml studio check --human).
        Check("a long value wraps under the value's start", () =>
        {
            var words = string.Join(" ", Enumerable.Range(0, 80).Select(i => $"w{i}"));
            var lines = Human("{\"next\":\"" + words + "\",\"a\":{\"detail\":\"" + words + "\",\"id\":\"x\"}}").Replace("\r\n", "\n").Split('\n');
            static int Lead(string l) => l.Length - l.TrimStart(' ').Length;
            int[] After(string label)
            {
                var at = Array.FindIndex(lines, l => StripAnsi(l).TrimStart().StartsWith(label, StringComparison.Ordinal));
                if (at < 0) return [];
                var start = StripAnsi(lines[at]).IndexOf(label, StringComparison.Ordinal) + label.Length;
                return lines.Skip(at + 1).TakeWhile(l => StripAnsi(l).TrimStart().StartsWith('w')).Select(l => Lead(StripAnsi(l)) - start).ToArray();
            }
            var next = After("next: ");
            var detail = After("detail: ");
            return next.Length > 0 && next.All(d => d == 0) && detail.Length > 0 && detail.All(d => d == 0);
        });
        // The first line's wrap took the least indentation of the other lines (2, "javascript:") and landed on the column of
        // the code lines under it (4): it read as a line of code (live: describe of a JavaScript node).
        Check("a wrapped first line of a multi-line text continues right of every other line", () =>
        {
            var sb = new StringBuilder();
            const string first = "JavaScriptNode ShowToast(Message: Text, Kind: Text, ActionLabel: Text) -> Clicked: Boolean";
            Line(sb, 0, first + "\n  javascript:\n    var wait = 1;\n    done();", 40, 4);
            var lines = sb.ToString().Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            static int Lead(string l) => l.Length - l.TrimStart(' ').Length;
            var starts = new[] { "javascript:", "var wait = 1;", "done();" }.Select(t => lines.First(l => l.Trim() == t)).Select(Lead).ToArray();
            var wraps = lines.Skip(1).TakeWhile(l => l.Trim() != "javascript:").ToArray();
            return wraps.Length > 0 && wraps.All(w => !starts.Contains(Lead(w)) && Lead(w) > starts.Max());
        });
        Check("help groups areas", () =>
        {
            var help = Help(CliUsage.Text, null);
            return CliUsage.Areas.Length == 11 && help.Contains("Project") && help.Contains("Read a module") && help.Contains("For people") && help.Contains("oml inspect")
                && !help.Contains("Project:");
        });

        return failures.Count == 0 ? "ok" : "FAIL\n" + string.Join("\n", failures);
    }
}

using System;
using System.Linq;

namespace ServiceStudioBridge.Layout
{
    public static partial class FlowLayout
    {
        // One paragraph of a note, wrapped at LINE_MAX characters. It breaks at a space,
        // outside double quotes when that keeps the line at least half full, so a
        // quoted suggestion stays in one piece. Continuation lines are indented like
        // the line's own text: past its leading spaces and a "- ", "* " or "1. "
        // marker. A word longer than a whole line is never split.
        private static string[] WrapLine(string s)
        {
            if (s.Length <= LINE_MAX) return new[] { s };
            var mark = 0;
            while (mark < s.Length && s[mark] == ' ') mark++;
            if (mark + 1 < s.Length && (s[mark] == '-' || s[mark] == '*') && s[mark + 1] == ' ') mark += 2;
            else
            {
                var d = mark;
                while (d < s.Length && s[d] >= '0' && s[d] <= '9') d++;
                if (d > mark && d + 1 < s.Length && (s[d] == '.' || s[d] == ')') && s[d + 1] == ' ') mark = d + 2;
            }
            var hang = mark <= LINE_MAX / 4 ? new string(' ', mark) : "";
            var quoted = new bool[s.Length + 1];                 // quoted[i]: an odd number of double quotes before i
            for (var i = 0; i < s.Length; i++) quoted[i + 1] = s[i] == (char)34 ? !quoted[i] : quoted[i];
            var wrapped = Array.Empty<string>().ToList();
            var pos = 0;
            var prefix = "";
            while (true)
            {
                var room = LINE_MAX - prefix.Length;
                if (s.Length - pos <= room) { wrapped.Add(string.Concat(prefix, s.AsSpan(pos))); break; }
                var cut = -1;
                for (var b = pos + room; b > pos && cut < 0; b--)
                    if (s[b] == ' ' && b > mark && !quoted[b] && 2 * (b - pos) >= room) cut = b;
                for (var b = pos + room; b > pos && cut < 0; b--) if (s[b] == ' ' && b > mark) cut = b;
                for (var b = pos + room + 1; b < s.Length && cut < 0; b++) if (s[b] == ' ') cut = b;
                if (cut < 0) { wrapped.Add(string.Concat(prefix, s.AsSpan(pos))); break; }
                wrapped.Add(prefix + s.Substring(pos, cut - pos).TrimEnd(' '));
                pos = cut;
                while (pos < s.Length && s[pos] == ' ') pos++;
                if (pos >= s.Length) break;
                prefix = hang;
            }
            return wrapped.ToArray();
        }

        // A paragraph line of a note: the leading indent kept on its first line and
        // dropped on the lines joined to it, tabs as spaces, runs of spaces as one
        // (so that wrapping its own output gives back the same text).
        private static string Squeeze(string row, bool first)
        {
            var lead = 0;
            while (lead < row.Length && (row[lead] == ' ' || row[lead] == (char)9)) lead++;
            var words = row.Substring(lead).Replace((char)9, ' ').Split(' ').Where(w => w.Length > 0);
            return (first ? new string(' ', lead) : "") + string.Join(" ", words);
        }

        // A note's text, unwrapped and then wrapped. Every line is trimmed at the
        // end. A single line break is unwrapped: the lines around it are joined
        // with a space. Only two or more line breaks in a row (an empty line) are
        // kept, as the break between paragraphs; empty lines at the start and end
        // go. Then every paragraph is wrapped at LINE_MAX. Running it on its own
        // output changes nothing.
        private static string WrapText(string text)
        {
            var crlf = ((char)13).ToString() + (char)10;
            var rows = text.Split((char)10).Select(l => l.TrimEnd()).ToList();
            while (rows.Count > 0 && rows[0].Length == 0) rows.RemoveAt(0);
            while (rows.Count > 0 && rows[rows.Count - 1].Length == 0) rows.RemoveAt(rows.Count - 1);
            var result = Array.Empty<string>().ToList();
            string? paragraph = null;
            foreach (var row in rows)
            {
                if (row.Length == 0)
                {
                    if (paragraph != null) { result.AddRange(WrapLine(paragraph)); paragraph = null; }
                    result.Add("");
                }
                else paragraph = paragraph == null ? Squeeze(row, true) : paragraph + " " + Squeeze(row, false);
            }
            if (paragraph != null) result.AddRange(WrapLine(paragraph));
            return string.Join(text.Contains(crlf) ? crlf : ((char)10).ToString(), result);
        }
    }
}

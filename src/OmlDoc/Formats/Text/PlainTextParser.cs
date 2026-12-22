using System.Text;
using OmlDoc.Model;

namespace OmlDoc.Formats.PlainText;

/// Pass-through parser for plain text (.txt) and Markdown (.md) files with
/// BOM stripping, encoding detection (UTF-8 / UTF-16 / Win-1252), and LF normalization.
internal static class PlainTextParser
{
    public static string ToMarkdown(byte[] bytes, bool isMarkdown)
    {
        _ = isMarkdown;
        string decoded = Csv.CsvParser.Decode(bytes);
        if (decoded.Length == 0) return "";

        string normalized = NormalizeLineEndings(decoded);
        if (string.IsNullOrWhiteSpace(normalized)) return "";
        // A normalized document already has the required terminator. Avoid two full copies.
        if (normalized[^1] == '\n' && normalized[^2] != '\n') return normalized;
        return string.Concat(normalized.AsSpan().TrimEnd('\n'), "\n");
    }

    public static Document Parse(byte[] bytes, bool isMarkdown, ConvertOptions? options = null)
    {
        _ = options;
        string decoded = Csv.CsvParser.Decode(bytes);
        var doc = new Document();
        if (string.IsNullOrWhiteSpace(decoded)) return doc;

        string normalized = NormalizeLineEndings(decoded);
        var paraSb = new StringBuilder();

        void FlushParagraph()
        {
            if (paraSb.Length == 0) return;
            string p = Shared.Text.CleanText(paraSb.ToString()).Trim();
            paraSb.Clear();
            if (p.Length > 0) doc.Blocks.Add(new Block.Paragraph([Inline.Plain(p)]));
        }

        foreach (string line in normalized.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                FlushParagraph();
                continue;
            }

            if (isMarkdown && TryParseAtxHeading(trimmed, out byte level, out string headingText))
            {
                FlushParagraph();
                doc.Blocks.Add(Block.HeadingBlock(level, [Inline.Plain(headingText)]));
                continue;
            }

            if (paraSb.Length > 0) paraSb.Append('\n');
            paraSb.Append(line);
        }
        FlushParagraph();
        return doc;
    }

    private static string NormalizeLineEndings(string s)
    {
        if (s.IndexOf('\r') < 0) return s;
        return s.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    private static bool TryParseAtxHeading(string trimmed, out byte level, out string text)
    {
        level = 0;
        text = "";
        int hashes = 0;
        while (hashes < trimmed.Length && trimmed[hashes] == '#' && hashes < 7) hashes++;
        if (hashes is < 1 or > 6 || hashes >= trimmed.Length || trimmed[hashes] != ' ')
            return false;
        string content = Shared.Text.CleanText(trimmed[(hashes + 1)..]).Trim();
        if (content.Length == 0) return false;
        level = (byte)hashes;
        text = content;
        return true;
    }
}

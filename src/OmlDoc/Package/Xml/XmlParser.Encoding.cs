using System.Text;

namespace OmlDoc.Package.Xml;

public static partial class XmlParser
{
    /// Skip a <!DOCTYPE ...> (or other <! declaration), honoring an internal
    /// subset in brackets and quoted strings within it.
    private static int SkipDeclaration(string text, int start)
    {
        int i = start + 2;
        int depth = 0;
        char quote = '\0';
        while (i < text.Length)
        {
            char c = text[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
            }
            else if (c == '"' || c == '\'')
            {
                if (depth > 0) quote = c;
            }
            else if (c == '[') depth++;
            else if (c == ']') depth--;
            else if (c == '>' && depth <= 0) return i + 1;
            i++;
        }
        return text.Length;
    }

    /// Transcode to a .NET string based on BOM or encoding declaration.
    private static string Transcode(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        int headLen = Math.Min(bytes.Length, 200);
        string? label = null;
        try
        {
            string head = StrictUtf8.GetString(bytes, 0, headLen);
            label = DeclaredEncoding(head);
        }
        catch (DecoderFallbackException) { } // the head is not valid UTF-8: no declared encoding to read
        if (label is not null)
        {
            var enc = LookupEncoding(label);
            if (enc is not null && enc != Encoding.UTF8)
                return enc.GetString(bytes);
        }
        return Encoding.UTF8.GetString(bytes);
    }

    private static string? DeclaredEncoding(string head)
    {
        int idx = head.IndexOf("encoding", StringComparison.Ordinal);
        if (idx < 0) return null;
        var rest = head[(idx + "encoding".Length)..].TrimStart();
        if (rest.Length == 0 || rest[0] != '=') return null;
        rest = rest[1..].TrimStart();
        if (rest.Length == 0 || (rest[0] != '"' && rest[0] != '\'')) return null;
        char quote = rest[0];
        rest = rest[1..];
        int end = rest.IndexOf(quote);
        return end < 0 ? null : rest[..end];
    }

    private static Encoding? LookupEncoding(string label)
    {
        string normalized = label.Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "latin1":
            case "l1":
            case "iso-8859-1":
            case "iso8859-1":
            case "iso_8859-1":
            case "cp819":
            case "ibm819":
            case "ascii":
            case "us-ascii":
            case "ansi_x3.4-1968":
                Shared.CodePages.EnsureRegistered();
                return Encoding.GetEncoding("windows-1252");
            case "utf-16":
            case "utf-16le":
            case "unicode":
            case "ucs-2":
                return Encoding.Unicode;
            case "utf-16be":
                return Encoding.BigEndianUnicode;
        }
        try
        {
            Shared.CodePages.EnsureRegistered();
            return Encoding.GetEncoding(normalized);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

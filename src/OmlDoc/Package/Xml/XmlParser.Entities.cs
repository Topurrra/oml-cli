using System.Globalization;
using System.Text;

namespace OmlDoc.Package.Xml;

public static partial class XmlParser
{
    private static void BumpNodes(ref int nodes)
    {
        nodes++;
        if (nodes > Limits.MaxXmlNodes)
            throw ConvertException.ResourceLimit("max_xml_nodes", $"part exceeds {Limits.MaxXmlNodes} xml nodes");
    }

    /// Read a text run up to the next '<', resolving entity references.
    /// Returns the index just past the run.
    private static int ReadTextFast(string text, ReadOnlySpan<char> span, int start, ref int nodes, out string result)
    {
        ReadOnlySpan<char> tail = span[start..];
        int relLt = tail.IndexOf('<');
        int len = relLt < 0 ? tail.Length : relLt;
        ReadOnlySpan<char> runSpan = tail[..len];
        int relAmp = runSpan.IndexOf('&');
        if (relAmp < 0)
        {
            if (len == 0)
            {
                result = "";
                return start;
            }
            BumpNodes(ref nodes);
            result = text.Substring(start, len);
            return start + len;
        }

        int end = start + len;
        var sb = new StringBuilder(len);
        int segStart = start;
        bool any = false;
        int i = start + relAmp;

        while (i < end)
        {
            if (span[i] == '&')
            {
                int relSemi = span.Slice(i + 1, end - (i + 1)).IndexOf(';');
                int semi = relSemi < 0 ? -1 : i + 1 + relSemi;
                if (semi > 0 && IsEntityName(span, i + 1, semi))
                {
                    if (i > segStart)
                    {
                        BumpNodes(ref nodes);
                        sb.Append(span.Slice(segStart, i - segStart));
                        any = true;
                    }
                    ReadOnlySpan<char> entName = span.Slice(i + 1, semi - (i + 1));
                    BumpNodes(ref nodes);
                    if (ResolveEntity(entName) is { } resolved)
                    {
                        sb.Append(resolved);
                    }
                    else
                    {
                        sb.Append('&').Append(entName).Append(';');
                    }
                    any = true;
                    i = semi + 1;
                    segStart = i;
                    continue;
                }
            }
            i++;
        }
        if (end > segStart)
        {
            BumpNodes(ref nodes);
            sb.Append(span.Slice(segStart, end - segStart));
            any = true;
        }
        result = any ? sb.ToString() : "";
        return end;
    }

    private static bool IsEntityName(ReadOnlySpan<char> text, int start, int end)
    {
        if (end == start) return false;
        for (int i = start; i < end; i++)
        {
            char c = text[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c == '#')) return false;
        }
        return true;
    }

    /// XML 1.0 attribute-value normalization: literal tab/newline/CR become
    /// spaces (CRLF is one); character references keep their original value.
    private static string NormalizeAttrValue(ReadOnlySpan<char> raw)
    {
        var sb = new StringBuilder(raw.Length);
        int i = 0;
        while (i < raw.Length)
        {
            char c = raw[i];
            switch (c)
            {
                case '\t':
                case '\n':
                    sb.Append(' ');
                    i++;
                    break;
                case '\r':
                    sb.Append(' ');
                    i++;
                    if (i < raw.Length && raw[i] == '\n') i++;
                    break;
                case '&':
                {
                    int relSemi = raw[(i + 1)..].IndexOf(';');
                    int semi = relSemi < 0 ? -1 : i + 1 + relSemi;
                    if (semi > 0 && IsEntityName(raw, i + 1, semi))
                    {
                        string? resolved = ResolveEntity(raw.Slice(i + 1, semi - (i + 1)));
                        if (resolved is not null)
                        {
                            sb.Append(resolved);
                            i = semi + 1;
                            break;
                        }
                    }
                    sb.Append(c);
                    i++;
                    break;
                }
                default:
                    sb.Append(c);
                    i++;
                    break;
            }
        }
        return sb.ToString();
    }

    private static string? ResolveEntity(ReadOnlySpan<char> name)
    {
        if (!name.IsEmpty && name[0] == '#')
        {
            ReadOnlySpan<char> num = name[1..];
            uint code;
            if (!num.IsEmpty && (num[0] == 'x' || num[0] == 'X'))
            {
                if (!uint.TryParse(num[1..], NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out code)) return null;
            }
            else if (!uint.TryParse(num, NumberStyles.Integer,
                         CultureInfo.InvariantCulture, out code))
            {
                return null;
            }
            if (code > 0x10FFFF || (code >= 0xD800 && code <= 0xDFFF)) return null;
            return char.ConvertFromUtf32((int)code);
        }
        return name switch
        {
            "amp" => "&",
            "lt" => "<",
            "gt" => ">",
            "apos" => "'",
            "quot" => "\"",
            "nbsp" => "\u00a0",
            "shy" => "\u00ad",
            "mdash" => "\u2014",
            "ndash" => "\u2013",
            "lsquo" => "\u2018",
            "rsquo" => "\u2019",
            "ldquo" => "\u201c",
            "rdquo" => "\u201d",
            "hellip" => "\u2026",
            "copy" => "\u00a9",
            "reg" => "\u00ae",
            "trade" => "\u2122",
            "deg" => "\u00b0",
            "middot" => "\u00b7",
            "bull" => "\u2022",
            "sect" => "\u00a7",
            "para" => "\u00b6",
            "laquo" => "\u00ab",
            "raquo" => "\u00bb",
            "times" => "\u00d7",
            "divide" => "\u00f7",
            "plusmn" => "\u00b1",
            "frac12" => "\u00bd",
            "frac14" => "\u00bc",
            "eacute" => "\u00e9",
            "egrave" => "\u00e8",
            "agrave" => "\u00e0",
            "ccedil" => "\u00e7",
            "uuml" => "\u00fc",
            "ouml" => "\u00f6",
            "auml" => "\u00e4",
            "szlig" => "\u00df",
            "aring" => "\u00e5",
            "oslash" => "\u00f8",
            "aelig" => "\u00e6",
            "euro" => "\u20ac",
            "pound" => "\u00a3",
            "yen" => "\u00a5",
            "cent" => "\u00a2",
            _ => null,
        };
    }
}

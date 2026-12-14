using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Unicode;
using OmlDoc.Package;

namespace OmlDoc.Formats.Sheet;

internal static partial class XlsxFast
{
    private static bool IsPlainUtf8Xml(byte[] bytes, out int offset)
    {
        offset = 0;
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
            return false;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            offset = 3;

        ReadOnlySpan<byte> body = bytes.AsSpan(offset);
        if (body.IsEmpty) return true;
        if (body.IndexOf("<!"u8) >= 0) return false;
        if (body.IndexOf("AlternateContent"u8) >= 0) return false;

        int headLen = Math.Min(body.Length, 200);
        ReadOnlySpan<byte> head = body[..headLen];
        int encIdx = head.IndexOf("encoding"u8);
        if (encIdx >= 0)
        {
            ReadOnlySpan<byte> rest = TrimAsciiWs(head[(encIdx + 8)..]);
            if (rest.Length >= 2 && rest[0] == (byte)'=')
            {
                rest = TrimAsciiWs(rest[1..]);
                if (rest.Length >= 2 && (rest[0] == (byte)'"' || rest[0] == (byte)'\''))
                {
                    byte q = rest[0];
                    rest = rest[1..];
                    int endQ = rest.IndexOf(q);
                    if (endQ >= 0)
                    {
                        ReadOnlySpan<byte> encVal = rest[..endQ];
                        if (!AsciiEqualsIgnoreCase(encVal, "utf-8")) return false;
                    }
                }
            }
        }

        return Utf8.IsValid(body);
    }

    private static bool CountTextNodes(ReadOnlySpan<byte> span, ref int nodes, out string decoded, bool decode)
    {
        if (span.IsEmpty) { decoded = ""; return true; }
        int relAmp = span.IndexOf((byte)'&');
        if (relAmp < 0)
        {
            BumpNodes(ref nodes);
            decoded = decode ? Encoding.UTF8.GetString(span) : "";
            return true;
        }
        return CountAndDecodeEntities(span, ref nodes, out decoded, decode);
    }

    private static bool CountAndDecodeEntities(ReadOnlySpan<byte> span, ref int nodes, out string decoded, bool decode)
    {
        StringBuilder? sb = decode ? new StringBuilder(span.Length) : null;
        int i = 0;
        int segStart = 0;
        int n = span.Length;
        while (i < n)
        {
            if (span[i] == (byte)'&')
            {
                int relSemi = span[(i + 1)..].IndexOf((byte)';');
                int semi = relSemi < 0 ? -1 : i + 1 + relSemi;
                if (semi > 0 && IsEntityNameBytes(span.Slice(i + 1, semi - (i + 1))))
                {
                    if (i > segStart)
                    {
                        BumpNodes(ref nodes);
                        if (sb is not null) sb.Append(Encoding.UTF8.GetString(span.Slice(segStart, i - segStart)));
                    }
                    ReadOnlySpan<byte> ent = span.Slice(i + 1, semi - (i + 1));
                    BumpNodes(ref nodes);
                    if (sb is not null)
                    {
                        if (ResolveEntityBytes(ent) is { } rep) sb.Append(rep);
                        else sb.Append('&').Append(Encoding.UTF8.GetString(ent)).Append(';');
                    }
                    i = semi + 1;
                    segStart = i;
                    continue;
                }
            }
            i++;
        }
        if (n > segStart)
        {
            BumpNodes(ref nodes);
            if (sb is not null) sb.Append(Encoding.UTF8.GetString(span.Slice(segStart, n - segStart)));
        }
        decoded = sb?.ToString() ?? "";
        return true;
    }

    private static void BumpNodes(ref int nodes)
    {
        nodes++;
        if (nodes > Limits.MaxStreamNodes)
            throw ConvertException.ResourceLimit("max_xml_nodes", $"part exceeds {Limits.MaxStreamNodes} xml nodes");
    }

    private static bool SkipAttributes(ReadOnlySpan<byte> span, ref int pos, ref bool selfClosing) =>
        SkipAttributesBounds(span, span.Length, ref pos, ref selfClosing);

    private static bool SkipAttributesBounds(ReadOnlySpan<byte> span, int end, ref int pos, ref bool selfClosing)
    {
        while (pos < end)
        {
            while (pos < end && IsXmlWs(span[pos])) pos++;
            if (pos >= end) return false;
            byte b = span[pos];
            if (b == (byte)'>') { pos++; return true; }
            if (b == (byte)'/')
            {
                selfClosing = true;
                pos++;
                while (pos < end && span[pos] != (byte)'>') pos++;
                if (pos >= end) return false;
                pos++;
                return true;
            }
            while (pos < end && !IsXmlWs(span[pos]) && span[pos] != (byte)'=' && span[pos] != (byte)'>'
                && span[pos] != (byte)'/') pos++;
            while (pos < end && IsXmlWs(span[pos])) pos++;
            if (pos < end && span[pos] == (byte)'=')
            {
                pos++;
                while (pos < end && IsXmlWs(span[pos])) pos++;
                if (pos < end && (span[pos] == (byte)'"' || span[pos] == (byte)'\''))
                {
                    byte q = span[pos++];
                    int relQ = span.Slice(pos, end - pos).IndexOf(q);
                    if (relQ < 0) return false;
                    pos += relQ + 1;
                }
                else
                {
                    while (pos < end && !IsXmlWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
                }
            }
        }
        return false;
    }

    private static bool SkipElementBody(
        ReadOnlySpan<byte> span, int end, ReadOnlySpan<byte> localTarget, ref int pos, ref int nodes)
    {
        int depth = 1;
        while (pos < end && depth > 0)
        {
            if (span[pos] != (byte)'<')
            {
                int relLt = span.Slice(pos, end - pos).IndexOf((byte)'<');
                int tEnd = relLt < 0 ? end : pos + relLt;
                if (!CountTextNodes(span.Slice(pos, tEnd - pos), ref nodes, out _, decode: false)) return false;
                pos = tEnd;
                continue;
            }
            if (pos + 1 < end && span[pos + 1] == (byte)'?')
            {
                int relEnd = span.Slice(pos + 2, end - (pos + 2)).IndexOf("?>"u8);
                pos = relEnd < 0 ? end : pos + 2 + relEnd + 2;
                continue;
            }
            if (pos + 3 < end && span[pos + 1] == (byte)'!' && span[pos + 2] == (byte)'-' && span[pos + 3] == (byte)'-')
            {
                int relEnd = span.Slice(pos + 4, end - (pos + 4)).IndexOf("-->"u8);
                pos = relEnd < 0 ? end : pos + 4 + relEnd + 3;
                continue;
            }
            if (pos + 1 < end && span[pos + 1] == (byte)'!') return false;
            if (pos + 1 < end && span[pos + 1] == (byte)'/')
            {
                pos += 2;
                int cs = pos;
                while (pos < end && !IsXmlWs(span[pos]) && span[pos] != (byte)'>') pos++;
                ReadOnlySpan<byte> cl = LocalByteName(span.Slice(cs, pos - cs));
                while (pos < end && span[pos] != (byte)'>') pos++;
                if (pos >= end) return false;
                pos++;
                depth--;
                if (depth == 0) return cl.SequenceEqual(localTarget);
                continue;
            }
            pos++;
            while (pos < end && !IsXmlWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
            bool sc = false;
            if (!SkipAttributesBounds(span, end, ref pos, ref sc)) return false;
            if (!sc && depth + 3 >= Limits.MaxXmlDepth)
                throw ConvertException.ResourceLimit("max_xml_depth", $"element nesting exceeds {Limits.MaxXmlDepth}");
            BumpNodes(ref nodes);
            if (!sc) depth++;
        }
        return depth == 0;
    }

    private static bool ParseColAttrs(
        ReadOnlySpan<byte> span, ref int pos, ref bool selfClosing,
        ref bool hidden, ref uint? min, ref uint? max)
    {
        while (pos < span.Length)
        {
            while (pos < span.Length && IsXmlWs(span[pos])) pos++;
            if (pos >= span.Length) return false;
            if (span[pos] == (byte)'>') { pos++; return true; }
            if (span[pos] == (byte)'/')
            {
                selfClosing = true; pos++;
                while (pos < span.Length && span[pos] != (byte)'>') pos++;
                if (pos >= span.Length) return false;
                pos++; return true;
            }
            if (!ReadAttrSpan(span, span.Length, ref pos, out var aName, out var aVal, out bool hasVal)) return false;
            if (!hasVal) continue;
            if (aName.SequenceEqual("hidden"u8)) hidden = IsTrueBytes(TrimAsciiWs(aVal));
            else if (aName.SequenceEqual("min"u8) && TryParseU32Utf8(aVal, out uint lo) && lo > 0) min = lo - 1;
            else if (aName.SequenceEqual("max"u8) && TryParseU32Utf8(aVal, out uint hi) && hi > 0) max = hi - 1;
        }
        return false;
    }

    private static bool ParseSingleAttr(
        ReadOnlySpan<byte> span, ref int pos, ref bool selfClosing, ReadOnlySpan<byte> targetAttr, out string? val)
    {
        val = null;
        while (pos < span.Length)
        {
            while (pos < span.Length && IsXmlWs(span[pos])) pos++;
            if (pos >= span.Length) return false;
            if (span[pos] == (byte)'>') { pos++; return true; }
            if (span[pos] == (byte)'/')
            {
                selfClosing = true; pos++;
                while (pos < span.Length && span[pos] != (byte)'>') pos++;
                if (pos >= span.Length) return false;
                pos++; return true;
            }
            if (!ReadAttrSpan(span, span.Length, ref pos, out var aName, out var aVal, out bool hasVal)) return false;
            if (hasVal && aName.SequenceEqual(targetAttr)) val = DecodeAttrValueBytes(aVal);
        }
        return false;
    }

    private static bool ParseRowAttrs(
        ReadOnlySpan<byte> span, int end, ref int pos, ref bool selfClosing, ref uint? rAttr, ref bool hidden)
    {
        while (pos < end)
        {
            while (pos < end && IsXmlWs(span[pos])) pos++;
            if (pos >= end) return false;
            if (span[pos] == (byte)'>') { pos++; return true; }
            if (span[pos] == (byte)'/')
            {
                selfClosing = true; pos++;
                while (pos < end && span[pos] != (byte)'>') pos++;
                if (pos >= end) return false;
                pos++; return true;
            }
            if (!ReadAttrSpan(span, end, ref pos, out var aName, out var aVal, out bool hasVal)) return false;
            if (!hasVal) continue;
            if (aName.SequenceEqual("r"u8) && TryParseU32Utf8(aVal, out uint rVal) && rVal > 0) rAttr = rVal - 1;
            else if (aName.SequenceEqual("hidden"u8)) hidden = IsTrueBytes(TrimAsciiWs(aVal));
        }
        return false;
    }

    private static bool ParseCellAttrs(
        ReadOnlySpan<byte> span, int end, ref int pos, ref bool selfClosing,
        ref bool hasRef, ref uint? row, ref uint? col, ref ulong? styleIdx, ref byte cellType)
    {
        while (pos < end)
        {
            while (pos < end && IsXmlWs(span[pos])) pos++;
            if (pos >= end) return false;
            if (span[pos] == (byte)'>') { pos++; return true; }
            if (span[pos] == (byte)'/')
            {
                selfClosing = true; pos++;
                while (pos < end && span[pos] != (byte)'>') pos++;
                if (pos >= end) return false;
                pos++; return true;
            }
            if (!ReadAttrSpan(span, end, ref pos, out var aName, out var aVal, out bool hasVal)) return false;
            if (!hasVal) continue;
            if (aName.SequenceEqual("r"u8))
            {
                hasRef = true;
                if (TryParseRefUtf8(aVal, out uint rr, out uint cc)) { row = rr; col = cc; }
            }
            else if (aName.SequenceEqual("s"u8))
            {
                ReadOnlySpan<byte> sv = aVal;
                if (sv.Length > 0 && sv[0] == (byte)'+') sv = sv[1..];
                if (Utf8Parser.TryParse(sv, out ulong si, out int con) && con == sv.Length) styleIdx = si;
            }
            else if (aName.SequenceEqual("t"u8))
            {
                cellType = aVal switch
                {
                    _ when aVal.SequenceEqual("s"u8) => (byte)'s',
                    _ when aVal.SequenceEqual("str"u8) => (byte)'r',
                    _ when aVal.SequenceEqual("inlineStr"u8) => (byte)'i',
                    _ when aVal.SequenceEqual("b"u8) => (byte)'b',
                    _ when aVal.SequenceEqual("e"u8) => (byte)'e',
                    _ when aVal.SequenceEqual("d"u8) => (byte)'d',
                    _ => (byte)'n',
                };
            }
        }
        return false;
    }

    private static bool ReadAttrSpan(
        ReadOnlySpan<byte> span, int end, ref int pos,
        out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> val, out bool hasVal)
    {
        int nStart = pos;
        while (pos < end && !IsXmlWs(span[pos]) && span[pos] != (byte)'=' && span[pos] != (byte)'>'
            && span[pos] != (byte)'/') pos++;
        name = span.Slice(nStart, pos - nStart);
        val = default;
        hasVal = false;
        while (pos < end && IsXmlWs(span[pos])) pos++;
        if (pos < end && span[pos] == (byte)'=')
        {
            hasVal = true;
            pos++;
            while (pos < end && IsXmlWs(span[pos])) pos++;
            if (pos < end && (span[pos] == (byte)'"' || span[pos] == (byte)'\''))
            {
                byte q = span[pos++];
                int vStart = pos;
                int relQ = span.Slice(pos, end - pos).IndexOf(q);
                if (relQ < 0) return false;
                val = span.Slice(vStart, relQ);
                pos += relQ + 1;
            }
            else
            {
                int vStart = pos;
                while (pos < end && !IsXmlWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
                val = span.Slice(vStart, pos - vStart);
            }
        }
        return !name.IsEmpty;
    }

    private static bool TryParseRefUtf8(ReadOnlySpan<byte> r, out uint row, out uint col)
    {
        row = 0; col = 0;
        int digitsAt = -1;
        for (int i = 0; i < r.Length; i++)
        {
            if (r[i] is >= (byte)'0' and <= (byte)'9') { digitsAt = i; break; }
        }
        if (digitsAt <= 0) return false;
        uint c = 0;
        for (int i = 0; i < digitsAt; i++)
        {
            byte ch = r[i];
            byte up = ch is >= (byte)'a' and <= (byte)'z' ? (byte)(ch - 32) : ch;
            if (up is < (byte)'A' or > (byte)'Z') return false;
            c = c * 26u + (uint)(up - (byte)'A' + 1);
            if (c > Xlsx.MaxCols) return false;
        }
        ReadOnlySpan<byte> dSpan = r[digitsAt..];
        if (!Utf8Parser.TryParse(dSpan, out uint rVal, out int con) || con != dSpan.Length
            || rVal is < 1 or > Xlsx.MaxRows)
            return false;
        row = rVal - 1;
        col = c - 1;
        return true;
    }

    private static bool TryParseU32Utf8(ReadOnlySpan<byte> s, out uint v)
    {
        v = 0;
        if (s.Length > 0 && s[0] == (byte)'+') s = s[1..];
        return Utf8Parser.TryParse(s, out v, out int con) && con == s.Length;
    }

    private static bool TryParseUlong(string s, out ulong v)
    {
        ReadOnlySpan<char> t = s;
        if (t.Length > 0 && t[0] == '+') t = t[1..];
        return ulong.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out v);
    }

    private static bool IsXmlWs(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private static ReadOnlySpan<byte> TrimAsciiWs(ReadOnlySpan<byte> s)
    {
        int i = 0, j = s.Length - 1;
        while (i <= j && IsXmlWs(s[i])) i++;
        while (j >= i && IsXmlWs(s[j])) j--;
        return i <= j ? s.Slice(i, j - i + 1) : ReadOnlySpan<byte>.Empty;
    }

    private static bool IsTrueBytes(ReadOnlySpan<byte> s) => s.SequenceEqual("1"u8) || s.SequenceEqual("true"u8);

    private static ReadOnlySpan<byte> LocalByteName(ReadOnlySpan<byte> name)
    {
        int colon = name.IndexOf((byte)':');
        return colon < 0 ? name : name[(colon + 1)..];
    }

    private static bool AsciiEquals(ReadOnlySpan<byte> b, string ascii)
    {
        if (b.Length != ascii.Length) return false;
        for (int i = 0; i < b.Length; i++)
        {
            if (b[i] != (byte)ascii[i]) return false;
        }
        return true;
    }

    private static bool AsciiEqualsIgnoreCase(ReadOnlySpan<byte> b, string ascii)
    {
        if (b.Length != ascii.Length) return false;
        for (int i = 0; i < b.Length; i++)
        {
            byte x = b[i];
            if (x is >= (byte)'A' and <= (byte)'Z') x += 32;
            char y = ascii[i];
            if (y is >= 'A' and <= 'Z') y = (char)(y + 32);
            if (x != (byte)y) return false;
        }
        return true;
    }

    private static string DecodeAttrValueBytes(ReadOnlySpan<byte> raw)
    {
        if (raw.IndexOfAny((byte)'\t', (byte)'\n', (byte)'\r') < 0 && raw.IndexOf((byte)'&') < 0)
            return Encoding.UTF8.GetString(raw);
        string s = Encoding.UTF8.GetString(raw);
        var sb = new StringBuilder(s.Length);
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (c is '\t' or '\n') { sb.Append(' '); i++; }
            else if (c == '\r') { sb.Append(' '); i++; if (i < s.Length && s[i] == '\n') i++; }
            else { sb.Append(c); i++; }
        }
        return sb.ToString();
    }

    private static bool IsEntityNameBytes(ReadOnlySpan<byte> s)
    {
        if (s.IsEmpty) return false;
        for (int i = 0; i < s.Length; i++)
        {
            byte b = s[i];
            if (!(b is (>= (byte)'0' and <= (byte)'9') or (>= (byte)'a' and <= (byte)'z')
                or (>= (byte)'A' and <= (byte)'Z') or (byte)'#'))
                return false;
        }
        return true;
    }

    private static string? ResolveEntityBytes(ReadOnlySpan<byte> name)
    {
        if (!name.IsEmpty && name[0] == (byte)'#')
        {
            ReadOnlySpan<byte> num = name[1..];
            uint code;
            if (!num.IsEmpty && (num[0] == (byte)'x' || num[0] == (byte)'X'))
            {
                if (!Utf8Parser.TryParse(num[1..], out code, out int con, 'x') || con != num.Length - 1) return null;
            }
            else if (!Utf8Parser.TryParse(num, out code, out int con) || con != num.Length)
            {
                return null;
            }
            if (code > 0x10FFFF || (code >= 0xD800 && code <= 0xDFFF)) return null;
            return char.ConvertFromUtf32((int)code);
        }
        return name.Length switch
        {
            2 when name.SequenceEqual("lt"u8) => "<",
            2 when name.SequenceEqual("gt"u8) => ">",
            3 when name.SequenceEqual("amp"u8) => "&",
            4 when name.SequenceEqual("apos"u8) => "'",
            4 when name.SequenceEqual("quot"u8) => "\"",
            4 when name.SequenceEqual("nbsp"u8) => "\u00a0",
            3 when name.SequenceEqual("shy"u8) => "\u00ad",
            _ => Encoding.UTF8.GetString(name) switch
            {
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
                _ => null
            }
        };
    }
}

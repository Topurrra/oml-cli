using System.Globalization;
using System.Text;

namespace OmlDoc.Formats.Docx;

internal static partial class DocxFast
{
    private ref partial struct Utf8ChunkReader
    {
        private bool TryReadSimpleText(ReadOnlySpan<byte> expectedEndTag, out string text)
        {
            text = "";
            int start = _pos;
            while (_pos < _span.Length)
            {
                int lt = _span[_pos..].IndexOf((byte)'<');
                if (lt < 0) return false;
                int tagPos = _pos + lt;
                if (tagPos + 1 >= _span.Length) return false;
                if (_span[tagPos + 1] == (byte)'/' &&
                    tagPos + 2 + expectedEndTag.Length < _span.Length)
                {
                    var raw = _span[start..tagPos];
                    _pos = tagPos;
                    if (!ReadCloseTag(out var cn) || !cn.SequenceEqual(expectedEndTag)) return false;
                    return TryDecodeElementText(raw, out text);
                }
                return false; // nested child or PI inside w:t -> fallback
            }
            return false;
        }

        private static bool TryDecodeElementText(ReadOnlySpan<byte> raw, out string text)
        {
            text = "";
            if (raw.IsEmpty) return true;
            if (raw.IndexOfAny(TextSpecialBytes) < 0)
            {
                text = Encoding.UTF8.GetString(raw);
                return true;
            }
            if (raw.IndexOf((byte)'&') < 0)
            {
                // CleanText handles \r, \n cleanly
                text = Encoding.UTF8.GetString(raw);
                return true;
            }
            return UnescapeXmlUtf8(raw, out text);
        }

        private static bool TryDecodeAttrString(ReadOnlySpan<byte> raw, out string value)
        {
            value = "";
            if (raw.IsEmpty) return true;
            if (raw.IndexOf((byte)'&') < 0)
            {
                value = Encoding.UTF8.GetString(raw);
                return true;
            }
            return UnescapeXmlUtf8(raw, out value);
        }

        private static bool UnescapeXmlUtf8(ReadOnlySpan<byte> raw, out string result)
        {
            string s = Encoding.UTF8.GetString(raw);
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c != '&')
                {
                    sb.Append(c);
                    continue;
                }
                int semi = s.IndexOf(';', i + 1);
                if (semi < 0)
                {
                    result = "";
                    return false;
                }
                var ent = s.AsSpan(i + 1, semi - i - 1);
                if (ent.SequenceEqual("amp")) sb.Append('&');
                else if (ent.SequenceEqual("lt")) sb.Append('<');
                else if (ent.SequenceEqual("gt")) sb.Append('>');
                else if (ent.SequenceEqual("quot")) sb.Append('"');
                else if (ent.SequenceEqual("apos")) sb.Append('\'');
                else if (ent.Length >= 2 && ent[0] == '#')
                {
                    int cp;
                    if (ent[1] is 'x' or 'X')
                    {
                        if (!int.TryParse(ent[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out cp))
                        {
                            result = "";
                            return false;
                        }
                    }
                    else if (!int.TryParse(ent[1..], NumberStyles.None, CultureInfo.InvariantCulture, out cp))
                    {
                        result = "";
                        return false;
                    }
                    if (cp is <= 0 or > 0x10FFFF || (cp is >= 0xD800 and <= 0xDFFF))
                    {
                        result = "";
                        return false;
                    }
                    sb.Append(char.ConvertFromUtf32(cp));
                }
                else
                {
                    result = "";
                    return false;
                }
                i = semi;
            }
            result = sb.ToString();
            return true;
        }

        private bool MoveToNextTag(out bool isClose)
        {
            isClose = false;
            while (_pos < _span.Length)
            {
                int lt = _span[_pos..].IndexOf((byte)'<');
                if (lt < 0) { _pos = _span.Length; return false; }
                _pos += lt;
                if (_pos + 1 >= _span.Length) return false;
                byte b = _span[_pos + 1];
                if (b == (byte)'?')
                {
                    if (!SkipPi()) return false;
                    continue;
                }
                if (b == (byte)'!') return false;
                isClose = b == (byte)'/';
                return true;
            }
            return false;
        }

        private bool SkipPi()
        {
            int end = _span[(_pos + 2)..].IndexOf("?>"u8);
            if (end < 0) return false;
            _pos += 2 + end + 2;
            return true;
        }

        private bool ReadStartTagName(out ReadOnlySpan<byte> name, out int attrsStart)
        {
            int p = _pos + 1;
            int nStart = p;
            while (p < _span.Length
                && _span[p] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'>' or (byte)'/'))
                p++;
            if (p == nStart || p >= _span.Length)
            {
                name = default;
                attrsStart = 0;
                return false;
            }
            name = _span[nStart..p];
            attrsStart = p;
            return true;
        }

        private bool ReadCloseTag(out ReadOnlySpan<byte> name)
        {
            int p = _pos + 2;
            int nStart = p;
            while (p < _span.Length && _span[p] != (byte)'>') p++;
            if (p >= _span.Length) { name = default; return false; }
            name = TrimAscii(_span[nStart..p]);
            _pos = p + 1;
            return true;
        }

        private bool ReadEndOfTagAttrs(int attrsStart, out bool selfClose)
        {
            int p = attrsStart;
            byte quote = 0;
            while (p < _span.Length)
            {
                byte ch = _span[p++];
                if (quote != 0)
                {
                    if (ch == quote) quote = 0;
                }
                else if (ch is (byte)'"' or (byte)'\'') quote = ch;
                else if (ch == (byte)'>')
                {
                    selfClose = p - 2 >= attrsStart && _span[p - 2] == (byte)'/';
                    _pos = p;
                    return true;
                }
            }
            selfClose = false;
            return false;
        }

        private bool ReadOnOffAndEnd(int attrsStart, out bool on, out bool selfClose)
        {
            if (!ReadAttrAndEnd(attrsStart, "w"u8, "val"u8, false, out var val, out selfClose))
            {
                on = false;
                return false;
            }
            if (val.IsEmpty)
            {
                // <w:b/> without a value is true; <w:b w:val="0"/> is false.
                on = true;
                return true;
            }
            on = !val.SequenceEqual("0"u8) && !val.SequenceEqual("false"u8) &&
                 !val.SequenceEqual("off"u8) && !val.SequenceEqual("none"u8);
            return true;
        }

        private bool ReadAttrAndEnd(
            int attrsStart, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> local, bool qualifiedOnly,
            out ReadOnlySpan<byte> val, out bool selfClose)
        {
            val = default;
            selfClose = false;
            bool hasQual = false, hasUnqual = false;
            ReadOnlySpan<byte> qualVal = default, unqualVal = default;
            int p = attrsStart;

            while (p < _span.Length)
            {
                while (p < _span.Length && _span[p] <= (byte)' ') p++;
                if (p >= _span.Length) return false;
                if (_span[p] == (byte)'>') { _pos = p + 1; break; }
                if (_span[p] == (byte)'/' && p + 1 < _span.Length && _span[p + 1] == (byte)'>')
                {
                    selfClose = true;
                    _pos = p + 2;
                    break;
                }
                int nStart = p;
                while (p < _span.Length
                    && _span[p] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'='
                        or (byte)'>' or (byte)'/'))
                    p++;
                var attrName = _span[nStart..p];
                while (p < _span.Length && _span[p] <= (byte)' ') p++;
                ReadOnlySpan<byte> attrVal = default;
                if (p < _span.Length && _span[p] == (byte)'=')
                {
                    p++;
                    while (p < _span.Length && _span[p] <= (byte)' ') p++;
                    if (p < _span.Length && (_span[p] == (byte)'"' || _span[p] == (byte)'\''))
                    {
                        byte q = _span[p++];
                        int vStart = p;
                        while (p < _span.Length && _span[p] != q) p++;
                        if (p >= _span.Length) return false;
                        attrVal = _span[vStart..p];
                        p++;
                    }
                    else
                    {
                        int vStart = p;
                        while (p < _span.Length
                            && _span[p] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'
                                or (byte)'>' or (byte)'/'))
                            p++;
                        attrVal = _span[vStart..p];
                    }
                }
                if (!hasQual && attrName.Length == prefix.Length + 1 + local.Length &&
                    attrName[prefix.Length] == (byte)':' &&
                    attrName[..prefix.Length].SequenceEqual(prefix) &&
                    attrName[(prefix.Length + 1)..].SequenceEqual(local))
                {
                    qualVal = attrVal;
                    hasQual = true;
                }
                else if (!qualifiedOnly && !hasUnqual && attrName.SequenceEqual(local))
                {
                    unqualVal = attrVal;
                    hasUnqual = true;
                }
            }

            val = hasQual ? qualVal : (hasUnqual ? unqualVal : default);
            return true;
        }

        private bool SkipRestOfElement(int attrsStart, ReadOnlySpan<byte> openTag, ref int elemCount)
        {
            if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
            return sc || SkipElementBody(openTag, ref elemCount);
        }

        private bool SkipElementBody(ReadOnlySpan<byte> stopTag, ref int elemCount)
        {
            int depth = 1;
            while (_pos < _span.Length)
            {
                if (!MoveToNextTag(out bool isClose)) return false;
                if (isClose)
                {
                    if (!ReadCloseTag(out var cn)) return false;
                    depth--;
                    if (depth == 0) return cn.SequenceEqual(stopTag);
                }
                else
                {
                    if (!ReadStartTagName(out _, out int attrsStart)) return false;
                    elemCount++;
                    if (elemCount > Package.Limits.MaxXmlNodes) return false;
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (!sc) depth++;
                }
            }
            return false;
        }

        private static bool TryParseUlongSpan(ReadOnlySpan<byte> s, out ulong value)
        {
            if (s.IsEmpty || s.Length > 20)
            {
                value = 0;
                return false;
            }
            ulong n = 0;
            for (int i = 0; i < s.Length; i++)
            {
                uint d = (uint)(s[i] - (byte)'0');
                if (d > 9) { value = 0; return false; }
                n = n * 10 + d;
            }
            value = n;
            return true;
        }
    }
}

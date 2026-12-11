using System.Buffers.Text;
using System.Globalization;
using System.Text;
using OmlDoc.Package;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Odf;

internal static partial class OdfSheetFast
{
    private static bool ParseCellAttrsAndBody(
        ReadOnlySpan<byte> span,
        int end,
        ref int pos,
        out ulong repeat,
        out string? text,
        ref int nodes)
    {
        repeat = 1;
        text = null;
        bool cellSc = false;
        int vtS = 0, vtL = 0, valS = 0, valL = 0, curS = 0, curL = 0, dateS = 0, dateL = 0,
            timeS = 0, timeL = 0, boolS = 0, boolL = 0, strS = 0, strL = 0;

        while (pos < end)
        {
            while (pos < end && IsWs(span[pos])) pos++;
            if (pos >= end) return false;
            if (span[pos] == (byte)'>') { pos++; break; }
            if (span[pos] == (byte)'/')
            {
                cellSc = true; pos++;
                while (pos < end && span[pos] != (byte)'>') pos++;
                if (pos >= end) return false;
                pos++; break;
            }
            if (!ReadAttrRanges(span, end, ref pos, out int anS, out int anL, out int avS, out int avL, out bool hv))
                return false;
            if (!hv) continue;
            ReadOnlySpan<byte> an = span.Slice(anS, anL);
            if (an.SequenceEqual("table:number-columns-repeated"u8) && TryParseU64(span.Slice(avS, avL), out ulong r))
                repeat = Math.Max(r, 1ul);
            else if (an.SequenceEqual("office:value-type"u8)) { vtS = avS; vtL = avL; }
            else if (an.SequenceEqual("office:value"u8)) { valS = avS; valL = avL; }
            else if (an.SequenceEqual("office:currency"u8)) { curS = avS; curL = avL; }
            else if (an.SequenceEqual("office:date-value"u8)) { dateS = avS; dateL = avL; }
            else if (an.SequenceEqual("office:time-value"u8)) { timeS = avS; timeL = avL; }
            else if (an.SequenceEqual("office:boolean-value"u8)) { boolS = avS; boolL = avL; }
            else if (an.SequenceEqual("office:string-value"u8)) { strS = avS; strL = avL; }
        }
        BumpNodes(ref nodes);

        string? pText = null;
        int pCount = 0;
        if (!cellSc)
        {
            int cDepth = 1;
            bool inP = false;
            StringBuilder? pSb = null;
            while (pos < end && cDepth > 0)
            {
                if (span[pos] != (byte)'<')
                {
                    int relLt = span.Slice(pos, end - pos).IndexOf((byte)'<');
                    int tEnd = relLt < 0 ? end : pos + relLt;
                    ReadOnlySpan<byte> ts = span.Slice(pos, tEnd - pos);
                    if (inP && cDepth == 2)
                    {
                        BumpTextNodes(ts, ref nodes);
                        pSb ??= new StringBuilder();
                        DecodeAndAppend(ts, pSb);
                    }
                    else
                    {
                        BumpTextNodes(ts, ref nodes);
                    }
                    pos = tEnd;
                    continue;
                }
                if (pos + 1 < end && span[pos + 1] == (byte)'/')
                {
                    pos += 2;
                    int cs = pos;
                    while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'>') pos++;
                    ReadOnlySpan<byte> cl = span.Slice(cs, pos - cs);
                    while (pos < end && span[pos] != (byte)'>') pos++;
                    if (pos >= end) return false;
                    pos++;
                    cDepth--;
                    if (cDepth == 0)
                    {
                        if (!cl.SequenceEqual("table:table-cell"u8)) return false;
                        break;
                    }
                    if (inP && cDepth == 1) inP = false;
                    continue;
                }
                if (pos + 1 < end && (span[pos + 1] == (byte)'?' || span[pos + 1] == (byte)'!')) return false;
                pos++;
                int tsStart = pos;
                while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
                ReadOnlySpan<byte> chTag = span.Slice(tsStart, pos - tsStart);
                bool sc = false;
                if (!SkipAttrs(span, end, ref pos, ref sc)) return false;
                BumpNodes(ref nodes);
                if (!sc)
                {
                    cDepth++;
                    if (cDepth == 2 && chTag.SequenceEqual("text:p"u8))
                    {
                        pCount++;
                        if (pCount > 1) return false; // multiple paragraphs -> DOM handles multiline <br>
                        inP = true;
                    }
                    else
                    {
                        return false; // unknown element inside cell -> DOM fallback
                    }
                }
            }
            if (pSb is { Length: > 0 })
            {
                string collapsed = Text.CollapseWs(Text.CleanText(pSb.ToString()));
                if (!string.IsNullOrWhiteSpace(collapsed)) pText = collapsed;
            }
        }

        if (pText is not null)
        {
            text = pText;
            return true;
        }
        if (vtL == 0)
        {
            text = null;
            return true;
        }

        ReadOnlySpan<byte> valueType = span.Slice(vtS, vtL);
        ReadOnlySpan<byte> valAttr = span.Slice(valS, valL);

        // Value-type fallback identical to OdfTable.ValueText
        if (valueType.SequenceEqual("percentage"u8))
        {
            if (TryParseF64(valAttr, out double v)) text = Floats.Display(v * 100.0) + "%";
        }
        else if (valueType.SequenceEqual("currency"u8))
        {
            if (TryParseF64(valAttr, out double v))
            {
                string cur = curL == 0 ? "" : Encoding.UTF8.GetString(span.Slice(curS, curL));
                text = cur.Length == 0 ? Floats.Display(v) : $"{Floats.Display(v)} {cur}";
            }
        }
        else if (valueType.SequenceEqual("float"u8))
        {
            if (TryParseF64(valAttr, out double v)) text = Floats.Display(v);
        }
        else if (valueType.SequenceEqual("date"u8) && dateL > 0)
        {
            text = Encoding.UTF8.GetString(span.Slice(dateS, dateL));
        }
        else if (valueType.SequenceEqual("boolean"u8) && boolL > 0)
        {
            text = span.Slice(boolS, boolL).SequenceEqual("true"u8) ? "TRUE" : "FALSE";
        }
        else if (valueType.SequenceEqual("string"u8) && strL > 0)
        {
            text = Encoding.UTF8.GetString(span.Slice(strS, strL));
        }
        else if (valueType.SequenceEqual("time"u8) && timeL > 0)
        {
            return false; // duration parser fallback
        }
        return true;
    }

    private static void DecodeAndAppend(ReadOnlySpan<byte> span, StringBuilder sb)
    {
        if (span.IndexOf((byte)'&') < 0)
        {
            sb.Append(Encoding.UTF8.GetString(span));
            return;
        }
        string raw = Encoding.UTF8.GetString(span);
        int i = 0;
        while (i < raw.Length)
        {
            if (raw[i] == '&')
            {
                int semi = raw.IndexOf(';', i + 1);
                if (semi > 0)
                {
                    string ent = raw.Substring(i + 1, semi - (i + 1));
                    string? rep = ent switch
                    {
                        "amp" => "&",
                        "lt" => "<",
                        "gt" => ">",
                        "apos" => "'",
                        "quot" => "\"",
                        "nbsp" => "\u00a0",
                        _ => null
                    };
                    if (rep is not null) { sb.Append(rep); i = semi + 1; continue; }
                }
            }
            sb.Append(raw[i++]);
        }
    }

    private static void BumpNodes(ref int nodes)
    {
        nodes++;
        if (nodes > Limits.MaxStreamNodes)
            throw ConvertException.ResourceLimit("max_xml_nodes", $"part exceeds {Limits.MaxStreamNodes} xml nodes");
    }

    private static void BumpTextNodes(ReadOnlySpan<byte> span, ref int nodes)
    {
        if (span.IsEmpty) return;
        BumpNodes(ref nodes);
    }

    private static bool SkipAttrs(ReadOnlySpan<byte> span, int end, ref int pos, ref bool sc)
    {
        while (pos < end)
        {
            while (pos < end && IsWs(span[pos])) pos++;
            if (pos >= end) return false;
            if (span[pos] == (byte)'>') { pos++; return true; }
            if (span[pos] == (byte)'/')
            {
                sc = true; pos++;
                while (pos < end && span[pos] != (byte)'>') pos++;
                if (pos >= end) return false;
                pos++; return true;
            }
            if (!ReadAttr(span, end, ref pos, out _, out _, out _)) return false;
        }
        return false;
    }

    private static bool ParseTableNameAttr(ReadOnlySpan<byte> span, int end, ref int pos, ref bool sc, out string name)
    {
        name = "";
        while (pos < end)
        {
            while (pos < end && IsWs(span[pos])) pos++;
            if (pos >= end) return false;
            if (span[pos] == (byte)'>') { pos++; return true; }
            if (span[pos] == (byte)'/')
            {
                sc = true; pos++;
                while (pos < end && span[pos] != (byte)'>') pos++;
                if (pos >= end) return false;
                pos++; return true;
            }
            if (!ReadAttr(span, end, ref pos, out var an, out var av, out bool hv)) return false;
            if (hv && an.SequenceEqual("table:name"u8))
            {
                if (av.IndexOf((byte)'&') < 0) name = Encoding.UTF8.GetString(av);
                else { var sb = new StringBuilder(av.Length); DecodeAndAppend(av, sb); name = sb.ToString(); }
            }
        }
        return false;
    }

    private static bool ParseRepeatAttr(
        ReadOnlySpan<byte> span, int end, ref int pos, ref bool sc, ReadOnlySpan<byte> target, out ulong rep)
    {
        rep = 1;
        while (pos < end)
        {
            while (pos < end && IsWs(span[pos])) pos++;
            if (pos >= end) return false;
            if (span[pos] == (byte)'>') { pos++; return true; }
            if (span[pos] == (byte)'/')
            {
                sc = true; pos++;
                while (pos < end && span[pos] != (byte)'>') pos++;
                if (pos >= end) return false;
                pos++; return true;
            }
            if (!ReadAttr(span, end, ref pos, out var an, out var av, out bool hv)) return false;
            if (hv && an.SequenceEqual(target) && TryParseU64(av, out ulong v)) rep = v;
        }
        return false;
    }

    private static bool SkipTagBody(
        ReadOnlySpan<byte> span, int end, ReadOnlySpan<byte> tag, ref int pos, ref int nodes)
    {
        int depth = 1;
        while (pos < end && depth > 0)
        {
            if (span[pos] != (byte)'<')
            {
                int relLt = span.Slice(pos, end - pos).IndexOf((byte)'<');
                int tEnd = relLt < 0 ? end : pos + relLt;
                BumpTextNodes(span.Slice(pos, tEnd - pos), ref nodes);
                pos = tEnd;
                continue;
            }
            if (pos + 1 < end && span[pos + 1] == (byte)'/')
            {
                pos += 2;
                int cs = pos;
                while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'>') pos++;
                ReadOnlySpan<byte> cl = span.Slice(cs, pos - cs);
                while (pos < end && span[pos] != (byte)'>') pos++;
                if (pos >= end) return false;
                pos++;
                depth--;
                if (depth == 0) return cl.SequenceEqual(tag);
                continue;
            }
            if (pos + 1 < end && (span[pos + 1] == (byte)'?' || span[pos + 1] == (byte)'!')) return false;
            pos++;
            while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
            bool sc = false;
            if (!SkipAttrs(span, end, ref pos, ref sc)) return false;
            BumpNodes(ref nodes);
            if (!sc) depth++;
        }
        return depth == 0;
    }

    private static bool ReadAttrRanges(
        ReadOnlySpan<byte> span, int end, ref int pos,
        out int anS, out int anL, out int avS, out int avL, out bool hv)
    {
        anS = pos;
        while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'=' && span[pos] != (byte)'>'
            && span[pos] != (byte)'/') pos++;
        anL = pos - anS;
        avS = 0;
        avL = 0;
        hv = false;
        while (pos < end && IsWs(span[pos])) pos++;
        if (pos < end && span[pos] == (byte)'=')
        {
            hv = true; pos++;
            while (pos < end && IsWs(span[pos])) pos++;
            if (pos < end && (span[pos] == (byte)'"' || span[pos] == (byte)'\''))
            {
                byte q = span[pos++];
                avS = pos;
                int rq = span.Slice(pos, end - pos).IndexOf(q);
                if (rq < 0) return false;
                avL = rq;
                pos += rq + 1;
            }
            else
            {
                avS = pos;
                while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
                avL = pos - avS;
            }
        }
        return anL > 0;
    }

    private static bool ReadAttr(
        ReadOnlySpan<byte> span, int end, ref int pos, out ReadOnlySpan<byte> an, out ReadOnlySpan<byte> av,
        out bool hv)
    {
        int ns = pos;
        while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'=' && span[pos] != (byte)'>'
            && span[pos] != (byte)'/') pos++;
        an = span.Slice(ns, pos - ns);
        av = default;
        hv = false;
        while (pos < end && IsWs(span[pos])) pos++;
        if (pos < end && span[pos] == (byte)'=')
        {
            hv = true; pos++;
            while (pos < end && IsWs(span[pos])) pos++;
            if (pos < end && (span[pos] == (byte)'"' || span[pos] == (byte)'\''))
            {
                byte q = span[pos++];
                int vs = pos;
                int rq = span.Slice(pos, end - pos).IndexOf(q);
                if (rq < 0) return false;
                av = span.Slice(vs, rq);
                pos += rq + 1;
            }
            else
            {
                int vs = pos;
                while (pos < end && !IsWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
                av = span.Slice(vs, pos - vs);
            }
        }
        return !an.IsEmpty;
    }

    private static bool TryParseU64(ReadOnlySpan<byte> s, out ulong v)
    {
        v = 0;
        if (s.Length > 0 && s[0] == (byte)'+') s = s[1..];
        return Utf8Parser.TryParse(s, out v, out int c) && c == s.Length;
    }

    private static bool TryParseF64(ReadOnlySpan<byte> s, out double v) =>
        double.TryParse(TrimWs(s), NumberStyles.Float, CultureInfo.InvariantCulture, out v);

    private static bool IsWs(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private static ReadOnlySpan<byte> TrimWs(ReadOnlySpan<byte> s)
    {
        int i = 0, j = s.Length - 1;
        while (i <= j && IsWs(s[i])) i++;
        while (j >= i && IsWs(s[j])) j--;
        return i <= j ? s.Slice(i, j - i + 1) : ReadOnlySpan<byte>.Empty;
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

    private static ulong SatAdd(ulong a, ulong b)
    {
        ulong sum = a + b;
        return sum < a ? ulong.MaxValue : sum;
    }

    private static ulong SatMul(ulong a, ulong b)
    {
        UInt128 product = (UInt128)a * b;
        return product > ulong.MaxValue ? ulong.MaxValue : (ulong)product;
    }
}

using System.Text;

namespace OmlDoc.Formats.Pdf;

/// /ToUnicode CMap parser supporting 1..4-byte codespace ranges, beginbfchar,
/// and both scalar and array forms of beginbfrange (including surrogate pairs
/// and multi-codepoint ligature/emoji sequences).
internal sealed class PdfCMap
{
    private readonly int[] _codeLengths;
    private readonly Dictionary<ulong, string> _map1 = new();
    private readonly Dictionary<ulong, string> _mapN = new();

    private PdfCMap(int[] codeLengths) => _codeLengths = codeLengths;

    public int[] CodeLengths => _codeLengths;

    public bool TryMap(ulong code, int byteLen, out string unicode)
    {
        if (byteLen == 1) return _map1.TryGetValue(code, out unicode!);
        return _mapN.TryGetValue(((ulong)byteLen << 32) | code, out unicode!);
    }

    public static PdfCMap Parse(byte[] bytes)
    {
        var lengths = new SortedSet<int>();
        var singles = new List<(ulong Code, int ByteLen, string Str)>();
        var ranges = new List<(ulong Start, ulong End, int ByteLen, byte[]? BaseDst, List<string>? ArrDst)>();

        var lexer = new PdfLexer(bytes, 0);
        var stack = new List<PdfObj>(16);

        while (true)
        {
            lexer.SkipWsAndComments();
            if (lexer.Pos >= bytes.Length) break;

            var tok = lexer.ReadObject();
            if (tok is null) break;

            if (tok.Kind == PdfKind.Name)
            {
                switch (tok.StrVal)
                {
                    case "begincodespacerange":
                    {
                        stack.Clear();
                        while (true)
                        {
                            var o = lexer.ReadObject();
                            if (o is null) break;
                            if (o.Kind == PdfKind.Name && o.StrVal == "endcodespacerange") break;
                            if (o.Kind == PdfKind.Bytes)
                            {
                                if (stack.Count == 0) stack.Add(o);
                                else
                                {
                                    int blen = Math.Clamp(stack[0].BytesVal.Length, 1, 4);
                                    lengths.Add(blen);
                                    stack.Clear();
                                }
                            }
                        }
                        break;
                    }
                    case "beginbfchar":
                    {
                        while (true)
                        {
                            var src = lexer.ReadObject();
                            if (src is null) break;
                            if (src.Kind == PdfKind.Name && src.StrVal == "endbfchar") break;
                            var dst = lexer.ReadObject();
                            if (dst is null) break;
                            if (src.Kind == PdfKind.Bytes && dst.Kind == PdfKind.Bytes
                                && src.BytesVal.Length is >= 1 and <= 4)
                            {
                                ulong code = BytesToCode(src.BytesVal);
                                string u = CollapseDoubledSymbol(DecodeUtf16BeTarget(dst.BytesVal));
                                singles.Add((code, src.BytesVal.Length, u));
                                lengths.Add(src.BytesVal.Length);
                            }
                        }
                        break;
                    }
                    case "beginbfrange":
                    {
                        while (true)
                        {
                            var sObj = lexer.ReadObject();
                            if (sObj is null) break;
                            if (sObj.Kind == PdfKind.Name && sObj.StrVal == "endbfrange") break;
                            var eObj = lexer.ReadObject();
                            var dObj = lexer.ReadObject();
                            if (eObj is null || dObj is null) break;
                            if (sObj.Kind == PdfKind.Bytes && eObj.Kind == PdfKind.Bytes
                                && sObj.BytesVal.Length is >= 1 and <= 4)
                            {
                                int blen = sObj.BytesVal.Length;
                                ulong start = BytesToCode(sObj.BytesVal);
                                ulong end = BytesToCode(eObj.BytesVal);
                                lengths.Add(blen);

                                if (dObj.Kind == PdfKind.Array)
                                {
                                    var list = new List<string>(dObj.ArrayVal.Count);
                                    foreach (var item in dObj.ArrayVal)
                                        list.Add(item.Kind == PdfKind.Bytes ? DecodeUtf16BeTarget(item.BytesVal) : "");
                                    ranges.Add((start, end, blen, null, list));
                                }
                                else if (dObj.Kind == PdfKind.Bytes)
                                {
                                    ranges.Add((start, end, blen, dObj.BytesVal, null));
                                }
                            }
                        }
                        break;
                    }
                }
            }
        }

        if (lengths.Count == 0) lengths.Add(1);
        var cmap = new PdfCMap(lengths.ToArray());

        foreach (var (start, end, blen, baseDst, arrDst) in ranges)
        {
            if (end < start || end - start > 65536) continue;
            ulong count = end - start + 1;
            if (arrDst is not null)
            {
                int n = Math.Min((int)count, arrDst.Count);
                for (int i = 0; i < n; i++)
                    cmap.Set(start + (ulong)i, blen, arrDst[i]);
            }
            else if (baseDst is not null && baseDst.Length > 0)
            {
                var buf = (byte[])baseDst.Clone();
                for (ulong i = 0; i < count; i++)
                {
                    cmap.Set(start + i, blen, DecodeUtf16BeTarget(buf));
                    IncrementBigEndian(buf);
                }
            }
        }

        foreach (var (code, blen, str) in singles)
            cmap.Set(code, blen, str);

        return cmap;
    }

    /// Some producers (Word's math fonts) map one glyph to the same symbol twice, e.g. U+1D707 U+1D707 for a
    /// single italic mu. A real ligature never repeats one non-Latin symbol, so the pair becomes one. Latin
    /// letters stay as they are: "ff" is a genuine ligature.
    internal static string CollapseDoubledSymbol(string u)
    {
        if (u.Length is not (2 or 4)) return u;
        int half = u.Length / 2;
        if (!u.AsSpan(0, half).SequenceEqual(u.AsSpan(half))) return u;
        int cp;
        if (half == 1)
        {
            if (char.IsSurrogate(u[0]) || char.IsWhiteSpace(u[0])) return u;
            cp = u[0];
        }
        else
        {
            if (!char.IsSurrogatePair(u[0], u[1])) return u;
            cp = char.ConvertToUtf32(u[0], u[1]);
        }
        return cp > 0x24F ? u[..half] : u;
    }

    private void Set(ulong code, int byteLen, string value)
    {
        if (byteLen == 1) _map1[code] = value;
        else _mapN[((ulong)byteLen << 32) | code] = value;
    }

    private static ulong BytesToCode(byte[] bytes)
    {
        ulong v = 0;
        for (int i = 0; i < bytes.Length; i++) v = (v << 8) | bytes[i];
        return v;
    }

    private static string DecodeUtf16BeTarget(byte[] bytes)
    {
        if (bytes.Length == 0) return "";
        if (bytes.Length == 1) return ((char)bytes[0]).ToString();
        return Encoding.BigEndianUnicode.GetString(bytes, 0, bytes.Length & ~1);
    }

    private static void IncrementBigEndian(byte[] bytes)
    {
        for (int i = bytes.Length - 1; i >= 0; i--)
        {
            bytes[i]++;
            if (bytes[i] != 0) break;
        }
    }
}

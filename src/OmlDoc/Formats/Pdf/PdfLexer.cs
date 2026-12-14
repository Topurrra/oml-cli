using System.Globalization;
using System.Text;

namespace OmlDoc.Formats.Pdf;

/// Low-allocation byte-span PDF object and content-stream lexer.
internal ref struct PdfLexer
{
    private readonly ReadOnlySpan<byte> _data;
    private readonly byte[]? _backingArray;
    public int Pos;

    public PdfLexer(byte[] data, int start = 0)
    {
        _data = data;
        _backingArray = data;
        Pos = Math.Clamp(start, 0, data.Length);
    }

    public PdfLexer(ReadOnlySpan<byte> data, int start = 0)
    {
        _data = data;
        _backingArray = null;
        Pos = Math.Clamp(start, 0, data.Length);
    }

    public void SkipWsAndComments()
    {
        while (Pos < _data.Length)
        {
            byte b = _data[Pos];
            if (IsWs(b))
            {
                Pos++;
                continue;
            }
            if (b == (byte)'%')
            {
                Pos++;
                while (Pos < _data.Length && _data[Pos] is not ((byte)'\r' or (byte)'\n')) Pos++;
                continue;
            }
            break;
        }
    }

    public static bool IsWs(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;

    public static bool IsDelimiter(byte b) =>
        b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']'
            or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

    public PdfObj? ReadObject(int depth = 0)
    {
        if (depth > 64) return null;
        SkipWsAndComments();
        if (Pos >= _data.Length) return null;

        byte b = _data[Pos];
        switch (b)
        {
            case (byte)'/':
                return PdfObj.FromName(ReadName());
            case (byte)'(':
                return PdfObj.FromBytes(ReadLiteralString());
            case (byte)'[':
                return ReadArray(depth + 1);
            case (byte)'<':
                if (Pos + 1 < _data.Length && _data[Pos + 1] == (byte)'<')
                    return ReadDictOrStream(depth + 1);
                return PdfObj.FromBytes(ReadHexString());
            case (byte)']' or (byte)'>' or (byte)')':
                Pos++;
                return null;
        }

        // Number (with possible indirect reference `N G R`) or keyword (`true`/`false`/`null`/op).
        if (TryReadNumberToken(out var numObj, out bool isInt, out long intVal, out _))
        {
            if (isInt && intVal >= 0 && intVal <= int.MaxValue)
            {
                int saved = Pos;
                SkipWsAndComments();
                if (Pos < _data.Length && _data[Pos] >= (byte)'0' && _data[Pos] <= (byte)'9' &&
                    TryReadNumberToken(out _, out bool genIsInt, out long genVal, out _) &&
                    genIsInt && genVal is >= 0 and <= 65535)
                {
                    SkipWsAndComments();
                    if (Pos < _data.Length && _data[Pos] == (byte)'R' &&
                        (Pos + 1 >= _data.Length || IsWs(_data[Pos + 1]) || IsDelimiter(_data[Pos + 1])))
                    {
                        Pos++;
                        return PdfObj.FromRef((int)intVal, (int)genVal);
                    }
                }
                Pos = saved;
            }
            return numObj;
        }

        string kw = ReadBareKeyword();
        if (kw.Length == 0)
        {
            // '{' or '}' (the only delimiters no branch above takes): step over it. Without this the lexer does not
            // move, and a caller that loops on ReadObject (the ToUnicode CMap sections) spins forever.
            Pos++;
            return PdfObj.FromName(kw);
        }
        return kw switch
        {
            "true" => PdfObj.True,
            "false" => PdfObj.False,
            "null" => PdfObj.Null,
            _ => PdfObj.FromName(kw), // content-stream operators or unexpected keywords
        };
    }

    /// Peek/read next token in a PDF content stream (no indirect ref lookahead or stream handling).
    public bool NextContentToken(out ContentTok tok, List<ContentTok>? arrayPool = null)
    {
        SkipWsAndComments();
        if (Pos >= _data.Length)
        {
            tok = default;
            return false;
        }

        byte b = _data[Pos];
        switch (b)
        {
            case (byte)'/':
                tok = ContentTok.ForName(ReadName());
                return true;
            case (byte)'(':
                tok = ContentTok.ForBytes(ReadLiteralString());
                return true;
            case (byte)'<':
                if (Pos + 1 < _data.Length && _data[Pos + 1] == (byte)'<')
                {
                    var d = ReadDict(0);
                    tok = ContentTok.ForDict(d);
                    return true;
                }
                tok = ContentTok.ForBytes(ReadHexString());
                return true;
            case (byte)'[':
            {
                Pos++;
                var arr = new List<ContentTok>();
                while (true)
                {
                    SkipWsAndComments();
                    if (Pos >= _data.Length) break;
                    if (_data[Pos] == (byte)']') { Pos++; break; }
                    if (!NextContentToken(out var elem)) break;
                    arr.Add(elem);
                    if (arr.Count > 100_000) break;
                }
                tok = ContentTok.ForArray(arr);
                return true;
            }
            case (byte)']':
                Pos++;
                tok = ContentTok.ForOp("]");
                return true;
            case (byte)'>':
                Pos++;
                tok = ContentTok.ForOp(">");
                return true;
        }

        if (TryReadNumberToken(out _, out _, out _, out double numVal, materialize: false))
        {
            tok = ContentTok.ForNumber(numVal);
            return true;
        }

        int kStart = Pos;
        while (Pos < _data.Length && !IsWs(_data[Pos]) && !IsDelimiter(_data[Pos])) Pos++;
        if (Pos == kStart)
        {
            Pos++;
            tok = ContentTok.ForOp("");
            return true;
        }
        // Operator keywords come from a small fixed set: serve them from the intern table instead of
        // allocating a byte[] slice + a fresh string per token; unknown tokens fall back (same value).
        string op = TryInternOp(_data.Slice(kStart, Pos - kStart))
            ?? Encoding.ASCII.GetString(_data.Slice(kStart, Pos - kStart));
        tok = op switch
        {
            "true" => ContentTok.ForBool(true),
            "false" => ContentTok.ForBool(false),
            "null" => ContentTok.Null,
            _ => ContentTok.ForOp(op),
        };
        return true;
    }

    public string ReadBareKeyword()
    {
        SkipWsAndComments();
        int start = Pos;
        while (Pos < _data.Length && !IsWs(_data[Pos]) && !IsDelimiter(_data[Pos])) Pos++;
        return Encoding.ASCII.GetString(_data[start..Pos]);
    }

    /// Interned content-stream operator strings, keyed by packed ASCII bytes (length <= 7). Removes one
    /// string plus one byte[] slice allocation per operator token; the pack is injective over byte values,
    /// so a token containing a non-ASCII byte can never collide with an ASCII cache entry.
    private static readonly Dictionary<ulong, string> OpCache = BuildOpCache();

    private static Dictionary<ulong, string> BuildOpCache()
    {
        string[] ops =
        [
            "q", "Q", "cm", "BT", "ET", "Tc", "Tw", "Tz", "TL", "Tf", "Ts", "Td", "TD", "Tm", "T*", "Tj", "TJ", "'",
            "\"", "SC", "sc", "SCN", "scn", "G", "g", "RG", "rg", "K", "k", "CS", "cs", "i", "gs", "sh", "Do", "BI",
            "ID", "EI",
            "BMC", "BDC", "EMC", "MP", "DP", "BX", "EX", "f", "F", "f*", "B", "B*", "b", "b*", "S", "s", "W", "W*", "n",
            "re", "l", "m", "c", "v", "y", "h", "j", "J", "M", "w", "ri", "d0", "d1", "ps",
            "true", "false", "null",
        ];
        var d = new Dictionary<ulong, string>(ops.Length * 2);
        foreach (var op in ops) d[PackOpKey(op)] = op;
        return d;
    }

    private static ulong PackOpKey(string s)
    {
        ulong k = ((ulong)s.Length) << 56;
        for (int i = 0; i < s.Length; i++) k |= ((ulong)(byte)s[i]) << (8 * i);
        return k;
    }

    private static string? TryInternOp(ReadOnlySpan<byte> t)
    {
        if (t.Length is 0 or > 7) return null;
        ulong k = ((ulong)t.Length) << 56;
        for (int i = 0; i < t.Length; i++) k |= ((ulong)t[i]) << (8 * i);
        return OpCache.TryGetValue(k, out var s) ? s : null;
    }

    // Per-thread scratch for string-token decoding: pages extract in parallel and each thread reuses one
    // growable buffer instead of a fresh List<byte> per literal/hex string. Never returned to a pool; one
    // per thread, grown as needed.
    [ThreadStatic] private static byte[]? t_scratch;

    private static void AddScratch(ref byte[] buf, ref int n, byte v)
    {
        if (n == buf.Length) Array.Resize(ref buf, buf.Length * 2);
        buf[n++] = v;
    }

    private string ReadName()
    {
        Pos++;
        int start = Pos;
        bool hasHash = false;
        while (Pos < _data.Length && !IsWs(_data[Pos]) && !IsDelimiter(_data[Pos]))
        {
            if (_data[Pos] == (byte)'#') hasHash = true;
            Pos++;
        }
        if (!hasHash) return Encoding.UTF8.GetString(_data.Slice(start, Pos - start));
        var raw = _data[start..Pos];

        var buf = new List<byte>(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == (byte)'#' && i + 2 < raw.Length &&
                TryHex(raw[i + 1], out int hi) && TryHex(raw[i + 2], out int lo))
            {
                buf.Add((byte)((hi << 4) | lo));
                i += 2;
            }
            else
            {
                buf.Add(raw[i]);
            }
        }
        return Encoding.UTF8.GetString(buf.ToArray());
    }

    private byte[] ReadLiteralString()
    {
        Pos++;
        var output = t_scratch ?? new byte[256];
        int n = 0;
        int parenDepth = 1;

        while (Pos < _data.Length)
        {
            byte b = _data[Pos++];
            if (b == (byte)'(')
            {
                parenDepth++;
                AddScratch(ref output, ref n, b);
            }
            else if (b == (byte)')')
            {
                parenDepth--;
                if (parenDepth == 0) break;
                AddScratch(ref output, ref n, b);
            }
            else if (b == (byte)'\r')
            {
                // Spec 7.3.4.2: literal CR / CRLF -> LF
                if (Pos < _data.Length && _data[Pos] == (byte)'\n') Pos++;
                AddScratch(ref output, ref n, (byte)'\n');
            }
            else if (b == (byte)'\\')
            {
                if (Pos >= _data.Length) break;
                byte esc = _data[Pos++];
                switch (esc)
                {
                    case (byte)'n': AddScratch(ref output, ref n, (byte)'\n'); break;
                    case (byte)'r': AddScratch(ref output, ref n, (byte)'\r'); break;
                    case (byte)'t': AddScratch(ref output, ref n, (byte)'\t'); break;
                    case (byte)'b': AddScratch(ref output, ref n, (byte)'\b'); break;
                    case (byte)'f': AddScratch(ref output, ref n, (byte)'\f'); break;
                    case (byte)'(': AddScratch(ref output, ref n, (byte)'('); break;
                    case (byte)')': AddScratch(ref output, ref n, (byte)')'); break;
                    case (byte)'\\': AddScratch(ref output, ref n, (byte)'\\'); break;
                    case (byte)'\r':
                        if (Pos < _data.Length && _data[Pos] == (byte)'\n') Pos++;
                        break;
                    case (byte)'\n':
                        break;
                    case >= (byte)'0' and <= (byte)'7':
                    {
                        int oct = esc - (byte)'0';
                        for (int k = 0; k < 2 && Pos < _data.Length; k++)
                        {
                            byte d = _data[Pos];
                            if (d is >= (byte)'0' and <= (byte)'7')
                            {
                                oct = (oct << 3) | (d - (byte)'0');
                                Pos++;
                            }
                            else break;
                        }
                        AddScratch(ref output, ref n, (byte)(oct & 0xFF));
                        break;
                    }
                    default:
                        AddScratch(ref output, ref n, esc);
                        break;
                }
            }
            else
            {
                AddScratch(ref output, ref n, b);
            }
            if (n > 16 * 1024 * 1024) break;
        }
        t_scratch = output;
        return output.AsSpan(0, n).ToArray();
    }

    private byte[] ReadHexString()
    {
        Pos++;
        var output = t_scratch ?? new byte[256];
        int n = 0;
        int high = -1;
        while (Pos < _data.Length)
        {
            byte b = _data[Pos++];
            if (b == (byte)'>') break;
            if (TryHex(b, out int digit))
            {
                if (high < 0) high = digit;
                else
                {
                    AddScratch(ref output, ref n, (byte)((high << 4) | digit));
                    high = -1;
                }
            }
        }
        if (high >= 0) AddScratch(ref output, ref n, (byte)(high << 4));
        t_scratch = output;
        return output.AsSpan(0, n).ToArray();
    }

    private PdfObj ReadArray(int depth)
    {
        Pos++;
        var items = new List<PdfObj>();
        while (true)
        {
            SkipWsAndComments();
            if (Pos >= _data.Length) break;
            if (_data[Pos] == (byte)']') { Pos++; break; }
            var item = ReadObject(depth);
            if (item is null) break;
            items.Add(item);
            if (items.Count > 500_000) break;
        }
        return PdfObj.FromArray(items);
    }

    private Dictionary<string, PdfObj> ReadDict(int depth)
    {
        Pos += 2;
        var dict = new Dictionary<string, PdfObj>(StringComparer.Ordinal);
        while (true)
        {
            SkipWsAndComments();
            if (Pos + 1 < _data.Length && _data[Pos] == (byte)'>' && _data[Pos + 1] == (byte)'>')
            {
                Pos += 2;
                break;
            }
            if (Pos >= _data.Length || _data[Pos] != (byte)'/')
            {
                // Skip invalid token inside malformed dict cleanly to avoid infinite loop.
                if (Pos >= _data.Length) break;
                Pos++;
                continue;
            }
            string key = ReadName();
            var val = ReadObject(depth);
            if (val is null) break;
            if (val.Kind != PdfKind.Null) dict[key] = val;
            if (dict.Count > 10_000) break;
        }
        return dict;
    }

    private PdfObj ReadDictOrStream(int depth)
    {
        var dict = ReadDict(depth);
        if (_backingArray is null) return PdfObj.FromDict(dict);

        int saved = Pos;
        SkipWsAndComments();
        if (Pos + 6 <= _data.Length && _data.Slice(Pos, 6).SequenceEqual("stream"u8) &&
            (Pos + 6 >= _data.Length || _data[Pos + 6] is (byte)'\r' or (byte)'\n'))
        {
            Pos += 6;
            if (Pos < _data.Length && _data[Pos] == (byte)'\r') Pos++;
            if (Pos < _data.Length && _data[Pos] == (byte)'\n') Pos++;
            int dataStart = Pos;

            int dataLen = -1;
            if (dict.TryGetValue("Length", out var lenObj) && lenObj.AsInt() is { } explicitLen &&
                explicitLen >= 0 && explicitLen <= _data.Length - dataStart)
            {
                int candEnd = dataStart + (int)explicitLen;
                int check = candEnd;
                while (check < _data.Length && _data[check] is (byte)' ' or (byte)'\r' or (byte)'\n') check++;
                if (check + 9 <= _data.Length && _data.Slice(check, 9).SequenceEqual("endstream"u8))
                {
                    dataLen = (int)explicitLen;
                    Pos = check + 9;
                }
            }

            if (dataLen < 0)
            {
                int endRel = _data[dataStart..].IndexOf("endstream"u8);
                if (endRel >= 0)
                {
                    int rawEnd = dataStart + endRel;
                    if (rawEnd > dataStart && _data[rawEnd - 1] == (byte)'\n') rawEnd--;
                    if (rawEnd > dataStart && _data[rawEnd - 1] == (byte)'\r') rawEnd--;
                    dataLen = Math.Max(0, rawEnd - dataStart);
                    Pos = dataStart + endRel + 9;
                }
                else
                {
                    dataLen = Math.Max(0, _data.Length - dataStart);
                    Pos = _data.Length;
                }
            }
            return PdfObj.FromStream(dict, dataStart, dataLen, _backingArray);
        }

        Pos = saved;
        return PdfObj.FromDict(dict);
    }

    private bool TryReadNumberToken(
        out PdfObj obj, out bool isInt, out long intVal, out double realVal, bool materialize = true)
    {
        obj = PdfObj.Null;
        isInt = false;
        intVal = 0;
        realVal = 0;
        if (Pos >= _data.Length) return false;

        int start = Pos;
        byte first = _data[Pos];
        if (first is not ((byte)'+' or (byte)'-' or (byte)'.' or (>= (byte)'0' and <= (byte)'9')))
            return false;

        int p = Pos;
        if (_data[p] is (byte)'+' or (byte)'-') p++;
        bool seenDigit = false;
        bool seenDot = false;
        while (p < _data.Length)
        {
            byte c = _data[p];
            if (c is >= (byte)'0' and <= (byte)'9')
            {
                seenDigit = true;
                p++;
            }
            else if (c == (byte)'.' && !seenDot)
            {
                seenDot = true;
                p++;
            }
            else
            {
                break;
            }
        }
        if (!seenDigit) return false;
        if (p < _data.Length && !IsWs(_data[p]) && !IsDelimiter(_data[p]))
            return false;

        Pos = p;
        // One string for both parses, and no byte[] slice copy: number tokens are the most common token
        // in content streams (every operator operand), so this path counted millions of small allocations.
        string s = Encoding.ASCII.GetString(_data.Slice(start, p - start));
        if (!seenDot && long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out intVal))
        {
            isInt = true;
            realVal = intVal;
            if (materialize) obj = PdfObj.FromInt(intVal);
            return true;
        }
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double rv))
        {
            realVal = rv;
            if (materialize) obj = PdfObj.FromReal(rv);
            return true;
        }
        Pos = start;
        return false;
    }

    public static bool TryHex(byte b, out int val)
    {
        if (b is >= (byte)'0' and <= (byte)'9') { val = b - (byte)'0'; return true; }
        if (b is >= (byte)'a' and <= (byte)'f') { val = b - (byte)'a' + 10; return true; }
        if (b is >= (byte)'A' and <= (byte)'F') { val = b - (byte)'A' + 10; return true; }
        val = 0;
        return false;
    }
}

using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace OmlDoc.Formats.Rtf;

internal enum RtfTokKind : byte
{
    None = 0,
    Open = 1,
    Close = 2,
    Word = 3,
    Symbol = 4,
    Hex = 5,
    RawByte = 6,
    Bin = 7,
}

internal struct RtfTok
{
    public RtfTokKind Kind;
    public byte ByteVal;
    public bool HasParam;
    public int Param;
    public string WordName;
    public int BinStart;
    public int BinLen;
}

internal readonly record struct PreludeScan(
    int Codepage,
    List<byte[]> Fonttbl,
    List<byte[]> Stylesheet,
    List<byte[]> Listtable,
    List<byte[]> Listoverridetable);

internal abstract record Token
{
    public sealed record Open() : Token;
    public sealed record Close() : Token;
    public sealed record Word(string Name, int? Param) : Token;
    public sealed record Symbol(byte Value) : Token;
    public sealed record Hex(byte Value) : Token;
    public sealed record RawByte(byte Value) : Token;
    public sealed record Bin(byte[] Payload) : Token;
}

/// Position-explicit RTF tokenizer. Carriage returns, line feeds and NUL bytes
/// between tokens are ignored; a backslash immediately before a line break is
/// a paragraph mark.
internal sealed class Lexer(byte[] bytes)
{
    private static readonly SearchValues<byte> RawStopBytes = SearchValues.Create("\0\r\n\\{}"u8);
    private Dictionary<string, string>? _wordPool;
    private Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _wordLookup;

    public int Pos { get; private set; }

    public byte[] Bytes => bytes;

    public void CopyRawRun(List<byte> dest)
    {
        int start = Pos;
        var rest = bytes.AsSpan(start);
        int count = rest.IndexOfAny(RawStopBytes);
        if (count < 0) count = rest.Length;
        if (count > 0)
        {
            int oldCount = dest.Count;
            CollectionsMarshal.SetCount(dest, oldCount + count);
            rest.Slice(0, count).CopyTo(CollectionsMarshal.AsSpan(dest).Slice(oldCount));
            Pos = start + count;
        }
    }

    public bool NextFast(out RtfTok tok)
    {
        while (Pos < bytes.Length)
        {
            byte b = bytes[Pos++];
            switch (b)
            {
                case (byte)'{':
                    tok = new RtfTok { Kind = RtfTokKind.Open };
                    return true;
                case (byte)'}':
                    tok = new RtfTok { Kind = RtfTokKind.Close };
                    return true;
                case (byte)'\\':
                    return ControlFast(out tok);
                case (byte)'\r':
                case (byte)'\n':
                case 0:
                    continue;
                default:
                    tok = new RtfTok { Kind = RtfTokKind.RawByte, ByteVal = b };
                    return true;
            }
        }
        tok = default;
        return false;
    }

    private string InternWord(int start, int len)
    {
        if (_wordPool is null)
        {
            _wordPool = new Dictionary<string, string>(64, StringComparer.Ordinal);
            _wordLookup = _wordPool.GetAlternateLookup<ReadOnlySpan<char>>();
        }
        Span<char> chars = len <= 128 ? stackalloc char[len] : new char[len];
        for (int i = 0; i < len; i++) chars[i] = (char)bytes[start + i];
        if (_wordLookup.TryGetValue(chars, out var existing)) return existing;
        string created = new(chars);
        _wordPool[created] = created;
        return created;
    }

    private bool ControlFast(out RtfTok tok)
    {
        if (Pos >= bytes.Length)
        {
            tok = default;
            return false;
        }
        byte b = bytes[Pos];
        if (!IsAsciiAlphabetic(b))
        {
            Pos++;
            if (b is (byte)'\r' or (byte)'\n')
            {
                tok = new RtfTok { Kind = RtfTokKind.Word, WordName = "par" };
                return true;
            }
            if (b == (byte)'\'')
            {
                if (Pos + 2 > bytes.Length)
                {
                    tok = default;
                    return false;
                }
                int hi = HexDigit(bytes[Pos]);
                int lo = HexDigit(bytes[Pos + 1]);
                if (hi >= 0 && lo >= 0)
                {
                    Pos += 2;
                    tok = new RtfTok { Kind = RtfTokKind.Hex, ByteVal = (byte)(hi * 16 + lo) };
                    return true;
                }
                tok = new RtfTok { Kind = RtfTokKind.RawByte, ByteVal = (byte)'\'' };
                return true;
            }
            tok = new RtfTok { Kind = RtfTokKind.Symbol, ByteVal = b };
            return true;
        }

        int nameStart = Pos;
        while (Pos < bytes.Length && IsAsciiAlphabetic(bytes[Pos])) Pos++;
        string name = InternWord(nameStart, Pos - nameStart);

        bool hasParam = false;
        int param = 0;
        bool negative = false;
        if (Pos < bytes.Length && bytes[Pos] == (byte)'-')
        {
            negative = true;
            Pos++;
        }
        int numStart = Pos;
        while (Pos < bytes.Length && IsAsciiDigit(bytes[Pos])) Pos++;
        int numLen = Pos - numStart;
        if (numLen > 0)
        {
            if (numLen <= 18)
            {
                long n = 0;
                for (int i = numStart; i < Pos; i++)
                    n = n * 10 + (bytes[i] - (byte)'0');
                if (negative) n = -n;
                param = (int)Math.Clamp(n, int.MinValue, (long)int.MaxValue);
                hasParam = true;
            }
            else
            {
                string digits = Encoding.ASCII.GetString(bytes, numStart, numLen);
                if (long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long n))
                {
                    if (negative) n = -n;
                    param = (int)Math.Clamp(n, int.MinValue, (long)int.MaxValue);
                    hasParam = true;
                }
            }
        }
        else if (negative) Pos--;

        if (Pos < bytes.Length && bytes[Pos] == (byte)' ') Pos++;

        if (name == "bin")
        {
            int n = Math.Max(hasParam ? param : 0, 0);
            int end = (int)Math.Min((long)Pos + n, bytes.Length);
            tok = new RtfTok
            {
                Kind = RtfTokKind.Bin,
                BinStart = Pos,
                BinLen = end - Pos,
            };
            Pos = end;
            return true;
        }

        tok = new RtfTok
        {
            Kind = RtfTokKind.Word,
            WordName = name,
            HasParam = hasParam,
            Param = param,
        };
        return true;
    }

    public static PreludeScan CollectPrelude(byte[] bytes)
    {
        var fonttbl = new List<byte[]>();
        var stylesheet = new List<byte[]>();
        var listtable = new List<byte[]>();
        var listoverridetable = new List<byte[]>();

        int? codepage = null;
        var lexer = new Lexer(bytes);
        int depth = 0;

        int expFont = -1, capFontDepth = -1, capFontStart = 0;
        int expStyle = -1, capStyleDepth = -1, capStyleStart = 0;
        int expList = -1, capListDepth = -1, capListStart = 0;
        int expOver = -1, capOverDepth = -1, capOverStart = 0;

        while (true)
        {
            int before = lexer.Pos;
            if (!lexer.NextFast(out var tok)) break;
            switch (tok.Kind)
            {
                case RtfTokKind.Open:
                    depth++;
                    expFont = depth;
                    expStyle = depth;
                    expList = depth;
                    expOver = depth;
                    break;
                case RtfTokKind.Close:
                    if (capFontDepth == depth) { fonttbl.Add(bytes[capFontStart..before]); capFontDepth = -1; }
                    if (capStyleDepth == depth) { stylesheet.Add(bytes[capStyleStart..before]); capStyleDepth = -1; }
                    if (capListDepth == depth) { listtable.Add(bytes[capListStart..before]); capListDepth = -1; }
                    if (capOverDepth == depth)
                    {
                        listoverridetable.Add(bytes[capOverStart..before]);
                        capOverDepth = -1;
                    }
                    depth = Math.Max(depth - 1, 0);
                    expFont = -1;
                    expStyle = -1;
                    expList = -1;
                    expOver = -1;
                    break;
                case RtfTokKind.Symbol when tok.ByteVal == (byte)'*':
                    if (expFont != depth) expFont = -1;
                    if (expStyle != depth) expStyle = -1;
                    if (expList != depth) expList = -1;
                    if (expOver != depth) expOver = -1;
                    break;
                case RtfTokKind.Word:
                    string name = tok.WordName;
                    if (codepage is null && tok.HasParam && name == "ansicpg")
                        codepage = Math.Max(tok.Param, 0);
                    if (expFont == depth && name == "fonttbl" && capFontDepth < 0)
                    {
                        capFontDepth = depth;
                        capFontStart = lexer.Pos;
                    }
                    else if (expStyle == depth && name == "stylesheet" && capStyleDepth < 0)
                    {
                        capStyleDepth = depth;
                        capStyleStart = lexer.Pos;
                    }
                    else if (expList == depth && name == "listtable" && capListDepth < 0)
                    {
                        capListDepth = depth;
                        capListStart = lexer.Pos;
                    }
                    else if (expOver == depth && name == "listoverridetable" && capOverDepth < 0)
                    {
                        capOverDepth = depth;
                        capOverStart = lexer.Pos;
                    }
                    expFont = -1;
                    expStyle = -1;
                    expList = -1;
                    expOver = -1;
                    break;
                default:
                    expFont = -1;
                    expStyle = -1;
                    expList = -1;
                    expOver = -1;
                    break;
            }
        }

        return new PreludeScan(codepage ?? 1252, fonttbl, stylesheet, listtable, listoverridetable);
    }

    public Token? NextToken()
    {
        if (!NextFast(out var tok)) return null;
        return tok.Kind switch
        {
            RtfTokKind.Open => new Token.Open(),
            RtfTokKind.Close => new Token.Close(),
            RtfTokKind.Word => new Token.Word(tok.WordName, tok.HasParam ? tok.Param : null),
            RtfTokKind.Symbol => new Token.Symbol(tok.ByteVal),
            RtfTokKind.Hex => new Token.Hex(tok.ByteVal),
            RtfTokKind.RawByte => new Token.RawByte(tok.ByteVal),
            RtfTokKind.Bin => new Token.Bin(bytes.AsSpan(tok.BinStart, tok.BinLen).ToArray()),
            _ => null,
        };
    }

    /// Raw bytes of every `{\name ...}` group whose first control word is `name`,
    /// excluding the group's opening brace and its control word.
    public static List<byte[]> DestinationGroups(byte[] bytes, string name)
    {
        var output = new List<byte[]>();
        var lexer = new Lexer(bytes);
        int depth = 0;
        int? expectingWordAt = null;
        (int Depth, int Start)? capture = null;
        while (true)
        {
            int before = lexer.Pos;
            if (!lexer.NextFast(out var tok)) break;
            switch (tok.Kind)
            {
                case RtfTokKind.Open:
                    depth++;
                    expectingWordAt = depth;
                    break;
                case RtfTokKind.Close:
                    if (capture is { } c && depth == c.Depth)
                    {
                        output.Add(bytes[c.Start..before]);
                        capture = null;
                    }
                    depth = Math.Max(depth - 1, 0);
                    expectingWordAt = null;
                    break;
                case RtfTokKind.Symbol when tok.ByteVal == (byte)'*' && expectingWordAt == depth:
                    break;
                case RtfTokKind.Word:
                    if (expectingWordAt == depth && tok.WordName == name && capture is null)
                        capture = (depth, lexer.Pos);
                    expectingWordAt = null;
                    break;
                default:
                    expectingWordAt = null;
                    break;
            }
        }
        return output;
    }

    private static bool IsAsciiAlphabetic(byte b) =>
        b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z');

    private static bool IsAsciiDigit(byte b) => b is >= (byte)'0' and <= (byte)'9';

    internal static int HexDigit(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - (byte)'0',
        >= (byte)'a' and <= (byte)'f' => b - (byte)'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - (byte)'A' + 10,
        _ => -1,
    };
}

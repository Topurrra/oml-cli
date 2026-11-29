using System.Globalization;
using System.Text;

namespace OmlDoc.Formats.Rtf;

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
    public int Pos { get; private set; }

    public Token? NextToken()
    {
        while (Pos < bytes.Length)
        {
            byte b = bytes[Pos++];
            switch (b)
            {
                case (byte)'{': return new Token.Open();
                case (byte)'}': return new Token.Close();
                case (byte)'\\': return Control();
                case (byte)'\r':
                case (byte)'\n':
                case 0: continue;
                default: return new Token.RawByte(b);
            }
        }
        return null;
    }

    private Token? Control()
    {
        if (Pos >= bytes.Length) return null;
        byte b = bytes[Pos];
        if (!IsAsciiAlphabetic(b))
        {
            Pos++;
            if (b is (byte)'\r' or (byte)'\n') return new Token.Word("par", null);
            if (b == (byte)'\'')
            {
                if (Pos + 2 > bytes.Length) return null;
                int hi = HexDigit(bytes[Pos]);
                int lo = HexDigit(bytes[Pos + 1]);
                if (hi >= 0 && lo >= 0)
                {
                    Pos += 2;
                    return new Token.Hex((byte)(hi * 16 + lo));
                }
                // Truncated escape: recover by treating it as literal.
                return new Token.RawByte((byte)'\'');
            }
            return new Token.Symbol(b);
        }

        int nameStart = Pos;
        while (Pos < bytes.Length && IsAsciiAlphabetic(bytes[Pos])) Pos++;
        string name = Encoding.ASCII.GetString(bytes, nameStart, Pos - nameStart);

        int? param = null;
        bool negative = false;
        if (Pos < bytes.Length && bytes[Pos] == (byte)'-')
        {
            negative = true;
            Pos++;
        }
        int numStart = Pos;
        while (Pos < bytes.Length && IsAsciiDigit(bytes[Pos])) Pos++;
        if (Pos > numStart)
        {
            string digits = Encoding.ASCII.GetString(bytes, numStart, Pos - numStart);
            if (long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long n))
            {
                if (negative) n = -n;
                param = (int)Math.Clamp(n, int.MinValue, (long)int.MaxValue);
            }
        }
        else if (negative) Pos--;

        if (Pos < bytes.Length && bytes[Pos] == (byte)' ') Pos++;

        if (name == "bin")
        {
            int n = Math.Max(param ?? 0, 0);
            int end = (int)Math.Min((long)Pos + n, bytes.Length);
            var payload = new byte[end - Pos];
            Array.Copy(bytes, Pos, payload, 0, payload.Length);
            Pos = end;
            return new Token.Bin(payload);
        }
        return new Token.Word(name, param);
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
            if (lexer.NextToken() is not { } token) break;
            switch (token)
            {
                case Token.Open:
                    depth++;
                    expectingWordAt = depth;
                    break;
                case Token.Close:
                    if (capture is { } c && depth == c.Depth)
                    {
                        output.Add(bytes[c.Start..before]);
                        capture = null;
                    }
                    depth = Math.Max(depth - 1, 0);
                    expectingWordAt = null;
                    break;
                case Token.Symbol s when s.Value == (byte)'*' && expectingWordAt == depth:
                    break;
                case Token.Word w:
                    if (expectingWordAt == depth && w.Name == name && capture is null)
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

    private static bool IsAsciiAlphabetic(byte b) => b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z');

    private static bool IsAsciiDigit(byte b) => b is >= (byte)'0' and <= (byte)'9';

    internal static int HexDigit(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - (byte)'0',
        >= (byte)'a' and <= (byte)'f' => b - (byte)'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - (byte)'A' + 10,
        _ => -1,
    };
}

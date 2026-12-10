using System.Text;
using OmlDoc.Formats.HtmlDoc;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Email;

/// Pure managed RFC 5322 + MIME email (.eml) parser.
internal static class EmlParser
{
    private const int MaxMimeDepth = 16;

    public static Document Parse(byte[] bytes, ConvertOptions? options = null)
    {
        var opts = options ?? ConvertOptions.Default;
        var assets = new AssetSink();
        var plainBodies = new List<string>();
        var htmlBodies = new List<string>();
        var attachments = new List<(string Name, string MimeType, int Size)>();

        var headers = SplitHeadersAndBody(bytes, out var bodyBytes);
        if (headers.Count == 0 && bodyBytes.Length == 0)
            throw ConvertException.Malformed("empty email message");

        ParseEntity(headers, bodyBytes, 0, plainBodies, htmlBodies, attachments, assets);

        string? subject = CleanHeaderValue(GetHeader(headers, "subject"));
        string? from = CleanHeaderValue(GetHeader(headers, "from"));
        string? to = CleanHeaderValue(GetHeader(headers, "to"));
        string? cc = CleanHeaderValue(GetHeader(headers, "cc"));
        string? date = CleanHeaderValue(GetHeader(headers, "date"));

        var blocks = BuildEmailHeaderBlocks(subject, from, to, cc, date);
        AppendBodyAndAttachments(blocks, htmlBodies, plainBodies, attachments, opts);

        return new Document
        {
            Metadata = Metadata.FromFields(subject, from, null, date, null),
            Blocks = blocks,
            Assets = assets.Assets,
        };
    }

    internal static List<Block> BuildEmailHeaderBlocks(
        string? subject, string? from, string? to, string? cc, string? date)
    {
        var blocks = new List<Block>();
        if (!string.IsNullOrEmpty(subject))
            blocks.Add(Block.HeadingBlock(1, [Inline.Plain(subject)]));

        var bold = new Style(true, false, false, false);
        void AddField(string label, string? val)
        {
            if (string.IsNullOrEmpty(val)) return;
            blocks.Add(new Block.Paragraph([
                new Inline.Text($"{label}:", bold),
                Inline.Plain($" {val}"),
            ]));
        }
        AddField("From", from);
        AddField("To", to);
        AddField("Cc", cc);
        AddField("Date", date);
        return blocks;
    }

    internal static void AppendBodyAndAttachments(
        List<Block> blocks,
        List<string> htmlBodies,
        List<string> plainBodies,
        List<(string Name, string MimeType, int Size)> attachments,
        ConvertOptions opts)
    {
        if (htmlBodies.Count > 0)
        {
            foreach (string html in htmlBodies)
            {
                var doc = HtmlFormatParser.ParseHtmlString(html, opts);
                blocks.AddRange(doc.Blocks);
            }
        }
        else if (plainBodies.Count > 0)
        {
            foreach (string plain in plainBodies)
            {
                AppendPlainEmailBody(blocks, plain);
            }
        }

        if (attachments.Count > 0)
        {
            blocks.Add(Block.HeadingBlock(2, [Inline.Plain("Attachments")]));
            var list = new List { Marker = MarkerKind.Bullet, Start = 1 };
            foreach (var (name, mime, size) in attachments)
            {
                list.Items.Add(new ListItem
                {
                    Blocks = [new Block.Paragraph([Inline.Plain($"{name} ({mime}, {size} bytes)")])],
                });
            }
            blocks.Add(new Block.ListBlock(list));
        }
    }

    private static void AppendPlainEmailBody(List<Block> blocks, string plain)
    {
        string norm = plain.Replace("\r\n", "\n").Replace('\r', '\n');
        var sb = new StringBuilder();
        foreach (string line in norm.Split('\n'))
        {
            if (line.Trim().Length == 0)
            {
                if (sb.Length > 0)
                {
                    blocks.Add(new Block.Paragraph([Inline.Plain(Text.CleanText(sb.ToString()).Trim())]));
                    sb.Clear();
                }
            }
            else
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(line);
            }
        }
        if (sb.Length > 0)
        {
            blocks.Add(new Block.Paragraph([Inline.Plain(Text.CleanText(sb.ToString()).Trim())]));
        }
    }

    private static void ParseEntity(
        Dictionary<string, string> headers,
        ReadOnlySpan<byte> bodyBytes,
        int depth,
        List<string> plainBodies,
        List<string> htmlBodies,
        List<(string Name, string MimeType, int Size)> attachments,
        AssetSink assets)
    {
        if (depth > MaxMimeDepth) return;

        string ctRaw = GetHeader(headers, "content-type") ?? "text/plain; charset=utf-8";
        ParseContentType(ctRaw, out string mimeType, out string? charset, out string? boundary, out string? ctName);
        string? cdRaw = GetHeader(headers, "content-disposition");
        ParseDisposition(cdRaw, out bool isAttachment, out string? cdFilename);
        string cte = (GetHeader(headers, "content-transfer-encoding") ?? "").Trim().ToLowerInvariant();

        if (mimeType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(boundary))
        {
            bool isAlt = mimeType.Equals("multipart/alternative", StringComparison.OrdinalIgnoreCase);
            var altPlain = isAlt ? new List<string>() : plainBodies;
            var altHtml = isAlt ? new List<string>() : htmlBodies;

            foreach (var partSpan in SplitMultipart(bodyBytes, boundary))
            {
                var partHeaders = SplitHeadersAndBody(partSpan.Span, out var partBody);
                ParseEntity(partHeaders, partBody, depth + 1, altPlain, altHtml, attachments, assets);
            }

            if (isAlt)
            {
                if (altHtml.Count > 0) htmlBodies.AddRange(altHtml);
                else plainBodies.AddRange(altPlain);
            }
            return;
        }

        byte[] decodedBytes = DecodeTransferEncoding(bodyBytes, cte);
        string? fileName = CleanHeaderValue(cdFilename ?? ctName);

        if (isAttachment || (!mimeType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(fileName)))
        {
            string name = string.IsNullOrEmpty(fileName) ? $"attachment_{attachments.Count + 1}" : fileName;
            assets.Add(mimeType, name, decodedBytes);
            attachments.Add((name, mimeType, decodedBytes.Length));
            return;
        }

        if (!mimeType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
        {
            if (decodedBytes.Length > 0 && !mimeType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                string name = $"part_{attachments.Count + 1}";
                assets.Add(mimeType, name, decodedBytes);
                attachments.Add((name, mimeType, decodedBytes.Length));
            }
            return;
        }

        string text = DecodeTextBytes(decodedBytes, charset);
        if (mimeType.Equals("text/html", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(text)) htmlBodies.Add(text);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(text)) plainBodies.Add(text);
        }
    }

    private static Dictionary<string, string> SplitHeadersAndBody(
        ReadOnlySpan<byte> bytes, out ReadOnlySpan<byte> body)
    {
        int i = 0;
        int n = bytes.Length;
        int headerEnd = n;
        int bodyStart = n;

        while (i < n)
        {
            int lineStart = i;
            while (i < n && bytes[i] != (byte)'\n') i++;
            int lineEnd = i;
            if (lineEnd > lineStart && bytes[lineEnd - 1] == (byte)'\r') lineEnd--;
            if (lineEnd == lineStart)
            {
                headerEnd = lineStart;
                bodyStart = i < n ? i + 1 : n;
                break;
            }
            if (i < n) i++;
        }

        string rawHeaders = Encoding.Latin1.GetString(bytes[..headerEnd]);
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? curKey = null;
        var curVal = new StringBuilder();

        void Flush()
        {
            if (curKey is not null)
                dict[curKey] = curVal.ToString().Trim();
            curKey = null;
            curVal.Clear();
        }

        foreach (string rawLine in rawHeaders.Split('\n'))
        {
            string line = rawLine.EndsWith('\r') ? rawLine[..^1] : rawLine;
            if (line.Length == 0) continue;
            if ((line[0] == ' ' || line[0] == '\t') && curKey is not null)
            {
                curVal.Append(' ').Append(line.Trim());
                continue;
            }
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            Flush();
            curKey = line[..colon].Trim();
            curVal.Append(line[(colon + 1)..].TrimStart());
        }
        Flush();

        body = bytes[bodyStart..];
        return dict;
    }

    private static string? GetHeader(Dictionary<string, string> headers, string name) =>
        headers.TryGetValue(name, out string? v) ? v : null;

    private static string? CleanHeaderValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string decoded = DecodeRfc2047(value);
        string cleaned = Text.CleanText(decoded).Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    internal static string DecodeRfc2047(string input)
    {
        if (!input.Contains("=?", StringComparison.Ordinal)) return input;
        var sb = new StringBuilder(input.Length);
        int i = 0;
        bool lastWasEncoded = false;
        int pendingSpaceStart = -1;

        while (i < input.Length)
        {
            int start = input.IndexOf("=?", i, StringComparison.Ordinal);
            if (start < 0)
            {
                sb.Append(input, i, input.Length - i);
                break;
            }
            if (start > i)
            {
                string between = input[i..start];
                if (lastWasEncoded && string.IsNullOrWhiteSpace(between))
                {
                    pendingSpaceStart = i;
                }
                else
                {
                    sb.Append(between);
                    pendingSpaceStart = -1;
                }
            }

            int q1 = input.IndexOf('?', start + 2);
            if (q1 < 0) { sb.Append(input, start, input.Length - start); break; }
            int q2 = input.IndexOf('?', q1 + 1);
            if (q2 < 0) { sb.Append(input, start, input.Length - start); break; }
            int end = input.IndexOf("?=", q2 + 1, StringComparison.Ordinal);
            if (end < 0) { sb.Append(input, start, input.Length - start); break; }

            string charset = input[(start + 2)..q1];
            string encType = input[(q1 + 1)..q2];
            string payload = input[(q2 + 1)..end];

            byte[]? raw = null;
            if (encType.Equals("B", StringComparison.OrdinalIgnoreCase))
            {
                raw = DecodeBase64Lenient(payload.AsSpan());
            }
            else if (encType.Equals("Q", StringComparison.OrdinalIgnoreCase))
            {
                raw = DecodeQuotedPrintableBytes(Encoding.ASCII.GetBytes(payload.Replace('_', ' ')));
            }

            if (raw is not null)
            {
                sb.Append(DecodeTextBytes(raw, charset));
                lastWasEncoded = true;
                pendingSpaceStart = -1;
            }
            else
            {
                if (pendingSpaceStart >= 0) sb.Append(input, pendingSpaceStart, start - pendingSpaceStart);
                sb.Append(input, start, end + 2 - start);
                lastWasEncoded = false;
            }
            i = end + 2;
        }
        return sb.ToString();
    }

    private static List<ReadOnlyMemory<byte>> SplitMultipart(ReadOnlySpan<byte> body, string boundary)
    {
        byte[] boundaryBytes = Encoding.ASCII.GetBytes("--" + boundary);
        var parts = new List<ReadOnlyMemory<byte>>();
        byte[] arr = body.ToArray();
        int searchFrom = 0;

        int firstIdx = arr.AsSpan().IndexOf(boundaryBytes);
        if (firstIdx < 0) return parts;
        searchFrom = firstIdx + boundaryBytes.Length;

        while (searchFrom < arr.Length)
        {
            if (arr.AsSpan(searchFrom).StartsWith("--"u8)) break;
            if (searchFrom < arr.Length && arr[searchFrom] == (byte)'\r') searchFrom++;
            if (searchFrom < arr.Length && arr[searchFrom] == (byte)'\n') searchFrom++;

            int nextIdx = arr.AsSpan(searchFrom).IndexOf(boundaryBytes);
            int partEnd = nextIdx < 0 ? arr.Length : searchFrom + nextIdx;
            // Trim trailing CRLF / LF immediately preceding the next boundary delimiter.
            if (nextIdx >= 0)
            {
                if (partEnd > searchFrom && arr[partEnd - 1] == (byte)'\n') partEnd--;
                if (partEnd > searchFrom && arr[partEnd - 1] == (byte)'\r') partEnd--;
            }
            if (partEnd > searchFrom)
            {
                parts.Add(arr.AsMemory(searchFrom, partEnd - searchFrom));
            }
            if (nextIdx < 0) break;
            searchFrom = searchFrom + nextIdx + boundaryBytes.Length;
        }
        return parts;
    }

    private static byte[] DecodeTransferEncoding(ReadOnlySpan<byte> input, string cte) => cte switch
    {
        "base64" => DecodeBase64Lenient(Encoding.ASCII.GetString(input).AsSpan()),
        "quoted-printable" => DecodeQuotedPrintableBytes(input),
        _ => input.ToArray(),
    };

    private static byte[] DecodeBase64Lenient(ReadOnlySpan<char> chars)
    {
        var clean = new StringBuilder(chars.Length);
        foreach (char c in chars)
        {
            if (!char.IsWhiteSpace(c)) clean.Append(c);
        }
        while (clean.Length % 4 != 0) clean.Append('=');
        try { return Convert.FromBase64String(clean.ToString()); }
        catch (FormatException) { return Encoding.UTF8.GetBytes(chars.ToString()); }
    }

    private static byte[] DecodeQuotedPrintableBytes(ReadOnlySpan<byte> input)
    {
        var ms = new MemoryStream(input.Length);
        for (int i = 0; i < input.Length; i++)
        {
            byte b = input[i];
            if (b != (byte)'=')
            {
                ms.WriteByte(b);
                continue;
            }
            if (i + 1 < input.Length && input[i + 1] == (byte)'\r')
            {
                i += (i + 2 < input.Length && input[i + 2] == (byte)'\n') ? 2 : 1;
                continue;
            }
            if (i + 1 < input.Length && input[i + 1] == (byte)'\n')
            {
                i++;
                continue;
            }
            if (i + 2 < input.Length &&
                TryHex(input[i + 1], out int hi) &&
                TryHex(input[i + 2], out int lo))
            {
                ms.WriteByte((byte)((hi << 4) | lo));
                i += 2;
                continue;
            }
            ms.WriteByte(b);
        }
        return ms.ToArray();
    }

    private static bool TryHex(byte b, out int val)
    {
        val = b switch
        {
            >= (byte)'0' and <= (byte)'9' => b - '0',
            >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
            >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
            _ => -1,
        };
        return val >= 0;
    }

    private static string DecodeTextBytes(byte[] bytes, string? charset)
    {
        if (!string.IsNullOrWhiteSpace(charset))
        {
            string cs = charset.Trim().Trim('"', '\'');
            if (!cs.Equals("utf-8", StringComparison.OrdinalIgnoreCase) &&
                !cs.Equals("utf8", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    CodePages.EnsureRegistered();
                    return Encoding.GetEncoding(cs).GetString(bytes);
                }
                catch (Exception e) when (e is ArgumentException or NotSupportedException)
                {
                    // Unknown charset name: fall through to strict UTF-8 / Win1252.
                }
            }
        }
        return Csv.CsvParser.Decode(bytes);
    }

    private static void ParseContentType(
        string raw, out string mimeType, out string? charset, out string? boundary, out string? name)
    {
        charset = null;
        boundary = null;
        name = null;
        var segs = SplitHeaderParams(raw);
        mimeType = segs.Count > 0 && segs[0].Trim().Length > 0 ? segs[0].Trim().ToLowerInvariant() : "text/plain";
        for (int i = 1; i < segs.Count; i++)
        {
            int eq = segs[i].IndexOf('=');
            if (eq <= 0) continue;
            string k = segs[i][..eq].Trim().ToLowerInvariant();
            string v = Unquote(segs[i][(eq + 1)..].Trim());
            if (k == "charset") charset = v;
            else if (k == "boundary") boundary = v;
            else if (k == "name") name = v;
        }
    }

    private static void ParseDisposition(string? raw, out bool isAttachment, out string? filename)
    {
        isAttachment = false;
        filename = null;
        if (string.IsNullOrWhiteSpace(raw)) return;
        var segs = SplitHeaderParams(raw);
        if (segs.Count > 0 && segs[0].Trim().Equals("attachment", StringComparison.OrdinalIgnoreCase))
            isAttachment = true;
        for (int i = 1; i < segs.Count; i++)
        {
            int eq = segs[i].IndexOf('=');
            if (eq <= 0) continue;
            string k = segs[i][..eq].Trim().ToLowerInvariant();
            string v = Unquote(segs[i][(eq + 1)..].Trim());
            if (k is "filename" or "filename*") filename = v;
        }
    }

    private static List<string> SplitHeaderParams(string raw)
    {
        var parts = new List<string>();
        bool inQuotes = false;
        int start = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '"' && (i == 0 || raw[i - 1] != '\\')) inQuotes = !inQuotes;
            else if (c == ';' && !inQuotes)
            {
                parts.Add(raw[start..i]);
                start = i + 1;
            }
        }
        parts.Add(raw[start..]);
        return parts;
    }

    private static string Unquote(string s)
    {
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') return s[1..^1];
        return s;
    }
}

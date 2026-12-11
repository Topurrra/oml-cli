namespace OmlDoc.Formats.Docx;

internal static partial class DocxFast
{
    private static bool TrySplitBody(
        byte[] mainBytes,
        out byte[] prefix,
        out byte[] suffix,
        out List<(int Start, int End)> slices,
        out bool allowDirectUtf8)
    {
        prefix = [];
        suffix = [];
        slices = [];
        allowDirectUtf8 = false;

        ReadOnlySpan<byte> span = mainBytes;
        if (span.IndexOf((byte)0) >= 0 || span.IndexOf("<!"u8) >= 0) return false;

        int pos = 0;
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF) pos = 3;
        pos = SkipWs(span, pos);

        if (pos + 5 <= span.Length && span[pos] == (byte)'<' && span[pos + 1] == (byte)'?')
        {
            int piClose = span[(pos + 2)..].IndexOf("?>"u8);
            if (piClose < 0) return false;
            var pi = span.Slice(pos, piClose + 4);
            if (pi.IndexOf("encoding"u8) >= 0 &&
                pi.IndexOf("utf-8"u8) < 0 &&
                pi.IndexOf("UTF-8"u8) < 0)
            {
                return false;
            }
            pos = SkipWs(span, pos + piClose + 4);
        }

        if (!MatchesOpenTag(span, pos, "w:document"u8, out int docEnd, out bool docSelfClose) || docSelfClose)
            return false;
        pos = SkipWs(span, docEnd);

        if (!MatchesOpenTag(span, pos, "w:body"u8, out int bodyStart, out bool bodySelfClose) || bodySelfClose)
            return false;

        var headerSlice = span[..bodyStart];
        bool hasWNs =
            headerSlice.IndexOf("xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\""u8) >= 0 ||
            headerSlice.IndexOf("xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'"u8) >= 0;
        bool hasRNsorNoR =
            headerSlice.IndexOf("xmlns:r="u8) < 0 ||
            headerSlice.IndexOf(
                "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\""u8) >= 0 ||
            headerSlice.IndexOf(
                "xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships'"u8) >= 0;
        allowDirectUtf8 = hasWNs && hasRNsorNoR;

        var splitPoints = new List<int>(256);
        int depth = 0;
        int i = bodyStart;
        int bodyEnd = -1;

        while (i < span.Length)
        {
            int ltRel = span[i..].IndexOf((byte)'<');
            if (ltRel < 0) return false;
            int tagStart = i + ltRel;
            if (tagStart + 1 >= span.Length) return false;

            byte next = span[tagStart + 1];
            if (next == (byte)'?')
            {
                int piClose = span[(tagStart + 2)..].IndexOf("?>"u8);
                if (piClose < 0) return false;
                i = tagStart + 2 + piClose + 2;
                continue;
            }

            bool isClose = next == (byte)'/';
            int j = tagStart + (isClose ? 2 : 1);
            byte quote = 0;
            while (j < span.Length)
            {
                byte ch = span[j++];
                if (quote != 0)
                {
                    if (ch == quote) quote = 0;
                }
                else if (ch is (byte)'"' or (byte)'\'')
                {
                    quote = ch;
                }
                else if (ch == (byte)'>')
                {
                    break;
                }
            }
            if (j > span.Length || span[j - 1] != (byte)'>' || quote != 0) return false;

            if (isClose)
            {
                depth--;
                if (depth < 0)
                {
                    var closeName = TrimAscii(span[(tagStart + 2)..(j - 1)]);
                    if (!closeName.SequenceEqual("w:body"u8)) return false;
                    bodyEnd = tagStart;
                    int afterBody = SkipWs(span, j);
                    if (!MatchesCloseTag(span, afterBody, "w:document"u8, out int afterDoc)) return false;
                    if (SkipWs(span, afterDoc) != span.Length) return false;
                    depth = 0;
                    break;
                }
                if (depth == 0) splitPoints.Add(j);
            }
            else
            {
                bool selfClose = j - 2 > tagStart && span[j - 2] == (byte)'/';
                if (!selfClose) depth++;
                else if (depth == 0) splitPoints.Add(j);
            }
            i = j;
        }

        if (bodyEnd < 0 || depth != 0 || splitPoints.Count < 2) return false;

        int bodyLen = bodyEnd - bodyStart;
        if (bodyLen < MinChunkSize * 2) return false;

        int targetChunks = Math.Clamp(Environment.ProcessorCount * 2, 2, 16);
        int targetStep = Math.Max(bodyLen / targetChunks, MinChunkSize);

        int chunkStart = bodyStart;
        for (int p = 0; p < splitPoints.Count; p++)
        {
            int pt = splitPoints[p];
            if (pt - chunkStart >= targetStep && bodyEnd - pt >= MinChunkSize / 2)
            {
                slices.Add((chunkStart, pt));
                chunkStart = pt;
            }
        }
        if (chunkStart < bodyEnd) slices.Add((chunkStart, bodyEnd));
        if (slices.Count < 2) return false;

        prefix = mainBytes[..bodyStart];
        suffix = "</w:body></w:document>"u8.ToArray();
        return true;
    }

    private static int SkipWs(ReadOnlySpan<byte> span, int pos)
    {
        while (pos < span.Length && span[pos] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') pos++;
        return pos;
    }

    private static ReadOnlySpan<byte> TrimAscii(ReadOnlySpan<byte> s)
    {
        int a = 0;
        int b = s.Length;
        while (a < b && s[a] <= (byte)' ') a++;
        while (b > a && s[b - 1] <= (byte)' ') b--;
        return s[a..b];
    }

    private static bool MatchesOpenTag(
        ReadOnlySpan<byte> span, int pos, ReadOnlySpan<byte> tagName, out int endPos, out bool selfClose)
    {
        endPos = 0;
        selfClose = false;
        if (pos >= span.Length || span[pos] != (byte)'<') return false;
        int nameStart = pos + 1;
        if (nameStart + tagName.Length >= span.Length) return false;
        if (!span.Slice(nameStart, tagName.Length).SequenceEqual(tagName)) return false;
        byte afterName = span[nameStart + tagName.Length];
        if (afterName is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'>' or (byte)'/'))
            return false;

        int j = nameStart + tagName.Length;
        byte quote = 0;
        while (j < span.Length)
        {
            byte ch = span[j++];
            if (quote != 0)
            {
                if (ch == quote) quote = 0;
            }
            else if (ch is (byte)'"' or (byte)'\'')
            {
                quote = ch;
            }
            else if (ch == (byte)'>')
            {
                endPos = j;
                selfClose = j - 2 > pos && span[j - 2] == (byte)'/';
                return true;
            }
        }
        return false;
    }

    private static bool MatchesCloseTag(ReadOnlySpan<byte> span, int pos, ReadOnlySpan<byte> tagName, out int endPos)
    {
        endPos = 0;
        if (pos + 2 >= span.Length || span[pos] != (byte)'<' || span[pos + 1] != (byte)'/') return false;
        int j = pos + 2;
        while (j < span.Length && span[j] != (byte)'>') j++;
        if (j >= span.Length) return false;
        if (!TrimAscii(span[(pos + 2)..j]).SequenceEqual(tagName)) return false;
        endPos = j + 1;
        return true;
    }
}

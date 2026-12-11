using System.Buffers;
using System.Text;
using OmlDoc.Package;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Sheet;

/// Streaming UTF-8 XML + chunked-parallel reader and direct Markdown fast path
/// for SpreadsheetML (.xlsx / .xlsm). Any malformed XML, unsupported encoding,
/// or edge case cleanly returns false so the DOM parser handles recovery verbatim.
internal static partial class XlsxFast
{
    private const int ChunkByteThreshold = 128 * 1024;
    private const int ParallelRowRenderThreshold = 4000;
    private const int RenderChunkRows = 2048;

    private static readonly SearchValues<byte> EscOrAngle = SearchValues.Create((byte)'<', (byte)'&');
    private static readonly SearchValues<byte> wsBytesSet =
        SearchValues.Create((byte)' ', (byte)'\t', (byte)'\r', (byte)'\n');

    internal readonly record struct CellEntry(uint Col, string Text);

    internal sealed class FastRow
    {
        public uint RowIndex;
        public bool Hidden;
        public List<CellEntry> Cells = new(8);
        public uint MaxCol;
    }

    internal sealed class SheetParseResult
    {
        public List<FastRow> Rows = [];
        public List<(uint Min, uint Max)> HiddenCols = [];
        public List<(uint R1, uint C1, uint R2, uint C2)> Merges = [];
        public bool HasHiddenRows;
        public bool HasWhitespaceOnlyCells;
        public bool AscendingUniqueCoords = true;
        public uint MinRow = uint.MaxValue;
        public uint MaxRow;
        public uint MinCol = uint.MaxValue;
        public uint MaxCol;
    }

    /// Parse sharedStrings.xml from UTF-8 bytes without allocating DOM nodes.
    public static bool TryReadSharedStrings(byte[] bytes, out List<string> shared)
    {
        shared = [];
        if (!IsPlainUtf8Xml(bytes, out int pos)) return false;

        ReadOnlySpan<byte> span = bytes;
        int n = span.Length;
        int nodes = 0;
        int depth = 0;
        var tagStack = new List<string>(16);

        bool inSst = false;
        bool inSi = false;
        bool inR = false;
        bool inRPh = false;
        bool inT = false;
        StringBuilder? siText = null;
        int siDepth = -1;
        int rDepth = -1;
        int rPhDepth = -1;
        int tDepth = -1;

        while (pos < n)
        {
            if (span[pos] != (byte)'<')
            {
                int relLt = span[pos..].IndexOf((byte)'<');
                int end = relLt < 0 ? n : pos + relLt;
                ReadOnlySpan<byte> textSpan = span.Slice(pos, end - pos);
                if (!CountTextNodes(textSpan, ref nodes, out string decoded, inSi && inT && !inRPh))
                    return false;
                if (inSi && inT && !inRPh && decoded.Length > 0)
                {
                    siText ??= new StringBuilder();
                    siText.Append(decoded);
                }
                pos = end;
                continue;
            }

            if (pos + 1 < n && span[pos + 1] == (byte)'?')
            {
                int relEnd = span[(pos + 2)..].IndexOf("?>"u8);
                pos = relEnd < 0 ? n : pos + 2 + relEnd + 2;
                continue;
            }
            if (pos + 3 < n && span[pos + 1] == (byte)'!' && span[pos + 2] == (byte)'-' && span[pos + 3] == (byte)'-')
            {
                int relEnd = span[(pos + 4)..].IndexOf("-->"u8);
                pos = relEnd < 0 ? n : pos + 4 + relEnd + 3;
                continue;
            }
            if (pos + 1 < n && span[pos + 1] == (byte)'!') return false;

            if (pos + 1 < n && span[pos + 1] == (byte)'/')
            {
                pos += 2;
                int nameStart = pos;
                while (pos < n && !IsXmlWs(span[pos]) && span[pos] != (byte)'>') pos++;
                ReadOnlySpan<byte> closeName = LocalByteName(span.Slice(nameStart, pos - nameStart));
                while (pos < n && span[pos] != (byte)'>') pos++;
                if (pos >= n) return false;
                pos++;
                if (tagStack.Count == 0) return false;
                string expected = tagStack[^1];
                tagStack.RemoveAt(tagStack.Count - 1);
                depth--;
                if (!AsciiEquals(closeName, expected)) return false;

                if (inT && depth < tDepth) { inT = false; tDepth = -1; }
                if (inRPh && depth < rPhDepth) { inRPh = false; rPhDepth = -1; }
                if (inR && depth < rDepth) { inR = false; rDepth = -1; }
                if (inSi && depth < siDepth)
                {
                    shared.Add(siText is { Length: > 0 } ? Text.CleanText(siText.ToString()) : "");
                    siText?.Clear();
                    inSi = false;
                    siDepth = -1;
                }
                if (inSst && depth == 0) inSst = false;
                continue;
            }

            // Start or self-closing tag
            pos++;
            int tStart = pos;
            while (pos < n && !IsXmlWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
            ReadOnlySpan<byte> rawName = span.Slice(tStart, pos - tStart);
            if (rawName.IsEmpty) return false;
            ReadOnlySpan<byte> local = LocalByteName(rawName);

            bool selfClosing = false;
            if (!SkipAttributes(span, ref pos, ref selfClosing)) return false;

            if (!selfClosing && depth >= Limits.MaxXmlDepth)
                throw ConvertException.ResourceLimit("max_xml_depth", $"element nesting exceeds {Limits.MaxXmlDepth}");
            BumpNodes(ref nodes);

            if (!selfClosing)
            {
                string pushed = ClassifySsTag(local);
                tagStack.Add(pushed);
                depth++;

                if (!inSst && AsciiEquals(local, "sst")) inSst = true;
                else if (inSst && !inSi && AsciiEquals(local, "si")) { inSi = true; siDepth = depth; siText?.Clear(); }
                else if (inSi)
                {
                    if (!inRPh && depth == siDepth + 1 && AsciiEquals(local, "t")) { inT = true; tDepth = depth; }
                    else if (!inRPh && depth == siDepth + 1 && AsciiEquals(local, "r")) { inR = true; rDepth = depth; }
                    else if (inR && !inRPh && depth == rDepth + 1 && AsciiEquals(local, "t"))
                    {
                        inT = true;
                        tDepth = depth;
                    }
                    else if (AsciiEquals(local, "rPh")) { inRPh = true; rPhDepth = depth; }
                }
            }
            else if (inSst && !inSi && AsciiEquals(local, "si"))
            {
                shared.Add("");
            }
        }

        return depth == 0;
    }

    private static string ClassifySsTag(ReadOnlySpan<byte> local) => local switch
    {
        _ when AsciiEquals(local, "sst") => "sst",
        _ when AsciiEquals(local, "si") => "si",
        _ when AsciiEquals(local, "t") => "t",
        _ when AsciiEquals(local, "r") => "r",
        _ when AsciiEquals(local, "rPh") => "rPh",
        _ => Encoding.UTF8.GetString(local),
    };

    /// Parse a worksheet's UTF-8 XML into SheetParseResult without DOM allocations.
    public static bool TryReadWorksheet(
        byte[] bytes,
        List<string> shared,
        Xlsx.Styles styles,
        bool date1904,
        out SheetParseResult result)
    {
        result = new SheetParseResult();
        if (!IsPlainUtf8Xml(bytes, out int pos)) return false;

        ReadOnlySpan<byte> span = bytes;
        int n = span.Length;
        int outerNodes = 0;
        int depth = 0;
        var tagStack = new List<string>(16);

        bool inWorksheet = false;
        bool inCols = false;
        bool inMergeCells = false;
        int wsDepth = -1;
        int colsDepth = -1;
        int mergeDepth = -1;
        int sheetDataStart = -1;
        int sheetDataEnd = -1;
        int sheetDataCount = 0;

        while (pos < n)
        {
            if (span[pos] != (byte)'<')
            {
                int relLt = span[pos..].IndexOf((byte)'<');
                int end = relLt < 0 ? n : pos + relLt;
                if (!CountTextNodes(span.Slice(pos, end - pos), ref outerNodes, out _, decode: false))
                    return false;
                pos = end;
                continue;
            }

            if (pos + 1 < n && span[pos + 1] == (byte)'?')
            {
                int relEnd = span[(pos + 2)..].IndexOf("?>"u8);
                pos = relEnd < 0 ? n : pos + 2 + relEnd + 2;
                continue;
            }
            if (pos + 3 < n && span[pos + 1] == (byte)'!' && span[pos + 2] == (byte)'-' && span[pos + 3] == (byte)'-')
            {
                int relEnd = span[(pos + 4)..].IndexOf("-->"u8);
                pos = relEnd < 0 ? n : pos + 4 + relEnd + 3;
                continue;
            }
            if (pos + 1 < n && span[pos + 1] == (byte)'!') return false;

            if (pos + 1 < n && span[pos + 1] == (byte)'/')
            {
                pos += 2;
                int nameStart = pos;
                while (pos < n && !IsXmlWs(span[pos]) && span[pos] != (byte)'>') pos++;
                ReadOnlySpan<byte> closeName = LocalByteName(span.Slice(nameStart, pos - nameStart));
                while (pos < n && span[pos] != (byte)'>') pos++;
                if (pos >= n) return false;
                pos++;
                if (tagStack.Count == 0) return false;
                string expected = tagStack[^1];
                tagStack.RemoveAt(tagStack.Count - 1);
                depth--;
                if (!AsciiEquals(closeName, expected)) return false;

                if (inCols && depth < colsDepth) { inCols = false; colsDepth = -1; }
                if (inMergeCells && depth < mergeDepth) { inMergeCells = false; mergeDepth = -1; }
                if (inWorksheet && depth < wsDepth) { inWorksheet = false; wsDepth = -1; }
                continue;
            }

            pos++;
            int tStart = pos;
            while (pos < n && !IsXmlWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
            ReadOnlySpan<byte> rawName = span.Slice(tStart, pos - tStart);
            if (rawName.IsEmpty) return false;
            ReadOnlySpan<byte> local = LocalByteName(rawName);

            bool selfClosing = false;
            if (inWorksheet && AsciiEquals(local, "sheetData") && depth == wsDepth)
            {
                if (!SkipAttributes(span, ref pos, ref selfClosing)) return false;
                BumpNodes(ref outerNodes);
                if (selfClosing) continue;
                sheetDataCount++;
                if (sheetDataCount > 1) return false;

                sheetDataStart = pos;
                int relClose = span[pos..].IndexOf("</"u8);
                int searchPos = pos;
                int closeTagStart = -1;
                while (relClose >= 0)
                {
                    int abs = searchPos + relClose;
                    ReadOnlySpan<byte> afterSlash = span[(abs + 2)..];
                    int closeNameEnd = 0;
                    while (closeNameEnd < afterSlash.Length && !IsXmlWs(afterSlash[closeNameEnd])
                        && afterSlash[closeNameEnd] != (byte)'>')
                        closeNameEnd++;
                    ReadOnlySpan<byte> candLocal = LocalByteName(afterSlash[..closeNameEnd]);
                    if (AsciiEquals(candLocal, "sheetData"))
                    {
                        closeTagStart = abs;
                        int gt = abs + 2 + closeNameEnd;
                        while (gt < n && span[gt] != (byte)'>') gt++;
                        if (gt >= n) return false;
                        pos = gt + 1;
                        break;
                    }
                    searchPos = abs + 2;
                    relClose = span[searchPos..].IndexOf("</"u8);
                }
                if (closeTagStart < 0) return false;
                sheetDataEnd = closeTagStart;
                continue;
            }
            else if (inCols && AsciiEquals(local, "col"))
            {
                bool hidden = false;
                uint? min = null, max = null;
                if (!ParseColAttrs(span, ref pos, ref selfClosing, ref hidden, ref min, ref max)) return false;
                if (hidden && min is { } lo && max is { } hi && lo <= hi)
                    result.HiddenCols.Add((lo, Math.Min(hi, Xlsx.MaxCols - 1)));
            }
            else if (inMergeCells && AsciiEquals(local, "mergeCell"))
            {
                string? mRef = null;
                if (!ParseSingleAttr(span, ref pos, ref selfClosing, "ref"u8, out mRef)) return false;
                if (mRef is null || Xlsx.ParseRegion(mRef) is not { } region)
                    Log.Debug("skipping unparseable merge reference");
                else if (region.R1 != region.R2 || region.C1 != region.C2)
                    result.Merges.Add(region);
            }
            else
            {
                if (!SkipAttributes(span, ref pos, ref selfClosing)) return false;
            }

            if (!selfClosing && depth >= Limits.MaxXmlDepth)
                throw ConvertException.ResourceLimit("max_xml_depth", $"element nesting exceeds {Limits.MaxXmlDepth}");
            BumpNodes(ref outerNodes);

            if (!selfClosing)
            {
                string nameStr = Encoding.UTF8.GetString(local);
                tagStack.Add(nameStr);
                depth++;
                if (!inWorksheet && AsciiEquals(local, "worksheet")) { inWorksheet = true; wsDepth = depth; }
                else if (inWorksheet && depth == wsDepth + 1)
                {
                    if (AsciiEquals(local, "cols")) { inCols = true; colsDepth = depth; }
                    else if (AsciiEquals(local, "mergeCells")) { inMergeCells = true; mergeDepth = depth; }
                }
            }
        }

        if (depth != 0) return false;
        if (sheetDataStart < 0) return true; // empty worksheet without sheetData

        ReadOnlySpan<byte> sdSpan = span.Slice(sheetDataStart, sheetDataEnd - sheetDataStart);
        int sdLen = sdSpan.Length;
        bool useParallel = sdLen >= ChunkByteThreshold && ParallelContext.Depth == 0;

        if (!useParallel)
        {
            var r = ParseSheetDataChunk(
                bytes, sheetDataStart, sheetDataEnd, shared, styles, date1904, startNextRow: 0, startNodes: outerNodes);
            if (!r.Ok) return false;
            FinalizeSheetRows(result, [r]);
            return true;
        }

        List<(int Start, int End)> chunks = PartitionRowChunks(bytes, sheetDataStart, sheetDataEnd);
        int k = chunks.Count;
        var chunkResults = new ChunkParseOutput[k];
        Parallel.For(0, k, idx =>
        {
            chunkResults[idx] = ParseSheetDataChunk(
                bytes, chunks[idx].Start, chunks[idx].End,
                shared, styles, date1904, startNextRow: 0, startNodes: 0);
        });

        int totalNodes = outerNodes;
        bool needSeqFallback = false;
        for (int idx = 0; idx < k; idx++)
        {
            if (!chunkResults[idx].Ok) return false;
            totalNodes += chunkResults[idx].Nodes;
            if (totalNodes > Limits.MaxStreamNodes)
                throw ConvertException.ResourceLimit(
                    "max_xml_nodes", $"part exceeds {Limits.MaxStreamNodes} xml nodes");
            if (idx > 0 && chunkResults[idx].SawOmittedRowAttr) needSeqFallback = true;
        }

        if (needSeqFallback)
        {
            var seq = ParseSheetDataChunk(
                bytes, sheetDataStart, sheetDataEnd, shared, styles, date1904, startNextRow: 0, startNodes: outerNodes);
            if (!seq.Ok) return false;
            FinalizeSheetRows(result, [seq]);
            return true;
        }

        FinalizeSheetRows(result, chunkResults);
        return true;
    }

    private struct ChunkParseOutput
    {
        public bool Ok;
        public int Nodes;
        public bool SawOmittedRowAttr;
        public bool HasHiddenRows;
        public bool HasWhitespaceOnlyCells;
        public List<FastRow> Rows;
    }
}

using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Unicode;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Render.Markdown;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Sheet;

/// Streaming UTF-8 XML + chunked-parallel reader and direct Markdown fast path
/// for SpreadsheetML (.xlsx / .xlsm). Any malformed XML, unsupported encoding,
/// or edge case cleanly returns false so the DOM parser handles recovery verbatim.
internal static class XlsxFast
{
    private const int ChunkByteThreshold = 128 * 1024;
    private const int ParallelRowRenderThreshold = 4000;
    private const int RenderChunkRows = 2048;

    private static readonly SearchValues<byte> EscOrAngle = SearchValues.Create((byte)'<', (byte)'&');
    private static readonly SearchValues<byte> wsBytesSet = SearchValues.Create((byte)' ', (byte)'\t', (byte)'\r', (byte)'\n');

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
                    else if (inR && !inRPh && depth == rDepth + 1 && AsciiEquals(local, "t")) { inT = true; tDepth = depth; }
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
                    while (closeNameEnd < afterSlash.Length && !IsXmlWs(afterSlash[closeNameEnd]) && afterSlash[closeNameEnd] != (byte)'>')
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
            var r = ParseSheetDataChunk(bytes, sheetDataStart, sheetDataEnd, shared, styles, date1904, startNextRow: 0, startNodes: outerNodes);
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
                throw ConvertException.ResourceLimit("max_xml_nodes", $"part exceeds {Limits.MaxStreamNodes} xml nodes");
            if (idx > 0 && chunkResults[idx].SawOmittedRowAttr) needSeqFallback = true;
        }

        if (needSeqFallback)
        {
            var seq = ParseSheetDataChunk(bytes, sheetDataStart, sheetDataEnd, shared, styles, date1904, startNextRow: 0, startNodes: outerNodes);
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

    private static List<(int Start, int End)> PartitionRowChunks(byte[] bytes, int start, int end)
    {
        ReadOnlySpan<byte> span = bytes;
        int len = end - start;
        int maxChunks = Math.Clamp(Environment.ProcessorCount, 2, 16);
        int targetBytes = Math.Max(ChunkByteThreshold, (len + maxChunks - 1) / maxChunks);
        var chunks = new List<(int, int)>(maxChunks + 1);
        int cur = start;
        int nextCut = start + targetBytes;

        while (nextCut < end)
        {
            // Snap forward to </row> (or prefixed </x:row>)
            int search = nextCut;
            int cut = -1;
            while (search < end)
            {
                int rel = span.Slice(search, end - search).IndexOf("</"u8);
                if (rel < 0) break;
                int abs = search + rel;
                int nameStart = abs + 2;
                int nameEnd = nameStart;
                while (nameEnd < end && !IsXmlWs(span[nameEnd]) && span[nameEnd] != (byte)'>') nameEnd++;
                ReadOnlySpan<byte> local = LocalByteName(span.Slice(nameStart, nameEnd - nameStart));
                int gt = nameEnd;
                while (gt < end && span[gt] != (byte)'>') gt++;
                if (gt < end && AsciiEquals(local, "row"))
                {
                    cut = gt + 1;
                    break;
                }
                search = abs + 2;
            }
            if (cut < 0 || cut >= end) break;
            chunks.Add((cur, cut));
            cur = cut;
            nextCut = cur + targetBytes;
        }
        if (cur < end) chunks.Add((cur, end));
        return chunks;
    }

    private static ChunkParseOutput ParseSheetDataChunk(
        byte[] bytes,
        int start,
        int end,
        List<string> shared,
        Xlsx.Styles styles,
        bool date1904,
        uint startNextRow,
        int startNodes)
    {
        var output = new ChunkParseOutput { Rows = new List<FastRow>(256), Nodes = startNodes };
        ReadOnlySpan<byte> span = bytes;
        int pos = start;
        uint nextRow = startNextRow;

        var inlineRichSb = new StringBuilder(64);

        while (pos < end)
        {
            if (span[pos] != (byte)'<')
            {
                int relLt = span.Slice(pos, end - pos).IndexOf((byte)'<');
                int tEnd = relLt < 0 ? end : pos + relLt;
                if (!CountTextNodes(span.Slice(pos, tEnd - pos), ref output.Nodes, out _, decode: false))
                    return default;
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
            if (pos + 1 < end && span[pos + 1] == (byte)'!') return default;
            if (pos + 1 < end && span[pos + 1] == (byte)'/') return default; // unexpected close tag at sheetData level

            // Must be <row ...> or ignored sibling
            pos++;
            int nameStart = pos;
            while (pos < end && !IsXmlWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
            ReadOnlySpan<byte> rowLocal = LocalByteName(span.Slice(nameStart, pos - nameStart));
            if (rowLocal.IsEmpty) return default;

            if (!AsciiEquals(rowLocal, "row"))
            {
                bool sc = false;
                if (!SkipAttributesBounds(span, end, ref pos, ref sc)) return default;
                BumpNodes(ref output.Nodes);
                if (!sc && !SkipElementBody(span, end, rowLocal, ref pos, ref output.Nodes)) return default;
                continue;
            }

            uint? rAttr = null;
            bool rowHidden = false;
            bool rowSelfClosing = false;
            if (!ParseRowAttrs(span, end, ref pos, ref rowSelfClosing, ref rAttr, ref rowHidden)) return default;
            BumpNodes(ref output.Nodes);

            if (rAttr is null) output.SawOmittedRowAttr = true;
            uint rIdx = rAttr ?? nextRow;
            bool validRow = rIdx < Xlsx.MaxRows;
            if (validRow)
            {
                nextRow = rIdx + 1;
                if (rowHidden) output.HasHiddenRows = true;
            }

            if (rowSelfClosing)
            {
                if (validRow && rowHidden)
                {
                    var hr = new FastRow { RowIndex = rIdx, Hidden = true };
                    output.Rows.Add(hr);
                }
                continue;
            }

            FastRow? fastRow = validRow && (rowHidden || true) ? new FastRow { RowIndex = rIdx, Hidden = rowHidden } : null;
            uint nextCol = 0;

            // Parse children of <row> until </row>
            while (pos < end)
            {
                if (span[pos] != (byte)'<')
                {
                    int relLt = span.Slice(pos, end - pos).IndexOf((byte)'<');
                    int tEnd = relLt < 0 ? end : pos + relLt;
                    if (!CountTextNodes(span.Slice(pos, tEnd - pos), ref output.Nodes, out _, decode: false))
                        return default;
                    pos = tEnd;
                    continue;
                }
                if (pos + 1 < end && span[pos + 1] == (byte)'/')
                {
                    pos += 2;
                    int cNameStart = pos;
                    while (pos < end && !IsXmlWs(span[pos]) && span[pos] != (byte)'>') pos++;
                    ReadOnlySpan<byte> cLocal = LocalByteName(span.Slice(cNameStart, pos - cNameStart));
                    while (pos < end && span[pos] != (byte)'>') pos++;
                    if (pos >= end || !AsciiEquals(cLocal, "row")) return default;
                    pos++;
                    break;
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
                if (pos + 1 < end && span[pos + 1] == (byte)'!') return default;

                pos++;
                int cellTagStart = pos;
                while (pos < end && !IsXmlWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
                ReadOnlySpan<byte> cellTagLocal = LocalByteName(span.Slice(cellTagStart, pos - cellTagStart));
                if (cellTagLocal.IsEmpty) return default;

                if (!AsciiEquals(cellTagLocal, "c"))
                {
                    bool sc = false;
                    if (!SkipAttributesBounds(span, end, ref pos, ref sc)) return default;
                    BumpNodes(ref output.Nodes);
                    if (!sc && !SkipElementBody(span, end, cellTagLocal, ref pos, ref output.Nodes)) return default;
                    continue;
                }

                // Parse <c r="..." s="..." t="...">
                bool cellSelfClosing = false;
                uint? cRow = null, cCol = null;
                bool hasRefAttr = false;
                ulong? styleIdx = null;
                byte cellType = (byte)'n'; // 's'=shared, 'n'=num, 'i'=inlineStr, 'b'=bool, 'r'=str, 'e'=err/date

                if (!ParseCellAttrs(span, end, ref pos, ref cellSelfClosing, ref hasRefAttr, ref cRow, ref cCol, ref styleIdx, ref cellType))
                    return default;
                BumpNodes(ref output.Nodes);

                bool coordsValid = true;
                uint targetRow = rIdx;
                uint targetCol = nextCol;
                if (hasRefAttr)
                {
                    if (cRow is null || cCol is null) coordsValid = false;
                    else { targetRow = cRow.Value; targetCol = cCol.Value; }
                }
                if (coordsValid) nextCol = targetCol + 1;
                if (!validRow && hasRefAttr) { } // original ReadSheet still advances nextCol before bounds check? Wait: ReadSheet skipped row if r >= MaxRows BEFORE cells!
                if (!validRow)
                {
                    if (!cellSelfClosing && !SkipElementBody(span, end, "c"u8, ref pos, ref output.Nodes)) return default;
                    continue;
                }

                // Consume body of <c> (find <v> and <is> text directly)
                int vStart = -1, vLen = 0;
                bool hasV = false;
                string? inlineStrVal = null;

                if (!cellSelfClosing)
                {
                    int cDepth = 1;
                    bool capturingV = false;
                    int capIsDepth = -1;
                    bool inIsR = false;
                    bool inIsRPh = false;
                    bool capturingIsT = false;
                    inlineRichSb.Clear();

                    while (pos < end && cDepth > 0)
                    {
                        if (span[pos] != (byte)'<')
                        {
                            int relLt = span.Slice(pos, end - pos).IndexOf((byte)'<');
                            int tEnd = relLt < 0 ? end : pos + relLt;
                            ReadOnlySpan<byte> tSlice = span.Slice(pos, tEnd - pos);
                            if (capturingV && cDepth == 2)
                            {
                                // Defer UTF-8 decode for <v> when simple single run without entities!
                                if (!hasV && tSlice.IndexOf((byte)'&') < 0)
                                {
                                    if (tSlice.Length > 0) BumpNodes(ref output.Nodes);
                                    vStart = pos;
                                    vLen = tEnd - pos;
                                    hasV = true;
                                }
                                else
                                {
                                    if (!CountTextNodes(tSlice, ref output.Nodes, out string dec, decode: true)) return default;
                                    if (hasV)
                                    {
                                        inlineRichSb.Clear();
                                        inlineRichSb.Append(Encoding.UTF8.GetString(span.Slice(vStart, vLen)));
                                        hasV = false;
                                    }
                                    inlineRichSb.Append(dec);
                                }
                            }
                            else if (capturingIsT && !inIsRPh)
                            {
                                if (!CountTextNodes(tSlice, ref output.Nodes, out string dec, decode: true)) return default;
                                inlineRichSb.Append(dec);
                            }
                            else
                            {
                                if (!CountTextNodes(tSlice, ref output.Nodes, out _, decode: false)) return default;
                            }
                            pos = tEnd;
                            continue;
                        }

                        if (pos + 1 < end && span[pos + 1] == (byte)'/')
                        {
                            pos += 2;
                            int clStart = pos;
                            while (pos < end && !IsXmlWs(span[pos]) && span[pos] != (byte)'>') pos++;
                            ReadOnlySpan<byte> cl = LocalByteName(span.Slice(clStart, pos - clStart));
                            while (pos < end && span[pos] != (byte)'>') pos++;
                            if (pos >= end) return default;
                            pos++;
                            cDepth--;
                            if (cDepth == 0)
                            {
                                if (!AsciiEquals(cl, "c")) return default;
                                break;
                            }
                            if (capturingV && cDepth == 1) capturingV = false;
                            if (capturingIsT && ((inIsR && cDepth == capIsDepth + 1) || (!inIsR && cDepth == capIsDepth)))
                                capturingIsT = false;
                            if (inIsR && cDepth == capIsDepth) inIsR = false;
                            if (inIsRPh && cDepth <= capIsDepth) inIsRPh = false;
                            if (capIsDepth >= 0 && cDepth < capIsDepth) capIsDepth = -1;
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
                        if (pos + 1 < end && span[pos + 1] == (byte)'!') return default;

                        pos++;
                        int chStart = pos;
                        while (pos < end && !IsXmlWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
                        ReadOnlySpan<byte> chLocal = LocalByteName(span.Slice(chStart, pos - chStart));
                        bool chSc = false;
                        if (!SkipAttributesBounds(span, end, ref pos, ref chSc)) return default;
                        if (!chSc && cDepth + 2 >= Limits.MaxXmlDepth)
                            throw ConvertException.ResourceLimit("max_xml_depth", $"element nesting exceeds {Limits.MaxXmlDepth}");
                        BumpNodes(ref output.Nodes);

                        if (!chSc)
                        {
                            cDepth++;
                            if (cDepth == 2)
                            {
                                if (!hasV && inlineRichSb.Length == 0 && AsciiEquals(chLocal, "v") && cellType != (byte)'i')
                                {
                                    capturingV = true;
                                }
                                else if (cellType == (byte)'i' && capIsDepth < 0 && AsciiEquals(chLocal, "is"))
                                {
                                    capIsDepth = 2;
                                    inlineRichSb.Clear();
                                }
                            }
                            else if (capIsDepth == 2)
                            {
                                if (cDepth == 3 && !inIsRPh)
                                {
                                    if (AsciiEquals(chLocal, "t")) capturingIsT = true;
                                    else if (AsciiEquals(chLocal, "r")) inIsR = true;
                                    else if (AsciiEquals(chLocal, "rPh")) inIsRPh = true;
                                }
                                else if (cDepth == 4 && inIsR && !inIsRPh && AsciiEquals(chLocal, "t"))
                                {
                                    capturingIsT = true;
                                }
                            }
                        }
                    }

                    if (cellType == (byte)'i')
                    {
                        inlineStrVal = inlineRichSb.Length > 0 ? inlineRichSb.ToString() : "";
                        inlineRichSb.Clear();
                    }
                    else if (!hasV && inlineRichSb.Length > 0)
                    {
                        inlineStrVal = inlineRichSb.ToString();
                        inlineRichSb.Clear();
                    }
                }

                if (!coordsValid || targetRow >= Xlsx.MaxRows || targetCol >= Xlsx.MaxCols) continue;

                NumberFormat? fmt = styles.ForCellIndex(styleIdx);
                string cellText = EvaluateCell(
                    bytes, hasV ? vStart : 0, hasV ? vLen : 0, inlineStrVal,
                    cellType, fmt, shared, date1904);

                if (cellText.Length == 0) continue;
                if (string.IsNullOrWhiteSpace(cellText)) output.HasWhitespaceOnlyCells = true;

                if (fastRow is not null && targetRow == rIdx && (fastRow.Cells.Count == 0 || targetCol > fastRow.MaxCol))
                {
                    fastRow.Cells.Add(new CellEntry(targetCol, cellText));
                    fastRow.MaxCol = targetCol;
                }
                else
                {
                    // Sparse / cross-row cell reference (c r="Z5" inside <row r="1">)
                    fastRow ??= new FastRow { RowIndex = targetRow, Hidden = rowHidden };
                    if (targetRow == fastRow.RowIndex)
                    {
                        fastRow.Cells.Add(new CellEntry(targetCol, cellText));
                        if (targetCol > fastRow.MaxCol) fastRow.MaxCol = targetCol;
                    }
                    else
                    {
                        var extraRow = new FastRow { RowIndex = targetRow };
                        extraRow.Cells.Add(new CellEntry(targetCol, cellText));
                        extraRow.MaxCol = targetCol;
                        output.Rows.Add(extraRow);
                    }
                }
            }

            if (fastRow is not null && (fastRow.Cells.Count > 0 || fastRow.Hidden))
            {
                output.Rows.Add(fastRow);
            }
        }

        output.Ok = true;
        return output;
    }

    private static string EvaluateCell(
        byte[] bytes,
        int vStart,
        int vLen,
        string? strVal,
        byte cellType,
        NumberFormat? fmt,
        List<string> shared,
        bool date1904)
    {
        switch (cellType)
        {
            case (byte)'s':
            {
                if (strVal is null && vLen > 0)
                {
                    ReadOnlySpan<byte> v = TrimAsciiWs(bytes.AsSpan(vStart, vLen));
                    if (v.Length > 0 && v[0] == (byte)'+') v = v[1..];
                    if (Utf8Parser.TryParse(v, out ulong idx, out int consumed) && consumed == v.Length)
                    {
                        if (idx < (ulong)shared.Count) return Xlsx.FormatAsText(fmt, shared[(int)idx]);
                        Log.Debug($"shared string index {PathResolver.DebugQuote(Encoding.UTF8.GetString(v))} out of range");
                        return "";
                    }
                }
                string s = strVal ?? (vLen > 0 ? Encoding.UTF8.GetString(bytes, vStart, vLen) : "");
                if (TryParseUlong(s.Trim(), out ulong si) && si < (ulong)shared.Count)
                    return Xlsx.FormatAsText(fmt, shared[(int)si]);
                Log.Debug($"shared string index {PathResolver.DebugQuote(s)} out of range");
                return "";
            }
            case (byte)'r':
            {
                string s = strVal ?? (vLen > 0 ? Encoding.UTF8.GetString(bytes, vStart, vLen) : "");
                return Xlsx.FormatAsText(fmt, Text.CleanText(s));
            }
            case (byte)'i':
                return Xlsx.FormatAsText(fmt, Text.CleanText(strVal ?? ""));
            case (byte)'b':
            {
                ReadOnlySpan<byte> bSpan = strVal is null && vLen > 0
                    ? TrimAsciiWs(bytes.AsSpan(vStart, vLen))
                    : default;
                if (strVal is null && vLen > 0)
                {
                    if (bSpan.SequenceEqual("1"u8) || bSpan.SequenceEqual("true"u8)) return "TRUE";
                    if (bSpan.SequenceEqual("0"u8) || bSpan.SequenceEqual("false"u8)) return "FALSE";
                    return "";
                }
                return (strVal ?? "").Trim() switch
                {
                    "1" or "true" => "TRUE",
                    "0" or "false" => "FALSE",
                    _ => "",
                };
            }
            case (byte)'e' or (byte)'d':
            {
                string s = strVal ?? (vLen > 0 ? Encoding.UTF8.GetString(bytes, vStart, vLen) : "");
                return Text.CleanText(s);
            }
            default:
            {
                if (strVal is null)
                {
                    if (vLen == 0) return "";
                    ReadOnlySpan<byte> v = TrimAsciiWs(bytes.AsSpan(vStart, vLen));
                    if (v.IsEmpty) return "";
                    if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double n))
                    {
                        Log.Debug($"unparseable numeric cell value {PathResolver.DebugQuote(Encoding.UTF8.GetString(v))}");
                        return "";
                    }
                    return Xlsx.RenderNumber(fmt, n, date1904);
                }
                else
                {
                    string v = strVal.Trim();
                    if (v.Length == 0) return "";
                    if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double n))
                    {
                        Log.Debug($"unparseable numeric cell value {PathResolver.DebugQuote(v)}");
                        return "";
                    }
                    return Xlsx.RenderNumber(fmt, n, date1904);
                }
            }
        }
    }

    private static void FinalizeSheetRows(SheetParseResult result, ChunkParseOutput[] chunks)
    {
        int totalRows = 0;
        for (int i = 0; i < chunks.Length; i++) totalRows += chunks[i].Rows.Count;
        result.Rows = new List<FastRow>(totalRows);

        uint prevRow = uint.MaxValue;
        for (int c = 0; c < chunks.Length; c++)
        {
            if (chunks[c].HasHiddenRows) result.HasHiddenRows = true;
            if (chunks[c].HasWhitespaceOnlyCells) result.HasWhitespaceOnlyCells = true;
            var list = chunks[c].Rows;
            for (int i = 0; i < list.Count; i++)
            {
                var row = list[i];
                if (row.Cells.Count > 0)
                {
                    if (row.RowIndex < result.MinRow) result.MinRow = row.RowIndex;
                    if (row.RowIndex > result.MaxRow) result.MaxRow = row.RowIndex;
                    uint rowMinC = uint.MaxValue, rowMaxC = 0;
                    for (int j = 0; j < row.Cells.Count; j++)
                    {
                        uint col = row.Cells[j].Col;
                        if (col < rowMinC) rowMinC = col;
                        if (col > rowMaxC) rowMaxC = col;
                        if (j > 0 && col <= row.Cells[j - 1].Col) result.AscendingUniqueCoords = false;
                    }
                    if (rowMinC < result.MinCol) result.MinCol = rowMinC;
                    if (rowMaxC > result.MaxCol) result.MaxCol = rowMaxC;
                }
                if (prevRow != uint.MaxValue && row.RowIndex <= prevRow) result.AscendingUniqueCoords = false;
                prevRow = row.RowIndex;
                result.Rows.Add(row);
            }
        }
    }

    public static Xlsx.SheetContent ToSheetContent(SheetParseResult fast, Dictionary<(uint Row, uint Col), List<Checkbox>> checkboxes)
    {
        var sc = new Xlsx.SheetContent
        {
            Checkboxes = checkboxes,
            HiddenCols = fast.HiddenCols,
            Merges = fast.Merges,
        };
        for (int i = 0; i < fast.Rows.Count; i++)
        {
            var r = fast.Rows[i];
            if (r.Hidden) sc.HiddenRows.Add(r.RowIndex);
            for (int j = 0; j < r.Cells.Count; j++)
            {
                var cell = r.Cells[j];
                sc.Cells[(r.RowIndex, cell.Col)] = cell.Text;
            }
        }
        return sc;
    }

    /// Directly render a clean, span-free worksheet into GFM Markdown without
    /// allocating Dictionary<(row,col)> or Cell/Block/Inline/Table objects.
    public static bool TryRenderSheetMarkdownDirect(
        SheetParseResult fast,
        Dictionary<(uint Row, uint Col), List<Checkbox>> checkboxes,
        ref ulong slots,
        out StringBuilder? mdOut)
    {
        mdOut = null;
        if (checkboxes.Count > 0 || fast.Merges.Count > 0 || fast.HiddenCols.Count > 0 || fast.HasHiddenRows || fast.HasWhitespaceOnlyCells || !fast.AscendingUniqueCoords)
            return false;

        // Drop empty rows cleanly (only rows with Cells.Count > 0 matter)
        if (fast.MinRow == uint.MaxValue)
        {
            mdOut = null;
            return true;
        }

        ulong rowCount64 = (ulong)fast.MaxRow - fast.MinRow + 1;
        ulong colCount64 = (ulong)fast.MaxCol - fast.MinCol + 1;
        slots = Xlsx.SaturatingAdd(slots, rowCount64 > 0 && colCount64 > ulong.MaxValue / rowCount64 ? ulong.MaxValue : rowCount64 * colCount64);
        if (slots > Limits.MaxGridSlots)
        {
            throw ConvertException.ResourceLimit("max_grid_slots", $"workbook extent covers {slots} grid positions");
        }

        int width = (int)colCount64;
        uint minRow = fast.MinRow;
        uint minCol = fast.MinCol;

        // Collect surviving rows indexed smoothly for header resolution (rows 0..min(50, rowCount-1))
        var rows = fast.Rows;
        int firstNonEmptyIdx = 0;
        while (firstNonEmptyIdx < rows.Count && rows[firstNonEmptyIdx].Cells.Count == 0) firstNonEmptyIdx++;
        int lastNonEmptyIdx = rows.Count - 1;
        while (lastNonEmptyIdx >= firstNonEmptyIdx && rows[lastNonEmptyIdx].Cells.Count == 0) lastNonEmptyIdx--;

        // Build mini table up to relative row index 50 for exact Header.ResolveHeaderRows parity
        int headerRows = 0;
        if (rowCount64 >= 2)
        {
            int sampleRowsCount = (int)Math.Min(rowCount64, 51ul);
            var builder = new GridBuilder();
            int ptr = firstNonEmptyIdx;
            for (int relR = 0; relR < sampleRowsCount; relR++)
            {
                uint targetR = minRow + (uint)relR;
                while (ptr <= lastNonEmptyIdx && rows[ptr].RowIndex < targetR) ptr++;
                builder.NextRow();
                FastRow? fr = ptr <= lastNonEmptyIdx && rows[ptr].RowIndex == targetR ? rows[ptr] : null;
                int cPtr = 0;
                for (int relC = 0; relC < width; relC++)
                {
                    uint targetC = minCol + (uint)relC;
                    if (fr is not null && cPtr < fr.Cells.Count && fr.Cells[cPtr].Col == targetC)
                    {
                        builder.Place(Cell.FromInlines([Inline.Plain(fr.Cells[cPtr].Text)]));
                        cPtr++;
                    }
                    else
                    {
                        builder.Place(new Cell([]));
                    }
                }
            }
            var miniTable = builder.Finish(TableKind.Data);
            headerRows = Header.ResolveHeaderRows(miniTable, 0);
        }

        int totalOutputRows = (int)rowCount64;
        var outSb = new StringBuilder(Math.Min(totalOutputRows * width * 10 + 32, 32 * 1024 * 1024));

        // Header + separator
        if (headerRows >= 1)
            AppendSheetRow(outSb, rows[firstNonEmptyIdx], minCol, width, leadingNewline: false);
        else
            AppendEmptyRow(outSb, width, leadingNewline: false);

        outSb.Append("\n|");
        for (int c = 0; c < width; c++) outSb.Append(" --- |");

        int bodyStartRelRow = headerRows >= 1 ? 1 : 0;
        if (bodyStartRelRow < totalOutputRows)
        {
            int bodyCount = totalOutputRows - bodyStartRelRow;
            bool denseNoGaps = rows.Count == totalOutputRows && firstNonEmptyIdx == 0 && lastNonEmptyIdx == rows.Count - 1;

            if (denseNoGaps && bodyCount >= ParallelRowRenderThreshold && ParallelContext.Depth == 0)
            {
                int bodyChunks = (bodyCount + RenderChunkRows - 1) / RenderChunkRows;
                var builders = new StringBuilder[bodyChunks];
                Parallel.For(0, bodyChunks, bIdx =>
                {
                    int start = bodyStartRelRow + bIdx * RenderChunkRows;
                    int end = Math.Min(start + RenderChunkRows, totalOutputRows);
                    var localSb = new StringBuilder((end - start) * width * 10);
                    for (int r = start; r < end; r++)
                        AppendSheetRow(localSb, rows[r], minCol, width, leadingNewline: true);
                    builders[bIdx] = localSb;
                });
                int addCap = 0;
                for (int b = 0; b < bodyChunks; b++) addCap += builders[b].Length;
                outSb.EnsureCapacity(outSb.Length + addCap);
                for (int b = 0; b < bodyChunks; b++) outSb.Append(builders[b]);
            }
            else if (denseNoGaps)
            {
                for (int r = bodyStartRelRow; r < totalOutputRows; r++)
                    AppendSheetRow(outSb, rows[r], minCol, width, leadingNewline: true);
            }
            else
            {
                // Sparse rows (with interior empty gap rows)
                int ptr = firstNonEmptyIdx;
                for (int relR = bodyStartRelRow; relR < totalOutputRows; relR++)
                {
                    uint targetR = minRow + (uint)relR;
                    while (ptr <= lastNonEmptyIdx && rows[ptr].RowIndex < targetR) ptr++;
                    if (ptr <= lastNonEmptyIdx && rows[ptr].RowIndex == targetR && rows[ptr].Cells.Count > 0)
                        AppendSheetRow(outSb, rows[ptr], minCol, width, leadingNewline: true);
                    else
                        AppendEmptyRow(outSb, width, leadingNewline: true);
                }
            }
        }

        mdOut = outSb;
        return true;
    }

    private static void AppendSheetRow(StringBuilder sb, FastRow row, uint minCol, int width, bool leadingNewline)
    {
        sb.Append(leadingNewline ? "\n|" : "|");
        int cPtr = 0;
        var cells = row.Cells;
        for (int relC = 0; relC < width; relC++)
        {
            uint targetC = minCol + (uint)relC;
            if (cPtr < cells.Count && cells[cPtr].Col == targetC)
            {
                sb.Append(' ');
                string text = cells[cPtr].Text;
                if (Escaper.CanPassVerbatim(text.AsSpan(), InlineContext.TableCell, default))
                    sb.Append(text.AsSpan().Trim());
                else
                    sb.Append(Escaper.EscapeText(text, InlineContext.TableCell, default).AsSpan().Trim());
                sb.Append(" |");
                cPtr++;
            }
            else
            {
                sb.Append("  |");
            }
        }
    }

    private static void AppendEmptyRow(StringBuilder sb, int width, bool leadingNewline)
    {
        sb.Append(leadingNewline ? "\n|" : "|");
        for (int c = 0; c < width; c++) sb.Append("  |");
    }

    // ---- Shared low-level UTF-8 XML helpers ----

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
            while (pos < end && !IsXmlWs(span[pos]) && span[pos] != (byte)'=' && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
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

    private static bool SkipElementBody(ReadOnlySpan<byte> span, int end, ReadOnlySpan<byte> localTarget, ref int pos, ref int nodes)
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
        while (pos < end && !IsXmlWs(span[pos]) && span[pos] != (byte)'=' && span[pos] != (byte)'>' && span[pos] != (byte)'/') pos++;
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
        if (!Utf8Parser.TryParse(dSpan, out uint rVal, out int con) || con != dSpan.Length || rVal is < 1 or > Xlsx.MaxRows)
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
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool IsEntityNameBytes(ReadOnlySpan<byte> s)
    {
        if (s.IsEmpty) return false;
        for (int i = 0; i < s.Length; i++)
        {
            byte b = s[i];
            if (!(b is (>= (byte)'0' and <= (byte)'9') or (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (byte)'#'))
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

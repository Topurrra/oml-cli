using System.Buffers.Text;
using System.Globalization;
using System.Text;
using OmlDoc.Package;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Sheet;

internal static partial class XlsxFast
{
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

            FastRow? fastRow = validRow && (rowHidden || true)
                ? new FastRow { RowIndex = rIdx, Hidden = rowHidden }
                : null;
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
                if (pos + 3 < end && span[pos + 1] == (byte)'!' && span[pos + 2] == (byte)'-'
                    && span[pos + 3] == (byte)'-')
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

                if (!ParseCellAttrs(
                        span, end, ref pos, ref cellSelfClosing, ref hasRefAttr, ref cRow, ref cCol, ref styleIdx,
                        ref cellType))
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
                if (!validRow)
                {
                    if (!cellSelfClosing && !SkipElementBody(span, end, "c"u8, ref pos, ref output.Nodes))
                        return default;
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
                                    if (!CountTextNodes(tSlice, ref output.Nodes, out string dec, decode: true))
                                        return default;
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
                                if (!CountTextNodes(tSlice, ref output.Nodes, out string dec, decode: true))
                                    return default;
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
                            if (capturingIsT
                                && ((inIsR && cDepth == capIsDepth + 1) || (!inIsR && cDepth == capIsDepth)))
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
                        if (pos + 3 < end && span[pos + 1] == (byte)'!' && span[pos + 2] == (byte)'-'
                            && span[pos + 3] == (byte)'-')
                        {
                            int relEnd = span.Slice(pos + 4, end - (pos + 4)).IndexOf("-->"u8);
                            pos = relEnd < 0 ? end : pos + 4 + relEnd + 3;
                            continue;
                        }
                        if (pos + 1 < end && span[pos + 1] == (byte)'!') return default;

                        pos++;
                        int chStart = pos;
                        while (pos < end && !IsXmlWs(span[pos]) && span[pos] != (byte)'>' && span[pos] != (byte)'/')
                            pos++;
                        ReadOnlySpan<byte> chLocal = LocalByteName(span.Slice(chStart, pos - chStart));
                        bool chSc = false;
                        if (!SkipAttributesBounds(span, end, ref pos, ref chSc)) return default;
                        if (!chSc && cDepth + 2 >= Limits.MaxXmlDepth)
                            throw ConvertException.ResourceLimit(
                                "max_xml_depth", $"element nesting exceeds {Limits.MaxXmlDepth}");
                        BumpNodes(ref output.Nodes);

                        if (!chSc)
                        {
                            cDepth++;
                            if (cDepth == 2)
                            {
                                if (!hasV && inlineRichSb.Length == 0 && AsciiEquals(chLocal, "v")
                                    && cellType != (byte)'i')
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

                if (fastRow is not null && targetRow == rIdx
                    && (fastRow.Cells.Count == 0 || targetCol > fastRow.MaxCol))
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
                        Log.Debug(
                            $"shared string index {PathResolver.DebugQuote(Encoding.UTF8.GetString(v))} out of range");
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
                        Log.Debug(
                            $"unparseable numeric cell value {PathResolver.DebugQuote(Encoding.UTF8.GetString(v))}");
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
}

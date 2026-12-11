using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Docx;

internal static partial class DocxFast
{
    private ref partial struct Utf8ChunkReader
    {
        private bool TryReadTable(out List<Block> result, ref int elemCount)
        {
            result = [];
            var matrix = new List<List<DirectTcInfo>>();
            int headerRows = 0;
            bool countingHeader = true;

            while (_pos < _span.Length)
            {
                if (!MoveToNextTag(out bool isClose)) return false;
                if (isClose)
                {
                    if (!ReadCloseTag(out var cn) || !cn.SequenceEqual("w:tbl"u8)) return false;
                    var active = new Dictionary<int, (int Row, int Idx)>();
                    for (int r = 0; r < matrix.Count; r++)
                    {
                        int col = 0;
                        var nextActive = new Dictionary<int, (int Row, int Idx)>();
                        for (int i = 0; i < matrix[r].Count; i++)
                        {
                            var (covered, span) = (matrix[r][i].Covered, matrix[r][i].ColSpan);
                            if (covered)
                            {
                                if (active.TryGetValue(col, out var origin))
                                {
                                    matrix[origin.Row][origin.Idx].RowSpan++;
                                    for (int c = col; c < col + span; c++) nextActive[c] = origin;
                                }
                                else
                                {
                                    matrix[r][i].Covered = false;
                                }
                            }
                            else
                            {
                                for (int c = col; c < col + span; c++) nextActive[c] = (r, i);
                            }
                            col += span;
                        }
                        active = nextActive;
                    }

                    var builder = new GridBuilder();
                    for (int r = 0; r < matrix.Count; r++)
                    {
                        builder.NextRow();
                        var row = matrix[r];
                        for (int c = 0; c < row.Count; c++)
                        {
                            var tc = row[c];
                            if (tc.Covered)
                            {
                                for (int k = 0; k < tc.ColSpan; k++) builder.Covered();
                            }
                            else
                            {
                                builder.Place(Cell.Spanning(tc.Blocks, (uint)tc.ColSpan, (uint)tc.RowSpan));
                            }
                        }
                    }
                    var table = builder.Finish(TableKind.Data);
                    if (table.Grid.Count == 0) return true;
                    table.HeaderRows = Header.ResolveHeaderRows(table, headerRows);
                    result = [new Block.TableBlock(table)];
                    return true;
                }

                if (!ReadStartTagName(out var tag, out int attrsStart)) return false;
                elemCount++;
                if (elemCount > Package.Limits.MaxXmlNodes) return false;

                if (tag.SequenceEqual("w:tr"u8))
                {
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (sc)
                    {
                        countingHeader = false;
                        matrix.Add([]);
                    }
                    else
                    {
                        if (!TryReadTr(out var row, out bool isHdr, ref elemCount)) return false;
                        if (countingHeader)
                        {
                            if (isHdr) headerRows++;
                            else countingHeader = false;
                        }
                        matrix.Add(row);
                    }
                }
                else
                {
                    if (!SkipRestOfElement(attrsStart, tag, ref elemCount)) return false;
                }
            }
            return false;
        }

        private bool TryReadTr(out List<DirectTcInfo> row, out bool isHeaderRow, ref int elemCount)
        {
            row = new List<DirectTcInfo>(8);
            isHeaderRow = false;
            bool seenTrPr = false;
            int gridBefore = 0;
            int gridAfter = 0;

            while (_pos < _span.Length)
            {
                if (!MoveToNextTag(out bool isClose)) return false;
                if (isClose)
                {
                    if (!ReadCloseTag(out var cn) || !cn.SequenceEqual("w:tr"u8)) return false;
                    if (gridBefore > 0)
                    {
                        var fillers = new DirectTcInfo[gridBefore];
                        for (int i = 0; i < gridBefore; i++) fillers[i] = new DirectTcInfo();
                        row.InsertRange(0, fillers);
                    }
                    for (int i = 0; i < gridAfter; i++) row.Add(new DirectTcInfo());
                    return true;
                }

                if (!ReadStartTagName(out var tag, out int attrsStart)) return false;
                elemCount++;
                if (elemCount > Package.Limits.MaxXmlNodes) return false;

                if (tag.SequenceEqual("w:trPr"u8))
                {
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (!seenTrPr)
                    {
                        seenTrPr = true;
                        if (!sc && !TryReadTrPr(out isHeaderRow, out gridBefore, out gridAfter, ref elemCount))
                            return false;
                    }
                    else if (!sc && !SkipElementBody(tag, ref elemCount))
                    {
                        return false;
                    }
                }
                else if (tag.SequenceEqual("w:tc"u8))
                {
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (sc) row.Add(new DirectTcInfo());
                    else if (!TryReadTc(row, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:sdt"u8) || tag.SequenceEqual("w:customXml"u8))
                {
                    return false; // rare row-level sdt -> chunk fallback
                }
                else
                {
                    if (!SkipRestOfElement(attrsStart, tag, ref elemCount)) return false;
                }
            }
            return false;
        }

        private bool TryReadTrPr(out bool isHeaderRow, out int gridBefore, out int gridAfter, ref int elemCount)
        {
            isHeaderRow = false;
            gridBefore = 0;
            gridAfter = 0;
            bool seenHdr = false, seenBefore = false, seenAfter = false;

            while (_pos < _span.Length)
            {
                if (!MoveToNextTag(out bool isClose)) return false;
                if (isClose) return ReadCloseTag(out var cn) && cn.SequenceEqual("w:trPr"u8);

                if (!ReadStartTagName(out var tag, out int attrsStart)) return false;
                elemCount++;
                if (elemCount > Package.Limits.MaxXmlNodes) return false;

                if (tag.SequenceEqual("w:tblHeader"u8) && !seenHdr)
                {
                    seenHdr = true;
                    if (!ReadOnOffAndEnd(attrsStart, out isHeaderRow, out bool sc)) return false;
                    if (!sc && !SkipElementBody(tag, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:gridBefore"u8) && !seenBefore)
                {
                    seenBefore = true;
                    if (!ReadAttrAndEnd(attrsStart, "w"u8, "val"u8, false, out var val, out bool sc)) return false;
                    if (TryParseUlongSpan(val, out ulong n)) gridBefore = (int)Math.Min(n, 1000);
                    if (!sc && !SkipElementBody(tag, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:gridAfter"u8) && !seenAfter)
                {
                    seenAfter = true;
                    if (!ReadAttrAndEnd(attrsStart, "w"u8, "val"u8, false, out var val, out bool sc)) return false;
                    if (TryParseUlongSpan(val, out ulong n)) gridAfter = (int)Math.Min(n, 1000);
                    if (!sc && !SkipElementBody(tag, ref elemCount)) return false;
                }
                else
                {
                    if (!SkipRestOfElement(attrsStart, tag, ref elemCount)) return false;
                }
            }
            return false;
        }

        private bool TryReadTc(List<DirectTcInfo> row, ref int elemCount)
        {
            bool seenTcPr = false;
            bool covered = false;
            int colSpan = 1;
            bool hmergeCont = false;
            var rawCell = new List<RawBodyItem>(4);

            while (_pos < _span.Length)
            {
                if (!MoveToNextTag(out bool isClose)) return false;
                if (isClose)
                {
                    if (!ReadCloseTag(out var cn) || !cn.SequenceEqual("w:tc"u8)) return false;
                    if (covered)
                    {
                        row.Add(new DirectTcInfo { ColSpan = colSpan, Covered = true });
                        return true;
                    }
                    var blocks = new List<Block>(rawCell.Count);
                    var runs = new Runs();
                    MergeItemsInto(rawCell, blocks, runs);
                    runs.Flush(blocks);
                    if (hmergeCont && row.Count > 0 && !row[^1].Covered)
                    {
                        row[^1].ColSpan += colSpan;
                        row[^1].Blocks.AddRange(blocks);
                        return true;
                    }
                    row.Add(new DirectTcInfo { ColSpan = colSpan, Blocks = blocks });
                    return true;
                }

                if (!ReadStartTagName(out var tag, out int attrsStart)) return false;
                elemCount++;
                if (elemCount > Package.Limits.MaxXmlNodes) return false;

                if (tag.SequenceEqual("w:tcPr"u8))
                {
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (!seenTcPr)
                    {
                        seenTcPr = true;
                        if (!sc && !TryReadTcPr(out covered, out colSpan, out hmergeCont, ref elemCount))
                            return false;
                    }
                    else if (!sc && !SkipElementBody(tag, ref elemCount))
                    {
                        return false;
                    }
                }
                else if (tag.SequenceEqual("w:p"u8))
                {
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (sc)
                    {
                        if (!covered) rawCell.Add(new RawBodyItem(true, new ParaKind.Plain(), [], null));
                    }
                    else
                    {
                        if (!TryReadParagraph(out var kind, out var pieces, ref elemCount)) return false;
                        if (!covered) rawCell.Add(new RawBodyItem(true, kind, pieces, null));
                    }
                }
                else if (tag.SequenceEqual("w:tbl"u8))
                {
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (!sc)
                    {
                        if (!TryReadTable(out var tblBlocks, ref elemCount)) return false;
                        if (!covered && tblBlocks.Count > 0) rawCell.Add(new RawBodyItem(false, null, null, tblBlocks));
                    }
                }
                else if (tag.SequenceEqual("w:sdt"u8))
                {
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (!sc && !TryReadSdtBlocks(rawCell, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:customXml"u8))
                {
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (!sc && !ReadBlockContainer(rawCell, "w:customXml"u8, ref elemCount)) return false;
                }
                else if (tag.StartsWith("w:"u8))
                {
                    if (!SkipRestOfElement(attrsStart, tag, ref elemCount)) return false;
                }
                else
                {
                    return false;
                }
            }
            return false;
        }

        private bool TryReadTcPr(out bool covered, out int colSpan, out bool hmergeCont, ref int elemCount)
        {
            covered = false;
            colSpan = 1;
            hmergeCont = false;
            bool seenVMerge = false, seenSpan = false, seenHMerge = false;

            while (_pos < _span.Length)
            {
                if (!MoveToNextTag(out bool isClose)) return false;
                if (isClose) return ReadCloseTag(out var cn) && cn.SequenceEqual("w:tcPr"u8);

                if (!ReadStartTagName(out var tag, out int attrsStart)) return false;
                elemCount++;
                if (elemCount > Package.Limits.MaxXmlNodes) return false;

                if (tag.SequenceEqual("w:vMerge"u8) && !seenVMerge)
                {
                    seenVMerge = true;
                    if (!ReadAttrAndEnd(attrsStart, "w"u8, "val"u8, false, out var val, out bool sc)) return false;
                    covered = !val.SequenceEqual("restart"u8);
                    if (!sc && !SkipElementBody(tag, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:gridSpan"u8) && !seenSpan)
                {
                    seenSpan = true;
                    if (!ReadAttrAndEnd(attrsStart, "w"u8, "val"u8, false, out var val, out bool sc)) return false;
                    if (TryParseUlongSpan(val, out ulong gs)) colSpan = (int)Math.Clamp(gs, 1, 1000);
                    if (!sc && !SkipElementBody(tag, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:hMerge"u8) && !seenHMerge)
                {
                    seenHMerge = true;
                    if (!ReadAttrAndEnd(attrsStart, "w"u8, "val"u8, false, out var val, out bool sc)) return false;
                    hmergeCont = !val.SequenceEqual("restart"u8);
                    if (!sc && !SkipElementBody(tag, ref elemCount)) return false;
                }
                else
                {
                    if (!SkipRestOfElement(attrsStart, tag, ref elemCount)) return false;
                }
            }
            return false;
        }

        private bool ReadHyperlinkAttrs(int attrsStart, out LinkTarget? target, out bool selfClose)
        {
            target = null;
            selfClose = false;
            int p = attrsStart;
            ReadOnlySpan<byte> rId = default;
            bool hasRId = false;
            ReadOnlySpan<byte> wAnchor = default;
            bool hasWAnchor = false;
            ReadOnlySpan<byte> unqualAnchor = default;
            bool hasUnqualAnchor = false;

            while (p < _span.Length)
            {
                while (p < _span.Length && _span[p] <= (byte)' ') p++;
                if (p >= _span.Length) return false;
                if (_span[p] == (byte)'>') { _pos = p + 1; break; }
                if (_span[p] == (byte)'/' && p + 1 < _span.Length && _span[p + 1] == (byte)'>')
                {
                    selfClose = true;
                    _pos = p + 2;
                    break;
                }
                int nStart = p;
                while (p < _span.Length
                    && _span[p] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'='
                        or (byte)'>' or (byte)'/'))
                    p++;
                var attrName = _span[nStart..p];
                while (p < _span.Length && _span[p] <= (byte)' ') p++;
                ReadOnlySpan<byte> attrVal = default;
                if (p < _span.Length && _span[p] == (byte)'=')
                {
                    p++;
                    while (p < _span.Length && _span[p] <= (byte)' ') p++;
                    if (p < _span.Length && (_span[p] == (byte)'"' || _span[p] == (byte)'\''))
                    {
                        byte q = _span[p++];
                        int vStart = p;
                        while (p < _span.Length && _span[p] != q) p++;
                        if (p >= _span.Length) return false;
                        attrVal = _span[vStart..p];
                        p++;
                    }
                    else
                    {
                        int vStart = p;
                        while (p < _span.Length
                            && _span[p] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'
                                or (byte)'>' or (byte)'/'))
                            p++;
                        attrVal = _span[vStart..p];
                    }
                }
                if (attrName.SequenceEqual("r:id"u8)) { rId = attrVal; hasRId = true; }
                else if (attrName.SequenceEqual("w:anchor"u8)) { wAnchor = attrVal; hasWAnchor = true; }
                else if (attrName.SequenceEqual("anchor"u8)) { unqualAnchor = attrVal; hasUnqualAnchor = true; }
            }

            if (p >= _span.Length && (_pos == 0 || _span[_pos - 1] != (byte)'>')) return false;

            if (hasRId && TryDecodeAttrString(rId, out var idStr) && _ctx.Rels.Get(idStr) is { } rel)
            {
                target = Fields.ClassifyRelTarget(rel.Mode == Package.TargetMode.External, rel.Target);
                return true;
            }
            var anchorBytes = hasWAnchor ? wAnchor : (hasUnqualAnchor ? unqualAnchor : default);
            if ((hasWAnchor || hasUnqualAnchor) && TryDecodeAttrString(anchorBytes, out var anchorStr))
                target = new LinkTarget.Anchor(anchorStr);
            return true;
        }
    }
}

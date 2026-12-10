using System.Buffers;
using System.Globalization;
using System.Text;
using OmlDoc.Model;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Docx;

internal readonly record struct RawBodyItem(bool IsParagraph, ParaKind? Kind, List<Piece>? Pieces, List<Block>? Blocks);

/// Parallel UTF-8 chunking and streaming body parsing for large word/document.xml parts,
/// with per-chunk XML DOM fallback for complex/unusual markup.
internal static class DocxFast
{
    private const int MinChunkedBytes = 64 * 1024;
    private const int MinChunkSize = 32 * 1024;

    private static readonly SearchValues<byte> TextSpecialBytes = SearchValues.Create((byte)'&', (byte)'\r', (byte)'\n');

    public static List<Block> ParseDocumentBody(byte[] mainBytes, string mainPart, Ctx ctx)
    {
        if (mainBytes.Length >= MinChunkedBytes &&
            ParallelContext.Depth == 0 &&
            TrySplitBody(mainBytes, out var prefix, out var suffix, out var slices, out bool allowDirectUtf8))
        {
            if (allowDirectUtf8 &&
                !ctx.Numbering.HasOrderedLevels() &&
                (!ctx.Options.IncludeComments || ctx.CommentIds is not { Count: > 0 }) &&
                (!ctx.Options.EmitDeletedChangeNotice || mainBytes.AsSpan().IndexOf("w:del"u8) < 0) &&
                (!ctx.OmitHidden || mainBytes.AsSpan().IndexOf("anish"u8) < 0) &&
                mainBytes.AsSpan().IndexOf("drawing"u8) < 0 &&
                mainBytes.AsSpan().IndexOf("pict"u8) < 0 &&
                mainBytes.AsSpan().IndexOf("object"u8) < 0 &&
                mainBytes.AsSpan().IndexOf("imagedata"u8) < 0)
            {
                var fastItems = TryParseChunksParallelDirect(mainBytes, prefix, suffix, slices, ctx);
                if (fastItems is not null)
                {
                    return MergeRawItems(fastItems);
                }
            }

            var bodies = ParseChunkBodies(mainBytes, prefix, suffix, slices);
            if (bodies is not null)
            {
                bool canParallelBlocks =
                    !ctx.Numbering.HasOrderedLevels() &&
                    mainBytes.AsSpan().IndexOf("drawing"u8) < 0 &&
                    mainBytes.AsSpan().IndexOf("pict"u8) < 0 &&
                    mainBytes.AsSpan().IndexOf("object"u8) < 0 &&
                    mainBytes.AsSpan().IndexOf("imagedata"u8) < 0;

                if (canParallelBlocks)
                {
                    var chunkItems = new List<RawBodyItem>[bodies.Length];
                    Parallel.For(0, bodies.Length, i =>
                    {
                        ParallelContext.Depth++;
                        try
                        {
                            var items = new List<RawBodyItem>(64);
                            CollectRawItems(bodies[i], ctx, items);
                            chunkItems[i] = items;
                        }
                        finally
                        {
                            ParallelContext.Depth--;
                        }
                    });
                    return MergeRawItems(chunkItems);
                }
                else
                {
                    var blocks = new List<Block>();
                    var runs = new Runs();
                    for (int i = 0; i < bodies.Length; i++)
                        CollectBodyBlocksSequential(bodies[i], ctx, blocks, runs);
                    runs.Flush(blocks);
                    return blocks;
                }
            }
        }

        var docTree = XmlParser.ParseXml(mainBytes);
        var body = docTree.Find(Ns.W, "document")?.Find(Ns.W, "body")
            ?? throw ConvertException.MalformedPart(mainPart, "no document body");
        return Content.ParseBlocks(body, ctx);
    }

    private static List<Block> MergeRawItems(List<RawBodyItem>[] chunkItems)
    {
        var blocks = new List<Block>();
        var runs = new Runs();
        for (int i = 0; i < chunkItems.Length; i++)
            MergeItemsInto(chunkItems[i], blocks, runs);
        runs.Flush(blocks);
        return blocks;
    }

    private static void MergeItemsInto(List<RawBodyItem> items, List<Block> blocks, Runs runs)
    {
        for (int k = 0; k < items.Count; k++)
        {
            var item = items[k];
            if (item.IsParagraph)
            {
                Content.EmitParagraph(item.Kind!, item.Pieces!, blocks, runs);
            }
            else
            {
                runs.Flush(blocks);
                if (item.Blocks is { Count: > 0 } ready) blocks.AddRange(ready);
            }
        }
    }

    private static List<RawBodyItem>[]? TryParseChunksParallelDirect(
        byte[] mainBytes, byte[] prefix, byte[] suffix, List<(int Start, int End)> slices, Ctx ctx)
    {
        var chunkItems = new List<RawBodyItem>[slices.Count];
        var nodeCounts = new int[slices.Count];
        ConvertException? fatalLimit = null;
        bool failed = false;

        Parallel.For(0, slices.Count, i =>
        {
            ParallelContext.Depth++;
            try
            {
                var (start, end) = slices[i];
                var chunkSpan = mainBytes.AsSpan(start, end - start);
                var items = new List<RawBodyItem>(64);
                int nodes = 0;

                if (chunkSpan.IndexOf("xmlns"u8) < 0 &&
                    new Utf8ChunkReader(chunkSpan, ctx).TryReadBodyItems(items, ref nodes))
                {
                    chunkItems[i] = items;
                    nodeCounts[i] = nodes;
                    return;
                }

                // Per-chunk fallback to XmlParser + CollectRawItems
                int sliceLen = end - start;
                var buf = new byte[prefix.Length + sliceLen + suffix.Length];
                Buffer.BlockCopy(prefix, 0, buf, 0, prefix.Length);
                Buffer.BlockCopy(mainBytes, start, buf, prefix.Length, sliceLen);
                Buffer.BlockCopy(suffix, 0, buf, prefix.Length + sliceLen, suffix.Length);

                var tree = XmlParser.ParseXml(buf);
                var body = tree.Find(Ns.W, "document")?.Find(Ns.W, "body");
                if (body is null)
                {
                    failed = true;
                    return;
                }
                nodeCounts[i] = CountElements(body) - 1;
                items.Clear();
                CollectRawItems(body, ctx, items);
                chunkItems[i] = items;
            }
            catch (ConvertException e) when (e.IsFatal)
            {
                Interlocked.CompareExchange(ref fatalLimit, e, null);
            }
            catch
            {
                failed = true;
            }
            finally
            {
                ParallelContext.Depth--;
            }
        });

        if (fatalLimit is not null) throw fatalLimit;
        if (failed) return null;

        long totalNodes = 2;
        for (int i = 0; i < nodeCounts.Length; i++) totalNodes += nodeCounts[i];
        if (totalNodes > Package.Limits.MaxXmlNodes)
            throw ConvertException.ResourceLimit("max_xml_nodes", $"XML element count exceeds {Package.Limits.MaxXmlNodes}");

        return chunkItems;
    }

    private sealed class DirectTcInfo
    {
        public List<Block> Blocks = [];
        public int ColSpan = 1;
        public int RowSpan = 1;
        public bool Covered;
    }

    private readonly record struct CachedParaStyle(
        HeadingSpec? Heading,
        BlockStyle? BlockStyle,
        ulong? StyleNumId,
        Style ParagraphLevel);

    private ref struct Utf8ChunkReader
    {
        private readonly ReadOnlySpan<byte> _span;
        private readonly Ctx _ctx;
        private readonly Dictionary<string, CachedParaStyle> _paraStyles;
        private readonly Dictionary<string, Toggles> _charToggles;
        private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _strPool;
        private int _pos;

        public Utf8ChunkReader(ReadOnlySpan<byte> span, Ctx ctx)
        {
            _span = span;
            _ctx = ctx;
            _paraStyles = new Dictionary<string, CachedParaStyle>(16, StringComparer.Ordinal);
            _charToggles = new Dictionary<string, Toggles>(8, StringComparer.Ordinal);
            var pool = new Dictionary<string, string>(32, StringComparer.Ordinal);
            _strPool = pool.GetAlternateLookup<ReadOnlySpan<char>>();
            _pos = 0;
        }

        private CachedParaStyle GetCachedParaStyle(string id)
        {
            if (_paraStyles.TryGetValue(id, out var cached)) return cached;
            var h = _ctx.Styles.HeadingLevel(id);
            var b = _ctx.Styles.BlockStyleFor(id);
            var n = _ctx.Styles.StyleNumPr(id);
            var p = _ctx.Styles.RunToggles(id);
            var lvl = p.ApplyOver(_ctx.Styles.DocDefaults);
            cached = new CachedParaStyle(h, b, n, lvl);
            _paraStyles[id] = cached;
            return cached;
        }

        private Toggles GetCachedCharToggles(string id)
        {
            if (_charToggles.TryGetValue(id, out var t)) return t;
            t = _ctx.Styles.RunToggles(id);
            _charToggles[id] = t;
            return t;
        }

        private string InternAsciiOrDecode(ReadOnlySpan<byte> utf8)
        {
            if (utf8.IsEmpty) return "";
            if (utf8.IndexOf((byte)'&') < 0 && utf8.Length <= 64)
            {
                bool allAscii = true;
                Span<char> chars = stackalloc char[utf8.Length];
                for (int i = 0; i < utf8.Length; i++)
                {
                    byte b = utf8[i];
                    if (b >= 0x80) { allAscii = false; break; }
                    chars[i] = (char)b;
                }
                if (allAscii)
                {
                    if (_strPool.TryGetValue(chars, out var existing)) return existing;
                    string s = new(chars);
                    _strPool[s] = s;
                    return s;
                }
            }
            return TryDecodeAttrString(utf8, out var dec) ? dec : "";
        }

        public bool TryReadBodyItems(List<RawBodyItem> output, ref int elemCount) =>
            ReadBlockContainer(output, stopTag: default, ref elemCount);

        private bool ReadBlockContainer(List<RawBodyItem> output, ReadOnlySpan<byte> stopTag, ref int elemCount)
        {
            while (_pos < _span.Length)
            {
                if (!MoveToNextTag(out bool isClose))
                    return stopTag.IsEmpty && !isClose;

                if (isClose)
                {
                    if (stopTag.IsEmpty) return false;
                    return ReadCloseTag(out var cn) && cn.SequenceEqual(stopTag);
                }

                if (!ReadStartTagName(out var tag, out int attrsStart)) return false;
                elemCount++;
                if (elemCount > Package.Limits.MaxXmlNodes) return false;

                if (tag.SequenceEqual("w:p"u8))
                {
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (sc)
                    {
                        output.Add(new RawBodyItem(true, new ParaKind.Plain(), [], null));
                    }
                    else
                    {
                        if (!TryReadParagraph(out var kind, out var pieces, ref elemCount)) return false;
                        output.Add(new RawBodyItem(true, kind, pieces, null));
                    }
                }
                else if (tag.SequenceEqual("w:tbl"u8))
                {
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (!sc)
                    {
                        if (!TryReadTable(out var tblBlocks, ref elemCount)) return false;
                        if (tblBlocks.Count > 0) output.Add(new RawBodyItem(false, null, null, tblBlocks));
                    }
                }
                else if (tag.SequenceEqual("w:sdt"u8))
                {
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (!sc && !TryReadSdtBlocks(output, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:customXml"u8))
                {
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (!sc && !ReadBlockContainer(output, "w:customXml"u8, ref elemCount)) return false;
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
            return stopTag.IsEmpty;
        }

        private bool TryReadSdtBlocks(List<RawBodyItem> output, ref int elemCount)
        {
            while (_pos < _span.Length)
            {
                if (!MoveToNextTag(out bool isClose)) return false;
                if (isClose) return ReadCloseTag(out var cn) && cn.SequenceEqual("w:sdt"u8);

                if (!ReadStartTagName(out var tag, out int attrsStart)) return false;
                elemCount++;
                if (elemCount > Package.Limits.MaxXmlNodes) return false;

                if (tag.SequenceEqual("w:sdtContent"u8))
                {
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (!sc && !ReadBlockContainer(output, "w:sdtContent"u8, ref elemCount)) return false;
                }
                else
                {
                    if (!SkipRestOfElement(attrsStart, tag, ref elemCount)) return false;
                }
            }
            return false;
        }

        private bool TryReadParagraph(out ParaKind kind, out List<Piece> pieces, ref int elemCount)
        {
            kind = default!;
            pieces = default!;

            bool seenPPr = false;
            string? pstyleId = null;
            byte? directOutlineVal = null;
            bool hasDirectOutline = false;
            ulong? directNumId = null;
            int? directIlvl = null;

            // Delay resolving ParaKind until pPr (if first) has been read.
            bool kindResolved = false;
            Style paraLevel = _ctx.Styles.DocDefaults;
            List<Inline>? inlines = null;

            while (_pos < _span.Length)
            {
                if (!MoveToNextTag(out bool isClose)) return false;
                if (isClose)
                {
                    if (!ReadCloseTag(out var cn) || !cn.SequenceEqual("w:p"u8)) return false;
                    if (!kindResolved)
                        kind = ResolveParaKind(pstyleId, hasDirectOutline, directOutlineVal, directNumId, directIlvl, out paraLevel);
                    pieces = inlines is { Count: > 0 } ? [new Piece.InlinePiece(inlines)] : [];
                    return true;
                }

                if (!ReadStartTagName(out var tag, out int attrsStart)) return false;
                elemCount++;
                if (elemCount > Package.Limits.MaxXmlNodes) return false;

                if (tag.SequenceEqual("w:pPr"u8))
                {
                    if (kindResolved) return false; // rare pPr after runs -> fallback
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (!seenPPr)
                    {
                        seenPPr = true;
                        if (!sc && !TryReadPPr(
                            ref pstyleId, ref hasDirectOutline, ref directOutlineVal,
                            ref directNumId, ref directIlvl, ref elemCount))
                        {
                            return false;
                        }
                    }
                    else if (!sc && !SkipElementBody("w:pPr"u8, ref elemCount))
                    {
                        return false;
                    }
                    continue;
                }

                if (!kindResolved)
                {
                    kind = ResolveParaKind(pstyleId, hasDirectOutline, directOutlineVal, directNumId, directIlvl, out paraLevel);
                    kindResolved = true;
                }
                inlines ??= [];
                if (!TryReadParaChild(tag, attrsStart, paraLevel, inlines, ref elemCount))
                    return false;
            }
            return false;
        }

        private ParaKind ResolveParaKind(
            string? pstyleId, bool hasDirectOutline, byte? directOutlineVal,
            ulong? directNumId, int? directIlvl, out Style paragraphLevel)
        {
            CachedParaStyle? cs = pstyleId is not null ? GetCachedParaStyle(pstyleId) : null;
            paragraphLevel = cs?.ParagraphLevel ?? _ctx.Styles.DocDefaults;

            byte? heading = hasDirectOutline ? directOutlineVal : cs?.Heading?.Level;

            ulong? numId = directNumId ?? cs?.StyleNumId;
            (int Ilvl, ListKey Key, ulong Number, string? Label)? numbering = null;
            if (numId is { } instanceId && instanceId != 0 &&
                _ctx.Numbering.GetInstance(instanceId) is { } instance)
            {
                int ilvl = directIlvl
                    ?? (pstyleId is not null ? _ctx.Styles.StyleNumberingLevel(pstyleId, instance) : null)
                    ?? 0;
                var def = instance.Levels[Math.Min(ilvl, Numbering.Levels - 1)];
                if (def.Marker is { } marker)
                {
                    numbering = (ilvl, new ListKey(instanceId, marker), 0UL, null);
                }
            }

            if (heading is { } level)
                return new ParaKind.Heading(level, null, paragraphLevel);
            if (numbering is { } n)
                return new ParaKind.ListItem(n.Ilvl, n.Key, n.Number, n.Label);
            if (cs?.BlockStyle is { } style)
                return new ParaKind.Styled(style);
            return new ParaKind.Plain();
        }

        private bool TryReadPPr(
            ref string? pstyleId, ref bool hasDirectOutline, ref byte? directOutlineVal,
            ref ulong? directNumId, ref int? directIlvl, ref int elemCount)
        {
            bool seenPStyle = false;
            bool seenOutline = false;
            bool seenNumPr = false;

            while (_pos < _span.Length)
            {
                if (!MoveToNextTag(out bool isClose)) return false;
                if (isClose) return ReadCloseTag(out var cn) && cn.SequenceEqual("w:pPr"u8);

                if (!ReadStartTagName(out var tag, out int attrsStart)) return false;
                elemCount++;
                if (elemCount > Package.Limits.MaxXmlNodes) return false;

                if (tag.SequenceEqual("w:pStyle"u8) && !seenPStyle)
                {
                    seenPStyle = true;
                    if (!ReadAttrAndEnd(attrsStart, "w"u8, "val"u8, false, out var val, out bool sc)) return false;
                    if (!val.IsEmpty) pstyleId = InternAsciiOrDecode(val);
                    if (!sc && !SkipElementBody("w:pStyle"u8, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:outlineLvl"u8) && !seenOutline)
                {
                    seenOutline = true;
                    if (!ReadAttrAndEnd(attrsStart, "w"u8, "val"u8, false, out var val, out bool sc)) return false;
                    if (TryDecodeAttrString(val, out var raw) && byte.TryParse(raw, CultureInfo.InvariantCulture, out var outline))
                    {
                        hasDirectOutline = true;
                        directOutlineVal = outline < 9 ? (byte)(outline + 1) : null;
                    }
                    if (!sc && !SkipElementBody("w:outlineLvl"u8, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:numPr"u8) && !seenNumPr)
                {
                    seenNumPr = true;
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (!sc && !TryReadNumPr(ref directNumId, ref directIlvl, ref elemCount)) return false;
                }
                else
                {
                    if (!SkipRestOfElement(attrsStart, tag, ref elemCount)) return false;
                }
            }
            return false;
        }

        private bool TryReadNumPr(ref ulong? directNumId, ref int? directIlvl, ref int elemCount)
        {
            bool seenNumId = false;
            bool seenIlvl = false;
            while (_pos < _span.Length)
            {
                if (!MoveToNextTag(out bool isClose)) return false;
                if (isClose) return ReadCloseTag(out var cn) && cn.SequenceEqual("w:numPr"u8);

                if (!ReadStartTagName(out var tag, out int attrsStart)) return false;
                elemCount++;
                if (elemCount > Package.Limits.MaxXmlNodes) return false;

                if (tag.SequenceEqual("w:numId"u8) && !seenNumId)
                {
                    seenNumId = true;
                    if (!ReadAttrAndEnd(attrsStart, "w"u8, "val"u8, false, out var val, out bool sc)) return false;
                    if (TryParseUlongSpan(val, out ulong nid)) directNumId = nid;
                    if (!sc && !SkipElementBody("w:numId"u8, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:ilvl"u8) && !seenIlvl)
                {
                    seenIlvl = true;
                    if (!ReadAttrAndEnd(attrsStart, "w"u8, "val"u8, false, out var val, out bool sc)) return false;
                    if (TryParseUlongSpan(val, out ulong il)) directIlvl = (int)Math.Min(il, int.MaxValue);
                    if (!sc && !SkipElementBody("w:ilvl"u8, ref elemCount)) return false;
                }
                else
                {
                    if (!SkipRestOfElement(attrsStart, tag, ref elemCount)) return false;
                }
            }
            return false;
        }

        private bool TryReadParaChild(
            ReadOnlySpan<byte> tag, int attrsStart, Style baseStyle, List<Inline> output, ref int elemCount)
        {
            if (tag.SequenceEqual("w:r"u8))
            {
                if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                return sc || TryReadRun(baseStyle, output, ref elemCount);
            }
            if (tag.SequenceEqual("w:hyperlink"u8))
            {
                if (!ReadHyperlinkAttrs(attrsStart, out var target, out bool sc)) return false;
                if (sc)
                {
                    if (target is not null) output.Add(new Inline.Link([], target));
                    return true;
                }
                var inner = new List<Inline>();
                if (!TryReadInlineContainer("w:hyperlink"u8, baseStyle, inner, ref elemCount)) return false;
                if (target is not null) output.Add(new Inline.Link(inner, target));
                else output.AddRange(inner);
                return true;
            }
            if (tag.SequenceEqual("w:bookmarkStart"u8))
            {
                if (!ReadAttrAndEnd(attrsStart, "w"u8, "name"u8, false, out var val, out bool sc)) return false;
                if (TryDecodeAttrString(val, out var name) && name.Length > 0 && name != "_GoBack")
                    output.Add(new Inline.Anchor(name));
                return sc || SkipElementBody("w:bookmarkStart"u8, ref elemCount);
            }
            if (tag.SequenceEqual("w:sdt"u8))
            {
                if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                return sc || TryReadSdtInlines(baseStyle, output, ref elemCount);
            }
            if (tag.SequenceEqual("w:smartTag"u8) || tag.SequenceEqual("w:ins"u8) ||
                tag.SequenceEqual("w:bdo"u8) || tag.SequenceEqual("w:dir"u8) ||
                tag.SequenceEqual("w:moveTo"u8) || tag.SequenceEqual("w:customXml"u8))
            {
                if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                return sc || TryReadInlineContainer(tag, baseStyle, output, ref elemCount);
            }
            if (tag.SequenceEqual("w:fldSimple"u8) ||
                tag.SequenceEqual("mc:AlternateContent"u8) ||
                tag.SequenceEqual("m:oMath"u8) ||
                tag.SequenceEqual("m:oMathPara"u8))
            {
                return false;
            }
            if (tag.StartsWith("w:"u8))
            {
                return SkipRestOfElement(attrsStart, tag, ref elemCount);
            }
            return false;
        }

        private bool TryReadInlineContainer(
            ReadOnlySpan<byte> stopTag, Style baseStyle, List<Inline> output, ref int elemCount)
        {
            while (_pos < _span.Length)
            {
                if (!MoveToNextTag(out bool isClose)) return false;
                if (isClose) return ReadCloseTag(out var cn) && cn.SequenceEqual(stopTag);

                if (!ReadStartTagName(out var tag, out int attrsStart)) return false;
                elemCount++;
                if (elemCount > Package.Limits.MaxXmlNodes) return false;
                if (tag.SequenceEqual("w:pPr"u8))
                {
                    if (!SkipRestOfElement(attrsStart, tag, ref elemCount)) return false;
                    continue;
                }
                if (!TryReadParaChild(tag, attrsStart, baseStyle, output, ref elemCount)) return false;
            }
            return false;
        }

        private bool TryReadSdtInlines(Style baseStyle, List<Inline> output, ref int elemCount)
        {
            while (_pos < _span.Length)
            {
                if (!MoveToNextTag(out bool isClose)) return false;
                if (isClose) return ReadCloseTag(out var cn) && cn.SequenceEqual("w:sdt"u8);

                if (!ReadStartTagName(out var tag, out int attrsStart)) return false;
                elemCount++;
                if (elemCount > Package.Limits.MaxXmlNodes) return false;

                if (tag.SequenceEqual("w:sdtContent"u8))
                {
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (!sc && !TryReadInlineContainer("w:sdtContent"u8, baseStyle, output, ref elemCount)) return false;
                }
                else
                {
                    if (!SkipRestOfElement(attrsStart, tag, ref elemCount)) return false;
                }
            }
            return false;
        }

        private bool TryReadRun(Style baseStyle, List<Inline> output, ref int elemCount)
        {
            Style style = baseStyle;
            bool seenRPr = false;

            while (_pos < _span.Length)
            {
                if (!MoveToNextTag(out bool isClose)) return false;
                if (isClose) return ReadCloseTag(out var cn) && cn.SequenceEqual("w:r"u8);

                if (!ReadStartTagName(out var tag, out int attrsStart)) return false;
                elemCount++;
                if (elemCount > Package.Limits.MaxXmlNodes) return false;

                if (tag.SequenceEqual("w:t"u8))
                {
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (!sc)
                    {
                        if (!TryReadSimpleText("w:t"u8, out var rawText)) return false;
                        string cleaned = Text.CleanText(rawText);
                        if (cleaned.Length > 0) output.Add(new Inline.Text(cleaned, style));
                    }
                }
                else if (tag.SequenceEqual("w:rPr"u8))
                {
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (!seenRPr)
                    {
                        seenRPr = true;
                        if (!sc && !TryReadRPr(baseStyle, out style, ref elemCount)) return false;
                    }
                    else if (!sc && !SkipElementBody("w:rPr"u8, ref elemCount))
                    {
                        return false;
                    }
                }
                else if (tag.SequenceEqual("w:tab"u8) || tag.SequenceEqual("w:ptab"u8))
                {
                    output.Add(Inline.Plain(" "));
                    if (!SkipRestOfElement(attrsStart, tag, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:br"u8) || tag.SequenceEqual("w:cr"u8))
                {
                    output.Add(new Inline.LineBreak());
                    if (!SkipRestOfElement(attrsStart, tag, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:footnoteReference"u8))
                {
                    if (!ReadAttrAndEnd(attrsStart, "w"u8, "id"u8, false, out var val, out bool sc)) return false;
                    if (TryDecodeAttrString(val, out var fnId) && !val.IsEmpty)
                        output.Add(new Inline.NoteRef($"fn{fnId}"));
                    if (!sc && !SkipElementBody(tag, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:endnoteReference"u8))
                {
                    if (!ReadAttrAndEnd(attrsStart, "w"u8, "id"u8, false, out var val, out bool sc)) return false;
                    if (TryDecodeAttrString(val, out var enId) && !val.IsEmpty)
                        output.Add(new Inline.NoteRef($"en{enId}"));
                    if (!sc && !SkipElementBody(tag, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:drawing"u8) || tag.SequenceEqual("w:pict"u8) ||
                         tag.SequenceEqual("w:object"u8) || tag.SequenceEqual("w:fldChar"u8) ||
                         tag.SequenceEqual("w:instrText"u8) || !tag.StartsWith("w:"u8))
                {
                    return false;
                }
                else
                {
                    if (!SkipRestOfElement(attrsStart, tag, ref elemCount)) return false;
                }
            }
            return false;
        }

        private bool TryReadRPr(Style baseStyle, out Style resolved, ref int elemCount)
        {
            resolved = baseStyle;
            string? rstyleId = null;
            bool seenRStyle = false;
            bool? b = null, i = null, strike = null, dstrike = null;

            while (_pos < _span.Length)
            {
                if (!MoveToNextTag(out bool isClose)) return false;
                if (isClose)
                {
                    if (!ReadCloseTag(out var cn) || !cn.SequenceEqual("w:rPr"u8)) return false;
                    var charParity = rstyleId is not null ? GetCachedCharToggles(rstyleId) : new Toggles();
                    var delta = new StyleDelta(
                        b, i,
                        strike is not null || dstrike is not null ? (strike ?? false) || (dstrike ?? false) : null);
                    resolved = delta.Apply(charParity.ApplyOver(baseStyle));
                    return true;
                }

                if (!ReadStartTagName(out var tag, out int attrsStart)) return false;
                elemCount++;
                if (elemCount > Package.Limits.MaxXmlNodes) return false;

                if (tag.SequenceEqual("w:rStyle"u8) && !seenRStyle)
                {
                    seenRStyle = true;
                    if (!ReadAttrAndEnd(attrsStart, "w"u8, "val"u8, false, out var val, out bool sc)) return false;
                    if (!val.IsEmpty) rstyleId = InternAsciiOrDecode(val);
                    if (!sc && !SkipElementBody(tag, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:b"u8) && b is null)
                {
                    if (!ReadOnOffAndEnd(attrsStart, out bool on, out bool sc)) return false;
                    b = on;
                    if (!sc && !SkipElementBody(tag, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:i"u8) && i is null)
                {
                    if (!ReadOnOffAndEnd(attrsStart, out bool on, out bool sc)) return false;
                    i = on;
                    if (!sc && !SkipElementBody(tag, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:strike"u8) && strike is null)
                {
                    if (!ReadOnOffAndEnd(attrsStart, out bool on, out bool sc)) return false;
                    strike = on;
                    if (!sc && !SkipElementBody(tag, ref elemCount)) return false;
                }
                else if (tag.SequenceEqual("w:dstrike"u8) && dstrike is null)
                {
                    if (!ReadOnOffAndEnd(attrsStart, out bool on, out bool sc)) return false;
                    dstrike = on;
                    if (!sc && !SkipElementBody(tag, ref elemCount)) return false;
                }
                else
                {
                    if (!SkipRestOfElement(attrsStart, tag, ref elemCount)) return false;
                }
            }
            return false;
        }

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
                while (p < _span.Length && _span[p] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'=' or (byte)'>' or (byte)'/')) p++;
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
                        while (p < _span.Length && _span[p] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'>' or (byte)'/')) p++;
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

        private bool TryReadSimpleText(ReadOnlySpan<byte> expectedEndTag, out string text)
        {
            text = "";
            int start = _pos;
            while (_pos < _span.Length)
            {
                int lt = _span[_pos..].IndexOf((byte)'<');
                if (lt < 0) return false;
                int tagPos = _pos + lt;
                if (tagPos + 1 >= _span.Length) return false;
                if (_span[tagPos + 1] == (byte)'/' &&
                    tagPos + 2 + expectedEndTag.Length < _span.Length)
                {
                    var raw = _span[start..tagPos];
                    _pos = tagPos;
                    if (!ReadCloseTag(out var cn) || !cn.SequenceEqual(expectedEndTag)) return false;
                    return TryDecodeElementText(raw, out text);
                }
                return false; // nested child or PI inside w:t -> fallback
            }
            return false;
        }

        private bool TryDecodeElementText(ReadOnlySpan<byte> raw, out string text)
        {
            text = "";
            if (raw.IsEmpty) return true;
            if (raw.IndexOfAny(TextSpecialBytes) < 0)
            {
                text = Encoding.UTF8.GetString(raw);
                return true;
            }
            if (raw.IndexOf((byte)'&') < 0)
            {
                // CleanText handles \r, \n cleanly
                text = Encoding.UTF8.GetString(raw);
                return true;
            }
            return UnescapeXmlUtf8(raw, out text);
        }

        private static bool TryDecodeAttrString(ReadOnlySpan<byte> raw, out string value)
        {
            value = "";
            if (raw.IsEmpty) return true;
            if (raw.IndexOf((byte)'&') < 0)
            {
                value = Encoding.UTF8.GetString(raw);
                return true;
            }
            return UnescapeXmlUtf8(raw, out value);
        }

        private static bool UnescapeXmlUtf8(ReadOnlySpan<byte> raw, out string result)
        {
            string s = Encoding.UTF8.GetString(raw);
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c != '&')
                {
                    sb.Append(c);
                    continue;
                }
                int semi = s.IndexOf(';', i + 1);
                if (semi < 0)
                {
                    result = "";
                    return false;
                }
                var ent = s.AsSpan(i + 1, semi - i - 1);
                if (ent.SequenceEqual("amp")) sb.Append('&');
                else if (ent.SequenceEqual("lt")) sb.Append('<');
                else if (ent.SequenceEqual("gt")) sb.Append('>');
                else if (ent.SequenceEqual("quot")) sb.Append('"');
                else if (ent.SequenceEqual("apos")) sb.Append('\'');
                else if (ent.Length >= 2 && ent[0] == '#')
                {
                    int cp;
                    if (ent[1] is 'x' or 'X')
                    {
                        if (!int.TryParse(ent[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out cp))
                        {
                            result = "";
                            return false;
                        }
                    }
                    else if (!int.TryParse(ent[1..], NumberStyles.None, CultureInfo.InvariantCulture, out cp))
                    {
                        result = "";
                        return false;
                    }
                    if (cp is <= 0 or > 0x10FFFF || (cp is >= 0xD800 and <= 0xDFFF))
                    {
                        result = "";
                        return false;
                    }
                    sb.Append(char.ConvertFromUtf32(cp));
                }
                else
                {
                    result = "";
                    return false;
                }
                i = semi;
            }
            result = sb.ToString();
            return true;
        }

        private bool MoveToNextTag(out bool isClose)
        {
            isClose = false;
            while (_pos < _span.Length)
            {
                int lt = _span[_pos..].IndexOf((byte)'<');
                if (lt < 0) { _pos = _span.Length; return false; }
                _pos += lt;
                if (_pos + 1 >= _span.Length) return false;
                byte b = _span[_pos + 1];
                if (b == (byte)'?')
                {
                    if (!SkipPi()) return false;
                    continue;
                }
                if (b == (byte)'!') return false;
                isClose = b == (byte)'/';
                return true;
            }
            return false;
        }

        private bool SkipPi()
        {
            int end = _span[(_pos + 2)..].IndexOf("?>"u8);
            if (end < 0) return false;
            _pos += 2 + end + 2;
            return true;
        }

        private bool ReadStartTagName(out ReadOnlySpan<byte> name, out int attrsStart)
        {
            int p = _pos + 1;
            int nStart = p;
            while (p < _span.Length && _span[p] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'>' or (byte)'/')) p++;
            if (p == nStart || p >= _span.Length)
            {
                name = default;
                attrsStart = 0;
                return false;
            }
            name = _span[nStart..p];
            attrsStart = p;
            return true;
        }

        private bool ReadCloseTag(out ReadOnlySpan<byte> name)
        {
            int p = _pos + 2;
            int nStart = p;
            while (p < _span.Length && _span[p] != (byte)'>') p++;
            if (p >= _span.Length) { name = default; return false; }
            name = TrimAscii(_span[nStart..p]);
            _pos = p + 1;
            return true;
        }

        private bool ReadEndOfTagAttrs(int attrsStart, out bool selfClose)
        {
            int p = attrsStart;
            byte quote = 0;
            while (p < _span.Length)
            {
                byte ch = _span[p++];
                if (quote != 0)
                {
                    if (ch == quote) quote = 0;
                }
                else if (ch is (byte)'"' or (byte)'\'') quote = ch;
                else if (ch == (byte)'>')
                {
                    selfClose = p - 2 >= attrsStart && _span[p - 2] == (byte)'/';
                    _pos = p;
                    return true;
                }
            }
            selfClose = false;
            return false;
        }

        private bool ReadOnOffAndEnd(int attrsStart, out bool on, out bool selfClose)
        {
            if (!ReadAttrAndEnd(attrsStart, "w"u8, "val"u8, false, out var val, out selfClose))
            {
                on = false;
                return false;
            }
            if (val.IsEmpty)
            {
                // Distinguish absent attribute vs empty val=""? Note: <w:b/> is true, <w:b w:val="0"/> is false.
                on = true;
                return true;
            }
            on = !val.SequenceEqual("0"u8) && !val.SequenceEqual("false"u8) &&
                 !val.SequenceEqual("off"u8) && !val.SequenceEqual("none"u8);
            return true;
        }

        private bool ReadAttrAndEnd(
            int attrsStart, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> local, bool qualifiedOnly,
            out ReadOnlySpan<byte> val, out bool selfClose)
        {
            val = default;
            selfClose = false;
            bool hasQual = false, hasUnqual = false;
            ReadOnlySpan<byte> qualVal = default, unqualVal = default;
            int p = attrsStart;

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
                while (p < _span.Length && _span[p] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'=' or (byte)'>' or (byte)'/')) p++;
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
                        while (p < _span.Length && _span[p] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'>' or (byte)'/')) p++;
                        attrVal = _span[vStart..p];
                    }
                }
                if (!hasQual && attrName.Length == prefix.Length + 1 + local.Length &&
                    attrName[prefix.Length] == (byte)':' &&
                    attrName[..prefix.Length].SequenceEqual(prefix) &&
                    attrName[(prefix.Length + 1)..].SequenceEqual(local))
                {
                    qualVal = attrVal;
                    hasQual = true;
                }
                else if (!qualifiedOnly && !hasUnqual && attrName.SequenceEqual(local))
                {
                    unqualVal = attrVal;
                    hasUnqual = true;
                }
            }

            val = hasQual ? qualVal : (hasUnqual ? unqualVal : default);
            return true;
        }

        private bool SkipRestOfElement(int attrsStart, ReadOnlySpan<byte> openTag, ref int elemCount)
        {
            if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
            return sc || SkipElementBody(openTag, ref elemCount);
        }

        private bool SkipElementBody(ReadOnlySpan<byte> stopTag, ref int elemCount)
        {
            int depth = 1;
            while (_pos < _span.Length)
            {
                if (!MoveToNextTag(out bool isClose)) return false;
                if (isClose)
                {
                    if (!ReadCloseTag(out var cn)) return false;
                    depth--;
                    if (depth == 0) return cn.SequenceEqual(stopTag);
                }
                else
                {
                    if (!ReadStartTagName(out _, out int attrsStart)) return false;
                    elemCount++;
                    if (elemCount > Package.Limits.MaxXmlNodes) return false;
                    if (!ReadEndOfTagAttrs(attrsStart, out bool sc)) return false;
                    if (!sc) depth++;
                }
            }
            return false;
        }

        private static bool TryParseUlongSpan(ReadOnlySpan<byte> s, out ulong value)
        {
            if (s.IsEmpty || s.Length > 20)
            {
                value = 0;
                return false;
            }
            ulong n = 0;
            for (int i = 0; i < s.Length; i++)
            {
                uint d = (uint)(s[i] - (byte)'0');
                if (d > 9) { value = 0; return false; }
                n = n * 10 + d;
            }
            value = n;
            return true;
        }
    }

    private static XmlElement[]? ParseChunkBodies(
        byte[] mainBytes, byte[] prefix, byte[] suffix, List<(int Start, int End)> slices)
    {
        var bodies = new XmlElement[slices.Count];
        var nodeCounts = new int[slices.Count];
        ConvertException? fatalLimit = null;
        bool failed = false;

        Parallel.For(0, slices.Count, i =>
        {
            ParallelContext.Depth++;
            try
            {
                var (start, end) = slices[i];
                int sliceLen = end - start;
                var buf = new byte[prefix.Length + sliceLen + suffix.Length];
                Buffer.BlockCopy(prefix, 0, buf, 0, prefix.Length);
                Buffer.BlockCopy(mainBytes, start, buf, prefix.Length, sliceLen);
                Buffer.BlockCopy(suffix, 0, buf, prefix.Length + sliceLen, suffix.Length);

                var tree = XmlParser.ParseXml(buf);
                var body = tree.Find(Ns.W, "document")?.Find(Ns.W, "body");
                if (body is null)
                {
                    failed = true;
                    return;
                }
                bodies[i] = body;
                nodeCounts[i] = CountElements(body) - 1;
            }
            catch (ConvertException e) when (e.IsFatal)
            {
                Interlocked.CompareExchange(ref fatalLimit, e, null);
            }
            catch
            {
                failed = true;
            }
            finally
            {
                ParallelContext.Depth--;
            }
        });

        if (fatalLimit is not null) throw fatalLimit;
        if (failed) return null;

        long totalNodes = 2;
        for (int i = 0; i < nodeCounts.Length; i++) totalNodes += nodeCounts[i];
        if (totalNodes > Package.Limits.MaxXmlNodes)
            throw ConvertException.ResourceLimit("max_xml_nodes", $"XML element count exceeds {Package.Limits.MaxXmlNodes}");

        return bodies;
    }

    private static int CountElements(XmlElement root)
    {
        int count = 1;
        var stack = new Stack<XmlElement>(32);
        stack.Push(root);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            var children = cur.Children;
            for (int i = 0; i < children.Count; i++)
            {
                if (children[i] is XmlElement child)
                {
                    count++;
                    stack.Push(child);
                }
            }
        }
        return count;
    }

    private static void CollectRawItems(XmlElement parent, Ctx ctx, List<RawBodyItem> output)
    {
        var children = parent.Children;
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i] is not XmlElement child) continue;
            if (child.Is(Ns.Mc, "AlternateContent"))
            {
                if (ctx.AlternateBranch(child) is { } branch) CollectRawItems(branch, ctx, output);
                continue;
            }
            if (child.Is(Ns.M, "oMathPara") || child.Is(Ns.M, "oMath"))
            {
                var mathBlocks = new List<Block>();
                foreach (var tex in Omml.OmathParaToTex(child)) mathBlocks.Add(new Block.Math(tex));
                if (mathBlocks.Count > 0) output.Add(new RawBodyItem(false, null, null, mathBlocks));
                continue;
            }
            if (child.Ns != Ns.W) continue;
            switch (child.Local)
            {
                case "p":
                {
                    var (kind, pieces) = Content.ParseParagraph(child, ctx);
                    output.Add(new RawBodyItem(true, kind, pieces, null));
                    break;
                }
                case "tbl":
                    output.Add(new RawBodyItem(false, null, null, Content.ParseTable(child, ctx)));
                    break;
                case "sdt":
                    if (child.Find(Ns.W, "sdtContent") is { } content) CollectRawItems(content, ctx, output);
                    break;
                case "customXml":
                    CollectRawItems(child, ctx, output);
                    break;
            }
        }
    }

    private static void CollectBodyBlocksSequential(XmlElement parent, Ctx ctx, List<Block> blocks, Runs runs)
    {
        var children = parent.Children;
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i] is not XmlElement child) continue;
            if (child.Is(Ns.Mc, "AlternateContent"))
            {
                if (ctx.AlternateBranch(child) is { } branch) CollectBodyBlocksSequential(branch, ctx, blocks, runs);
                continue;
            }
            if (child.Is(Ns.M, "oMathPara") || child.Is(Ns.M, "oMath"))
            {
                runs.Flush(blocks);
                foreach (var tex in Omml.OmathParaToTex(child)) blocks.Add(new Block.Math(tex));
                continue;
            }
            if (child.Ns != Ns.W) continue;
            switch (child.Local)
            {
                case "p":
                {
                    var (kind, pieces) = Content.ParseParagraph(child, ctx);
                    Content.EmitParagraph(kind, pieces, blocks, runs);
                    break;
                }
                case "tbl":
                    runs.Flush(blocks);
                    blocks.AddRange(Content.ParseTable(child, ctx));
                    break;
                case "sdt":
                    if (child.Find(Ns.W, "sdtContent") is { } content)
                        CollectBodyBlocksSequential(content, ctx, blocks, runs);
                    break;
                case "customXml":
                    CollectBodyBlocksSequential(child, ctx, blocks, runs);
                    break;
            }
        }
    }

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
            headerSlice.IndexOf("xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\""u8) >= 0 ||
            headerSlice.IndexOf("xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships'"u8) >= 0;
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

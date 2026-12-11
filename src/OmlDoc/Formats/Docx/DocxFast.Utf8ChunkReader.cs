using OmlDoc.Model;

namespace OmlDoc.Formats.Docx;

internal static partial class DocxFast
{
    private ref partial struct Utf8ChunkReader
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
                        kind = ResolveParaKind(
                            pstyleId, hasDirectOutline, directOutlineVal, directNumId, directIlvl, out paraLevel);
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
                    kind = ResolveParaKind(
                        pstyleId, hasDirectOutline, directOutlineVal, directNumId, directIlvl, out paraLevel);
                    kindResolved = true;
                }
                inlines ??= [];
                if (!TryReadParaChild(tag, attrsStart, paraLevel, inlines, ref elemCount))
                    return false;
            }
            return false;
        }
    }
}

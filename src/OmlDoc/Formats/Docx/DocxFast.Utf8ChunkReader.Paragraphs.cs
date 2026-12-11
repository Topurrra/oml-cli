using System.Globalization;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Docx;

internal static partial class DocxFast
{
    private ref partial struct Utf8ChunkReader
    {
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
                    if (TryDecodeAttrString(val, out var raw)
                        && byte.TryParse(raw, CultureInfo.InvariantCulture, out var outline))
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
                    if (!sc && !TryReadInlineContainer("w:sdtContent"u8, baseStyle, output, ref elemCount))
                        return false;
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
    }
}

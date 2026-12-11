using OmlDoc.Model;

namespace OmlDoc.Formats.Pdf;

internal static partial class PdfLayout
{
    private static bool TryMatchListMarker(
        string trimmed,
        List<ListLevelState> activeStack,
        out MarkerKind kind,
        out ulong number,
        out char? bulletGlyph,
        out string? markerLabel,
        out int stripLen)
    {
        kind = MarkerKind.Bullet;
        number = 0;
        bulletGlyph = null;
        markerLabel = null;
        stripLen = 0;
        if (trimmed.Length < 2) return false;

        char first = trimmed[0];
        if (first is '•' or '◦' or '▪' or '●' or '○')
        {
            bulletGlyph = first;
            stripLen = char.IsWhiteSpace(trimmed[1]) ? 2 : 1;
            return true;
        }

        if (first == '-' && char.IsWhiteSpace(trimmed[1]))
        {
            bulletGlyph = '-';
            stripLen = 2;
            return true;
        }

        // Find '.' or ')' delimiter within first 8 chars
        int delim = -1;
        for (int i = 1; i < Math.Min(trimmed.Length, 8); i++)
        {
            char c = trimmed[i];
            if (c is '.' or ')')
            {
                delim = i;
                break;
            }
            if (!char.IsAsciiLetterOrDigit(c))
                return false;
        }

        if (delim <= 0 || delim + 1 >= trimmed.Length) return false;

        char delimCh = trimmed[delim];
        char after = trimmed[delim + 1];
        // Avoid matching decimal numbers ("0.0000004") or abbreviations ("i.e.")
        if (char.IsAsciiDigit(after)) return false;
        if (delimCh == '.' && delim + 2 < trimmed.Length && trimmed[delim + 2] == '.') return false;

        string token = trimmed[..delim];
        int skipWs = char.IsWhiteSpace(after) ? 2 : 1;
        stripLen = delim + skipWs;

        if (ulong.TryParse(
                token, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                out ulong decVal)
            && decVal > 0)
        {
            kind = MarkerKind.Decimal;
            number = decVal;
            return true;
        }

        bool activeLowerRoman = activeStack.Count > 0 && activeStack[^1].Kind == MarkerKind.LowerRoman;
        bool insideAlphaOrDecimal = activeStack.Count > 0
            && activeStack[^1].Kind is MarkerKind.LowerAlpha or MarkerKind.Decimal;

        if (TryParseRoman(token, upper: true, out ulong upRom))
        {
            if (token.Length > 1 || char.IsWhiteSpace(after)
                || (activeStack.Count > 0 && activeStack[^1].Kind == MarkerKind.UpperRoman))
            {
                kind = MarkerKind.UpperRoman;
                number = upRom;
                if (delimCh == ')') markerLabel = $"{token})";
                return true;
            }
        }

        if (TryParseRoman(token, upper: false, out ulong loRom) &&
            (token.Length > 1 || activeLowerRoman || (insideAlphaOrDecimal && token is "i")
                || (token is "i" && delimCh == '.')))
        {
            kind = MarkerKind.LowerRoman;
            number = loRom;
            if (delimCh == ')') markerLabel = $"{token})";
            return true;
        }

        if (token.Length == 1 && token[0] is >= 'a' and <= 'z' &&
            (delimCh == ')' || activeStack.Count > 0))
        {
            kind = MarkerKind.LowerAlpha;
            number = (ulong)(token[0] - 'a' + 1);
            if (delimCh == ')') markerLabel = $"{token})";
            return true;
        }

        if (token.Length == 1 && token[0] is >= 'A' and <= 'Z' && delimCh == ')')
        {
            kind = MarkerKind.UpperAlpha;
            number = (ulong)(token[0] - 'A' + 1);
            markerLabel = $"{token})";
            return true;
        }

        return false;
    }

    private static int ResolveListDepth(
        List<ListLevelState> stack,
        double minX,
        double bodySize,
        MarkerKind kind,
        ulong number,
        char? bulletGlyph)
    {
        if (stack.Count == 0)
        {
            stack.Add(new ListLevelState(minX, kind, bulletGlyph));
            return 0;
        }

        double indentThresh = Math.Max(6.0, bodySize * 0.75);

        // 1. Deeper geometric X indent
        if (minX > stack[^1].BaseX + indentThresh)
        {
            stack.Add(new ListLevelState(minX, kind, bulletGlyph));
            return stack.Count - 1;
        }

        // 2. Match existing stack level by X + compatible marker identity (unwind sub-levels)
        for (int k = stack.Count - 1; k >= 0; k--)
        {
            bool xMatches = Math.Abs(minX - stack[k].BaseX) <= Math.Max(6.0, bodySize * 0.6);
            if (!xMatches) continue;
            if (stack[k].Kind == kind && stack[k].BulletGlyph == bulletGlyph)
            {
                if (k + 1 < stack.Count)
                    stack.RemoveRange(k + 1, stack.Count - (k + 1));
                return k;
            }
        }

        // 3. Same-X hierarchical sub-list transition (e.g., 1.,2. -> a); a),b) -> i.; • -> ◦)
        var top = stack[^1];
        if (Math.Abs(minX - top.BaseX) <= Math.Max(6.0, bodySize * 0.6))
        {
            bool isSubBullet = top.Kind == MarkerKind.Bullet && kind == MarkerKind.Bullet &&
                               top.BulletGlyph is '•' or '●' or null && bulletGlyph is '◦' or '○' or '▪';
            bool isSubOrdered = number == 1 &&
                                ((top.Kind == MarkerKind.Decimal
                                  && kind is MarkerKind.LowerAlpha or MarkerKind.LowerRoman or MarkerKind.Bullet) ||
                                 (top.Kind == MarkerKind.LowerAlpha
                                  && kind is MarkerKind.LowerRoman or MarkerKind.Bullet) ||
                                 (top.Kind == MarkerKind.UpperRoman
                                  && kind is MarkerKind.LowerAlpha or MarkerKind.Decimal));

            if (isSubBullet || isSubOrdered)
            {
                stack.Add(new ListLevelState(minX, kind, bulletGlyph));
                return stack.Count - 1;
            }

            // Sibling list change at top level (e.g. 4. -> IV. -> •)
            stack[0] = new ListLevelState(minX, kind, bulletGlyph);
            if (stack.Count > 1) stack.RemoveRange(1, stack.Count - 1);
            return 0;
        }

        // Fallback for outdent above stack[0]
        stack.Clear();
        stack.Add(new ListLevelState(minX, kind, bulletGlyph));
        return 0;
    }

    private static bool TryParseRoman(string token, bool upper, out ulong value)
    {
        value = 0;
        if (string.IsNullOrEmpty(token) || token.Length > 7) return false;

        int prev = int.MaxValue;
        int total = 0;
        int i = 0;
        while (i < token.Length)
        {
            int cur = RomanDigit(token[i], upper);
            if (cur <= 0) return false;
            int next = i + 1 < token.Length ? RomanDigit(token[i + 1], upper) : 0;
            if (next < 0) return false;

            int sym;
            if (next > cur)
            {
                sym = next - cur;
                i += 2;
            }
            else
            {
                sym = cur;
                i++;
            }

            if (sym > prev && prev != int.MaxValue) return false;
            total += sym;
            prev = cur;
        }

        value = (ulong)total;
        return value > 0;
    }

    private static int RomanDigit(char c, bool upper) => upper
        ? c switch { 'I' => 1, 'V' => 5, 'X' => 10, 'L' => 50, 'C' => 100, 'D' => 500, 'M' => 1000, _ => -1 }
        : c switch { 'i' => 1, 'v' => 5, 'x' => 10, 'l' => 50, 'c' => 100, 'd' => 500, 'm' => 1000, _ => -1 };

    private static List<Inline> StripLeadingChars(List<Inline> inlines, int count)
    {
        if (count <= 0) return inlines;
        var output = new List<Inline>(inlines.Count);
        int remaining = count;
        foreach (var inline in inlines)
        {
            if (remaining <= 0) { output.Add(inline); continue; }
            if (inline is Inline.Text t)
            {
                string trimmed = t.Value.TrimStart();
                int wsLead = t.Value.Length - trimmed.Length;
                if (trimmed.Length >= remaining)
                {
                    string rest = trimmed[remaining..];
                    remaining = 0;
                    if (rest.Length > 0) output.Add(t with { Value = rest });
                }
                else
                {
                    remaining -= trimmed.Length;
                    _ = wsLead;
                }
            }
            else
            {
                output.Add(inline);
            }
        }
        return output;
    }

    private static List<Inline> MergeAdjacentSameStyle(List<Inline> inlines)
    {
        if (inlines.Count == 0) return [];
        if (inlines.Count == 1) return [inlines[0]];
        var merged = new List<Inline>(inlines.Count);
        foreach (var cur in inlines)
        {
            if (merged.Count > 0 && cur is Inline.Text ct && merged[^1] is Inline.Text pt && pt.Style == ct.Style)
            {
                merged[^1] = pt with { Value = pt.Value + ct.Value };
            }
            else
            {
                merged.Add(cur);
            }
        }
        return merged;
    }

    private static void TrimEdgeSpaces(List<Inline> inlines)
    {
        while (inlines.Count > 0 && inlines[0] is Inline.Text first)
        {
            string trimmed = first.Value.TrimStart();
            if (trimmed.Length == 0) inlines.RemoveAt(0);
            else { inlines[0] = first with { Value = trimmed }; break; }
        }
        while (inlines.Count > 0 && inlines[^1] is Inline.Text last)
        {
            string trimmed = last.Value.TrimEnd();
            if (trimmed.Length == 0) inlines.RemoveAt(inlines.Count - 1);
            else { inlines[^1] = last with { Value = trimmed }; break; }
        }
    }
}

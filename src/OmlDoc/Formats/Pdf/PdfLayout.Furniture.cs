using System.Text;

namespace OmlDoc.Formats.Pdf;

/// Running headers, footers and page numbers ("page furniture"), dropped before assembly.
///
/// Two signals, each conservative on its own:
/// - Repetition: a line at body size or smaller in the top or bottom 15% of the page whose text (digits masked)
///   recurs at about the same height on at least 40% of the pages (and at least two).
/// - Page numbers: a short line in the top or bottom 9% that reads as a page number ("12", "Page 3 of 9", "- iv -").
/// A header on a single page with no such text cannot be told from content by position alone, so it is kept.
internal static partial class PdfLayout
{
    private const double FurnitureBand = 0.09;
    private const double RepeatBand = 0.15;

    /// Opt-in position-only rule (ConvertOptions.StripPageHeaders): a block of 1 to 4 text rows in the outer band of
    /// the page, set apart from the next line by more than this many normal line pitches, is a running header or footer
    /// even when it occurs on one page only.
    /// The rule also takes a block in the outer 12.5% of the page, up to 4 rows, set in a larger type than the body
    /// (running titles are often bold), and works on a page of two lines.
    private const double EdgeGapPitches = 1.4;
    private const double EdgeBand = 0.125;
    private const int EdgeRows = 4;
    private const double EdgeFont = 1.5;

    /// A one-inch margin on a letter page is 9.1% of its height, so page numbers set on the margin line were just
    /// outside the 9% band. The wider band applies to page numbers only and is off in the compatibility preset.
    private static double PageNumberBand => TableAnalysis ? 0.125 : FurnitureBand;

    private static void MarkPageFurniture(List<VisualLine>[] pageLines, PdfPageExtract[] pages, double bodySize,
        bool stripSinglePageHeaders)
    {
        var boxes = new (double Bottom, double Top)[pages.Length];
        for (int p = 0; p < pages.Length; p++)
            boxes[p] = PageExtent(pages[p]);

        if (pages.Length >= 2) MarkRepeated(pageLines, boxes, bodySize);

        for (int p = 0; p < pageLines.Length; p++)
        {
            var lines = pageLines[p];
            if (lines.Count < (stripSinglePageHeaders ? 2 : 3)) continue;
            var (bottom, top) = boxes[p];
            double h = top - bottom;
            if (h <= 0) continue;
            var sorted = new List<VisualLine>(lines.Count);
            bool outside = false;
            foreach (var l in lines)
            {
                if (l.Table is not null || l.PlainText.Length == 0) continue;
                if (l.BaseY > top + 0.05 * h || l.BaseY < bottom - 0.05 * h) outside = true;
                sorted.Add(l);
            }
            // Coordinates that leave the page box mean a turned or transformed page: positions say nothing.
            if (outside || sorted.Count < (stripSinglePageHeaders ? 2 : 3)) continue;
            sorted.Sort(static (a, b) => b.BaseY.CompareTo(a.BaseY));

            if (sorted.Count >= 3)
            {
                MarkPageNumber(sorted, top, h, bodySize, fromTop: true);
                MarkPageNumber(sorted, bottom, h, bodySize, fromTop: false);
            }
            if (stripSinglePageHeaders)
            {
                MarkEdgeBlock(sorted, top, h, bodySize, fromTop: true);
                MarkEdgeBlock(sorted, bottom, h, bodySize, fromTop: false);
            }
        }

        foreach (var lines in pageLines)
            lines.RemoveAll(static l => l.Furniture);
    }

    private static (double Bottom, double Top) PageExtent(PdfPageExtract page) =>
        page.MediaBox is { Length: 4 } b ? (Math.Min(b[1], b[3]), Math.Max(b[1], b[3])) : (0, 792);

    /// Marks page-number lines among the two outermost text rows at the top or the bottom of the page.
    private static void MarkPageNumber(List<VisualLine> sorted, double edge, double h, double bodySize, bool fromTop)
    {
        int n = sorted.Count;
        int step = fromTop ? 1 : -1;
        int rows = 0;
        double lastY = double.NaN;
        for (int k = fromTop ? 0 : n - 1; k >= 0 && k < n; k += step)
        {
            var l = sorted[k];
            if (l.Furniture) continue;
            if ((fromTop ? edge - l.BaseY : l.BaseY - edge) > PageNumberBand * h) return;
            if (double.IsNaN(lastY) || Math.Abs(lastY - l.BaseY) > l.BaseFontSize * 0.5) rows++;
            if (rows > 2) return;
            lastY = l.BaseY;
            if (l.BaseFontSize <= bodySize * 1.1 && IsPageNumber(l.PlainText)) l.Furniture = true;
        }
    }

    /// Marks the outermost block of up to 3 text rows when it sits in the edge band and is set apart from the body.
    private static void MarkEdgeBlock(List<VisualLine> sorted, double edge, double h, double bodySize, bool fromTop)
    {
        int n = sorted.Count;
        int step = fromTop ? 1 : -1;
        int rows = 0;
        double lastY = double.NaN;
        var block = new List<VisualLine>(3);
        VisualLine? next = null;
        for (int k = fromTop ? 0 : n - 1; k >= 0 && k < n; k += step)
        {
            var l = sorted[k];
            if (l.Furniture) continue;
            bool newRow = double.IsNaN(lastY) || Math.Abs(lastY - l.BaseY) > l.BaseFontSize * 0.5;
            bool inBand = (fromTop ? edge - l.BaseY : l.BaseY - edge) <= EdgeBand * h;
            // The block ends where the band ends, a fourth row starts, or the next row is far enough away.
            if (newRow && block.Count > 0
                && (!inBand || rows >= EdgeRows || Math.Abs(lastY - l.BaseY) > EdgeGapPitches * 1.2 * bodySize))
            {
                next = l;
                break;
            }
            if (!inBand || l.BaseFontSize > bodySize * EdgeFont) return;
            if (newRow) { rows++; lastY = l.BaseY; }
            block.Add(l);
        }
        if (next is null || block.Count == 0 || rows > EdgeRows) return;
        // Gap from the block's innermost row to the first line of the body.
        if (Math.Abs(lastY - next.BaseY) <= EdgeGapPitches * 1.2 * bodySize) return;
        foreach (var l in block) l.Furniture = true;
    }

    /// Drops a page number at either end of a masked line, so "# journal of x" (even pages) and "journal of x #"
    /// (odd pages) share a key. A line left with no letter keeps its key.
    private static string TrimPageNumbers(string key)
    {
        var k = key.AsSpan();
        if (k.StartsWith("# ")) k = k[2..];
        if (k.EndsWith(" #")) k = k[..^2];
        if (k.Length == key.Length) return key;
        foreach (char c in k)
        {
            if (char.IsLetter(c)) return k.ToString();
        }
        return key;
    }

    private static void MarkRepeated(List<VisualLine>[] pageLines, (double Bottom, double Top)[] boxes, double bodySize)
    {
        var seen = new Dictionary<(bool Large, string Text), List<(int Page, VisualLine Line)>>();
        for (int p = 0; p < pageLines.Length; p++)
        {
            var (bottom, top) = boxes[p];
            double h = top - bottom;
            foreach (var l in pageLines[p])
            {
                if (l.Table is not null || l.PlainText.Length == 0) continue;
                if (l.BaseY < top - RepeatBand * h && l.BaseY > bottom + RepeatBand * h) continue;
                // Running titles can be larger than body type. Require exact repeats in the outer
                // margin so numbered section titles such as "Chapter 1" and "Chapter 2" survive.
                bool large = l.BaseFontSize > bodySize * 1.1;
                if (large && (!TableAnalysis || l.BaseFontSize > bodySize * EdgeFont ||
                    l.BaseY < top - 0.05 * h || l.BaseY > top)) continue;
                string key = large ? l.PlainText : MaskDigits(l.PlainText);
                if (TableAnalysis && !large) key = TrimPageNumbers(key);
                if (key.Length == 0 || key.Length > 200) continue;
                if (!seen.TryGetValue((large, key), out var list)) seen[(large, key)] = list = [];
                list.Add((p, l));
            }
        }
        int need = Math.Max(2, (int)Math.Ceiling(pageLines.Length * 0.4));
        foreach (var list in seen.Values)
        {
            if (list.Count < need) continue;
            int pagesWith = 0, last = -1;
            foreach (var (pg, _) in list)
            {
                if (pg != last) { pagesWith++; last = pg; }
            }
            if (pagesWith < need) continue;
            var ys = list.Select(static e => e.Line.BaseY).OrderBy(static y => y).ToArray();
            double median = ys[ys.Length / 2];
            int near = ys.Count(y => Math.Abs(y - median) <= 6);
            if (near < need) continue;
            foreach (var (_, l) in list)
            {
                if (Math.Abs(l.BaseY - median) <= 6) l.Furniture = true;
            }
        }
    }

    /// Lower-case text with digit runs replaced by '#', spaces collapsed: page 3 and page 4 headers share a key.
    private static string MaskDigits(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool space = false, digit = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c)) { space = sb.Length > 0; digit = false; continue; }
            if (space) { sb.Append(' '); space = false; }
            if (char.IsDigit(c))
            {
                if (!digit) sb.Append('#');
                digit = true;
                continue;
            }
            digit = false;
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    /// "12", "- 12 -", "Page 3", "Page 3 of 9", "3 / 9", "p. 4", "iv", "[7]".
    private static bool IsPageNumber(string text)
    {
        var t = text.AsSpan().Trim();
        if (t.Length == 0 || t.Length > 24) return false;
        t = t.Trim("-–—|[]()<>•·. ");
        if (t.Length == 0) return false;
        ReadOnlySpan<string> words = [
            "page ", "pages ", "pg. ", "pg ", "p. ", "p ", "seite ", "página ", "pagina ", "page", "p."];
        foreach (var w in words)
        {
            if (t.StartsWith(w, StringComparison.OrdinalIgnoreCase)) { t = t[w.Length..].TrimStart(); break; }
        }
        int i = 0;
        while (i < t.Length && char.IsAsciiDigit(t[i])) i++;
        if (i == 0)
        {
            // Roman numerals alone.
            if (t.Length > 7) return false;
            foreach (char c in t)
            {
                if (char.ToLowerInvariant(c) is not ('i' or 'v' or 'x' or 'l')) return false;
            }
            return TryParseRoman(t.ToString().ToLowerInvariant(), upper: false, out _);
        }
        if (i > 4) return false;
        var rest = t[i..].Trim();
        if (rest.Length == 0) return true;
        ReadOnlySpan<string> ofs = ["of ", "/ ", "/", "de ", "von "];
        foreach (var w in ofs)
        {
            if (!rest.StartsWith(w, StringComparison.OrdinalIgnoreCase)) continue;
            var num = rest[w.Length..].Trim();
            if (num.Length is 0 or > 4) return false;
            foreach (char c in num)
            {
                if (!char.IsAsciiDigit(c)) return false;
            }
            return true;
        }
        return false;
    }
}

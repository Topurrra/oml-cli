using System.Text;

namespace OmlDoc.Formats.Pdf;

/// Running headers, footers and page numbers ("page furniture"), dropped before assembly.
///
/// Two signals, each conservative on its own:
/// - Repetition: a line at body size or smaller in the top or bottom 15% of the page whose text (digits masked)
///   recurs at about the same height on at least 40% of the pages (and at least two).
/// - Page numbers: a short line in the top or bottom 9% that reads as a page number ("12", "Page 3 of 9", "- iv -").
/// - Signed lines: a block set apart at the page edge whose text says what it is (a cite-this notice, a copyright
///   line, a DOI, a journal citation). Off in the compatibility preset.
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

    /// A signed block has at most this many rows; a deeper block at the edge is body text or footnotes.
    private const int SignedRows = 3;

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
                if (SignedLines)
                {
                    MarkSignedBlock(sorted, top, h, bodySize, fromTop: true);
                    MarkSignedBlock(sorted, bottom, h, bodySize, fromTop: false);
                }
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

    /// Marks the block of up to 3 rows at the top or bottom edge when it is set apart from the body like an edge block
    /// and its text says it is a running line. A row with a notice ("Please cite this article", "Downloaded from") or a
    /// copyright line takes the whole block with it; a row with only a DOI, ISSN, ISBN, arXiv id or journal citation
    /// is dropped on its own, and only as the outermost row. A block with a footnote marker is kept.
    private static void MarkSignedBlock(List<VisualLine> sorted, double edge, double h, double bodySize, bool fromTop)
    {
        int n = sorted.Count;
        int step = fromTop ? 1 : -1;
        double apartGap = EdgeGapPitches * 1.2 * bodySize;
        var rows = new List<List<VisualLine>>(SignedRows);
        double lastY = double.NaN;
        bool apart = false;
        for (int k = fromTop ? 0 : n - 1; k >= 0 && k < n; k += step)
        {
            var l = sorted[k];
            if (l.Furniture) continue;
            bool newRow = double.IsNaN(lastY) || Math.Abs(lastY - l.BaseY) > l.BaseFontSize * 0.5;
            if (newRow && rows.Count > 0 && Math.Abs(lastY - l.BaseY) > apartGap)
            {
                apart = true;
                break;
            }
            if (newRow && rows.Count == SignedRows) return;
            if ((fromTop ? edge - l.BaseY : l.BaseY - edge) > EdgeBand * h || l.BaseFontSize > bodySize * EdgeFont)
                return;
            if (newRow)
            {
                rows.Add([]);
                lastY = l.BaseY;
            }
            rows[^1].Add(l);
        }
        if (!apart || rows.Count == 0) return;

        var kinds = new Signature[rows.Count];
        bool notice = false;
        for (int r = 0; r < rows.Count; r++)
        {
            foreach (var l in rows[r])
            {
                if (StartsWithNoteMarker(l)) return;
                var kind = SignatureOf(l.PlainText);
                if (kind > kinds[r]) kinds[r] = kind;
            }
            notice |= kinds[r] == Signature.Notice;
        }
        for (int r = 0; r < rows.Count; r++)
        {
            if (!notice && (kinds[r] == Signature.None || r > 0)) continue;
            foreach (var l in rows[r]) l.Furniture = true;
        }
    }

    private enum Signature { None, Reference, Notice }

    /// Reference: a DOI, ISSN, ISBN or arXiv id, or a journal citation (a year with a volume and page range, or
    /// with "vol.", "no." or "pp."), unless it reads as an entry of a reference list ("[7] ...", or a sentence
    /// that ends with a full stop). Notice: a cite-this or download notice, or a copyright line.
    private static Signature SignatureOf(string text)
    {
        if (text.Length < 4 || text.Length > 400) return Signature.None;
        string t = text.ToLowerInvariant();
        ReadOnlySpan<string> notices =
        [
            "please cite this article", "cite this article as", "downloaded from", "accepted manuscript",
            "author manuscript", "article in press", "all rights reserved",
            "contents lists available at", "journal homepage", "for personal use only", "copyright", "published by",
        ];
        foreach (var w in notices)
        {
            if (t.Contains(w, StringComparison.Ordinal)) return Signature.Notice;
        }
        if (t.Contains('©') || t.Contains("(c) 19", StringComparison.Ordinal)
            || t.Contains("(c) 20", StringComparison.Ordinal))
            return Signature.Notice;

        var trimmed = t.AsSpan().Trim();
        if (trimmed.EndsWith(".") || trimmed.StartsWith("[")) return Signature.None;
        if (t.Contains("doi.org/10.", StringComparison.Ordinal) || IdAfter(t, "doi", "10.") || IdAfter(t, "arxiv", "") ||
            IdAfter(t, "issn", "") || IdAfter(t, "isbn", ""))
            return Signature.Reference;
        if (HasYear(t) && (HasPageRange(t) || IdAfter(t, "vol.", "") || IdAfter(t, "volume", "") ||
            IdAfter(t, "no.", "") || IdAfter(t, "pp.", "")))
            return Signature.Reference;
        return Signature.None;
    }

    /// The word `word` (not inside a longer word), then spaces, ':' or '.', then `prefix` and a digit.
    private static bool IdAfter(string t, string word, string prefix)
    {
        for (int i = t.IndexOf(word, StringComparison.Ordinal); i >= 0;
             i = t.IndexOf(word, i + 1, StringComparison.Ordinal))
        {
            if (i > 0 && char.IsLetter(t[i - 1])) continue;
            int j = i + word.Length;
            while (j < t.Length && t[j] is ' ' or ':' or '.') j++;
            if (!t.AsSpan(j).StartsWith(prefix, StringComparison.Ordinal)) continue;
            j += prefix.Length;
            if (j < t.Length && char.IsAsciiDigit(t[j])) return true;
        }
        return false;
    }

    /// A four-digit year from 1900 to 2099 standing alone.
    private static bool HasYear(string t)
    {
        for (int i = 0; i + 4 <= t.Length; i++)
        {
            if (i > 0 && char.IsAsciiDigit(t[i - 1])) continue;
            if (i + 4 < t.Length && char.IsAsciiDigit(t[i + 4])) continue;
            if (!(t[i] == '1' && t[i + 1] == '9' || t[i] == '2' && t[i + 1] == '0')) continue;
            if (char.IsAsciiDigit(t[i + 2]) && char.IsAsciiDigit(t[i + 3])) return true;
        }
        return false;
    }

    /// A page range after a comma or colon: "24, 1-9", "12:345–367". A date ("2023-02-17") or a time ("2019 - 00:12")
    /// is not one.
    private static bool HasPageRange(string t)
    {
        for (int i = 0; i < t.Length; i++)
        {
            if (t[i] is not (',' or ':')) continue;
            int j = i + 1;
            while (j < t.Length && t[j] == ' ') j++;
            int a = j;
            while (j < t.Length && char.IsAsciiDigit(t[j])) j++;
            if (j == a || j - a > 5) continue;
            while (j < t.Length && t[j] == ' ') j++;
            if (j >= t.Length || t[j] is not ('-' or '–')) continue;
            j++;
            while (j < t.Length && t[j] == ' ') j++;
            int b = j;
            while (j < t.Length && char.IsAsciiDigit(t[j])) j++;
            if (j == b || j < t.Length && t[j] is '-' or '–' or ':' or '/') continue;
            return true;
        }
        return false;
    }

    /// A footnote starts with a raised small number or a note symbol; footnotes are content.
    private static bool StartsWithNoteMarker(VisualLine l)
    {
        var t = l.PlainText.AsSpan().TrimStart();
        if (t.Length > 0 && t[0] is '*' or '†' or '‡' or '§' or '¶') return true;
        if (l.Runs.Count == 0) return false;
        var first = l.Runs[0];
        foreach (var r in l.Runs)
        {
            if (r.X < first.X) first = r;
        }
        return IsSuperscriptNoteCandidate(first, l.BaseY, l.BaseFontSize, out _);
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
        var seen = new Dictionary<string, List<(int Page, VisualLine Line)>>(StringComparer.Ordinal);
        for (int p = 0; p < pageLines.Length; p++)
        {
            var (bottom, top) = boxes[p];
            double h = top - bottom;
            foreach (var l in pageLines[p])
            {
                if (l.Table is not null || l.PlainText.Length == 0 || l.BaseFontSize > bodySize * 1.1) continue;
                if (l.BaseY < top - RepeatBand * h && l.BaseY > bottom + RepeatBand * h) continue;
                string key = MaskDigits(l.PlainText);
                if (TableAnalysis) key = TrimPageNumbers(key);
                if (key.Length == 0 || key.Length > 200) continue;
                if (!seen.TryGetValue(key, out var list)) seen[key] = list = [];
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

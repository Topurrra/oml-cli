namespace OmlDoc.Formats.Pdf;

/// Heading detection beyond font size.
///
/// A line is a heading when it is set larger than the body text, or when it is a short standalone line at body size
/// that is bold or starts with a section number ("6.2.", "B.3", "Chapter 4"). Captions ("Figure 3:", "Table 2")
/// and table-of-contents entries are never headings. Levels follow the rank of the heading's font size among all
/// heading sizes in the document; body-size headings sit one level below the smallest larger size.
internal static partial class PdfLayout
{
    private sealed class HeadingLevels
    {
        private readonly double[] _sizes;
        private readonly int _top;

        private HeadingLevels(double[] sizes, int top)
        {
            _sizes = sizes;
            _top = top;
        }

        public byte BodyLevel => (byte)Math.Min(6, _sizes.Length == 0 ? 2 : _top + _sizes.Length);

        public static HeadingLevels Build(List<VisualLine>[] pages, double bodySize)
        {
            var sizes = new HashSet<double>();
            foreach (var lines in pages)
            {
                foreach (var l in lines)
                {
                    if (l.Table is not null || l.PlainText.Length == 0) continue;
                    string t = l.PlainText.Trim();
                    if (t.Length == 0 || ClassifyHeading(l.BaseFontSize, bodySize, l.AllBold, t) is null) continue;
                    sizes.Add(Math.Round(l.BaseFontSize * 2.0) * 0.5);
                }
            }
            var arr = sizes.OrderByDescending(static s => s).ToArray();
            int top = arr.Length == 0 ? 1 : ClassifyHeading(arr[0], bodySize, false, "") ?? 1;
            return new HeadingLevels(arr, top);
        }

        public byte ForSize(double size)
        {
            double r = Math.Round(size * 2.0) * 0.5;
            int rank = Array.IndexOf(_sizes, r);
            if (rank < 0) rank = _sizes.Length;
            return (byte)Math.Min(6, _top + rank);
        }
    }

    /// Short enough to be a title, and not ending like a clause.
    private static bool IsTitleLike(string t, int maxWords)
    {
        if (t.Length > 160) return false;
        bool letter = false;
        foreach (char c in t)
        {
            if (char.IsLetter(c)) { letter = true; break; }
        }
        if (!letter) return false;
        int words = CountWords(t);
        if (words > maxWords) return false;
        char last = t[^1];
        if (last is ',' or ';') return false;
        if (last == '.' && words > 8 && !t.EndsWith("...", StringComparison.Ordinal)) return false;
        return true;
    }

    /// "Figure 3", "Fig. 2", "Table 4:", "Source:", "Note:" and similar lines that label something else.
    private static bool IsCaption(string t)
    {
        ReadOnlySpan<string> numbered = [
            "Figure", "Fig.", "Fig", "Table", "Chart", "Graph", "Exhibit", "Box", "Plate", "Map", "Photo", "Diagram",
            "Scheme", "Algorithm", "Listing"];
        foreach (var w in numbered)
        {
            if (!t.StartsWith(w, StringComparison.OrdinalIgnoreCase) || t.Length <= w.Length) continue;
            int i = w.Length;
            while (i < t.Length && t[i] == ' ') i++;
            if (i == w.Length && w[^1] != '.') continue;
            if (i < t.Length && (char.IsAsciiDigit(t[i]) || IsLetterLabel(t, i)))
                return true;
        }
        ReadOnlySpan<string> labels = ["Source:", "Sources:", "Note:", "Notes:", "Source :", "Note :"];
        foreach (var w in labels)
        {
            if (t.StartsWith(w, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// "A1", "S2", "IV.", "B:" at <paramref name="i"/>: an upper-case label followed by a digit or punctuation.
    private static bool IsLetterLabel(string t, int i)
    {
        if (i >= t.Length || !char.IsAsciiLetterUpper(t[i])) return false;
        int j = i;
        while (j < t.Length && t[j] is 'I' or 'V' or 'X' or 'L') j++;
        if (j == i) j = i + 1;
        return j >= t.Length || char.IsAsciiDigit(t[j]) || t[j] is '.' or ':';
    }

    /// "6.2", "6.2.", "B.3", "IV.", "Chapter 4", "Section 2", "Appendix A", "Part II" at the start of the line.
    private static bool HasSectionNumber(string t)
    {
        ReadOnlySpan<string> words = [
            "Chapter ", "Section ", "Appendix ", "Part ", "CHAPTER ", "SECTION ", "APPENDIX ", "PART "];
        foreach (var w in words)
        {
            if (t.StartsWith(w, StringComparison.Ordinal) && t.Length > w.Length && char.IsLetterOrDigit(t[w.Length]))
                return true;
        }
        int i = 0;
        if (i < t.Length && char.IsAsciiLetterUpper(t[i]) && i + 1 < t.Length && t[i + 1] == '.') i++;
        else
        {
            while (i < t.Length && char.IsAsciiDigit(t[i])) i++;
            if (i == 0 || i > 2) return false;
        }
        int dots = 0;
        while (i + 1 < t.Length && t[i] == '.' && char.IsAsciiDigit(t[i + 1]))
        {
            i++;
            int s = i;
            while (i < t.Length && char.IsAsciiDigit(t[i])) i++;
            if (i - s > 2) return false;
            dots++;
        }
        if (dots == 0) return false;
        if (i < t.Length && t[i] == '.') i++;
        if (i >= t.Length || t[i] != ' ') return false;
        while (i < t.Length && t[i] == ' ') i++;
        return i < t.Length && char.IsUpper(t[i]);
    }

    /// True when line <paramref name="i"/> stands apart from running text: a bold line at the top of a short bold
    /// block, or a numbered line with extra space above it.
    private static bool IsStandalone(List<VisualLine> lines, int i, bool bold)
    {
        var line = lines[i];
        if (line.Segments.Count > 2) return false;
        string t = line.PlainText.Trim();
        if (t.Length > 0 && char.IsLower(t[0])) return false;
        int prev = Glued(lines, i, -1);
        int next = Glued(lines, i, +1);
        if (!bold) return prev < 0;

        // Count the bold lines glued above and below: more than three is a bold paragraph.
        int up = 0, k = i;
        while ((k = Glued(lines, k, -1)) >= 0 && lines[k].AllBold) up++;
        int down = 0;
        k = i;
        while ((k = Glued(lines, k, +1)) >= 0 && lines[k].AllBold) down++;
        if (up + down >= 3) return false;
        if (prev >= 0 && !lines[prev].AllBold)
        {
            string pt = lines[prev].PlainText.TrimEnd();
            if (pt.Length == 0 || pt[^1] is not ('.' or ':' or '!' or '?' or ')')) return false;
        }
        if (next >= 0 && !lines[next].AllBold)
        {
            string nt = lines[next].PlainText.TrimStart();
            if (nt.Length > 0 && char.IsLower(nt[0]) && t[^1] is not (':' or '.')) return false;
        }
        return true;
    }

    /// Words in the run of lines around <paramref name="i"/> that share its font size and sit within 1.7 em of each
    /// other: a paragraph set in a larger font, not a title, when this is long.
    private static int BlockWords(List<VisualLine> lines, int i)
    {
        int words = CountWords(lines[i].PlainText);
        for (int dir = -1; dir <= 1; dir += 2)
        {
            int k = i;
            while (true)
            {
                int j = k + dir;
                if (j < 0 || j >= lines.Count) break;
                var a = lines[k];
                var b = lines[j];
                if (b.Table is not null || b.Column != a.Column
                    || Math.Abs(b.BaseFontSize - a.BaseFontSize) > 0.6) break;
                double gap = dir < 0 ? b.BaseY - a.BaseY : a.BaseY - b.BaseY;
                if (gap <= 0 || gap > a.BaseFontSize * 1.7) break;
                words += CountWords(b.PlainText);
                if (words > 60) return words;
                k = j;
            }
        }
        return words;
    }

    /// Index of the neighbouring line in <paramref name="dir"/> when it sits at normal line spacing in the same
    /// column, else -1.
    private static int Glued(List<VisualLine> lines, int i, int dir)
    {
        int j = i + dir;
        if (j < 0 || j >= lines.Count) return -1;
        var a = lines[i];
        var b = lines[j];
        if (b.Table is not null || b.Column != a.Column || b.PlainText.Length == 0) return -1;
        double gap = dir < 0 ? b.BaseY - a.BaseY : a.BaseY - b.BaseY;
        double fs = Math.Max(a.BaseFontSize, b.BaseFontSize);
        return gap > 0 && gap <= fs * 1.38 ? j : -1;
    }
}

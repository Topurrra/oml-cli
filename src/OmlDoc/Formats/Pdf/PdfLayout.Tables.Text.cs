using System.Text;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Pdf;

internal static partial class PdfLayout
{
    internal readonly record struct TextLine(double Y, double Fs);

    /// Baselines of the runs, top to bottom (runs within 0.45 em share a line).
    internal static List<TextLine> TextLines(List<PdfTextRun> runs)
    {
        var ys = runs.Select(r => (r.Y, r.FontSize)).OrderByDescending(t => t.Y).ToList();
        var lines = new List<TextLine>();
        foreach (var (y, fs) in ys)
        {
            if (lines.Count > 0 && lines[^1].Y - y <= Math.Max(lines[^1].Fs, fs) * 0.45) continue;
            lines.Add(new TextLine(y, fs));
        }
        return lines;
    }

    /// Column bounds from vertical whitespace that runs through (nearly) every text line of the table.
    private static List<double>? WhitespaceColumnBounds(List<PdfTextRun> runs, double x0, double x1)
    {
        var lines = TextLines(runs);
        if (lines.Count < 2) return null;
        int bins = (int)Math.Ceiling(x1 - x0) + 2;
        if (bins <= 4 || bins > 10000) return null;
        var cov = new int[bins];
        // Pieces per line: runs joined while the gap is word-sized.
        foreach (var line in lines)
        {
            var lr = runs.Where(r => Math.Abs(r.Y - line.Y) <= line.Fs * 0.45).OrderBy(r => r.X).ToList();
            var mark = new bool[bins];
            for (int i = 0; i < lr.Count; i++)
            {
                double a = lr[i].X, b = lr[i].EndX;
                // bridge word gaps to the next run
                if (i + 1 < lr.Count && lr[i + 1].X - b <= Math.Max(3.0, lr[i].FontSize * 0.5)) b = lr[i + 1].X;
                int b0 = Math.Clamp((int)Math.Floor(a - x0), 0, bins - 1),
                    b1 = Math.Clamp((int)Math.Ceiling(b - x0), 0, bins);
                for (int k = b0; k < b1; k++) mark[k] = true;
            }
            for (int k = 0; k < bins; k++) if (mark[k]) cov[k]++;
        }
        int tol = lines.Count / 5;
        var bounds = new List<double> { x0 - 1 };
        int first = -1, last = -1;
        for (int k = 0; k < bins; k++) if (cov[k] > 0) { if (first < 0) first = k; last = k; }
        if (first < 0) return null;
        int start = -1;
        for (int k = first; k <= last + 1; k++)
        {
            bool gap = k <= last && cov[k] <= tol;
            if (gap && start < 0) start = k;
            else if (!gap && start >= 0)
            {
                if (k - start >= 3) bounds.Add(x0 + (start + k) * 0.5);
                start = -1;
            }
        }
        bounds.Add(x1 + 1);
        return bounds.Count >= 3 ? bounds : null;
    }

    private static int CountWords(string s)
    {
        int w = 0;
        bool inWord = false;
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c)) inWord = false;
            else if (!inWord) { inWord = true; w++; }
        }
        return w;
    }

    /// Text of one cell: its runs in reading order, lines joined by a space, a word hyphenated across lines rejoined.
    internal static string CellText(List<PdfTextRun> runs)
    {
        runs.Sort(static (a, b) =>
        {
            double tol = Math.Max(a.FontSize, b.FontSize) * 0.45;
            if (Math.Abs(a.Y - b.Y) > tol) return b.Y.CompareTo(a.Y);
            return a.X.CompareTo(b.X);
        });
        var sb = new StringBuilder();
        PdfTextRun? prev = null;
        foreach (var r in runs)
        {
            string t = NormalizeVisualRtl(Text.CleanText(r.Text));
            if (t.Length == 0) continue;
            if (prev is { } p && sb.Length > 0)
            {
                bool newLine = Math.Abs(p.Y - r.Y) > Math.Max(p.FontSize, r.FontSize) * 0.45;
                if (newLine)
                {
                    if (sb[^1] == '-' && sb.Length >= 2 && char.IsLetter(sb[^2]) && char.IsLower(t[0])) sb.Length--;
                    else if (!char.IsWhiteSpace(sb[^1])) sb.Append(' ');
                }
                else
                {
                    double gap = r.X - p.EndX;
                    double spaceThreshold = Math.Max(
                        1.0, Math.Min(p.SpaceEm, r.SpaceEm) * Math.Min(p.FontSize, r.FontSize) * 0.55);
                    if (gap > spaceThreshold && !char.IsWhiteSpace(sb[^1]) && !char.IsWhiteSpace(t[0])) sb.Append(' ');
                }
            }
            sb.Append(t);
            prev = r;
        }
        return sb.ToString().Trim();
    }
}

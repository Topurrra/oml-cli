namespace OmlDoc.Formats.Pdf;

/// Display formulas set on several baselines: a fraction's numerator and denominator, limits and stacked
/// subscripts sit a little above or below the formula's main line and would otherwise come out as separate lines
/// before or after it. A short fragment that starts inside the main line's extent and lies within about one em of
/// it joins that line, in x order, so "(Df)(t) = d/dx f(x)|x=t" keeps its parts together and in place.
internal static partial class PdfLayout
{
    private const int MaxFragmentChars = 12;

    private static void MergeStackedMath(List<VisualLine> lines)
    {
        if (lines.Count < 2) return;
        List<VisualLine>? merged = null;
        for (int i = 0; i < lines.Count; i++)
        {
            var a = lines[i];
            if (a.Runs.Count > 4) continue;
            int chars = FragmentChars(a);
            if (chars == 0 || chars > MaxFragmentChars) continue;

            int best = -1;
            double bestDy = double.MaxValue;
            for (int j = i - 1; j <= i + 1; j += 2)
            {
                if (j < 0 || j >= lines.Count) continue;
                var b = lines[j];
                if (b.Runs.Count == 0 || b.Column != a.Column || FragmentChars(b) <= chars) continue;
                double fs = Math.Max(a.FontSize, b.FontSize);
                double dy = Math.Abs(a.Y - b.Y);
                if (dy > fs * 1.0) continue;
                // Inside the main line, and not at its left edge (a short last line of a paragraph starts there).
                if (a.MinX < b.MinX + fs || a.MaxX > b.MaxX + fs * 0.5) continue;
                if (dy < bestDy) { bestDy = dy; best = j; }
            }
            if (best < 0) continue;
            var main = lines[best];
            main.Runs.AddRange(a.Runs);
            main.MinX = Math.Min(main.MinX, a.MinX);
            main.MaxX = Math.Max(main.MaxX, a.MaxX);
            a.Runs.Clear();
            (merged ??= []).Add(main);
        }
        if (merged is null) return;
        lines.RemoveAll(static l => l.Runs.Count == 0);
        foreach (var l in merged)
        {
            var runs = l.Runs;
            runs.Sort(static (x, y) => x.X.CompareTo(y.X));
            l.StackOrdered = true;
            // Stacked parts that overlap in x read top first: numerator before denominator.
            for (int k = 1; k < runs.Count; k++)
            {
                var p = runs[k - 1];
                var q = runs[k];
                double overlap = Math.Min(p.EndX, q.EndX) - Math.Max(p.X, q.X);
                if (overlap > 0.5 * Math.Min(p.EndX - p.X, q.EndX - q.X) && q.Y > p.Y + q.FontSize * 0.3)
                {
                    runs[k - 1] = q;
                    runs[k] = p;
                }
            }
        }
    }

    private static int FragmentChars(VisualLine l)
    {
        int n = 0;
        foreach (var r in l.Runs)
        {
            foreach (char c in r.Text)
            {
                if (!char.IsWhiteSpace(c)) n++;
            }
            if (n > 64) return n;
        }
        return n;
    }
}

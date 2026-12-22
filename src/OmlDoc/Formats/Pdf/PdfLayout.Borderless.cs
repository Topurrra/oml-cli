namespace OmlDoc.Formats.Pdf;

/// Tables without rules. Rules that work on the text runs before lines and cells are built.
internal static partial class PdfLayout
{
    /// A run that holds a blank wider than any word space (a tab stop drawn as one string: "14664576   45182539.6")
    /// is cut into one run per piece, so that cells, segments and rivers see the gap the page shows. A blank counts
    /// when it is at least the cell gap of FinalizeLine (0.8 em, at least 4 pt) and it is not a stretched word space of
    /// justified text, whose blanks are all alike: it must be twice as wide as the run's ordinary blanks, or, when
    /// every blank of the run is wide, lie between two figures, or the run has two or more blanks of at least 2.5 em.
    /// Runs without character positions are left alone.
    internal static void SplitWideBlanks(List<PdfTextRun> runs, List<PdfRule>? verticals = null)
    {
        List<(int B, int K, double W)>? blanks = null;
        for (int i = 0; i < runs.Count; i++)
        {
            var r = runs[i];
            if (r.Dir != 0 || r.CharXs is not { } x || x.Length != r.Text.Length + 1 || r.Text.Length < 3) continue;
            double em = Math.Max(r.FontSize, 1.0);
            double need = Math.Max(4.0, em * 0.8);
            string t = r.Text;
            // Inner blanks (not leading or trailing), with their width.
            (blanks ??= []).Clear();
            bool anyWide = false;
            int k = 0;
            while (k < t.Length)
            {
                if (!IsBlankChar(t[k])) { k++; continue; }
                int b = k;
                while (k < t.Length && IsBlankChar(t[k])) k++;
                if (b == 0 || k == t.Length) continue;
                double w = x[k] - x[b];
                blanks.Add((b, k, w));
                anyWide |= w >= need;
            }
            if (!anyWide) continue;
            double narrowMax = 0, wideMin = double.MaxValue;
            int wide = 0;
            foreach (var (_, _, w) in blanks)
            {
                if (w < need) narrowMax = Math.Max(narrowMax, w);
                else { wide++; wideMin = Math.Min(wideMin, w); }
            }
            bool allWide = wide == blanks.Count;
            bool wideRun = allWide && wide >= 2 && wideMin >= em * 2.5;
            List<(int Start, int End)>? cuts = null;
            int pieceStart = 0;
            for (int j = 0; j < blanks.Count; j++)
            {
                var (b, kk, w) = blanks[j];
                if (w < need) continue;
                bool cut;
                // A single text operator can contain two cells. A rule crossing the blank
                // provides the boundary even when both cells are labels or only one is numeric.
                if (verticals is not null && CrossesRule(verticals, r.Y, x[b], x[kk])) cut = true;
                else if (!allWide) cut = w >= narrowMax * 2.0;
                else if (wideRun) cut = true;
                else
                {
                    int leftStart = j > 0 ? blanks[j - 1].K : 0;
                    int rightEnd = j + 1 < blanks.Count ? blanks[j + 1].B : t.Length;
                    cut = IsNumericLike(t[leftStart..b].Trim()) && IsNumericLike(t[kk..rightEnd].Trim());
                }
                if (!cut) continue;
                (cuts ??= []).Add((pieceStart, b));
                pieceStart = kk;
            }
            if (cuts is null) continue;
            cuts.Add((pieceStart, t.Length));
            runs.RemoveAt(i);
            int at = i;
            foreach (var (s, e) in cuts)
            {
                var sub = x[s..(e + 1)];
                runs.Insert(
                    at++, r with { X = sub[0], EndX = Math.Max(sub[0], sub[^1]), Text = t[s..e], CharXs = sub });
            }
            i = at - 1;
        }
    }

    private static bool CrossesRule(List<PdfRule> verticals, double y, double left, double right)
    {
        foreach (var v in verticals)
            if (v.Y0 <= y && y <= v.Y1 && v.X0 > left && v.X0 < right) return true;
        return false;
    }

    /// Blanks that pad a run out to the next cell ("0.039***" followed by 17 spaces) are not ink: when the leading or
    /// trailing blanks of a run are at least the cell gap (0.8 em, at least 4 pt) wide, they are cut off, so that the
    /// segments and the rivers of the line see the gap. Done per line after the column order is known (a padded running
    /// header that spans the page still cuts the page into sections there) and on the runs of each ruled table.
    internal static void TrimWidePadding(List<PdfTextRun> runs)
    {
        for (int i = 0; i < runs.Count; i++)
        {
            var r = runs[i];
            if (r.Dir != 0 || r.CharXs is not { } x || x.Length != r.Text.Length + 1) continue;
            string t = r.Text;
            double need = Math.Max(4.0, Math.Max(r.FontSize, 1.0) * 0.8);
            int lead = 0, trail = t.Length;
            while (lead < t.Length && IsBlankChar(t[lead])) lead++;
            while (trail > lead && IsBlankChar(t[trail - 1])) trail--;
            if (trail == lead) continue;
            int s0 = x[lead] - x[0] >= need ? lead : 0;
            int e0 = x[t.Length] - x[trail] >= need ? trail : t.Length;
            if (s0 == 0 && e0 == t.Length) continue;
            var sub = x[s0..(e0 + 1)];
            runs[i] = r with { X = sub[0], EndX = Math.Max(sub[0], sub[^1]), Text = t[s0..e0], CharXs = sub };
        }
    }

    /// A space or a no-break space (U+00A0).
    private static bool IsBlankChar(char c) => c == ' ' || c == (char)0xA0;
}

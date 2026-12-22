namespace OmlDoc.Formats.Pdf;

/// Column detection and column-major reading order.
///
/// A page is in columns when a vertical strip of whitespace (a gutter) runs through the text with prose on both
/// sides (or prose on one side and something unaligned, such as a figure, on the other). Lines that cross a gutter
/// (titles, full-width paragraphs, captions) are "spanning": they cut the page into sections, and inside a section
/// the columns are read left to right, each top to bottom.
internal static partial class PdfLayout
{
    private readonly record struct Piece(double X0, double X1, int Line, int Chars, int Spaces, bool LowerStart);

    private readonly record struct Gutter(double Lo, double Hi)
    {
        public double Mid => (Lo + Hi) * 0.5;
    }

    private static List<VisualLine> ReorderColumns(List<VisualLine> lines)
    {
        // Three aligned baselines can already carry three lines of prose on each side.
        bool shortPage = lines.Count < 6;
        if (shortPage && (!TableAnalysis || lines.Count < 3)) return lines;
        double minX = double.MaxValue, maxX = double.MinValue;
        foreach (var l in lines)
        {
            if (l.MinX < minX) minX = l.MinX;
            if (l.MaxX > maxX) maxX = l.MaxX;
        }
        double width = maxX - minX;
        if (width < 150 || width > 5000) return lines;

        // 1. Pieces: runs of one line joined while the gap between them is word-sized.
        var pieces = new List<Piece>(lines.Count * 2);
        var sizes = new List<double>(lines.Count);
        for (int li = 0; li < lines.Count; li++)
        {
            var l = lines[li];
            l.Runs.Sort(static (a, b) => a.X.CompareTo(b.X));
            sizes.Add(l.FontSize);
            double gapLimit = Math.Max(3.0, l.FontSize * 0.6);
            double px0 = l.Runs[0].X, px1 = l.Runs[0].EndX;
            int chars = 0, spaces = 0;
            bool lowerStart = false;
            for (int r = 0; r < l.Runs.Count; r++)
            {
                var run = l.Runs[r];
                if (r > 0 && run.X - px1 > gapLimit)
                {
                    pieces.Add(new Piece(px0, px1, li, chars, spaces, lowerStart));
                    px0 = run.X;
                    px1 = run.EndX;
                    chars = 0;
                    spaces = 0;
                    lowerStart = false;
                }
                else if (r > 0 && run.X - px1 > Math.Max(1.0, run.FontSize * 0.15))
                {
                    spaces++;
                }
                px1 = Math.Max(px1, run.EndX);
                foreach (char c in run.Text)
                {
                    if (c == ' ') spaces++;
                    else if (!char.IsWhiteSpace(c))
                    {
                        if (chars == 0) lowerStart = char.IsLower(c);
                        chars++;
                    }
                }
            }
            pieces.Add(new Piece(px0, px1, li, chars, spaces, lowerStart));
        }
        sizes.Sort();
        double medFs = sizes[sizes.Count / 2];

        // 2. Coverage of the x axis by the narrow pieces (wide ones cross any gutter by definition).
        int bins = (int)Math.Ceiling(width) + 2;
        var cov = new int[bins];
        int narrow = 0;
        foreach (var pc in pieces)
        {
            if (pc.X1 - pc.X0 > width * 0.6) continue;
            // A line number or a stray mark set in the gutter does not close it.
            if (TableAnalysis && pc.Chars <= 3 && pc.X1 - pc.X0 < 24) continue;
            // A title set larger than the text is a spanning line whatever its width.
            if (TableAnalysis && lines[pc.Line].FontSize > medFs * 1.25 && pc.X1 - pc.X0 > width * 0.25) continue;
            narrow++;
            int b0 = Math.Clamp((int)Math.Floor(pc.X0 - minX), 0, bins - 1);
            int b1 = Math.Clamp((int)Math.Ceiling(pc.X1 - minX), 0, bins);
            for (int b = b0; b < b1; b++) cov[b]++;
        }
        if (narrow < 6) return lines;
        int tolCov = shortPage ? 0 : TableAnalysis ? Math.Max(2, narrow / 22) : Math.Max(1, narrow / 33);
        // Dense small type (a dictionary or encyclopedia page at 6 pt) has gutters of 3 to 4 pt.
        double minGutter = shortPage ? medFs * 2 : TableAnalysis ? Math.Max(2.5, medFs * 0.4) : Math.Max(5.0, medFs * 0.5);
        var candidates = new List<Gutter>();
        int lo = (int)(width * 0.1), hi = (int)(width * 0.9);
        int runStart = -1;
        for (int b = lo; b <= hi + 1; b++)
        {
            bool free = b <= hi && cov[b] <= tolCov;
            if (free && runStart < 0) runStart = b;
            else if (!free && runStart >= 0)
            {
                double gLo = minX + runStart, gHi = minX + b;
                // Wide lines are left out of the coverage, so the strip may run on into a region where only wide
                // lines live; the gutter ends where the first text on its right starts.
                foreach (var pc in pieces)
                {
                    if (pc.X1 - pc.X0 > width * 0.6 && pc.X0 >= gLo - 0.5 && pc.X0 < gHi) gHi = pc.X0;
                }
                if (gHi - gLo >= minGutter)
                    candidates.Add(new Gutter(gLo, gHi));
                runStart = -1;
            }
        }
        if (candidates.Count == 0) return lines;

        // 3. Keep the gutters with prose beside them.
        var accepted = new List<Gutter>();
        double leftBound = minX;
        for (int g = 0; g < candidates.Count; g++)
        {
            double rightBound = g + 1 < candidates.Count ? candidates[g + 1].Lo : maxX;
            if (IsColumnGutter(lines, pieces, candidates[g], leftBound, rightBound))
            {
                accepted.Add(candidates[g]);
                leftBound = candidates[g].Hi;
            }
        }
        if (accepted.Count == 0) return lines;

        // 4. Split lines into per-column sub-lines; lines with a run across a gutter span.
        int cols = accepted.Count + 1;
        var buffers = new List<VisualLine>[cols];
        for (int c = 0; c < cols; c++) buffers[c] = [];
        var ordered = new List<VisualLine>(lines.Count + 8);
        var perCol = new List<PdfTextRun>?[cols];

        void FlushSection()
        {
            for (int c = 0; c < cols; c++)
            {
                ordered.AddRange(buffers[c]);
                buffers[c].Clear();
            }
        }

        var spanning = new bool[lines.Count];
        foreach (var pc in pieces)
        {
            foreach (var g in accepted)
            {
                if (pc.X0 < g.Lo - 1.0 && pc.X1 > g.Hi + 1.0) { spanning[pc.Line] = true; break; }
            }
        }

        for (int li = 0; li < lines.Count; li++)
        {
            var l = lines[li];
            if (spanning[li])
            {
                FlushSection();
                l.Column = -1;
                ordered.Add(l);
                continue;
            }

            Array.Clear(perCol);
            foreach (var run in l.Runs)
            {
                double mid = (run.X + run.EndX) * 0.5;
                int c = 0;
                while (c < accepted.Count && mid > accepted[c].Mid) c++;
                (perCol[c] ??= []).Add(run);
            }
            for (int c = 0; c < cols; c++)
            {
                if (perCol[c] is { Count: > 0 } runs)
                    buffers[c].Add(MakeLineFromRuns(runs, c));
            }
        }
        FlushSection();
        return ordered;
    }

    private static bool IsColumnGutter(
        List<VisualLine> lines, List<Piece> pieces, Gutter g, double leftBound, double rightBound)
    {
        // Per line, the text on each side of the gutter (chars, spaces, extent).
        var left = new Dictionary<int, (int Chars, int Spaces, bool LowerStart)>();
        var right = new Dictionary<int, (int Chars, int Spaces, bool LowerStart)>();
        double lTop = double.MinValue, lBot = double.MaxValue, rTop = double.MinValue, rBot = double.MaxValue;
        foreach (var pc in pieces)
        {
            if (pc.X1 <= g.Lo + 0.5 && pc.X0 >= leftBound - 0.5)
            {
                left[pc.Line] = left.TryGetValue(pc.Line, out var cur)
                    ? (cur.Chars + pc.Chars, cur.Spaces + pc.Spaces + 1, cur.LowerStart)
                    : (pc.Chars, pc.Spaces, pc.LowerStart);
                double y = lines[pc.Line].Y;
                lTop = Math.Max(lTop, y); lBot = Math.Min(lBot, y);
            }
            else if (pc.X0 >= g.Hi - 0.5 && pc.X1 <= rightBound + 0.5)
            {
                right[pc.Line] = right.TryGetValue(pc.Line, out var cur)
                    ? (cur.Chars + pc.Chars, cur.Spaces + pc.Spaces + 1, cur.LowerStart)
                    : (pc.Chars, pc.Spaces, pc.LowerStart);
                double y = lines[pc.Line].Y;
                rTop = Math.Max(rTop, y); rBot = Math.Min(rBot, y);
            }
        }
        if (left.Count < 3 || right.Count < 3) return false;

        double overlap = Math.Min(lTop, rTop) - Math.Max(lBot, rBot);
        double minH = Math.Min(lTop - lBot, rTop - rBot);
        if (overlap < Math.Max(0, minH * 0.3)) return false;

        bool proseL = IsProse(left), proseR = IsProse(right);
        if (lines.Count < 6) return proseL && proseR && pieces.Count == 2 * lines.Count;
        if (proseL && proseR) return true;
        if (!proseL && !proseR) return false;

        // One prose side: a column only if the other side's lines do not share its baselines (a table row would).
        var proseSide = proseL ? left : right;
        var otherSide = proseL ? right : left;
        int aligned = 0;
        foreach (var li in otherSide.Keys)
        {
            if (proseSide.ContainsKey(li)) aligned++;
        }
        return aligned < otherSide.Count * 0.4;
    }

    private static bool IsProse(Dictionary<int, (int Chars, int Spaces, bool LowerStart)> side)
    {
        // Long multi-word lines, or (narrow columns) many lines that continue a sentence (start in lower case).
        int prose = 0, lower = 0;
        foreach (var (chars, spaces, lowerStart) in side.Values)
        {
            if (chars >= 15 && spaces >= 3) prose++;
            if (lowerStart) lower++;
        }
        return prose >= side.Count * 0.5 || (side.Count >= 5 && lower >= side.Count * 0.4);
    }
}

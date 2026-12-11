using OmlDoc.Shared;

namespace OmlDoc.Formats.Pdf;

internal static partial class PdfLayout
{
    private static double ComputeBodyFontSize(List<VisualLine>[] pages)
    {
        var counts = new Dictionary<double, int>();
        foreach (var lines in pages)
        {
            foreach (var l in lines)
            {
                double sz = l.BaseFontSize > 0 ? l.BaseFontSize : l.FontSize;
                double rounded = Math.Round(sz * 2.0) * 0.5;
                if (rounded <= 0) continue;
                int weight = l.PlainText.Length > 0
                    ? l.PlainText.Trim().Length
                    : l.Runs.Sum(r => Text.CleanText(r.Text).Trim().Length);
                counts[rounded] = counts.GetValueOrDefault(rounded) + weight;
            }
        }
        double bestSize = 12.0;
        int bestCount = -1;
        foreach (var (sz, c) in counts)
        {
            if (c > bestCount) { bestCount = c; bestSize = sz; }
        }
        return bestSize;
    }

    private static HashSet<string> DiscoverValidNoteIds(List<VisualLine>[] pageLines, double bodySize)
    {
        var superIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var lines in pageLines)
        {
            foreach (var l in lines)
            {
                foreach (var r in l.Runs)
                {
                    if (IsSuperscriptNoteCandidate(r, l.BaseY, l.BaseFontSize, out string id))
                        superIds.Add(id);
                }
            }
        }

        if (superIds.Count == 0) return superIds;

        var valid = new HashSet<string>(StringComparer.Ordinal);
        foreach (var lines in pageLines)
        {
            foreach (var l in lines)
            {
                if (l.BaseFontSize > bodySize * 0.92 || l.Runs.Count == 0) continue;
                var sorted = l.Runs.OrderBy(static r => r.X).ToList();
                string firstRun = Text.CleanText(sorted[0].Text).Trim();
                if (superIds.Contains(firstRun) && sorted.Count >= 2)
                {
                    valid.Add(firstRun);
                    continue;
                }

                string raw = string.Concat(sorted.Select(r => Text.CleanText(r.Text))).Trim();
                int sp = raw.IndexOf(' ');
                if (sp > 0 && superIds.Contains(raw[..sp].Trim()))
                    valid.Add(raw[..sp].Trim());
            }
        }
        return valid;
    }

    private static bool IsSuperscriptNoteCandidate(PdfTextRun r, double baseY, double baseSize, out string noteId)
    {
        noteId = "";
        if (baseSize <= 0 || r.FontSize > baseSize * 0.82 || r.Y < baseY + baseSize * 0.14)
            return false;

        string t = Text.CleanText(r.Text).Trim();
        if (t.Length == 0 || t.Length > 6) return false;

        bool allDigits = true;
        bool allLowerRoman = true;
        foreach (char c in t)
        {
            if (!char.IsAsciiDigit(c)) allDigits = false;
            if (c is not ('i' or 'v' or 'x' or 'l' or 'c' or 'd' or 'm')) allLowerRoman = false;
        }

        if (allDigits && t.Length <= 3) { noteId = t; return true; }
        if (allLowerRoman && TryParseRoman(t, upper: false, out _)) { noteId = t; return true; }
        return false;
    }

    private static bool TryMatchNoteDefinition(
        string trimmed, HashSet<string> validNoteIds, out string noteId, out int stripLen)
    {
        noteId = "";
        stripLen = 0;
        if (validNoteIds.Count == 0) return false;
        int sp = trimmed.IndexOf(' ');
        if (sp <= 0 || sp >= trimmed.Length - 1) return false;
        string prefix = trimmed[..sp];
        if (!validNoteIds.Contains(prefix)) return false;
        noteId = prefix;
        stripLen = sp + 1;
        return true;
    }

    private static byte? ClassifyHeading(double fontSize, double bodySize, bool allBold, string trimmed)
    {
        if (fontSize >= bodySize * 1.42) return 1;
        if (fontSize >= bodySize * 1.18) return 2;
        if (fontSize >= bodySize * 1.07 && trimmed.Length <= 120) return 3;
        return null;
    }
}

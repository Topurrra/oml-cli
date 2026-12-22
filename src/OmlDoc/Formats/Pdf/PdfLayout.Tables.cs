using OmlDoc.Model;

namespace OmlDoc.Formats.Pdf;

/// Tables drawn with ruling lines: a grid of horizontal and vertical rules (cell borders), or three or more
/// horizontal rules of the same width (the booktabs style, columns found from whitespace).
internal static partial class PdfLayout
{
    private readonly record struct TableRegion(double X0, double Y0, double X1, double Y1, Block Block);

    /// A ruled table that was built: its text runs, column bounds and row bands. Handed to `t_sampleHook` (set only by
    /// the model trainer in bench/OmlDoc.TableModel, which turns the rules into row and column labels).
    internal readonly record struct RuledSample(List<PdfTextRun> Runs, List<double> Bounds,
        List<(double Top, double Bottom)> Bands, bool LineRows, bool InnerGrid, bool Forced);

    [ThreadStatic]
    internal static Action<RuledSample>? t_sampleHook;

    private const double RuleTol = 2.0;

    /// Finds ruled tables, builds them, and removes the runs they consume from `runs`.
    private static List<TableRegion>? ExtractRuledTables(List<PdfRule> rules, List<PdfTextRun> runs)
    {
        if (rules.Count < (TableAnalysis ? 2 : 3) || runs.Count == 0) return null;

        var hs = MergeRules(rules, horizontal: true);
        var vs = MergeRules(rules, horizontal: false);
        if (hs.Count < 2) return null;

        // Grid components: horizontal and vertical rules that touch.
        int n = hs.Count + vs.Count;
        var parent = new int[n];
        for (int i = 0; i < n; i++) parent[i] = i;
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        for (int i = 0; i < hs.Count; i++)
        {
            var h = hs[i];
            for (int j = 0; j < vs.Count; j++)
            {
                var v = vs[j];
                if (v.X0 >= h.X0 - 3 && v.X0 <= h.X1 + 3 && h.Y0 >= v.Y0 - 3 && h.Y0 <= v.Y1 + 3)
                    parent[Find(i)] = Find(hs.Count + j);
            }
        }

        var regions = new List<(double X0, double Y0, double X1, double Y1, List<PdfRule> H, List<PdfRule> V)>();
        var groups = new Dictionary<int, (List<PdfRule> H, List<PdfRule> V)>();
        for (int i = 0; i < n; i++)
        {
            int root = Find(i);
            if (!groups.TryGetValue(root, out var g)) groups[root] = g = ([], []);
            if (i < hs.Count) g.H.Add(hs[i]); else g.V.Add(vs[i - hs.Count]);
        }
        var usedH = new HashSet<PdfRule>();
        foreach (var (h, v) in groups.Values.OrderBy(g => -g.H.Concat(g.V).Max(r => r.Y1)))
        {
            if (h.Count < 2 || v.Count < 2) continue;
            double x0 = Math.Min(h.Min(r => r.X0), v.Min(r => r.X0)), x1 = Math.Max(h.Max(r => r.X1), v.Max(r => r.X1));
            double y0 = Math.Min(h.Min(r => r.Y0), v.Min(r => r.Y0)), y1 = Math.Max(h.Max(r => r.Y1), v.Max(r => r.Y1));
            if (x1 - x0 < 40 || y1 - y0 < 10) continue;
            regions.Add((x0, y0, x1, y1, h, v));
            foreach (var r in h) usedH.Add(r);
        }

        // Booktabs: three or more free horizontal rules of about the same extent, stacked.
        var free = hs.Where(r => !usedH.Contains(r) && r.X1 - r.X0 >= 60).OrderByDescending(r => r.Y0).ToList();
        // Chains of stacked rules: a rule joins the chain above it when the text between them is table text, not a
        // caption or a paragraph (two tables on a page share rules of one extent, with their captions in between).
        var chain = new List<PdfRule>();
        if (!TableAnalysis)
        {
            // Output of before the chains: every rule of about the top rule's extent, wherever it lies on the page.
            for (int i = 0; i < free.Count; i++)
            {
                var top = free[i];
                var stack = new List<PdfRule> { top };
                for (int k = i + 1; k < free.Count; k++)
                {
                    var r = free[k];
                    double w = Math.Max(top.X1 - top.X0, r.X1 - r.X0);
                    if (Math.Abs(r.X0 - top.X0) <= w * 0.05 + 2 && Math.Abs(r.X1 - top.X1) <= w * 0.05 + 2)
                        stack.Add(r);
                }
                if (stack.Count < 3) continue;
                double by0 = stack[^1].Y0, by1 = top.Y0;
                if (regions.Any(g => g.Y0 < by1 && g.Y1 > by0 && g.X0 < top.X1 && g.X1 > top.X0)) continue;
                regions.Add((
                    Math.Min(top.X0, stack.Min(r => r.X0)), by0, Math.Max(top.X1, stack.Max(r => r.X1)), by1,
                    stack, []));
                free.RemoveAll(stack.Contains);
                i--;
            }
            free.Clear();
        }
        for (int i = 0; i <= free.Count; i++)
        {
            if (i < free.Count && (chain.Count == 0 || RulesConnected(chain[^1], free[i], runs)))
            {
                chain.Add(free[i]);
                continue;
            }
            if (chain.Count >= 3)
            {
                var top = chain[0];
                double by0 = chain[^1].Y0, by1 = top.Y0;
                double cx0 = chain.Min(r => r.X0), cx1 = chain.Max(r => r.X1);
                if (!regions.Any(g => g.Y0 < by1 && g.Y1 > by0 && g.X0 < cx1 && g.X1 > cx0) &&
                    ChainLooksTabular(runs, cx0, by0, cx1, by1))
                    regions.Add((cx0, by0, cx1, by1, chain, []));
            }
            chain = [];
            if (i < free.Count) chain.Add(free[i]);
        }
        // Two rules (top and bottom) framing a header of several pieces over a body that only fills the first column.
        Dictionary<int, List<double>>? forced = null;
        if (TableAnalysis)
        {
            for (int i = 0; i + 1 < free.Count; i++)
            {
                var a = free[i];
                var b = free[i + 1];
                double w = Math.Max(a.X1 - a.X0, b.X1 - b.X0);
                if (Math.Abs(a.X0 - b.X0) > w * 0.05 + 2 || Math.Abs(a.X1 - b.X1) > w * 0.05 + 2) continue;
                if (regions.Any(g => g.Y0 <= a.Y0 + 1 && g.Y1 >= b.Y0 - 1 && g.X0 < a.X1 && g.X1 > a.X0)) continue;
                if (!RulesConnected(a, b, runs) || !HeaderOnlyFrameBounds(runs, a, b, out var fb)) continue;
                (forced ??= [])[regions.Count] = fb;
                regions.Add((Math.Min(a.X0, b.X0), b.Y0, Math.Max(a.X1, b.X1), a.Y0, [a, b], []));
                i++;
            }
        }
        if (regions.Count == 0) return null;

        var result = new List<TableRegion>();
        var consumed = new bool[runs.Count];
        for (int ri = 0; ri < regions.Count; ri++)
        {
            var reg = regions[ri];
            var inside = new List<int>();
            for (int i = 0; i < runs.Count; i++)
            {
                var r = runs[i];
                if (consumed[i] || r.Dir != 0) continue;
                double cx = (r.X + r.EndX) * 0.5, cy = r.Y + r.FontSize * 0.3;
                if (cx >= reg.X0 - 1 && cx <= reg.X1 + 1 && cy >= reg.Y0 - 1 && cy <= reg.Y1 + 1)
                    inside.Add(i);
            }
            if (inside.Count < 3) continue;
            var cellRuns = inside.Select(i => runs[i]).ToList();
            if (TableAnalysis)
            {
                TrimWidePadding(cellRuns);
                if (reg.V.Count > 0) SplitWideBlanks(cellRuns, reg.V);
            }
            var table = BuildRuledTable(cellRuns, reg.X0, reg.Y0, reg.X1, reg.Y1, reg.H, reg.V,
                forced is not null && forced.TryGetValue(ri, out var fbounds) ? fbounds : null);
            if (table is null) continue;
            if (TableAnalysis && !(forced is not null && forced.ContainsKey(ri)) &&
                LiftHeaderAboveRules(runs, consumed, inside, (reg.X0, reg.Y0, reg.X1, reg.Y1), reg.H, reg.V, table,
                    r => regions.Any(g => (r.X + r.EndX) * 0.5 >= g.X0 && (r.X + r.EndX) * 0.5 <= g.X1
                        && r.Y >= g.Y0 && r.Y <= g.Y1),
                    out var liftedRuns) is { } withHeader)
            {
                table = withHeader;
                foreach (int i in liftedRuns) consumed[i] = true;
            }
            foreach (int i in inside) consumed[i] = true;
            result.Add(new TableRegion(reg.X0, reg.Y0, reg.X1, reg.Y1, new Block.TableBlock(table)));
        }
        if (result.Count == 0) return null;

        int w2 = 0;
        for (int i = 0; i < runs.Count; i++)
        {
            if (!consumed[i]) runs[w2++] = runs[i];
        }
        runs.RemoveRange(w2, runs.Count - w2);
        return result;
    }

    /// A table of contents drawn with underlines: long titles in one column, page numbers (arabic or roman) in the
    /// other.
    private static bool IsContentsList(List<List<Cell>> rows)
    {
        if (rows.Count < 4 || rows[0].Count != 2) return false;
        int titles = 0, titleChars = 0, pages = 0;
        foreach (var row in rows)
        {
            string a = CellPlain(row[0]), b = CellPlain(row[1]);
            if (a.Length > 0) { titles++; titleChars += a.Length; }
            if (b.Length == 0) continue;
            foreach (var tok in b.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                bool num = tok.Length <= 4 && tok.All(char.IsAsciiDigit);
                bool roman = tok.Length <= 6 && tok.All(c => c is 'i' or 'v' or 'x' or 'l' or 'c');
                if (!num && !roman) return false;
            }
            pages++;
        }
        return titles >= 4 && pages >= 3 && titleChars >= titles * 15;
    }

    private static string CellPlain(Cell c) =>
        c.Blocks.Count > 0 && c.Blocks[0] is Block.Paragraph p ? Inline.ToPlainText(p.Inlines).Trim() : "";

    /// True when `lower` continues the table that `upper` belongs to: the two rules overlap in x, and the text lines
    /// between them are not a caption or a paragraph.
    private static bool RulesConnected(PdfRule upper, PdfRule lower, List<PdfTextRun> runs)
    {
        double ox0 = Math.Max(upper.X0, lower.X0), ox1 = Math.Min(upper.X1, lower.X1);
        double minW = Math.Min(upper.X1 - upper.X0, lower.X1 - lower.X0);
        if (ox1 - ox0 < minW * 0.5) return false;
        double ux0 = Math.Min(upper.X0, lower.X0), ux1 = Math.Max(upper.X1, lower.X1);
        double yTop = upper.Y0, yBot = lower.Y0;
        var between = new List<PdfTextRun>();
        foreach (var r in runs)
        {
            if (r.Dir != 0) continue;
            double cy = r.Y + r.FontSize * 0.3, cx = (r.X + r.EndX) * 0.5;
            if (cy < yTop && cy > yBot && cx >= ux0 - 1 && cx <= ux1 + 1) between.Add(r);
        }
        if (between.Count == 0) return true;
        between.Sort(static (a, b) => b.Y.CompareTo(a.Y));
        int i = 0;
        while (i < between.Count)
        {
            int j = i + 1;
            double ly = between[i].Y;
            while (j < between.Count && Math.Abs(between[j].Y - ly) <= between[i].FontSize * 0.45) j++;
            var line = between.GetRange(i, j - i);
            line.Sort(static (a, b) => a.X.CompareTo(b.X));
            i = j;
            double gapLimit = Math.Max(4.0, line[0].FontSize * 0.8);
            bool multi = false;
            for (int k = 1; k < line.Count; k++)
            {
                if (line[k].X - line[k - 1].EndX > gapLimit) { multi = true; break; }
            }
            string text = CellText(line);
            if (IsCaptionStart(text)) return false;
            if (!multi && text.Length >= 60) return false;
        }
        return true;
    }

    /// Two rules around a header line of two or more pieces (a gap wider than a word space) and at least three body
    /// lines that are one piece each, left-aligned under the first header piece: a table whose other columns are empty
    /// (a form to fill in). The column bounds are the gaps of the header.
    private static bool HeaderOnlyFrameBounds(
        List<PdfTextRun> runs, PdfRule top, PdfRule bottom, out List<double> bounds)
    {
        bounds = [];
        double x0 = Math.Min(top.X0, bottom.X0), x1 = Math.Max(top.X1, bottom.X1);
        var inside = new List<PdfTextRun>();
        foreach (var r in runs)
        {
            if (r.Dir != 0) continue;
            double cy = r.Y + r.FontSize * 0.3, cx = (r.X + r.EndX) * 0.5;
            if (cy < top.Y0 && cy > bottom.Y0 && cx >= x0 - 1 && cx <= x1 + 1 && r.Text.Trim().Length > 0)
                inside.Add(r);
        }
        if (inside.Count < 4) return false;
        inside.Sort(static (a, b) => b.Y.CompareTo(a.Y));
        var lines = new List<List<PdfTextRun>>();
        int i = 0;
        while (i < inside.Count)
        {
            int j = i + 1;
            while (j < inside.Count && Math.Abs(inside[j].Y - inside[i].Y) <= inside[i].FontSize * 0.45) j++;
            var line = inside.GetRange(i, j - i);
            line.Sort(static (a, b) => a.X.CompareTo(b.X));
            lines.Add(line);
            i = j;
        }
        if (lines.Count < 4) return false;
        var pieces = LinePieces(lines[0]);
        if (pieces.Count < 2) return false;
        for (int k = 1; k < lines.Count; k++)
        {
            var body = LinePieces(lines[k]);
            if (body.Count != 1) return false;
            if (Math.Abs(body[0].X0 - pieces[0].X0) > 2.0 || body[0].X1 > pieces[1].X0 - 1) return false;
            if (IsCaptionStart(CellText(lines[k]))) return false;
        }
        bounds.Add(Math.Min(top.X0, bottom.X0) - 1);
        for (int k = 1; k < pieces.Count; k++) bounds.Add((pieces[k - 1].X1 + pieces[k].X0) * 0.5);
        bounds.Add(x1 + 1);
        return true;
    }

    /// The runs of one line joined into pieces wherever the gap is no wider than a word space (half the type size).
    private static List<(double X0, double X1)> LinePieces(List<PdfTextRun> line)
    {
        var pieces = new List<(double X0, double X1)>();
        foreach (var r in line)
        {
            double limit = Math.Max(3.0, r.FontSize * 0.5);
            if (pieces.Count > 0 && r.X - pieces[^1].X1 <= limit)
                pieces[^1] = (pieces[^1].X0, Math.Max(pieces[^1].X1, r.EndX));
            else pieces.Add((r.X, r.EndX));
        }
        return pieces;
    }

    /// Rules that merely underline text lines, or are the gridlines of a chart, hold lines of one piece: a stack of
    /// rules is a table when its lines split into several pieces, at least in a few lines.
    private static bool ChainLooksTabular(List<PdfTextRun> runs, double x0, double y0, double x1, double y1)
    {
        var inside = new List<PdfTextRun>();
        foreach (var r in runs)
        {
            if (r.Dir != 0) continue;
            double cy = r.Y + r.FontSize * 0.3, cx = (r.X + r.EndX) * 0.5;
            if (cy <= y1 + 1 && cy >= y0 - 1 && cx >= x0 - 1 && cx <= x1 + 1) inside.Add(r);
        }
        if (inside.Count < 3) return false;
        inside.Sort(static (a, b) => b.Y.CompareTo(a.Y));
        int lines = 0, multi = 0, i = 0;
        while (i < inside.Count)
        {
            int j = i + 1;
            double ly = inside[i].Y;
            while (j < inside.Count && Math.Abs(inside[j].Y - ly) <= inside[i].FontSize * 0.45) j++;
            var line = inside.GetRange(i, j - i);
            line.Sort(static (a, b) => a.X.CompareTo(b.X));
            i = j;
            lines++;
            double gapLimit = Math.Max(4.0, line[0].FontSize * 0.8);
            for (int k = 1; k < line.Count; k++)
            {
                if (line[k].X - line[k - 1].EndX > gapLimit) { multi++; break; }
            }
        }
        return lines >= 3 && multi >= Math.Max(2, lines * 0.4);
    }

    private static bool IsCaptionStart(string text)
    {
        var t = text.AsSpan().TrimStart();
        foreach (var key in (ReadOnlySpan<string>)[
            "Table", "TABLE", "Figure", "FIGURE", "Fig.", "Fig ", "Source:", "Sources:", "Note:", "Notes:"])
        {
            if (!t.StartsWith(key, StringComparison.Ordinal)) continue;
            var rest = t[key.Length..].TrimStart();
            if (key.EndsWith(':')
                || (rest.Length > 0
                    && (char.IsAsciiDigit(rest[0]) || rest[0] is 'S' or 'A' or 'B' or 'C' or 'I' or 'V' or 'X')))
                return true;
        }
        return false;
    }
}

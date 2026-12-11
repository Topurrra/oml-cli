namespace OmlDoc.Formats.Pdf;

/// A small gradient-boosted tree model that tells, for one text line of a table without rules, whether it
/// starts a new row or carries on the cells of the row above (a wrapped cell). The features come from the text layer
/// only (cell text, which columns are filled, line pitch, type size); no rule and no image. Every feature is an
/// integer and the trees compare and add integers, so the result is the same on every run and every machine.
/// The weights are an embedded resource written by the trainer (bench/OmlDoc.TableModel).
internal static class TableRowModel
{
    public const int FeatureCount = 24;
    private const int Depth = 3;
    private const int Nodes = (1 << Depth) - 1;
    private const int Leaves = 1 << Depth;
    private const int Magic = 0x314D5254; // "TRM1"

    private sealed class Weights
    {
        public int Trees;
        public int Threshold;
        public int Bias;
        public byte[] Feature = [];
        public short[] Split = [];
        public short[] Leaf = [];
    }

    private static class Holder
    {
        public static readonly Weights? Loaded = Load();

        private static Weights? Load()
        {
            using var s = typeof(TableRowModel).Assembly.GetManifestResourceStream("table-row-model.bin");
            if (s is null) return null;
            using var br = new BinaryReader(s);
            if (br.ReadInt32() != Magic) return null;
            if (br.ReadInt16() != FeatureCount || br.ReadInt16() != Depth) return null;
            var w = new Weights { Trees = br.ReadInt16(), Threshold = br.ReadInt32(), Bias = br.ReadInt32() };
            w.Feature = new byte[w.Trees * Nodes];
            w.Split = new short[w.Trees * Nodes];
            w.Leaf = new short[w.Trees * Leaves];
            for (int t = 0; t < w.Trees; t++)
            {
                for (int n = 0; n < Nodes; n++)
                {
                    w.Feature[t * Nodes + n] = br.ReadByte();
                    w.Split[t * Nodes + n] = br.ReadInt16();
                }
                for (int l = 0; l < Leaves; l++) w.Leaf[t * Leaves + l] = br.ReadInt16();
            }
            return w;
        }
    }

    /// True when the weights are present in this build.
    public static bool Available => Holder.Loaded is not null;

    /// Sum of the leaf values of all trees plus the bias, minus the decision threshold: above zero means the line
    /// continues the row above. Integer arithmetic only.
    public static int Score(ReadOnlySpan<short> f)
    {
        var w = Holder.Loaded;
        if (w is null) return int.MinValue;
        int sum = w.Bias;
        for (int t = 0; t < w.Trees; t++)
        {
            int node = 0;
            for (int d = 0; d < Depth; d++)
            {
                int k = t * Nodes + node;
                node = 2 * node + (f[w.Feature[k]] <= w.Split[k] ? 1 : 2);
            }
            sum += w.Leaf[t * Leaves + (node - Nodes)];
        }
        return sum - w.Threshold;
    }

    /// Does line `r` (r at least 1) carry on the cells of the row above? `rows` holds the cell text of every line of
    /// the table in order, `y` and `fs` the baseline and type size of each line.
    public static bool ContinuesAbove(string[][] rows, double[] y, double[] fs, int r)
    {
        if (!Available || r < 1) return false;
        Span<short> f = stackalloc short[FeatureCount];
        Features(rows, y, fs, r, f);
        return Score(f) > 0;
    }

    private static short Q(double x, double scale, double cap) =>
        (short)Math.Round(Math.Clamp(x, 0, cap) * scale, MidpointRounding.AwayFromZero);

    private static bool Numeric(string t)
    {
        int digits = 0, other = 0;
        foreach (char c in t)
        {
            if (char.IsAsciiDigit(c)) digits++;
            else if (c is not (' ' or '.' or ',' or '%' or '-' or '+' or '(' or ')' or '$' or '−' or '€' or '£'))
                other++;
        }
        return digits > 0 && other * 2 <= digits;
    }

    private static int Words(string t)
    {
        int w = 0;
        bool inWord = false;
        foreach (char c in t)
        {
            if (char.IsWhiteSpace(c)) inWord = false;
            else if (!inWord) { inWord = true; w++; }
        }
        return w;
    }

    private static bool OpenEnd(string t)
    {
        if (t.Length == 0) return false;
        char last = t[^1];
        if (last is '-' or ',' or '/' or '(' or '&' or ';') return true;
        int sp = t.LastIndexOf(' ');
        string word = sp < 0 ? t : t[(sp + 1)..];
        return word is "of" or "and" or "or" or "the" or "for" or "to" or "in" or "on" or "with" or "a" or "an"
            or "by" or "at" or "from" or "as";
    }

    /// The feature vector of line `r`. Pure function of the arguments.
    public static void Features(string[][] rows, double[] y, double[] fs, int r, Span<short> f)
    {
        f.Clear();
        int n = rows.Length;
        int nCols = rows[0].Length;
        var row = rows[r];
        var prev = rows[r - 1];

        int filled = 0, lower = 0, upper = 0, numeric = 0, underNumeric = 0, openEnd = 0, words = 0, prevChars = 0,
            prevAtFilled = 0;
        int prevFilled = 0, prevWords = 0, mask = 0, prevMask = 0;
        for (int c = 0; c < nCols; c++)
        {
            string t = row[c];
            string p = prev[c];
            if (p.Length > 0) { prevFilled++; prevWords += Words(p); if (c < 30) prevMask |= 1 << c; }
            if (t.Length == 0) continue;
            filled++;
            if (c < 30) mask |= 1 << c;
            words += Words(t);
            if (char.IsLower(t[0])) lower++;
            else if (char.IsUpper(t[0])) upper++;
            if (Numeric(t)) numeric++;
            if (p.Length > 0)
            {
                prevAtFilled++;
                prevChars += p.Length;
                if (Numeric(p)) underNumeric++;
                if (OpenEnd(p)) openEnd++;
            }
        }

        // Median line pitch of the whole table.
        double gap = y[r - 1] - y[r];
        double median = fs[r];
        if (n >= 2)
        {
            var gaps = new double[n - 1];
            for (int i = 1; i < n; i++) gaps[i - 1] = y[i - 1] - y[i];
            Array.Sort(gaps);
            median = Math.Max(gaps[(gaps.Length - 1) / 2], 1.0);
        }
        double nextGap = r + 1 < n ? y[r] - y[r + 1] : median * 4;
        double fsMax = Math.Max(Math.Max(fs[r], fs[r - 1]), 1.0);

        int allCells = 0, allNumeric = 0;
        foreach (var rr in rows)
        {
            foreach (var t in rr)
            {
                if (t.Length == 0) continue;
                allCells++;
                if (Numeric(t)) allNumeric++;
            }
        }

        double fd = Math.Max(filled, 1);
        f[0] = (short)(row[0].Length == 0 ? 1 : 0);
        f[1] = Q(filled / (double)nCols, 32, 1);
        f[2] = Q(prevFilled / (double)nCols, 32, 1);
        f[3] = Q(gap / fsMax, 32, 4);
        f[4] = Q(gap / median, 32, 4);
        f[5] = Q(nextGap / median, 32, 4);
        f[6] = Q(lower / fd, 32, 1);
        f[7] = Q(upper / fd, 32, 1);
        f[8] = Q(numeric / fd, 32, 1);
        f[9] = Q(underNumeric / fd, 32, 1);
        f[10] = Q(openEnd / fd, 32, 1);
        f[11] = (short)(mask == prevMask ? 1 : 0);
        f[12] = (short)(mask != prevMask && (mask & ~prevMask) == 0 ? 1 : 0);
        string first = row[0];
        f[13] = (short)(first.Length is > 0 and <= 3
            && (char.IsAsciiDigit(first[0]) || (first.Length <= 2 && char.IsLetter(first[0]))) ? 1 : 0);
        f[14] = Q(words / fd, 8, 10);
        f[15] = Q(prevWords / (double)Math.Max(prevFilled, 1), 8, 10);
        f[16] = (short)(prev[0].Length == 0 ? 1 : 0);
        f[17] = (short)(r == n - 1 ? 1 : 0);
        f[18] = (short)Math.Round(
            Math.Clamp(fs[r] / Math.Max(fs[r - 1], 1.0), 0.5, 2.0) * 32, MidpointRounding.AwayFromZero);
        f[19] = Q(prevChars / (double)Math.Max(prevAtFilled, 1), 1, 60);
        f[20] = (short)(r + 1 < n && rows[r + 1][0].Length > 0 ? 1 : 0);
        f[21] = Q(nCols, 1, 12);
        f[22] = Q(allNumeric / (double)Math.Max(allCells, 1), 32, 1);
        f[23] = Q(filled, 1, 12);
    }
}

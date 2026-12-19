using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;
namespace OmlSearch.Index;

public sealed partial class SegmentSearchIndex
{
    /// <summary>
    /// Bound factor for global average lengths: x/(k1+x) grows at most linearly, and a field's length normalisation
    /// grows by at most avgGlobal/avgLocal when that ratio is above 1, so stored maxima times this stay upper bounds.
    /// </summary>
    private double GlobalLengthFactor(GlobalSearchStats g)
    {
        var c = 1.0;
        if (_options.TitleWeight > 0) c = Math.Max(c, g.AvgLenTitle / _header.AvgLenTitle);
        if (_options.KeysWeight > 0) c = Math.Max(c, g.AvgLenKeys / _header.AvgLenKeys);
        if (_options.BodyWeight > 0) c = Math.Max(c, g.AvgLenBody / _header.AvgLenBody);
        return c;
    }

    /// <summary>
    /// True when an upper bound (with a margin for float rounding of the stored maxima) cannot reach the threshold.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool BelowThreshold(double upperBound, double threshold) =>
        upperBound * (1.0 + 1e-6) + 1e-6 < threshold;

    /// <summary>
    /// Score of the cursors sitting on document <paramref name="doc"/>, summed in the exhaustive loop's order, so the
    /// double is bit for bit what that loop produced. <paramref name="order"/> is created on first need.
    /// </summary>
    private double SumLegacyOrder(
        TermCursor[] on,
        int m,
        int doc,
        ref LegacyOrder? order,
        double avgT,
        double avgK,
        double avgB)
    {
        if (m == 0) return 0;
        // All cursors here point at the same document. Share its field lengths, keeping score order intact.
        var norms = on[0].Norms(_options, avgT, avgK, avgB);
        if (m == 1) return on[0].ScoreCurrentDoc(_options, norms);
        if (m == 2) return on[0].ScoreCurrentDoc(_options, norms) + on[1].ScoreCurrentDoc(_options, norms);

        Span<double> parts = m <= 64 ? stackalloc double[m] : new double[m];
        for (var i = 0; i < m; i++) parts[i] = on[i].ScoreCurrentDoc(_options, norms);
        return SumLegacyOrder(on, parts, m, doc, ref order);
    }

    /// <summary>
    /// The same with each cursor's score part already computed (<paramref name="parts"/>[i] belongs to
    /// <paramref name="on"/>[i]).
    /// </summary>
    private static double SumLegacyOrder(
        TermCursor[] on,
        ReadOnlySpan<double> parts,
        int m,
        int doc,
        ref LegacyOrder? order)
    {
        if (m <= 2)
        {
            double s = 0;
            for (var i = 0; i < m; i++) s += parts[i];
            return s;
        }

        if (m == 3)
        {
            // Three terms give three possible sums; when they agree the order does not matter (the common case).
            var s01 = parts[0] + parts[1] + parts[2];
            if (s01 == parts[0] + parts[2] + parts[1] && s01 == parts[1] + parts[2] + parts[0]) return s01;
        }

        order ??= new LegacyOrder();
        Span<int> idx = m <= 64 ? stackalloc int[m] : new int[m];
        for (var i = 0; i < m; i++) idx[i] = i;
        for (var i = 1; i < m; i++)
        {
            var key = idx[i];
            var j = i - 1;
            while (j >= 0 && order.Before(on[key], on[idx[j]], doc))
            {
                idx[j + 1] = idx[j];
                j--;
            }

            idx[j + 1] = key;
        }

        double score = 0;
        for (var i = 0; i < m; i++) score += parts[idx[i]];
        return score;
    }

    /// <summary>
    /// The order in which the exhaustive DAAT loop (stable insertion sort by current document, every cursor moved one
    /// posting at a time) holds cursors that sit on the same document. For two cursors it is decided by the largest
    /// document below the current one that is in exactly one of the two posting lists: that list's cursor comes first;
    /// lists equal all the way back keep their query order. Each pair is tracked by a forward merge of the two lists
    /// from where it was last asked (documents are asked in increasing order), so a scan pays at most the two list
    /// lengths per pair, and only for pairs whose order changes a sum.
    /// </summary>
    private sealed class LegacyOrder : IDisposable
    {
        private readonly Dictionary<int, int[]> _docs = new();
        private readonly Dictionary<long, (int Ia, int Ib, int Side)> _pairs = new();

        public bool Before(TermCursor a, TermCursor b, int doc)
        {
            var swap = a.Order > b.Order;
            var lo = swap ? b : a;
            var hi = swap ? a : b;
            var key = ((long)lo.Order << 32) | (uint)hi.Order;
            if (!_pairs.TryGetValue(key, out var st))
            {
                // Usually the two lists differ within a few postings back from the current document.
                for (var k = 1; k <= 16; k++)
                {
                    var pa = a.DocBefore(k);
                    var pb = b.DocBefore(k);
                    if (pa != pb) return pa > pb;
                    if (pa < 0) return a.Order < b.Order;
                }

                // Long common runs (terms in almost every document): from now on a forward merge of the two lists.
                st = default;
            }
            var da = Docs(lo);
            var db = Docs(hi);
            int ia = st.Ia, ib = st.Ib, side = st.Side;
            int na = lo.Df, nb = hi.Df;
            while (true)
            {
                var x = ia < na ? da[ia] : int.MaxValue;
                var y = ib < nb ? db[ib] : int.MaxValue;
                if (x >= doc && y >= doc) break;
                if (x == y) { ia++; ib++; }
                else if (x < y) { side = 1; ia++; }
                else { side = -1; ib++; }
            }

            _pairs[key] = (ia, ib, side);
            var loFirst = side >= 0; // no difference: query order, lo first
            return swap ? !loFirst : loFirst;
        }

        private int[] Docs(TermCursor c)
        {
            if (!_docs.TryGetValue(c.Order, out var arr))
            {
                arr = c.RentAllDocIds();
                _docs[c.Order] = arr;
            }

            return arr;
        }

        public void Dispose()
        {
            foreach (var a in _docs.Values) ArrayPool<int>.Shared.Return(a);
            _docs.Clear();
        }
    }
}

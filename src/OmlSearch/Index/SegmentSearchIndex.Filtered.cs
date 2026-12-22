using System.Buffers;
using OmlSearch.Models;
using OmlSearch.Query;

namespace OmlSearch.Index;

public sealed partial class SegmentSearchIndex
{
    private void WalkPassedDocs(
        ReadOnlySpan<byte> span,
        TermCursor[] cursors,
        TermCursor[] on,
        ulong[] passed,
        int lo,
        int hi,
        List<FieldFilter>? filters,
        Func<SearchDocument, bool>? userFilter,
        double avgT,
        double avgK,
        double avgB,
        double[] dense,
        ref LegacyOrder? legacy)
    {
        var hasOtherFilters = filters is not null || userFilter is not null;
        var active = cursors.Length;
        var parts = new double[cursors.Length];
        var idx = new int[cursors.Length];
        var prev = new int[cursors.Length];
        var t = lo;
        while (active > 0)
        {
            t = NextPassed(passed, lo, hi, t);
            if (t >= hi) break;
            var m = 0;
            var next = int.MaxValue;
            for (var i = 0; i < active;)
            {
                var c = cursors[i];
                if (c.CurrentDocId < t) c.AdvanceTo(t);
                var cd = c.CurrentDocId;
                if (cd == int.MaxValue)
                {
                    // Exhausted: out of the active prefix (still in the array, so it is disposed).
                    cursors[i] = cursors[--active];
                    cursors[active] = c;
                    continue;
                }

                if (cd == t) on[m++] = c;
                else if (cd < next) next = cd;
                i++;
            }

            if (m == 0)
            {
                t = next;
                continue;
            }

            if (!hasOtherFilters || PassesFilters(span, t, filters, userFilter, null))
            {
                var norms = on[0].Norms(_options, avgT, avgK, avgB);
                for (var i = 0; i < m; i++) parts[i] = on[i].ScoreCurrentDoc(_options, norms);
                var score = SumSkippedInLegacyOrder(this, on, parts, idx, prev, m, t, ref legacy);
                if (score > 0) dense[t] = score;
            }

            t++;
        }
    }

    /// <summary>
    /// The parts of the cursors on <paramref name="doc"/> summed in the legacy order (<see cref="LegacyOrder"/>: of two
    /// cursors, the list holding the largest document below <paramref name="doc"/> that is in exactly one of the two comes
    /// first; lists equal all the way back keep query order), read from the lists without walking the documents before.
    /// Two lists of every document are equal (query order). A list of every document comes before a list that misses a
    /// document below <paramref name="doc"/>: certain when that list has at most <paramref name="doc"/> postings (it also
    /// holds <paramref name="doc"/>) or misses one of the few documents just below. Two other lists are ordered by their
    /// previous postings (the larger is that largest document); when those are equal, by the pair's cached difference list
    /// (<see cref="ListDifferences"/>) when it is small, else by <see cref="LegacyOrder.Before"/>.
    /// </summary>
    private static double SumSkippedInLegacyOrder(
        SegmentSearchIndex seg, TermCursor[] on, double[] parts, int[] idx, int[] prev, int m, int doc, ref LegacyOrder? legacy)
    {
        if (m <= 2)
        {
            // 0 + a == a and a + b == b + a in IEEE arithmetic: the order cannot matter.
            double s = 0;
            for (var i = 0; i < m; i++) s += parts[i];
            return s;
        }

        // Lists of every document first, then the others; a list of every document is before every other list unless
        // one of those might hold every document below doc (then all pairs go through the general comparison).
        var every = 0;
        for (var i = 0; i < m; i++)
        {
            if (on[i].InEveryDocument) idx[every++] = i;
        }

        var k = every;
        var general = false;
        for (var i = 0; i < m; i++)
        {
            var c = on[i];
            if (c.InEveryDocument) continue;
            prev[i] = c.DocBefore(1);
            if (every > 0 && !MissesBelow(c, prev[i], doc)) general = true;
            idx[k++] = i;
        }

        if (general)
        {
            InsertionSort(seg, idx, 0, m, on, prev, doc, ref legacy);
        }
        else
        {
            InsertionSort(seg, idx, 0, every, on, prev, doc, ref legacy);
            InsertionSort(seg, idx, every, m, on, prev, doc, ref legacy);
        }

        double score = 0;
        for (var i = 0; i < m; i++) score += parts[idx[i]];
        return score;

        static void InsertionSort(SegmentSearchIndex seg, int[] idx, int from, int to, TermCursor[] on, int[] prev, int doc, ref LegacyOrder? legacy)
        {
            for (var i = from + 1; i < to; i++)
            {
                var key = idx[i];
                var j = i - 1;
                while (j >= from && LegacyBefore(seg, on, prev, key, idx[j], doc, ref legacy))
                {
                    idx[j + 1] = idx[j];
                    j--;
                }

                idx[j + 1] = key;
            }
        }

        // True when the list (on doc, previous posting prevDoc) surely misses a document below doc; false when unsure.
        static bool MissesBelow(TermCursor c, int prevDoc, int doc)
        {
            if (c.Df <= doc || prevDoc != doc - 1) return true;
            for (var k = 2; k <= 8 && doc - k >= 0; k++)
            {
                if (c.DocBefore(k) != doc - k) return true;
            }

            return false;
        }

        static bool LegacyBefore(SegmentSearchIndex seg, TermCursor[] on, int[] prev, int x, int y, int doc, ref LegacyOrder? legacy)
        {
            var a = on[x];
            var b = on[y];
            if (a.InEveryDocument)
            {
                if (b.InEveryDocument) return a.Order < b.Order;
                if (MissesBelow(b, prev[y], doc)) return true;
            }
            else if (b.InEveryDocument)
            {
                if (MissesBelow(a, prev[x], doc)) return false;
            }
            else if (prev[x] != prev[y])
            {
                return prev[x] > prev[y];
            }

            if (a.TermId == b.TermId) return a.Order < b.Order; // one list: equal all the way back
            if (seg.ListDifferences(a, b) is { } diff) return BeforeByDifferences(diff, a, b, doc);
            legacy ??= new LegacyOrder();
            return legacy.Before(a, b, doc);
        }
    }

    /// <summary>
    /// <see cref="LegacyOrder.Before"/> from the documents in exactly one of the two lists (<see cref="ListDifferences"/>):
    /// the largest of them below <paramref name="doc"/> decides (its list first); none, query order.
    /// </summary>
    private static bool BeforeByDifferences(int[] diff, TermCursor a, TermCursor b, int doc)
    {
        // Entries are doc * 2 + 1 when the list of the smaller term id holds the document, doc * 2 otherwise.
        int lo = 0, hi = diff.Length;
        var bound = (long)doc * 2;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (diff[mid] < bound) lo = mid + 1;
            else hi = mid;
        }

        if (lo == 0) return a.Order < b.Order;
        var smallerHolds = (diff[lo - 1] & 1) != 0;
        return smallerHolds == (a.TermId < b.TermId);
    }

    /// <summary>
    /// Most documents a pair's difference list (<see cref="ListDifferences"/>) may hold, as a share of the segment
    /// (1/16): beyond it the pair is ordered by <see cref="LegacyOrder"/>'s merge, as before.
    /// </summary>
    internal const int MaxDifferenceShare = 16;

    /// <summary>Most term pairs a segment remembers (with or without a difference list); further pairs use the merge.</summary>
    internal const int MaxDifferencePairs = 4096;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, int[]?> _listDifferences = new();
    private long _listDifferenceInts;
    private readonly object _listDifferencesLock = new();

    /// <summary>Bytes held by the cached difference lists of term pairs (skip-ahead's legacy order).</summary>
    internal long ListDifferenceBytes => 4 * Interlocked.Read(ref _listDifferenceInts) + 40L * _listDifferences.Count;

    /// <summary>
    /// The documents in exactly one of the posting lists of <paramref name="a"/> and <paramref name="b"/> (different
    /// terms), sorted and tagged with the list that holds each (see <see cref="BeforeByDifferences"/>), or null when there
    /// are more than 1/<see cref="MaxDifferenceShare"/> of the segment's documents or the cache is full (four ints per
    /// document). Pairs whose lists share long runs (terms that always come together) are the ones that need it. Built once
    /// per pair (segments are immutable); a pair that was too large is remembered as null.
    /// </summary>
    private int[]? ListDifferences(TermCursor a, TermCursor b)
    {
        var (x, y) = a.TermId < b.TermId ? (a, b) : (b, a);
        var key = ((long)x.TermId << 32) | (uint)y.TermId;
        if (_listDifferences.TryGetValue(key, out var seen)) return seen;
        var docCount = _header.DocCount;
        var cap = Math.Max(64, docCount / MaxDifferenceShare);
        lock (_listDifferencesLock)
        {
            if (_listDifferences.TryGetValue(key, out var known)) return known;
            if (_listDifferences.Count >= MaxDifferencePairs || docCount > int.MaxValue / 2) return null;
            if (Math.Abs(x.Df - y.Df) > cap || _listDifferenceInts + cap > 4L * docCount)
            {
                _listDifferences[key] = null;
                return null;
            }

            var da = x.RentAllDocIds();
            var db = y.RentAllDocIds();
            try
            {
                var diff = new List<int>();
                int i = 0, j = 0, na = x.Df, nb = y.Df;
                while ((i < na || j < nb) && diff.Count <= cap)
                {
                    var p = i < na ? da[i] : int.MaxValue;
                    var q = j < nb ? db[j] : int.MaxValue;
                    if (p == q) { i++; j++; }
                    else if (p < q) { diff.Add(p * 2 + 1); i++; }
                    else { diff.Add(q * 2); j++; }
                }

                int[]? result = diff.Count <= cap ? diff.ToArray() : null;
                _listDifferences[key] = result;
                if (result is not null) Interlocked.Add(ref _listDifferenceInts, result.Length);
                return result;
            }
            finally
            {
                ArrayPool<int>.Shared.Return(da);
                ArrayPool<int>.Shared.Return(db);
            }
        }
    }
}

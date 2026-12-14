using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
    /// Scores matching documents with the same result as the exhaustive loop (every document of the union, phrases and
    /// filters checked per document): same documents, same scores bit for bit. Faster in three ways: required words and
    /// phrases drive a conjunctive (leapfrog) scan instead of the union; filters are checked only on documents that
    /// match; and with <paramref name="heapLimit"/> &gt; 0 only the top that many are kept,
    /// skipping documents and blocks whose upper bound cannot reach the k-th score (block-max WAND).
    /// Returns the k-th score when documents were left
    /// out that way (the caller checks it never needs one), or NaN when every matching document is in
    /// <paramref name="results"/>.
    /// </summary>
    private (double StrictlyBelow, double AtMost) RunExactScan(
        ReadOnlySpan<byte> span,
        TermCursor[] cursors,
        int heapLimit,
        HashSet<int> skipDocIds,
        DocExclusion? excludedDocs,
        RequiredMatcher? required,
        List<FieldFilter>? filters,
        Func<SearchDocument, bool>? userFilter,
        IdGate? idFilter,
        double avgT,
        double avgK,
        double avgB,
        List<CandidateDoc> results,
        int shownNeeded = 0,
        double boostSlack = 0,
        SharedTopK? shared = null,
        double[]? dense = null,
        bool[]? primaryByOrder = null)
    {
        var n = cursors.Length;
        var on = new TermCursor[n];
        var hasFilters = filters is not null || userFilter is not null || idFilter is not null;
        var heap = heapLimit > 0
            ? new PriorityQueue<CandidateDoc, MinHeapKey>(Math.Min(heapLimit + 1, 16))
            : null;
        var full = false;
        var dropped = false; // skipped by an upper bound: final score strictly below theta + boostSlack
        var evicted = false; // fell out of the full top list: final score at most the heap minimum
        var threshold = double.NegativeInfinity;
        var thresholdKey = default(MinHeapKey);
        LegacyOrder? legacy = null;

        // Pruning bound theta: below the heap minimum a document is not in the top list; below the shownNeeded-th best
        // score minus the largest proximity bonus it cannot be shown even boosted (and whatever moves into the top list
        // in its place scores lower still). Left-out documents end below theta + boostSlack: the caller checks it only
        // shows documents above that.
        var theta = double.NegativeInfinity;
        // The same bound for documents that cannot get the proximity bonus (fewer than two proximity terms; only known
        // when primaryByOrder says which cursors are proximity terms): theta0 >= theta.
        var theta0 = double.NegativeInfinity;
        var best = heap is not null && shownNeeded > 0 ? new PriorityQueue<double, double>(shownNeeded + 1) : null;

        void Accept(int doc, double score)
        {
            if (dense is not null)
            {
                // Ranked hybrid scan: every accepted score by document id, nothing is pruned (heap is null).
                dense[doc] = score;
                return;
            }

            if (heap is null)
            {
                results.Add(new CandidateDoc(doc, 0, score));
                return;
            }

            if (score < theta - 1e-9)
            {
                // Below the bound: left out like a document skipped by its upper bound (final < theta + boostSlack).
                dropped = true;
                return;
            }

            var key = new MinHeapKey(score, doc);
            if (!full)
            {
                heap.Enqueue(new CandidateDoc(doc, 0, score), key);
                if (heap.Count == heapLimit)
                {
                    full = true;
                    heap.TryPeek(out _, out thresholdKey);
                    threshold = thresholdKey.Score;
                }
            }
            else
            {
                evicted = true;
                if (key.CompareTo(thresholdKey) > 0)
                {
                    heap.EnqueueDequeue(new CandidateDoc(doc, 0, score), key);
                    heap.TryPeek(out _, out thresholdKey);
                    threshold = thresholdKey.Score;
                }
            }

            if (best is not null)
            {
                if (best.Count < shownNeeded) best.Enqueue(score, score);
                else if (score > best.Peek()) best.EnqueueDequeue(score, score);
            }

            var kthRaw = best is not null && best.Count == shownNeeded ? best.Peek() : double.NegativeInfinity;
            theta = Math.Max(full ? threshold : double.NegativeInfinity, kthRaw - boostSlack);
            theta0 = Math.Max(full ? threshold : double.NegativeInfinity, kthRaw);
            if (shared is not null)
            {
                shared.Offer(score);
                RefreshShared();
            }
        }

        // The k-th best score over all sources (k as the shared list was made with): nothing below it, minus the
        // proximity bonus a document can still get, can be among the k best of the whole store.
        void RefreshShared()
        {
            if (shared is not null)
            {
                var k = shared.Kth;
                if (k - boostSlack > theta) theta = k - boostSlack;
                if (k > theta0) theta0 = k;
            }
        }

        // The bound for a document that can hold fewer than two proximity terms: it gets no bonus, so theta0.
        double ThetaFor(int possiblePrimary) => possiblePrimary >= 2 || primaryByOrder is null ? theta : theta0;
        bool IsPrim(TermCursor c) =>
            primaryByOrder is null || (uint)c.Order < (uint)primaryByOrder.Length && primaryByOrder[c.Order];

        if (required is not null)
        {
            // Upper bound for documents in [t, minLast] from block headers alone; int.MaxValue when nothing can score.
            int SkipBelow(int t)
            {
                while (t != int.MaxValue)
                {
                    double ub = 0;
                    var minLast = int.MaxValue;
                    var pc = 0;
                    for (var i = 0; i < n; i++)
                    {
                        var c = cursors[i];
                        var (bMax, bLast) = c.ShallowBlockMax(t);
                        if (bLast == int.MaxValue) continue;
                        ub += bMax * c.BoundScale;
                        if (IsPrim(c)) pc++;
                        if (bLast < minLast) minLast = bLast;
                    }

                    if (minLast == int.MaxValue) return int.MaxValue;
                    if (!BelowThreshold(ub, ThetaFor(pc))) return t;
                    dropped = true;
                    t = minLast + 1;
                }

                return t;
            }

            Span<double> rBound = n <= 64 ? stackalloc double[n] : new double[n];

            // Optional cursors (not required) by upper bound. Once the required terms plus the smallest optional bounds
            // cannot reach the threshold, a document must also hold one of the other (essential) optional terms: the
            // candidates are then the union of the essential lists, intersected with the required conjunction.
            var reqUb = 0.0;
            var reqPrim = 0;
            var optList = new List<TermCursor>(n);
            foreach (var c in cursors)
            {
                if (Array.IndexOf(required.Cursors, c) >= 0)
                {
                    reqUb += c.TermMax * c.BoundScale;
                    if (IsPrim(c)) reqPrim++;
                }
                else
                {
                    optList.Add(c);
                }
            }

            var opt = optList.ToArray();
            Array.Sort(opt, static (a, b) => (a.TermMax * a.BoundScale).CompareTo(b.TermMax * b.BoundScale));
            var optNe = -1; // -1: required-driven; else opt[optNe..] are essential
            var optSeenTheta = double.NaN;
            var optSeenTheta0 = double.NaN;

            void UpdateOptional()
            {
                if (theta == optSeenTheta && theta0 == optSeenTheta0) return;
                optSeenTheta = theta;
                optSeenTheta0 = theta0;
                var acc = reqUb;
                var pc = reqPrim;
                var k = 0;
                var ok = -1;
                while (true)
                {
                    if (!BelowThreshold(acc, ThetaFor(pc))) break;
                    ok = k;
                    if (k == opt.Length) break;
                    acc += opt[k].TermMax * opt[k].BoundScale;
                    if (IsPrim(opt[k])) pc++;
                    k++;
                }

                if (ok > optNe) optNe = ok;
            }

            // The first candidate at or after x: every required term, and (once optional terms are essential) one of
            // them.
            int NextCandidate(int x)
            {
                while (true)
                {
                    x = required.Next(x);
                    if (x == int.MaxValue) return x;
                    if (theta == double.NegativeInfinity) return x;
                    UpdateOptional();
                    if (optNe < 0) return x;
                    if (optNe == opt.Length)
                    {
                        // Not even every term together can reach the threshold.
                        dropped = true;
                        return int.MaxValue;
                    }

                    var e = int.MaxValue;
                    for (var k = optNe; k < opt.Length; k++)
                    {
                        opt[k].AdvanceTo(x);
                        if (opt[k].CurrentDocId < e) e = opt[k].CurrentDocId;
                    }

                    if (e == x) return x;
                    dropped = true;
                    if (e == int.MaxValue) return e;
                    x = e;
                }
            }

            var d = NextCandidate(0);
            while (d != int.MaxValue)
            {
                RefreshShared();
                if (theta > double.NegativeInfinity)
                {
                    var t = SkipBelow(d);
                    if (t != d)
                    {
                        d = t == int.MaxValue ? int.MaxValue : NextCandidate(t);
                        continue;
                    }
                }

                // The cursors on the document (the required ones) are scored first; a cursor behind it is decoded at it
                // only while the exact part plus the block maxima of the others can still reach the threshold.
                var pruned = false;
                if (theta > double.NegativeInfinity)
                {
                    var sum = 0.0;
                    var rest = 0.0;
                    var possible = 0;
                    for (var i = 0; i < n; i++)
                    {
                        var c = cursors[i];
                        rBound[i] = -1;
                        if (c.CurrentDocId == d)
                        {
                            sum += c.ScoreCurrentDoc(_options, avgT, avgK, avgB);
                            if (IsPrim(c)) possible++;
                        }
                        else if (c.CurrentDocId < d)
                        {
                            var (bMax, bLast) = c.ShallowBlockMax(d);
                            if (bLast == int.MaxValue) continue;
                            rBound[i] = bMax * c.BoundScale;
                            rest += rBound[i];
                            if (IsPrim(c)) possible++;
                        }
                    }

                    for (var i = 0; i < n && !pruned; i++)
                    {
                        if (BelowThreshold(sum + rest, ThetaFor(possible)))
                        {
                            pruned = true;
                            break;
                        }

                        if (rBound[i] < 0) continue;
                        var c = cursors[i];
                        c.AdvanceTo(d);
                        rest -= rBound[i];
                        if (c.CurrentDocId == d) sum += c.ScoreCurrentDoc(_options, avgT, avgK, avgB);
                        else if (IsPrim(c)) possible--;
                    }
                }

                if (pruned)
                {
                    dropped = true;
                }
                else if (!skipDocIds.Contains(d) &&
                    (excludedDocs is null || !excludedDocs.Contains(d)) &&
                    required.PhrasesMatch() &&
                    (!hasFilters || PassesFilters(span, d, filters, userFilter, idFilter)))
                {
                    var m = 0;
                    for (var i = 0; i < n; i++)
                    {
                        var c = cursors[i];
                        c.AdvanceTo(d);
                        if (c.CurrentDocId == d) on[m++] = c;
                    }

                    if (m > 0)
                    {
                        var score = SumLegacyOrder(on, m, d, ref legacy, avgT, avgK, avgB);
                        if (score > 0) Accept(d, score);
                    }
                }

                var next = d + 1;
                if (theta > double.NegativeInfinity)
                {
                    next = SkipBelow(next);
                }

                d = next == int.MaxValue ? int.MaxValue : NextCandidate(next);
            }
        }
        else if (heap is not null && n <= 64)
        {
            // Block-max MaxScore. Cursors sorted by upper bound; the longest prefix whose bounds sum below the
            // threshold is non-essential: a document holding only those terms cannot reach it, so only documents of
            // the other
            // (essential) cursors are candidates. A candidate's essential terms are scored first; each non-essential
            // cursor is decoded at the candidate only while the exact part plus the block maxima of the rest can still
            // reach the threshold. Scores are summed in the legacy order, so every accepted score is the same double.
            Span<int> byUb = stackalloc int[n];
            Span<double> ub = stackalloc double[n];
            Span<double> parts = stackalloc double[n];
            Span<double> nb = stackalloc double[n];
            Span<bool> prim = stackalloc bool[n];
            Span<bool> canHold = stackalloc bool[n];
            Span<int> partDoc = stackalloc int[n];
            for (var i = 0; i < n; i++)
            {
                partDoc[i] = -1;
                byUb[i] = i;
                ub[i] = cursors[i].TermMax * cursors[i].BoundScale;
                prim[i] = primaryByOrder is null
                    || (uint)cursors[i].Order < (uint)primaryByOrder.Length && primaryByOrder[cursors[i].Order];
            }

            for (var i = 1; i < n; i++)
            {
                var key = byUb[i];
                var j = i - 1;
                while (j >= 0 && ub[byUb[j]] > ub[key])
                {
                    byUb[j + 1] = byUb[j];
                    j--;
                }

                byUb[j + 1] = key;
            }

            var ne = 0; // cursors byUb[0..ne) are non-essential
            var nePrim = 0;
            var neBound = 0.0;
            var seenTheta = double.NaN;
            var seenTheta0 = double.NaN;
            while (true)
            {
                RefreshShared();
                if (theta != seenTheta || theta0 != seenTheta0)
                {
                    // Thresholds only grow, so the non-essential prefix only grows.
                    seenTheta = theta;
                    seenTheta0 = theta0;
                    while (ne < n)
                    {
                        var idx = byUb[ne];
                        var acc = neBound + ub[idx];
                        var pc = nePrim + (prim[idx] ? 1 : 0);
                        if (!BelowThreshold(acc, ThetaFor(pc))) break;
                        neBound = acc;
                        nePrim = pc;
                        ne++;
                    }
                }

                var d = int.MaxValue;
                for (var k = ne; k < n; k++)
                {
                    var cd = cursors[byUb[k]].CurrentDocId;
                    if (cd < d) d = cd;
                }

                if (d == int.MaxValue)
                {
                    // Documents left only in non-essential lists were never candidates.
                    for (var k = 0; k < ne; k++)
                    {
                        if (cursors[byUb[k]].CurrentDocId != int.MaxValue)
                        {
                            dropped = true;
                            break;
                        }
                    }

                    break;
                }

                if (theta > double.NegativeInfinity && ne < n)
                {
                    // Block maxima of the essential cursors bound every document up to the first of their block ends.
                    var ubB = neBound;
                    var pc = nePrim;
                    var minLast = int.MaxValue;
                    for (var k = ne; k < n; k++)
                    {
                        var idx = byUb[k];
                        var (bMax, bLast) = cursors[idx].ShallowBlockMax(d);
                        if (bLast == int.MaxValue) continue;
                        ubB += bMax * cursors[idx].BoundScale;
                        if (prim[idx]) pc++;
                        if (bLast < minLast) minLast = bLast;
                    }

                    if (BelowThreshold(ubB, ThetaFor(pc)))
                    {
                        dropped = true;
                        var next = minLast == int.MaxValue ? int.MaxValue : minLast + 1;
                        for (var k = ne; k < n; k++) cursors[byUb[k]].AdvanceTo(next);
                        continue;
                    }
                }

                // The candidate: exact parts of the cursors on it, bounds of the non-essential ones behind it.
                var sum = 0.0;
                var present = 0;
                for (var k = ne; k < n; k++)
                {
                    var idx = byUb[k];
                    if (cursors[idx].CurrentDocId == d)
                    {
                        parts[idx] = cursors[idx].ScoreCurrentDoc(_options, avgT, avgK, avgB);
                        partDoc[idx] = d;
                        sum += parts[idx];
                        if (prim[idx]) present++;
                    }
                }

                var pruned = false;
                if (ne > 0)
                {
                    var rest = 0.0;
                    var possible = present;
                    for (var k = 0; k < ne; k++)
                    {
                        var idx = byUb[k];
                        var c = cursors[idx];
                        double b;
                        var can = true;
                        if (c.CurrentDocId == d) b = ub[idx];
                        else if (c.CurrentDocId > d)
                        {
                            b = 0;
                            can = false;
                        }
                        else
                        {
                            var (bMax, bLast) = c.ShallowBlockMax(d);
                            can = bLast != int.MaxValue;
                            b = can ? bMax * c.BoundScale : 0;
                        }

                        nb[k] = b;
                        canHold[k] = can;
                        rest += b;
                        if (can && prim[idx]) possible++;
                    }

                    if (BelowThreshold(sum + rest, ThetaFor(possible)))
                    {
                        pruned = true;
                    }
                    else
                    {
                        for (var k = ne - 1; k >= 0; k--)
                        {
                            if (!canHold[k]) continue;
                            var idx = byUb[k];
                            var c = cursors[idx];
                            c.AdvanceTo(d);
                            rest -= nb[k];
                            if (c.CurrentDocId == d)
                            {
                                parts[idx] = c.ScoreCurrentDoc(_options, avgT, avgK, avgB);
                                partDoc[idx] = d;
                                sum += parts[idx];
                            }
                            else if (prim[idx])
                            {
                                possible--;
                            }

                            if (k > 0 && BelowThreshold(sum + rest, ThetaFor(possible)))
                            {
                                pruned = true;
                                break;
                            }
                        }
                    }
                }

                if (pruned)
                {
                    dropped = true;
                }
                else if (!skipDocIds.Contains(d) &&
                         (excludedDocs is null || !excludedDocs.Contains(d)) &&
                         (!hasFilters || PassesFilters(span, d, filters, userFilter, idFilter)))
                {
                    var m = 0;
                    for (var i = 0; i < n; i++)
                    {
                        if (cursors[i].CurrentDocId == d)
                        {
                            on[m] = cursors[i];
                            nb[m] = partDoc[i] == d ? parts[i] : cursors[i].ScoreCurrentDoc(_options, avgT, avgK, avgB);
                            m++;
                        }
                    }

                    var score = SumLegacyOrder(on, nb[..m], m, d, ref legacy);
                    if (score > 0) Accept(d, score);
                }

                // Every cursor on the candidate moves past it (non-essential ones too, so a cursor left behind at the
                // end marks documents that were never candidates).
                for (var i = 0; i < n; i++)
                {
                    if (cursors[i].CurrentDocId == d) cursors[i].MoveNext();
                }
            }
        }
        else
        {
            var active = n;
            while (true)
            {
                RefreshShared();
                for (var i = 1; i < active; i++)
                {
                    var key = cursors[i];
                    var doc = key.CurrentDocId;
                    var j = i - 1;
                    while (j >= 0 && cursors[j].CurrentDocId > doc)
                    {
                        cursors[j + 1] = cursors[j];
                        j--;
                    }

                    cursors[j + 1] = key;
                }

                while (active > 0 && cursors[active - 1].CurrentDocId == int.MaxValue) active--;
                if (active == 0) break;

                var pivot = 0;
                var pruning = theta > double.NegativeInfinity;
                if (pruning)
                {
                    pivot = -1;
                    double acc = 0;
                    for (var i = 0; i < active; i++)
                    {
                        acc += cursors[i].TermMax * cursors[i].BoundScale;
                        if (!BelowThreshold(acc, theta))
                        {
                            pivot = i;
                            break;
                        }
                    }

                    if (pivot < 0)
                    {
                        dropped = true;
                        break;
                    }
                }

                var pivotDoc = cursors[pivot].CurrentDocId;
                while (pivot + 1 < active && cursors[pivot + 1].CurrentDocId == pivotDoc) pivot++;

                if (pruning)
                {
                    double ub = 0;
                    var minLast = int.MaxValue;
                    for (var i = 0; i <= pivot; i++)
                    {
                        var (bMax, bLast) = cursors[i].ShallowBlockMax(pivotDoc);
                        ub += bMax * cursors[i].BoundScale;
                        if (bLast < minLast) minLast = bLast;
                    }

                    if (BelowThreshold(ub, theta))
                    {
                        // Nothing in [pivotDoc, minLast] can reach the threshold, nor anything before pivotDoc.
                        dropped = true;
                        var next = minLast == int.MaxValue ? int.MaxValue : minLast + 1;
                        if (pivot + 1 < active && cursors[pivot + 1].CurrentDocId < next)
                            next = cursors[pivot + 1].CurrentDocId;
                        if (next <= pivotDoc) next = pivotDoc + 1;
                        for (var i = 0; i <= pivot; i++) cursors[i].AdvanceTo(next);
                        continue;
                    }
                }

                if (cursors[0].CurrentDocId == pivotDoc)
                {
                    if (!skipDocIds.Contains(pivotDoc) &&
                        (excludedDocs is null || !excludedDocs.Contains(pivotDoc)) &&
                        (!hasFilters || PassesFilters(span, pivotDoc, filters, userFilter, idFilter)))
                    {
                        for (var i = 0; i <= pivot; i++) on[i] = cursors[i];
                        var score = SumLegacyOrder(on, pivot + 1, pivotDoc, ref legacy, avgT, avgK, avgB);
                        if (score > 0) Accept(pivotDoc, score);
                    }

                    for (var i = 0; i <= pivot; i++) cursors[i].MoveNext();
                }
                else
                {
                    // Only while pruning: documents before pivotDoc hold only terms whose maxima sum below theta.
                    dropped = true;
                    for (var i = 0; i < pivot && cursors[i].CurrentDocId < pivotDoc; i++)
                        cursors[i].AdvanceTo(pivotDoc);
                }
            }
        }

        legacy?.Dispose();
        if (heap is not null)
        {
            while (heap.Count > 0) results.Add(heap.Dequeue());
        }

        return (dropped ? theta + boostSlack : double.NaN, evicted ? threshold : double.NaN);
    }
}

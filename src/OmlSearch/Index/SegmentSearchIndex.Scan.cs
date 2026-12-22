using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Query;
using OmlSearch.Storage;
using OmlSearch.Text;
namespace OmlSearch.Index;

public sealed partial class SegmentSearchIndex
{
    private void RunDaatWand(
        ReadOnlySpan<byte> span,
        TermCursor[] cursors,
        int candidateLimit,
        bool canUseWand,
        double proxSlack,
        HashSet<int> skipDocIds,
        DocExclusion? excludedDocs,
        List<string>? positivePhrases,
        List<FieldFilter>? filters,
        Func<SearchDocument, bool>? userFilter,
        double avgT,
        double avgK,
        double avgB,
        List<CandidateDoc> results)
    {
        var active = cursors.Length;
        // Min-heap storing top candidateLimit non-exact documents with deterministic DocId tie-breaking
        var heap = new PriorityQueue<CandidateDoc, MinHeapKey>(candidateLimit + 1);
        var threshold = 0.0;
        var thresholdKey = default(MinHeapKey);

        // Also guarantee every doc when positive phrase or filter is narrow & canUseWand is false
        while (active > 0)
        {
            // Sort active cursors by CurrentDocId ASC (small insertion sort — zero alloc)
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

            while (active > 0 && cursors[active - 1].CurrentDocId == int.MaxValue)
            {
                active--;
            }

            if (active == 0)
            {
                break;
            }

            var pivotIdx = -1;
            double termSum = 0;

            if (!canUseWand || heap.Count < candidateLimit)
            {
                pivotIdx = 0;
            }
            else
            {
                for (var i = 0; i < active; i++)
                {
                    termSum += cursors[i].TermMax;
                    if (termSum + proxSlack > threshold)
                    {
                        pivotIdx = i;
                        break;
                    }
                }

                if (pivotIdx < 0)
                {
                    break;
                }
            }

            var pivotDoc = cursors[pivotIdx].CurrentDocId;
            while (pivotIdx + 1 < active && cursors[pivotIdx + 1].CurrentDocId == pivotDoc)
            {
                pivotIdx++;
            }

            if (canUseWand && heap.Count >= candidateLimit && threshold > 0)
            {
                double blockUpper = 0;
                var minBlockLast = int.MaxValue;

                for (var i = 0; i <= pivotIdx; i++)
                {
                    var (bMax, bLast) = cursors[i].BlockMaxForDoc(pivotDoc);
                    blockUpper += bMax;
                    if (bLast < minBlockLast) minBlockLast = bLast;
                }

                if (blockUpper + proxSlack <= threshold)
                {
                    var nextDoc = minBlockLast == int.MaxValue ? int.MaxValue : minBlockLast + 1;
                    if (pivotIdx + 1 < active && cursors[pivotIdx + 1].CurrentDocId < nextDoc)
                    {
                        nextDoc = cursors[pivotIdx + 1].CurrentDocId;
                    }

                    var bestC = 0;
                    var bestTMax = cursors[0].TermMax;
                    for (var i = 1; i <= pivotIdx; i++)
                    {
                        if (cursors[i].TermMax > bestTMax)
                        {
                            bestTMax = cursors[i].TermMax;
                            bestC = i;
                        }
                    }

                    if (nextDoc <= cursors[bestC].CurrentDocId)
                    {
                        nextDoc = cursors[bestC].CurrentDocId + 1;
                    }

                    cursors[bestC].AdvanceTo(nextDoc);
                    continue;
                }
            }

            if (cursors[0].CurrentDocId == pivotDoc)
            {
                var excluded = (skipDocIds.Count > 0 && skipDocIds.Contains(pivotDoc)) ||
                               (excludedDocs is not null && excludedDocs.Contains(pivotDoc));

                if (!excluded)
                {
                    if ((positivePhrases is null || MatchesAllPositivePhrases(span, pivotDoc, positivePhrases)) &&
                        (filters is null && userFilter is null || PassesFilters(span, pivotDoc, filters, userFilter)))
                    {
                        double score = 0;
                        for (var i = 0; i <= pivotIdx; i++)
                        {
                            score += cursors[i].ScoreCurrentDoc(_options, avgT, avgK, avgB);
                        }

                        if (score > 0)
                        {
                            if (!canUseWand)
                            {
                                results.Add(new CandidateDoc(pivotDoc, 0, score));
                            }
                            else if (heap.Count < candidateLimit)
                            {
                                var key = new MinHeapKey(score, pivotDoc);
                                heap.Enqueue(new CandidateDoc(pivotDoc, 0, score), key);
                                if (heap.Count == candidateLimit && heap.TryPeek(out _, out var minKey))
                                {
                                    threshold = minKey.Score;
                                    thresholdKey = minKey;
                                }
                            }
                            else
                            {
                                var key = new MinHeapKey(score, pivotDoc);
                                if (key.CompareTo(thresholdKey) > 0)
                                {
                                    heap.EnqueueDequeue(new CandidateDoc(pivotDoc, 0, score), key);
                                    if (heap.TryPeek(out _, out var minKey))
                                    {
                                        threshold = minKey.Score;
                                        thresholdKey = minKey;
                                    }
                                }
                            }
                        }
                    }
                }

                for (var i = 0; i <= pivotIdx; i++)
                {
                    cursors[i].MoveNext();
                }
            }
            else
            {
                var bestC = 0;
                var bestTMax = cursors[0].TermMax;
                for (var i = 1; i < active && cursors[i].CurrentDocId < pivotDoc; i++)
                {
                    if (cursors[i].TermMax > bestTMax)
                    {
                        bestTMax = cursors[i].TermMax;
                        bestC = i;
                    }
                }

                cursors[bestC].AdvanceTo(pivotDoc);
            }
        }

        if (canUseWand)
        {
            while (heap.Count > 0)
            {
                results.Add(heap.Dequeue());
            }
        }
    }

    /// <summary>
    /// The non-WAND lexical scan (kept out of the main search method so its locals and cleanup stay here).
    /// </summary>
    private (double StrictlyBelow, double AtMost) RunExactPath(
        ReadOnlySpan<byte> span,
        ParsedQuery parsed,
        TermCursor[] cursors,
        int exactHeap,
        HashSet<int> seenExact,
        DocExclusion? excludedDocs,
        Func<SearchDocument, bool>? filter,
        IdGate? idFilter,
        double avgT,
        double avgK,
        double avgB,
        List<CandidateDoc> candidateDocs,
        int shownNeeded,
        double proxSlack,
        SharedTopK? shared = null,
        double[]? dense = null,
        bool[]? primaryByOrder = null)
    {
        using var required = parsed.PositivePhrases.Count > 0
            ? RequiredMatcher.Create(this, span, parsed.PositivePhrases, cursors)
            : null;
        if (required is { Impossible: true })
        {
            return (double.NaN, double.NaN);
        }

        return RunExactScan(
            span,
            cursors,
            exactHeap,
            seenExact,
            excludedDocs,
            required is { Cursors.Length: > 0 } ? required : null,
            parsed.Filters.Count > 0 ? parsed.Filters : null,
            filter,
            idFilter,
            avgT,
            avgK,
            avgB,
            candidateDocs,
            shownNeeded,
            proxSlack,
            shared,
            dense,
            primaryByOrder);
    }

    /// <summary>
    /// The ranked hybrid scan (every accepted score into <paramref name="dense"/>, nothing pruned) over
    /// <paramref name="parts"/> document ranges at once, each with its own cursors. It walks each range as
    /// <see cref="RunExactScan"/> walks the whole list without a bound: a document's score depends only on its own
    /// postings (the legacy summation order is read from the posting lists, not from the walk), so every entry is the
    /// same. Filters are asked from several threads.
    /// </summary>
    private void RunDenseScanParallel(
        TermCursor[] protos,
        int parts,
        HashSet<int> skipDocIds,
        DocExclusion? excludedDocs,
        List<FieldFilter>? filters,
        Func<SearchDocument, bool>? userFilter,
        IdGate? idFilter,
        double avgT,
        double avgK,
        double avgB,
        double[] dense)
    {
        var docCount = _header.DocCount;
        var hasFilters = filters is not null || userFilter is not null || idFilter is not null;
        // For a common term, precompute the range's ID mask once. A sparse mask lets us
        // advance the posting lists directly to allowed documents without changing score order.
        var gateFirst = idFilter is not null && protos.Any(c => 2L * c.Df >= docCount);
        Parallel.For(0, parts, p =>
        {
            var lo = (int)((long)p * docCount / parts);
            var hi = (int)((long)(p + 1) * docCount / parts);
            var span = _buffer.Span;
            var n = protos.Length;
            var cursors = new TermCursor[n];
            for (var i = 0; i < n; i++)
            {
                cursors[i] = protos[i].CloneFresh();
                cursors[i].AdvanceTo(lo);
            }

            var on = new TermCursor[n];
            LegacyOrder? legacy = null;
            try
            {
                ulong[]? passed = null;
                if (gateFirst)
                {
                    passed = GateRange(span, lo, hi, skipDocIds, excludedDocs, idFilter!, out var passing);
                    if (passing * 10L <= 3L * (hi - lo))
                    {
                        WalkPassedDocs(span, cursors, on, passed, lo, hi, filters, userFilter, avgT, avgK, avgB, dense, ref legacy);
                        return;
                    }
                }
                var active = n;
                while (true)
                {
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

                    var pivotDoc = cursors[0].CurrentDocId;
                    if (pivotDoc >= hi) break;
                    var pivot = 0;
                    while (pivot + 1 < active && cursors[pivot + 1].CurrentDocId == pivotDoc) pivot++;

                    if (passed is null
                        ? !skipDocIds.Contains(pivotDoc) && (excludedDocs is null || !excludedDocs.Contains(pivotDoc)) &&
                          (!hasFilters || PassesFilters(span, pivotDoc, filters, userFilter, idFilter))
                        : (passed[(pivotDoc - lo) >> 6] & (1UL << ((pivotDoc - lo) & 63))) != 0 &&
                          ((filters is null && userFilter is null) || PassesFilters(span, pivotDoc, filters, userFilter, null)))
                    {
                        for (var i = 0; i <= pivot; i++) on[i] = cursors[i];
                        var score = SumLegacyOrder(on, pivot + 1, pivotDoc, ref legacy, avgT, avgK, avgB);
                        if (score > 0) dense[pivotDoc] = score;
                    }

                    for (var i = 0; i <= pivot; i++) cursors[i].MoveNext();
                }
            }
            finally
            {
                legacy?.Dispose();
                foreach (var c in cursors) c.Dispose();
            }
        });
    }

    private ulong[] GateRange(
        ReadOnlySpan<byte> span, int lo, int hi, HashSet<int> skipDocIds, DocExclusion? excludedDocs, IdGate idFilter, out int passing)
    {
        var bits = new ulong[(hi - lo + 63) >> 6];
        var anySkip = skipDocIds.Count > 0;
        var count = 0;
        for (var d = lo; d < hi; d++)
        {
            if ((anySkip && skipDocIds.Contains(d)) ||
                (excludedDocs is not null && excludedDocs.Contains(d)) ||
                !idFilter.Accepts(this, span, d))
            {
                continue;
            }

            bits[(d - lo) >> 6] |= 1UL << ((d - lo) & 63);
            count++;
        }

        passing = count;
        return bits;
    }

    /// <summary>The first document at or after <paramref name="from"/> whose bit is set, or <paramref name="hi"/>.</summary>
    private static int NextPassed(ulong[] bits, int lo, int hi, int from)
    {
        var rel = from - lo;
        var w = rel >> 6;
        if (w >= bits.Length) return hi;
        var word = bits[w] & (~0UL << (rel & 63));
        while (word == 0)
        {
            if (++w >= bits.Length) return hi;
            word = bits[w];
        }

        return Math.Min(hi, lo + (w << 6) + System.Numerics.BitOperations.TrailingZeroCount(word));
    }
}

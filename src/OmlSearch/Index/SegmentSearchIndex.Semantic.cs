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
    /// <summary>True when the segment has vectors a hybrid query can use with this segment's options.</summary>
    internal bool CanSearchHybrid => _options.Hybrid && _options.Embedder is not null && _header.HasVectors;

    /// <summary>Cosine of one document against a quantised query (see <see cref="SourcePartial.QVec"/>).</summary>
    internal float CosineOfDoc(int docId, sbyte[] qVec, float qScale) =>
        CosineForDoc(_buffer.Span, docId, qVec, qScale);

    /// <summary>
    /// <see cref="SemKey"/> packed so that unsigned order is <see cref="SemKey"/> order: the cosine's bits mapped to
    /// an ordered integer (zero of either sign as +0, NaN lowest, as <see cref="float.CompareTo(float)"/> orders
    /// them), then the document id reversed (the smaller id wins a tie).
    /// </summary>
    internal static ulong SemOrderKey(float cos, int doc)
    {
        uint ordered;
        if (float.IsNaN(cos))
        {
            ordered = 0;
        }
        else
        {
            var bits = BitConverter.SingleToUInt32Bits(cos == 0f ? 0f : cos);
            ordered = (bits & 0x8000_0000u) != 0 ? ~bits : bits | 0x8000_0000u;
        }

        return ((ulong)ordered << 32) | (uint.MaxValue - (uint)doc);
    }

    internal static int DocOfSemKey(ulong key) => (int)(uint.MaxValue - (uint)key);

    /// <summary>Moves the <paramref name="k"/> largest (distinct) keys to the front, in no particular order
    /// (quickselect).</summary>
    internal static void SelectLargest(Span<ulong> a, int k)
    {
        if (k <= 0 || k >= a.Length)
        {
            return;
        }

        var target = k - 1;
        var lo = 0;
        var hi = a.Length - 1;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            ulong x = a[lo], y = a[mid], z = a[hi];
            var p = x < y ? (y < z ? y : (x < z ? z : x)) : (x < z ? x : (y < z ? z : y));
            var i = lo;
            var j = hi;
            while (i <= j)
            {
                while (a[i] > p) i++;
                while (a[j] < p) j--;
                if (i <= j)
                {
                    (a[i], a[j]) = (a[j], a[i]);
                    i++;
                    j--;
                }
            }

            if (target <= j) hi = j;
            else if (target >= i) lo = i;
            else return;
        }
    }

    /// <summary>Embeds and Int8-quantises the query; null when the segment has no vectors or the query embeds to
    /// zero.</summary>
    private sbyte[]? EmbedQueryInt8(string queryText, ITextEmbedder embedder, out float qScale)
    {
        qScale = 0f;
        var dim = _header.VectorDim;
        if (dim <= 0 || _header.DocCount == 0 || _header.VectorData.Length == 0)
        {
            return null;
        }

        Span<float> qFloat = dim <= 1024 ? stackalloc float[dim] : new float[dim];
        embedder.Embed(queryText.AsSpan(), qFloat);
        var qInt8 = new sbyte[dim];
        qScale = SimdVectorMath.QuantizeInt8(qFloat, qInt8);
        return qScale == 0f ? null : qInt8;
    }

    /// <summary>Cosine of one stored document vector against the quantised query (0 for an empty vector).</summary>
    private float CosineForDoc(ReadOnlySpan<byte> span, int docId, ReadOnlySpan<sbyte> qInt8, float qScale)
    {
        var dim = _header.VectorDim;
        var row = span.Slice((int)(_header.VectorData.Offset + (long)docId * (4 + dim)), 4 + dim);
        var docScale = BinaryPrimitives.ReadSingleLittleEndian(row);
        if (docScale == 0f)
        {
            return 0f;
        }

        return SimdVectorMath.DotInt8(
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte, sbyte>(row[4..]), docScale, qInt8, qScale);
    }

    /// <summary>
    /// Starts the semantic scan of a large hybrid segment on the thread pool, or returns null when the search is not
    /// hybrid or the segment is small (then the scan runs after the lexical scan, as before).
    /// </summary>
    private EarlySemantic? StartEarlySemantic(
        ReadOnlySpan<byte> span,
        ParsedQuery parsed,
        int semLimit,
        bool anyFilter)
    {
        if (!_options.Hybrid || _options.Embedder is not { } embedder || !_header.HasVectors ||
            string.IsNullOrWhiteSpace(parsed.PositiveText) || !SplitSemanticScan || _options.SingleThreadSearch)
        {
            // One thread: the same scan runs after the lexical scan instead of beside it.
            return null;
        }

        ValidateEmbedder(span, embedder);
        var tEmbed = QueryProfiler.Start();
        var qv = EmbedQueryInt8(parsed.PositiveText, embedder, out var qs);
        QueryProfiler.Stop(QueryProfiler.SemanticEmbed, tEmbed);
        if (qv is null)
        {
            return new EarlySemantic(null, qs, null);
        }

        var rawLimit = SemanticRawLimit(semLimit, anyFilter);
        return new EarlySemantic(qv, qs, Task.Run(() => ComputeSemanticTops(qv, qs, rawLimit)));
    }

    private void ValidateEmbedder(ReadOnlySpan<byte> span, Semantic.ITextEmbedder embedder)
    {
        if (embedder.Dimensions != _header.VectorDim)
        {
            throw new InvalidOperationException(
                $"Embedder dimensions ({embedder.Dimensions}) do not match segment VectorDim ({_header.VectorDim}).");
        }

        if (_header.VectorModelId.Length > 0 && !string.IsNullOrEmpty(embedder.ModelId))
        {
            var segModel = Encoding.UTF8.GetString(
                span.Slice((int)_header.VectorModelId.Offset, (int)_header.VectorModelId.Length));
            if (!string.IsNullOrEmpty(segModel)
                && !string.Equals(segModel, embedder.ModelId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Segment vectors were built with model '{segModel}', which does not match query embedder " +
                        $"'{embedder.ModelId}'.");
            }
        }
    }

    /// <summary>
    /// How many semantic hits each shard keeps before filtering: the hit limit without filters, four times it (at
    /// least 128) with any, never more than the documents.
    /// </summary>
    /// <summary>The sign code of a quantised query: word w has bit j set when component 64w + j is positive.</summary>
    private static ulong[] QuerySignBits(sbyte[] q, int words)
    {
        var bits = new ulong[words];
        for (var i = 0; i < q.Length; i++)
        {
            if (q[i] > 0)
            {
                bits[i >> 6] |= 1UL << (i & 63);
            }
        }

        return bits;
    }

    private int SemanticRawLimit(int semLimit, bool anyFilter) =>
        Math.Min(_header.DocCount, anyFilter ? Math.Max(semLimit * 4, 128) : semLimit);

    /// <summary>True when the semantic scan takes the split path (<see cref="ComputeSemanticTops"/>, then
    /// <see cref="TakeSemanticTops"/>).</summary>
    private bool SplitSemanticScan => _header.DocCount >= 8192;

    /// <summary>
    /// First half of the semantic scan of a large segment: the same shards as the priority-queue scan (one per
    /// processor), so the same candidates (a filtered search keeps the best <paramref name="rawLimit"/> of each shard
    /// before filtering, so the shards decide what survives). Each shard's best are picked by a selection over packed
    /// keys instead of a priority queue, cosines come from the exact integer dot product, and a few workers walk the
    /// shards (a task per core cost more than it saved). Reads no filter, so it may run beside the lexical scan.
    /// </summary>
    private unsafe SemanticTops ComputeSemanticTops(
        sbyte[] qArr, float qScale, int rawLimit, float? floorOverride = null, ulong[]? docBits = null,
        bool allowBinary = true)
    {
        var tScan = QueryProfiler.Start();
        var dim = _header.VectorDim;
        var docCount = _header.DocCount;
        var stride = 4 + dim;
        var vecFloor = floorOverride ?? (float)_options.SemanticFloor;
        // 1-bit prefilter (S22): per shard, the closest by Hamming distance of the sign codes, then the exact Int8 dot
        // product of just those.
        var useBits = allowBinary && _options.BinaryPrefilter && _header.HasVectorBits
            && docCount >= _options.BinaryPrefilterMinDocs;
        var bitWords = SegmentHeader.VectorBitsStride(dim) >> 3;
        var qBits = useBits ? QuerySignBits(qArr, bitWords) : null;
        var candidates = useBits ? Math.Max(128, rawLimit * Math.Max(1, _options.BinaryOversample)) : 0;
        var dop = Environment.ProcessorCount;
        var chunk = (docCount + dop - 1) / dop;
        var qSum = SimdVectorMath.SumInt8(qArr);
        var workers = Math.Clamp(docCount / 16384, 1, dop);
        var cosAll = ArrayPool<float>.Shared.Rent(docCount);
        var tops = ArrayPool<ulong>.Shared.Rent(dop * rawLimit);
        var topCounts = new int[dop];
        var shardCutoff = new ulong[dop];
        var span = _buffer.Span;
        fixed (byte* pSeg = span)
        fixed (sbyte* pQuery = qArr)
        {
            var baseAddr = (nint)(pSeg + _header.VectorData.Offset);
            var bitsAddr = qBits is null ? (nint)0 : (nint)(pSeg + _header.VectorBits.Offset);
            var qAddr = (nint)pQuery;
            Fan.For(workers, _options.SingleThreadSearch, w =>
            {
                var keys = ArrayPool<ulong>.Shared.Rent(chunk);
                try
                {
                    var vb = (byte*)baseAddr;
                    var q = (sbyte*)qAddr;
                    var sEnd = (int)((long)(w + 1) * dop / workers);
                    for (var s = (int)((long)w * dop / workers); s < sEnd; s++)
                    {
                        var start = s * chunk;
                        var end = Math.Min(docCount, start + chunk);
                        var m = 0;
                        if (qBits is not null)
                        {
                            var bb = (byte*)bitsAddr;
                            for (var d = start; d < end; d++)
                            {
                                if (docBits is not null && (docBits[d >> 6] & (1UL << (d & 63))) == 0) continue;
                                if (BinaryPrimitives.ReadSingleLittleEndian(
                                    new ReadOnlySpan<byte>(vb + (long)d * stride, 4)) == 0f) continue;
                                var words = (ulong*)(bb + (long)d * bitWords * 8);
                                var h = 0;
                                for (var wi = 0; wi < bitWords; wi++)
                                {
                                    h += System.Numerics.BitOperations.PopCount(
                                        System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ulong>(
                                        words + wi) ^ qBits[wi]);
                                }

                                // Largest key = fewest differing bits, then the smaller document id.
                                keys[m++] = ((ulong)(0xFFFFu - (uint)h) << 32) | (uint)(int.MaxValue - d);
                            }

                            if (m > candidates)
                            {
                                SelectLargest(keys.AsSpan(0, m), candidates);
                                m = candidates;
                            }

                            var kept = 0;
                            for (var i = 0; i < m; i++)
                            {
                                var d = int.MaxValue - (int)(keys[i] & 0xFFFFFFFFu);
                                var row = vb + (long)d * stride;
                                var docScale = BinaryPrimitives.ReadSingleLittleEndian(new ReadOnlySpan<byte>(row, 4));
                                var abScale = docScale * qScale;
                                var cos = abScale == 0f ? 0f
                                    : SimdVectorMath.DotInt8Sum((sbyte*)(row + 4), q, dim, qSum) * abScale;
                                if (cos < vecFloor) continue;

                                cosAll[d] = cos;
                                keys[kept++] = SemOrderKey(cos, d);
                            }

                            m = kept;
                        }
                        else
                        {
                            for (var d = start; d < end; d++)
                            {
                                if (docBits is not null && (docBits[d >> 6] & (1UL << (d & 63))) == 0) continue;
                                var row = vb + (long)d * stride;
                                var docScale = BinaryPrimitives.ReadSingleLittleEndian(new ReadOnlySpan<byte>(row, 4));
                                if (docScale == 0f) continue;

                                // Bit for bit SimdVectorMath.DotInt8(doc, docScale, query, qScale).
                                var abScale = docScale * qScale;
                                var cos = abScale == 0f ? 0f
                                    : SimdVectorMath.DotInt8Sum((sbyte*)(row + 4), q, dim, qSum) * abScale;
                                if (cos < vecFloor) continue;

                                cosAll[d] = cos;
                                keys[m++] = SemOrderKey(cos, d);
                            }
                        }

                        if (m > rawLimit)
                        {
                            SelectLargest(keys.AsSpan(0, m), rawLimit);
                            m = rawLimit;
                            var lowest = ulong.MaxValue;
                            for (var i = 0; i < m; i++)
                            {
                                if (keys[i] < lowest) lowest = keys[i];
                            }

                            shardCutoff[s] = lowest;
                        }

                        keys.AsSpan(0, m).CopyTo(tops.AsSpan(s * rawLimit, m));
                        topCounts[s] = m;
                    }
                }
                finally
                {
                    ArrayPool<ulong>.Shared.Return(keys);
                }
            });
        }

        // The shards' best side by side.
        var total = 0;
        for (var s = 0; s < dop; s++)
        {
            if (s * rawLimit != total) tops.AsSpan(s * rawLimit, topCounts[s]).CopyTo(tops.AsSpan(total));
            total += topCounts[s];
        }

        QueryProfiler.Stop(QueryProfiler.SemanticScan, tScan);
        return new SemanticTops(cosAll, tops, total, shardCutoff.Max());
    }

    /// <summary>
    /// Second half: the shards' best in <see cref="SemKey"/> order, only as far as the filters need (batches picked by
    /// selection, each sorted), keeping the first <paramref name="semLimit"/> that pass. The same entries in the same
    /// order as sorting all of them and filtering. Disposes <paramref name="t"/>.
    /// </summary>
    private List<(int DocId, float Cos)> TakeSemanticTops(
        ReadOnlySpan<byte> span,
        SemanticTops t,
        int semLimit,
        DocExclusion? excludedDocs,
        List<string>? positivePhrases,
        List<FieldFilter>? filters,
        Func<SearchDocument, bool>? userFilter,
        IdGate? idFilter)
    {
        using var _ = t;
        var tops = t.Tops;
        var total = t.Count;
        var anyFilter = excludedDocs is not null
            || positivePhrases is not null
            || filters is not null
            || userFilter is not null
            || idFilter is not null;
        var result = new List<(int DocId, float Cos)>(Math.Min(semLimit, total));
        var from = 0;
        var batch = Math.Max(semLimit, 64);
        while (from < total && result.Count < semLimit)
        {
            var rest = tops.AsSpan(from, total - from);
            var take = Math.Min(batch, rest.Length);
            SelectLargest(rest, take);
            var head = rest[..take];
            head.Sort();
            for (var j = take - 1; j >= 0; j--)
            {
                var docId = DocOfSemKey(head[j]);
                if (anyFilter)
                {
                    if (excludedDocs is not null && excludedDocs.Contains(docId)) continue;
                    if (positivePhrases is not null && !MatchesAllPositivePhrases(span, docId, positivePhrases))
                        continue;
                    if ((filters is not null || userFilter is not null || idFilter is not null)
                        && !PassesFilters(span, docId, filters, userFilter, idFilter))
                        continue;
                }

                result.Add((docId, t.CosAll[docId]));
                if (result.Count == semLimit) break;
            }

            from += take;
            batch *= 2;
        }

        return result;
    }

    private unsafe List<(int DocId, float Cos)> ScanSemanticVectors(
        ReadOnlySpan<byte> span,
        sbyte[] qArr,
        float qScale,
        int semLimit,
        DocExclusion? excludedDocs,
        List<string>? positivePhrases,
        List<FieldFilter>? filters,
        Func<SearchDocument, bool>? userFilter,
        IdGate? idFilter = null)
    {
        var dim = _header.VectorDim;
        var docCount = _header.DocCount;
        var stride = 4 + dim;
        var vecFloor = (float)_options.SemanticFloor;
        var rawLimit = SemanticRawLimit(
            semLimit,
            excludedDocs is not null
                || positivePhrases is not null
                || filters is not null
                || userFilter is not null
                || idFilter is not null);
        if (SplitSemanticScan)
        {
            return TakeSemanticTops(
                span, ComputeSemanticTops(qArr, qScale, rawLimit), semLimit, excludedDocs, positivePhrases, filters,
                userFilter, idFilter);
        }

        var rawTop = new List<(int DocId, float Cos)>(rawLimit);
        var tScan = QueryProfiler.Start();

        fixed (byte* pSeg = span)
        fixed (sbyte* pQuery = qArr)
        {
            var pVecBase = pSeg + _header.VectorData.Offset;
            if (docCount < 8192)
            {
                var qSpan = new ReadOnlySpan<sbyte>(pQuery, dim);
                var pq = new PriorityQueue<(int DocId, float Cos), SemKey>(rawLimit + 1);
                var minKey = default(SemKey);

                for (var d = 0; d < docCount; d++)
                {
                    var row = pVecBase + (long)d * stride;
                    var docScale = BinaryPrimitives.ReadSingleLittleEndian(new ReadOnlySpan<byte>(row, 4));
                    if (docScale == 0f) continue;

                    var docVec = new ReadOnlySpan<sbyte>((sbyte*)(row + 4), dim);
                    var cos = SimdVectorMath.DotInt8(docVec, docScale, qSpan, qScale);
                    if (cos < vecFloor) continue;

                    if (pq.Count < rawLimit)
                    {
                        pq.Enqueue((d, cos), new SemKey(cos, d));
                        if (pq.Count == rawLimit) pq.TryPeek(out _, out minKey);
                    }
                    else if (new SemKey(cos, d).CompareTo(minKey) > 0)
                    {
                        pq.EnqueueDequeue((d, cos), new SemKey(cos, d));
                        pq.TryPeek(out _, out minKey);
                    }
                }

                while (pq.Count > 0) rawTop.Add(pq.Dequeue());
            }
            else
            {
                var dop = Environment.ProcessorCount;
                var chunk = (docCount + dop - 1) / dop;
                var shardLists = new List<(int DocId, float Cos)>[dop];
                var baseAddr = (nint)pVecBase;
                var qAddr = (nint)pQuery;

                Fan.For(dop, _options.SingleThreadSearch, s =>
                {
                    var start = s * chunk;
                    var end = Math.Min(docCount, start + chunk);
                    if (start >= end)
                    {
                        shardLists[s] = [];
                        return;
                    }

                    var qSpan = new ReadOnlySpan<sbyte>((sbyte*)qAddr, dim);
                    var pq = new PriorityQueue<(int DocId, float Cos), SemKey>(rawLimit + 1);
                    var minKey = default(SemKey);
                    var vb = (byte*)baseAddr;

                    for (var d = start; d < end; d++)
                    {
                        var row = vb + (long)d * stride;
                        var docScale = BinaryPrimitives.ReadSingleLittleEndian(new ReadOnlySpan<byte>(row, 4));
                        if (docScale == 0f) continue;

                        var docVec = new ReadOnlySpan<sbyte>((sbyte*)(row + 4), dim);
                        var cos = SimdVectorMath.DotInt8(docVec, docScale, qSpan, qScale);
                        if (cos < vecFloor) continue;

                        if (pq.Count < rawLimit)
                        {
                            pq.Enqueue((d, cos), new SemKey(cos, d));
                            if (pq.Count == rawLimit) pq.TryPeek(out _, out minKey);
                        }
                        else if (new SemKey(cos, d).CompareTo(minKey) > 0)
                        {
                            pq.EnqueueDequeue((d, cos), new SemKey(cos, d));
                            pq.TryPeek(out _, out minKey);
                        }
                    }

                    var local = new List<(int DocId, float Cos)>(pq.Count);
                    while (pq.Count > 0) local.Add(pq.Dequeue());
                    shardLists[s] = local;
                });

                foreach (var sl in shardLists) rawTop.AddRange(sl);
            }
        }

        QueryProfiler.Stop(QueryProfiler.SemanticScan, tScan);
        rawTop.Sort(static (a, b) =>
        {
            var cmp = b.Cos.CompareTo(a.Cos);
            return cmp != 0 ? cmp : a.DocId.CompareTo(b.DocId);
        });

        var filtered = new List<(int DocId, float Cos)>(Math.Min(semLimit, rawTop.Count));
        for (var i = 0; i < rawTop.Count; i++)
        {
            var (docId, cos) = rawTop[i];
            if (excludedDocs is not null && excludedDocs.Contains(docId)) continue;
            if (positivePhrases is not null && !MatchesAllPositivePhrases(span, docId, positivePhrases)) continue;
            if ((filters is not null || userFilter is not null || idFilter is not null)
                && !PassesFilters(span, docId, filters, userFilter, idFilter))
                continue;

            filtered.Add((docId, cos));
            if (filtered.Count == semLimit) break;
        }

        return filtered;
    }
}

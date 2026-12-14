using System.Buffers;
using System.Buffers.Binary;
using OmlSearch.Storage;

namespace OmlSearch.Index;

/// <summary>
/// The SymSpell delete table of one segment: the SymBuckets and SymPool sections (see <see cref="SymLayout"/>).
/// </summary>
internal sealed class SymTable
{
    public required byte[] Buckets { get; init; }
    public required ReadOnlyMemory<byte> Pool { get; init; }
    public required int BucketCount { get; init; }
    public required int DirBits { get; init; }

    /// <summary>
    /// A table read from its cache file (<see cref="SymSidecar"/>) stays in the mapped file instead of the managed
    /// heap:
    /// <see cref="Buckets"/> and <see cref="Pool"/> are then empty and the sections are read from here.
    /// </summary>
    public MmapBuffer? Mapped { get; init; }

    public int MappedBucketsOffset { get; init; }
    public int MappedBucketsLength { get; init; }
    public int MappedPoolOffset { get; init; }
    public int MappedPoolLength { get; init; }

    public ReadOnlySpan<byte> BucketsSpan => Mapped is { } m ? m.Slice(MappedBucketsOffset, MappedBucketsLength)
        : Buckets;

    public ReadOnlySpan<byte> PoolSpan => Mapped is { } m ? m.Slice(MappedPoolOffset, MappedPoolLength) : Pool.Span;
}

/// <summary>
/// Builds the SymSpell delete table from the segment vocabulary. Used by the segment builder (table stored in the
/// file) and by a reader that builds it on first use for a segment written without it: both run this same code over
/// the same vocabulary, so the bytes, and therefore every search result, are identical.
/// </summary>
internal static class SymTableBuilder
{
    private const int MaxSymEntriesPerBucket = 24;

    private readonly record struct SymPair(ulong Hash, int VocabId) : IComparable<SymPair>
    {
        public int CompareTo(SymPair other)
        {
            var cmp = Hash.CompareTo(other.Hash);
            return cmp != 0 ? cmp : VocabId.CompareTo(other.VocabId);
        }
    }

    /// <summary>
    /// Eligible for SymSpell delete keys: a vocabulary word that maps to a term, pure alphabetic, length 3..22.
    /// </summary>
    public static bool IsEligible(int termId, string raw)
    {
        if (termId < 0 || raw.Length < 3 || raw.Length > 22) return false;
        foreach (var c in raw)
        {
            if (!char.IsLetter(c)) return false;
        }

        return true;
    }

    /// <summary>Delete keys per word: itself, plus 1-deletes (length 4+), plus 2-deletes (length 6+).</summary>
    private static int SymPairCount(int len) => 1 + (len >= 4 ? len : 0) + (len >= 6 ? len * (len - 1) / 2 : 0);

    /// <param name="sortedVocab">Vocabulary words in vid order.</param>
    /// <param name="vocabCounts">Occurrence count per vid (orders the words inside a bucket).</param>
    /// <param name="symEligible">The vids <see cref="IsEligible"/> accepted, ascending.</param>
    /// <param name="maxDegreeOfParallelism">Null: all cores for large vocabularies.</param>
    /// <param name="legacy">Format v2 layout (compatibility tests only).</param>
    public static SymTable Build(
        string[] sortedVocab,
        int[] vocabCounts,
        List<int> symEligible,
        int? maxDegreeOfParallelism,
        bool legacy = false)
    {
        var symWorkers = maxDegreeOfParallelism is { } mSym && mSym > 0
            ? mSym
            : (symEligible.Count >= 512 ? Environment.ProcessorCount : 1);
        symWorkers = symEligible.Count == 0 ? 1 : Math.Min(symWorkers, symEligible.Count);

        // Exact pair count per word is known up front, so every worker writes straight into one array
        // (no growing per-worker lists and no final copy; the sorted content is the same).
        var pairOffsets = new int[symEligible.Count + 1];
        for (var i = 0; i < symEligible.Count; i++)
        {
            pairOffsets[i + 1] = pairOffsets[i] + SymPairCount(sortedVocab[symEligible[i]].Length);
        }

        var allPairs = new SymPair[pairOffsets[symEligible.Count]];
        if (symWorkers == 1)
        {
            FillSymPairs(sortedVocab, symEligible, pairOffsets, allPairs, 0, symEligible.Count);
        }
        else
        {
            var symChunk = (symEligible.Count + symWorkers - 1) / symWorkers;
            Parallel.For(0, symWorkers, w =>
            {
                var start = w * symChunk;
                var cnt = Math.Min(symChunk, symEligible.Count - start);
                if (cnt > 0)
                {
                    FillSymPairs(sortedVocab, symEligible, pairOffsets, allPairs, start, cnt);
                }
            });
        }

        allPairs = SortPairs(allPairs, symWorkers > 1);

        // Compact SymSpell table (format v3, see SymLayout): one bucket per distinct 64-bit delete hash, as before,
        // stored as a top-bits directory + 16-bit key + 32-bit value (single vid inline, else a pool reference).
        var symBucketCount = 0;
        for (var i = 0; i < allPairs.Length; i++)
        {
            if (i == 0 || allPairs[i].Hash != allPairs[i - 1].Hash) symBucketCount++;
        }

        var symDirBits = legacy ? 0 : SymLayout.DirBitsFor(symBucketCount);
        var dirLen = (1 << symDirBits) + 1;
        var symDir = new int[dirLen];
        var symVals = legacy ? [] : new uint[symBucketCount];
        var symKeys = legacy ? [] : new ushort[symBucketCount];
        var legacyBuckets = legacy ? new byte[symBucketCount * 16] : null;
        var symPoolWriter = new ArrayBufferWriter<byte>(256);
        var symPoolIntCount = 0;
        var bucketVids = new List<int>(32);

        var pairIdx = 0;
        var bucketIdx = 0;
        var nextPrefix = 0;
        while (pairIdx < allPairs.Length)
        {
            var h = allPairs[pairIdx].Hash;
            bucketVids.Clear();
            var prevVid = -1;
            while (pairIdx < allPairs.Length && allPairs[pairIdx].Hash == h)
            {
                var vid = allPairs[pairIdx].VocabId;
                if (vid != prevVid)
                {
                    bucketVids.Add(vid);
                    prevVid = vid;
                }
                pairIdx++;
            }

            if (bucketVids.Count > 1)
            {
                bucketVids.Sort((a, b) =>
                {
                    var cmp = vocabCounts[b].CompareTo(vocabCounts[a]);
                    return cmp != 0 ? cmp : a.CompareTo(b);
                });
            }

            var prefix = SymLayout.Prefix(h, symDirBits);
            while (nextPrefix <= prefix) symDir[nextPrefix++] = bucketIdx;

            var takeCount = Math.Min(bucketVids.Count, MaxSymEntriesPerBucket);
            if (legacy)
            {
                // v2: 16-byte bucket (hash, pool offset, count); every bucket's vids are in the pool.
                var e = legacyBuckets!.AsSpan(bucketIdx * 16, 16);
                BinaryPrimitives.WriteUInt64LittleEndian(e, h);
                BinaryPrimitives.WriteInt32LittleEndian(e[8..], symPoolIntCount);
                BinaryPrimitives.WriteInt32LittleEndian(e[12..], takeCount);
                var lp = symPoolWriter.GetSpan(takeCount * 4);
                for (var j = 0; j < takeCount; j++)
                    BinaryPrimitives.WriteInt32LittleEndian(lp[(j * 4)..], bucketVids[j]);
                symPoolWriter.Advance(takeCount * 4);
                symPoolIntCount += takeCount;
                bucketIdx++;
                continue;
            }

            symKeys[bucketIdx] = SymLayout.Key(h, symDirBits);
            if (takeCount == 1)
            {
                symVals[bucketIdx] = (uint)bucketVids[0];
            }
            else
            {
                symVals[bucketIdx] = SymLayout.PoolFlag | (uint)symPoolIntCount;
                var poolSpan = symPoolWriter.GetSpan((takeCount + 1) * 4);
                BinaryPrimitives.WriteInt32LittleEndian(poolSpan, takeCount);
                for (var j = 0; j < takeCount; j++)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(poolSpan[((j + 1) * 4)..], bucketVids[j]);
                }

                symPoolWriter.Advance((takeCount + 1) * 4);
                symPoolIntCount += takeCount + 1;
            }

            bucketIdx++;
        }

        while (nextPrefix < dirLen) symDir[nextPrefix++] = bucketIdx;

        var symBucketsBytes = legacy ? legacyBuckets! : new byte[SymLayout.BucketsBytes(symBucketCount, symDirBits)];
        if (!legacy)
        {
            var sb = symBucketsBytes.AsSpan();
            for (var i = 0; i < dirLen; i++) BinaryPrimitives.WriteInt32LittleEndian(sb[(i * 4)..], symDir[i]);
            var valsOff = dirLen * 4;
            for (var i = 0; i < symBucketCount; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(sb[(valsOff + i * 4)..], symVals[i]);
            var keysOff = valsOff + symBucketCount * 4;
            for (var i = 0; i < symBucketCount; i++)
                BinaryPrimitives.WriteUInt16LittleEndian(sb[(keysOff + i * 2)..], symKeys[i]);
        }

        return new SymTable
        {
            Buckets = symBucketsBytes,
            Pool = symPoolWriter.WrittenMemory,
            BucketCount = symBucketCount,
            DirBits = symDirBits,
        };
    }

    /// <summary>
    /// Sorts by (hash, vid). With several cores: partition by the top 8 hash bits (a counting scatter), then sort the
    /// 256 partitions in parallel. The result is the same total order as one global sort, so the table is identical.
    /// </summary>
    private static SymPair[] SortPairs(SymPair[] pairs, bool parallel)
    {
        if (!parallel || pairs.Length < 1 << 16)
        {
            Array.Sort(pairs);
            return pairs;
        }

        const int parts = 256;
        var starts = new int[parts + 1];
        foreach (var p in pairs) starts[(int)(p.Hash >> 56) + 1]++;
        for (var i = 0; i < parts; i++) starts[i + 1] += starts[i];

        var scattered = new SymPair[pairs.Length];
        var next = new int[parts];
        Array.Copy(starts, next, parts);
        foreach (var p in pairs) scattered[next[(int)(p.Hash >> 56)]++] = p;

        Parallel.For(0, parts, i => scattered.AsSpan(starts[i], starts[i + 1] - starts[i]).Sort());
        return scattered;
    }

    private static void FillSymPairs(
        string[] sortedVocab,
        List<int> symEligible,
        int[] pairOffsets,
        SymPair[] dest,
        int start,
        int count)
    {
        var end = start + count;
        for (var idx = start; idx < end; idx++)
        {
            var vid = symEligible[idx];
            var span = sortedVocab[vid].AsSpan();
            var o = pairOffsets[idx];
            dest[o++] = new SymPair(Varint.Fnv1a64(span), vid);
            if (span.Length >= 4)
            {
                for (var skip1 = 0; skip1 < span.Length; skip1++)
                {
                    dest[o++] = new SymPair(Varint.Fnv1a64WithSkip(span, skip1), vid);
                    if (span.Length >= 6)
                    {
                        for (var skip2 = skip1 + 1; skip2 < span.Length; skip2++)
                        {
                            dest[o++] = new SymPair(Varint.Fnv1a64WithSkip(span, skip1, skip2), vid);
                        }
                    }
                }
            }
        }
    }
}

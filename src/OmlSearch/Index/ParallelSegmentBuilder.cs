using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;

namespace OmlSearch.Index;

/// <summary>
/// Deterministic, parallel multi-core builder producing compressed OML2 binary segment files.
/// Sequential and parallel execution produce byte-for-byte identical output.
/// </summary>
public static class ParallelSegmentBuilder
{
    private const int MaxStoredPositionsPerDocTerm = 64;
    private const int MaxSymEntriesPerBucket = 24;

    private readonly record struct ShardPosting(
        int DocId,
        int TfTitle,
        int TfKeys,
        int TfBody,
        int ShardIdx,
        int PosStart,
        int PosCount);

    private readonly record struct SymPair(ulong Hash, int VocabId) : IComparable<SymPair>
    {
        public int CompareTo(SymPair other)
        {
            var cmp = Hash.CompareTo(other.Hash);
            return cmp != 0 ? cmp : VocabId.CompareTo(other.VocabId);
        }
    }

    private sealed class TermPostingBuilder
    {
        // Most terms occur in one or two documents of a shard: start small (capacity 16 cost ~165 MB on SciFact).
        public readonly List<ShardPosting> Postings = new(2);
    }

    private sealed class ShardResult
    {
        public required int ShardIdx;
        public required int StartDoc;
        public required int Count;
        public required byte[][] Blobs;
        public required int[] LenTitle;
        public required int[] LenKeys;
        public required int[] LenBody;
        public required Dictionary<string, TermPostingBuilder> Terms;
        public required Dictionary<string, (string Term, int Count)> Vocab;
        public required Dictionary<string, List<int>> Exact;
        public required List<int> PositionPool;
    }

    public static void BuildToFile(
        IReadOnlyList<SearchDocument> docs,
        string path,
        SearchOptions? options = null,
        string? signatureKey = null,
        int? maxDegreeOfParallelism = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        var bytes = BuildBytes(docs, options, signatureKey, maxDegreeOfParallelism);
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { /* ignore */ }
            }
        }
    }

    public static byte[] BuildBytes(
        IReadOnlyList<SearchDocument> docs,
        SearchOptions? options = null,
        string? signatureKey = null,
        int? maxDegreeOfParallelism = null) =>
        BuildBytes(docs, options, signatureKey, maxDegreeOfParallelism, SegmentHeader.FormatVersion);

    /// <summary>Internal: <paramref name="formatVersion"/> 2 writes the legacy SymSpell layout (compatibility tests).</summary>
    internal static byte[] BuildBytes(
        IReadOnlyList<SearchDocument> docs,
        SearchOptions? options,
        string? signatureKey,
        int? maxDegreeOfParallelism,
        int formatVersion)
    {
        ArgumentNullException.ThrowIfNull(docs);
        options ??= new SearchOptions();

        var effectiveDocs = ExpandDocs(docs, options);
        var docCount = effectiveDocs.Count;

        // v2/v3 segments never carried script handling, so keep them exactly as they were.
        var mode = formatVersion >= 4 ? options.Analyzer : AnalyzerMode.None;
        var hasMetadata = formatVersion >= 4 && effectiveDocs.Any(static d => d.Metadata.Count > 0);
        var hasLex = formatVersion >= 4 && effectiveDocs.Any(static d => d.LexicalKeys.Length > 0);
        var dop = maxDegreeOfParallelism is { } m && m > 0
            ? m
            : Math.Min(Environment.ProcessorCount, Math.Max(1, docCount / 256));

        if (docCount == 0 || dop == 1)
        {
            dop = 1;
        }

        var shardCount = docCount == 0 ? 1 : Math.Min(dop, docCount);
        var shards = new ShardResult[shardCount];
        var chunkSize = docCount == 0 ? 0 : (docCount + shardCount - 1) / shardCount;

        if (shardCount == 1)
        {
            shards[0] = BuildShard(0, effectiveDocs, 0, docCount, options, mode, hasMetadata, hasLex);
        }
        else
        {
            Parallel.For(0, shardCount, s =>
            {
                var start = s * chunkSize;
                var count = Math.Min(chunkSize, docCount - start);
                shards[s] = count > 0
                    ? BuildShard(s, effectiveDocs, start, count, options, mode, hasMetadata, hasLex)
                    : EmptyShard(s, start);
            });
        }

        // Compute exact global field averages
        double totalTitle = 0, totalKeys = 0, totalBody = 0;
        for (var s = 0; s < shardCount; s++)
        {
            var sh = shards[s];
            for (var i = 0; i < sh.Count; i++)
            {
                totalTitle += sh.LenTitle[i];
                totalKeys += sh.LenKeys[i];
                totalBody += sh.LenBody[i];
            }
        }

        var avgTitle = docCount == 0 ? 1.0 : Math.Max(1.0, totalTitle / docCount);
        var avgKeys = docCount == 0 ? 1.0 : Math.Max(1.0, totalKeys / docCount);
        var avgBody = docCount == 0 ? 1.0 : Math.Max(1.0, totalBody / docCount);

        // Merge terms deterministically (sorted Ordinal) as zero-copy shard slice lists
        var mergedTerms = new Dictionary<string, List<List<ShardPosting>>>(StringComparer.Ordinal);
        var mergedVocab = new Dictionary<string, (string Term, int Count)>(StringComparer.Ordinal);
        var mergedExact = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        for (var s = 0; s < shardCount; s++)
        {
            var sh = shards[s];
            foreach (var (term, builder) in sh.Terms)
            {
                if (!mergedTerms.TryGetValue(term, out var list))
                {
                    mergedTerms[term] = list = new List<List<ShardPosting>>(shardCount);
                }

                list.Add(builder.Postings);
            }

            foreach (var (raw, info) in sh.Vocab)
            {
                if (mergedVocab.TryGetValue(raw, out var prev))
                {
                    mergedVocab[raw] = (prev.Term, prev.Count + info.Count);
                }
                else
                {
                    mergedVocab[raw] = info;
                }
            }

            foreach (var (exactKey, docIds) in sh.Exact)
            {
                if (!mergedExact.TryGetValue(exactKey, out var list))
                {
                    mergedExact[exactKey] = list = new List<int>(docIds.Count);
                }

                list.AddRange(docIds);
            }
        }

        var sortedTerms = mergedTerms.Keys.Order(StringComparer.Ordinal).ToArray();
        var termToId = new Dictionary<string, int>(sortedTerms.Length, StringComparer.Ordinal);
        for (var i = 0; i < sortedTerms.Length; i++) termToId[sortedTerms[i]] = i;

        var sortedVocab = mergedVocab.Keys.Order(StringComparer.Ordinal).ToArray();
        var sortedExact = mergedExact.Keys.Order(StringComparer.Ordinal).ToArray();

        // Gather DocMeta + DocBlob
        var docMeta = new byte[docCount * 24];
        using var docBlobStream = new MemoryStream(Math.Max(256, docCount * 128));
        for (var s = 0; s < shardCount; s++)
        {
            var sh = shards[s];
            for (var i = 0; i < sh.Count; i++)
            {
                var d = sh.StartDoc + i;
                var metaOff = d * 24;
                var blob = sh.Blobs[i];
                var blobOff = docBlobStream.Position;
                docBlobStream.Write(blob);

                BinaryPrimitives.WriteInt64LittleEndian(docMeta.AsSpan(metaOff), blobOff);
                BinaryPrimitives.WriteInt32LittleEndian(docMeta.AsSpan(metaOff + 8), blob.Length);
                BinaryPrimitives.WriteInt32LittleEndian(docMeta.AsSpan(metaOff + 12), sh.LenTitle[i]);
                BinaryPrimitives.WriteInt32LittleEndian(docMeta.AsSpan(metaOff + 16), sh.LenKeys[i]);
                BinaryPrimitives.WriteInt32LittleEndian(docMeta.AsSpan(metaOff + 20), sh.LenBody[i]);
            }
        }

        // Flatten lengths by DocId for quick BlockMax calculation
        var allLenT = new int[docCount];
        var allLenK = new int[docCount];
        var allLenB = new int[docCount];
        for (var s = 0; s < shardCount; s++)
        {
            var sh = shards[s];
            if (sh.Count == 0) continue;
            Array.Copy(sh.LenTitle, 0, allLenT, sh.StartDoc, sh.Count);
            Array.Copy(sh.LenKeys, 0, allLenK, sh.StartDoc, sh.Count);
            Array.Copy(sh.LenBody, 0, allLenB, sh.StartDoc, sh.Count);
        }

        // Encode TermDict + parallel TermMeta/BlockIndex/Postings per term
        var termDictIndex = new byte[sortedTerms.Length * 8];
        using var termDictBytes = new MemoryStream(sortedTerms.Length * 12);
        var termMeta = new byte[sortedTerms.Length * 24];

        var wT = options.TitleWeight;
        var wK = options.KeysWeight;
        var wB = options.BodyWeight;
        var k1 = options.K1;
        var bT = options.TitleB;
        var bK = options.KeysB;
        var bB = options.BodyB;

        Span<byte> scratch8 = stackalloc byte[8];
        for (var tid = 0; tid < sortedTerms.Length; tid++)
        {
            var termUtf8 = Encoding.UTF8.GetBytes(sortedTerms[tid]);
            var uOff = (int)termDictBytes.Position;
            termDictBytes.Write(termUtf8);

            BinaryPrimitives.WriteInt32LittleEndian(scratch8, uOff);
            BinaryPrimitives.WriteInt32LittleEndian(scratch8[4..], termUtf8.Length);
            scratch8.CopyTo(termDictIndex.AsSpan(tid * 8));
        }

        var encodedTerms = new (int Df, float TermMax, int BlockCount, byte[] BlockIdxBytes, byte[] PostingsBytes)[sortedTerms.Length];

        void EncodeSingleTerm(int tid)
        {
            var slices = mergedTerms[sortedTerms[tid]];
            var df = 0;
            for (var si = 0; si < slices.Count; si++) df += slices[si].Count;

            var flat = df <= 128 ? null : new List<ShardPosting>(df);
            List<ShardPosting> ordered;
            if (slices.Count == 1)
            {
                ordered = slices[0];
            }
            else
            {
                flat ??= new List<ShardPosting>(df);
                for (var si = 0; si < slices.Count; si++) flat.AddRange(slices[si]);
                ordered = flat;
            }

            var idf = Math.Log(1.0 + (docCount - df + 0.5) / (df + 0.5));
            var blockCount = (df + SegmentHeader.BlockSize - 1) / SegmentHeader.BlockSize;
            var blockIdxBuf = new byte[blockCount * 16];
            var pWriter = new ArrayBufferWriter<byte>(Math.Max(64, df * 6));
            float termMaxScore = 0;

            for (var bi = 0; bi < blockCount; bi++)
            {
                var startIdx = bi * SegmentHeader.BlockSize;
                var cnt = Math.Min(SegmentHeader.BlockSize, df - startIdx);
                var relBlockOff = pWriter.WrittenCount;

                pWriter.GetSpan(1)[0] = (byte)cnt;
                pWriter.Advance(1);

                var prevDocId = -1;
                double blockMaxDouble = 0;

                for (var j = 0; j < cnt; j++)
                {
                    var p = ordered[startIdx + j];
                    var delta = p.DocId - prevDocId - 1;
                    prevDocId = p.DocId;
                    Varint.WriteUInt32(pWriter, (uint)delta);

                    if (p.TfTitle < 4 && p.TfKeys < 4 && p.TfBody < 15)
                    {
                        pWriter.GetSpan(1)[0] = (byte)((p.TfTitle << 6) | (p.TfKeys << 4) | p.TfBody);
                        pWriter.Advance(1);
                    }
                    else
                    {
                        pWriter.GetSpan(1)[0] = 0xFF;
                        pWriter.Advance(1);
                        Varint.WriteUInt32(pWriter, (uint)p.TfTitle);
                        Varint.WriteUInt32(pWriter, (uint)p.TfKeys);
                        Varint.WriteUInt32(pWriter, (uint)p.TfBody);
                    }

                    double x = 0;
                    if (p.TfTitle > 0) x += wT * p.TfTitle / (1.0 - bT + bT * allLenT[p.DocId] / avgTitle);
                    if (p.TfKeys > 0) x += wK * p.TfKeys / (1.0 - bK + bK * allLenK[p.DocId] / avgKeys);
                    if (p.TfBody > 0) x += wB * p.TfBody / (1.0 - bB + bB * allLenB[p.DocId] / avgBody);
                    var docScore = idf * x / (k1 + x);
                    if (docScore > blockMaxDouble) blockMaxDouble = docScore;
                }

                for (var j = 0; j < cnt; j++)
                {
                    var p = ordered[startIdx + j];
                    Varint.WriteUInt32(pWriter, (uint)p.PosCount);
                    if (p.PosCount > 0)
                    {
                        var pool = shards[p.ShardIdx].PositionPool;
                        var prevPos = 0;
                        var endPos = p.PosStart + p.PosCount;
                        for (var pi = p.PosStart; pi < endPos; pi++)
                        {
                            var cur = pool[pi];
                            Varint.WriteUInt32(pWriter, (uint)(cur - prevPos));
                            prevPos = cur;
                        }
                    }
                }

                var blockLen = pWriter.WrittenCount - relBlockOff;
                var blockMaxFloat = (float)(blockMaxDouble + 1e-6);
                if (blockMaxFloat > termMaxScore) termMaxScore = blockMaxFloat;

                var lastDocId = ordered[startIdx + cnt - 1].DocId;
                var biSpan = blockIdxBuf.AsSpan(bi * 16);
                BinaryPrimitives.WriteInt32LittleEndian(biSpan, lastDocId);
                BinaryPrimitives.WriteSingleLittleEndian(biSpan[4..], blockMaxFloat);
                BinaryPrimitives.WriteInt32LittleEndian(biSpan[8..], relBlockOff);
                BinaryPrimitives.WriteInt32LittleEndian(biSpan[12..], blockLen);
            }

            encodedTerms[tid] = (df, termMaxScore, blockCount, blockIdxBuf, pWriter.WrittenSpan.ToArray());
        }

        if (dop == 1 || sortedTerms.Length <= 16)
        {
            for (var tid = 0; tid < sortedTerms.Length; tid++) EncodeSingleTerm(tid);
        }
        else
        {
            Parallel.For(0, sortedTerms.Length, new ParallelOptions { MaxDegreeOfParallelism = dop }, EncodeSingleTerm);
        }

        var totalBlocksSize = 0;
        var totalPostingsSize = 0;
        for (var tid = 0; tid < sortedTerms.Length; tid++)
        {
            totalBlocksSize += encodedTerms[tid].BlockIdxBytes.Length;
            totalPostingsSize += encodedTerms[tid].PostingsBytes.Length;
        }

        var blockIndexWriter = new ArrayBufferWriter<byte>(Math.Max(1024, totalBlocksSize));
        var postingsWriter = new ArrayBufferWriter<byte>(Math.Max(4096, totalPostingsSize));
        var totalBlocksWritten = 0;
        Span<byte> scratch24 = stackalloc byte[24];

        for (var tid = 0; tid < sortedTerms.Length; tid++)
        {
            var et = encodedTerms[tid];
            var termStartBlock = totalBlocksWritten;
            long termPostingsBaseOffset = postingsWriter.WrittenCount;

            blockIndexWriter.Write(et.BlockIdxBytes);
            postingsWriter.Write(et.PostingsBytes);
            totalBlocksWritten += et.BlockCount;

            BinaryPrimitives.WriteInt32LittleEndian(scratch24, et.Df);
            BinaryPrimitives.WriteSingleLittleEndian(scratch24[4..], et.TermMax);
            BinaryPrimitives.WriteInt32LittleEndian(scratch24[8..], termStartBlock);
            BinaryPrimitives.WriteInt32LittleEndian(scratch24[12..], et.BlockCount);
            BinaryPrimitives.WriteInt64LittleEndian(scratch24[16..], termPostingsBaseOffset);
            scratch24.CopyTo(termMeta.AsSpan(tid * 24));
        }

        // Encode ExactDict + ExactPostings
        var exactIndex = new byte[sortedExact.Length * 16];
        using var exactBytes = new MemoryStream(sortedExact.Length * 16);
        var exactPostingsWriter = new ArrayBufferWriter<byte>(Math.Max(256, sortedExact.Length * 8));
        var exactPostingIntCount = 0;

        for (var i = 0; i < sortedExact.Length; i++)
        {
            var key = sortedExact[i];
            var utf8 = Encoding.UTF8.GetBytes(key);
            var uOff = (int)exactBytes.Position;
            exactBytes.Write(utf8);

            var docIds = mergedExact[key];
            var pOff = exactPostingIntCount;
            var span = exactPostingsWriter.GetSpan(docIds.Count * 4);
            for (var j = 0; j < docIds.Count; j++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(span[(j * 4)..], docIds[j]);
            }
            exactPostingsWriter.Advance(docIds.Count * 4);
            exactPostingIntCount += docIds.Count;

            var entry = exactIndex.AsSpan(i * 16);
            BinaryPrimitives.WriteInt32LittleEndian(entry, uOff);
            BinaryPrimitives.WriteInt32LittleEndian(entry[4..], utf8.Length);
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..], pOff);
            BinaryPrimitives.WriteInt32LittleEndian(entry[12..], docIds.Count);
        }

        // Encode Vocab + build SymSpell delete index deterministically
        var vocabIndex = new byte[sortedVocab.Length * 16];
        using var vocabBytes = new MemoryStream(sortedVocab.Length * 12);
        var vocabCounts = new int[sortedVocab.Length];
        var symEligible = new List<int>(sortedVocab.Length);

        for (var vid = 0; vid < sortedVocab.Length; vid++)
        {
            var raw = sortedVocab[vid];
            var utf8 = Encoding.UTF8.GetBytes(raw);
            var uOff = (int)vocabBytes.Position;
            vocabBytes.Write(utf8);

            var (term, count) = mergedVocab[raw];
            vocabCounts[vid] = count;
            var termId = termToId.GetValueOrDefault(term, -1);

            var entry = vocabIndex.AsSpan(vid * 16);
            BinaryPrimitives.WriteInt32LittleEndian(entry, uOff);
            BinaryPrimitives.WriteInt32LittleEndian(entry[4..], utf8.Length);
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..], termId);
            BinaryPrimitives.WriteInt32LittleEndian(entry[12..], count);

            // Eligible for SymSpell delete keys: pure alphabetic words len 3..22
            if (termId >= 0 && raw.Length >= 3 && raw.Length <= 22 && raw.All(char.IsLetter))
            {
                symEligible.Add(vid);
            }
        }

        // Parallel SymSpell delete generation + single flat sort (identical byte layout to dictionary build)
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

        Array.Sort(allPairs);

        // Compact SymSpell table (format v3, see SymLayout): one bucket per distinct 64-bit delete hash, as before,
        // stored as a top-bits directory + 16-bit key + 32-bit value (single vid inline, else a pool reference).
        var symBucketCount = 0;
        for (var i = 0; i < allPairs.Length; i++)
        {
            if (i == 0 || allPairs[i].Hash != allPairs[i - 1].Hash) symBucketCount++;
        }

        var legacy = formatVersion == 2;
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
                for (var j = 0; j < takeCount; j++) BinaryPrimitives.WriteInt32LittleEndian(lp[(j * 4)..], bucketVids[j]);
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
            for (var i = 0; i < symBucketCount; i++) BinaryPrimitives.WriteUInt32LittleEndian(sb[(valsOff + i * 4)..], symVals[i]);
            var keysOff = valsOff + symBucketCount * 4;
            for (var i = 0; i < symBucketCount; i++) BinaryPrimitives.WriteUInt16LittleEndian(sb[(keysOff + i * 2)..], symKeys[i]);
        }

        var sigBytes = string.IsNullOrEmpty(signatureKey) ? [] : Encoding.UTF8.GetBytes(signatureKey);

        // Optional Phase 2 quantized Int8 document embeddings (parallelized across CPU cores)
        byte[] vectorDataBytes = [];
        byte[] vectorModelBytes = [];
        var vectorDim = 0;
        var vectorQuantType = 0;
        if (options.Embedder is { } embedder)
        {
            vectorDim = embedder.Dimensions;
            vectorQuantType = 1;
            vectorModelBytes = string.IsNullOrEmpty(embedder.ModelId) ? [] : Encoding.UTF8.GetBytes(embedder.ModelId);
            if (docCount > 0 && vectorDim > 0)
            {
                var rowStride = 4 + vectorDim;
                vectorDataBytes = new byte[docCount * rowStride];
                var embedDop = maxDegreeOfParallelism is { } m2 && m2 > 0 ? m2 : Environment.ProcessorCount;

                if (embedDop == 1 || docCount < 32)
                {
                    var floatBuf = new float[vectorDim];
                    var sbyteBuf = new sbyte[vectorDim];
                    for (var d = 0; d < docCount; d++)
                    {
                        EmbedSingleDoc(effectiveDocs[d], embedder, floatBuf, sbyteBuf, vectorDataBytes.AsSpan(d * rowStride, rowStride));
                    }
                }
                else
                {
                    Parallel.For(
                        0,
                        docCount,
                        new ParallelOptions { MaxDegreeOfParallelism = embedDop },
                        () => (FloatBuf: new float[vectorDim], SByteBuf: new sbyte[vectorDim]),
                        (d, _, local) =>
                        {
                            EmbedSingleDoc(effectiveDocs[d], embedder, local.FloatBuf, local.SByteBuf, vectorDataBytes.AsSpan(d * rowStride, rowStride));
                            return local;
                        },
                        static _ => { });
                }
            }
        }

        // Assemble final contiguous segment bytes
        ReadOnlyMemory<byte>[] payloads =
        [
            docMeta,
            docBlobStream.GetBuffer().AsMemory(0, (int)docBlobStream.Length),
            termDictIndex,
            termDictBytes.GetBuffer().AsMemory(0, (int)termDictBytes.Length),
            termMeta,
            blockIndexWriter.WrittenMemory,
            postingsWriter.WrittenMemory,
            exactIndex,
            exactBytes.GetBuffer().AsMemory(0, (int)exactBytes.Length),
            exactPostingsWriter.WrittenMemory,
            vocabIndex,
            vocabBytes.GetBuffer().AsMemory(0, (int)vocabBytes.Length),
            symBucketsBytes,
            symPoolWriter.WrittenMemory,
            sigBytes,
        ];

        var sections = new SectionSlice[SegmentHeader.SectionCount];
        long cursor = SegmentHeader.HeaderBytes;
        for (var i = 0; i < SegmentHeader.SectionCount; i++)
        {
            var len = payloads[i].Length;
            sections[i] = new SectionSlice(cursor, len);
            cursor += len;
        }

        var vectorDataSlice = new SectionSlice(cursor, vectorDataBytes.Length);
        cursor += vectorDataBytes.Length;
        var vectorModelSlice = new SectionSlice(cursor, vectorModelBytes.Length);
        cursor += vectorModelBytes.Length;

        var flags = SegmentHeader.FlagHasPositions
                    | (options.Normalize ? SegmentHeader.FlagNormalize : 0)
                    | (options.Fields ? SegmentHeader.FlagFields : 0)
                    | (options.GlossaryDocs ? SegmentHeader.FlagGlossaryExpanded : 0)
                    | (vectorDim > 0 ? SegmentHeader.FlagHasVectors : 0)
                    | ((mode & AnalyzerMode.Scripts) != 0 ? SegmentHeader.FlagScripts : 0)
                    | ((mode & AnalyzerMode.FoldDiacritics) != 0 ? SegmentHeader.FlagFoldDiacritics : 0)
                    | (hasMetadata ? SegmentHeader.FlagHasMetadata : 0)
                    | (hasLex ? SegmentHeader.FlagHasLexicalKeys : 0);

        var header = new SegmentHeader
        {
            MagicValue = SegmentHeader.Magic,
            Version = legacy ? 2 : Math.Min(formatVersion, SegmentHeader.FormatVersion),
            Flags = flags,
            DocCount = docCount,
            TermCount = sortedTerms.Length,
            VocabCount = sortedVocab.Length,
            ExactKeyCount = sortedExact.Length,
            SymBucketCount = symBucketCount,
            SymDirBits = symDirBits,
            AvgLenTitle = avgTitle,
            AvgLenKeys = avgKeys,
            AvgLenBody = avgBody,
            BuildTitleWeight = wT,
            BuildKeysWeight = wK,
            BuildBodyWeight = wB,
            BuildK1 = k1,
            BuildTitleB = bT,
            BuildKeysB = bK,
            BuildBodyB = bB,
            Sections = sections,
            VectorDim = vectorDim,
            VectorQuantType = vectorQuantType,
            VectorData = vectorDataSlice,
            VectorModelId = vectorModelSlice,
        };

        var output = new byte[cursor];
        header.WriteTo(output);
        for (var i = 0; i < SegmentHeader.SectionCount; i++)
        {
            if (payloads[i].Length > 0)
            {
                payloads[i].Span.CopyTo(output.AsSpan((int)sections[i].Offset));
            }
        }

        if (vectorDataBytes.Length > 0)
        {
            vectorDataBytes.AsSpan().CopyTo(output.AsSpan((int)vectorDataSlice.Offset));
        }

        if (vectorModelBytes.Length > 0)
        {
            vectorModelBytes.AsSpan().CopyTo(output.AsSpan((int)vectorModelSlice.Offset));
        }

        return output;
    }

    private static void EmbedSingleDoc(
        SearchDocument doc,
        ITextEmbedder embedder,
        float[] floatBuf,
        sbyte[] sbyteBuf,
        Span<byte> destRow)
    {
        var text = doc.Title;
        if (doc.Keys.Length > 0) text = text + " " + doc.Keys;
        if (doc.Body.Length > 0)
        {
            var bodySlice = doc.Body.Length > 1500 ? doc.Body[..1500] : doc.Body;
            text = text + " " + bodySlice;
        }

        embedder.Embed(text.AsSpan(), floatBuf);
        var scale = SimdVectorMath.QuantizeInt8(floatBuf, sbyteBuf);
        BinaryPrimitives.WriteSingleLittleEndian(destRow, scale);
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(sbyteBuf.AsSpan()).CopyTo(destRow[4..]);
    }

    private static IReadOnlyList<SearchDocument> ExpandDocs(IReadOnlyList<SearchDocument> docs, SearchOptions options)
    {
        if (!options.GlossaryDocs || options.DomainPack.Concepts.Count == 0)
        {
            return docs;
        }

        var targets = docs
            .GroupBy(static d => d.Id, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.Ordinal);
        var glossary = options.DomainPack.BuildGlossaryDocuments(targets);
        if (glossary.Count == 0)
        {
            return docs;
        }

        var combined = new List<SearchDocument>(docs.Count + glossary.Count);
        combined.AddRange(docs);
        combined.AddRange(glossary);
        return combined;
    }

    private static ShardResult EmptyShard(int shardIdx, int start) => new()
    {
        ShardIdx = shardIdx,
        StartDoc = start,
        Count = 0,
        Blobs = [],
        LenTitle = [],
        LenKeys = [],
        LenBody = [],
        Terms = new Dictionary<string, TermPostingBuilder>(StringComparer.Ordinal),
        Vocab = new Dictionary<string, (string, int)>(StringComparer.Ordinal),
        Exact = new Dictionary<string, List<int>>(StringComparer.Ordinal),
        PositionPool = [],
    };

    private static ShardResult BuildShard(
        int shardIdx,
        IReadOnlyList<SearchDocument> docs,
        int start,
        int count,
        SearchOptions options,
        AnalyzerMode mode,
        bool hasMetadata,
        bool hasLex)
    {
        var blobs = new byte[count][];
        var lenTitle = new int[count];
        var lenKeys = new int[count];
        var lenBody = new int[count];
        var terms = new Dictionary<string, TermPostingBuilder>(StringComparer.Ordinal);
        var vocab = new Dictionary<string, (string Term, int Count)>(StringComparer.Ordinal);
        var exact = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var positionPool = new List<int>(count * 16);

        var blobWriter = new ArrayBufferWriter<byte>(512);
        var docTermData = new Dictionary<string, DocTermAccum>(64, StringComparer.Ordinal);
        var accumPool = new Stack<DocTermAccum>(64);

        for (var i = 0; i < count; i++)
        {
            var docId = start + i;
            var doc = docs[docId];

            blobWriter.Clear();
            EncodeDocBlob(blobWriter, doc, hasMetadata, hasLex);
            blobs[i] = blobWriter.WrittenSpan.ToArray();

            string f0 = options.Fields ? doc.Title : doc.Title + "\n" + doc.IndexedKeys + "\n" + doc.Body;
            string f1 = options.Fields ? doc.IndexedKeys : "";
            string f2 = options.Fields ? doc.Body : "";

            lenTitle[i] = TokenizeField(f0, 0, 0, options.Normalize, mode, docTermData, accumPool, vocab);
            lenKeys[i] = TokenizeField(f1, 1, 1_000_000, options.Normalize, mode, docTermData, accumPool, vocab);
            lenBody[i] = TokenizeField(f2, 2, 2_000_000, options.Normalize, mode, docTermData, accumPool, vocab);

            foreach (var (term, acc) in docTermData)
            {
                if (!terms.TryGetValue(term, out var builder))
                {
                    terms[term] = builder = new TermPostingBuilder();
                }

                var posStart = positionPool.Count;
                var posCount = acc.Positions.Count;
                if (posCount > 0)
                {
                    positionPool.AddRange(acc.Positions);
                }

                builder.Postings.Add(new ShardPosting(docId, acc.TfT, acc.TfK, acc.TfB, shardIdx, posStart, posCount));
                acc.Reset();
                accumPool.Push(acc);
            }

            docTermData.Clear();

            var exactCandidates = (doc.TitleIsName ? doc.Names.Append(doc.Title) : doc.Names)
                .Select(n => TextAnalyzer.Norm(n, mode))
                .Where(static n => n.Length > 0)
                .SelectMany(n => new[] { n, TextAnalyzer.Stem(n, mode) })
                .Distinct(StringComparer.Ordinal);

            foreach (var key in exactCandidates)
            {
                if (!exact.TryGetValue(key, out var list))
                {
                    exact[key] = list = [];
                }

                list.Add(docId);
            }
        }

        return new ShardResult
        {
            ShardIdx = shardIdx,
            StartDoc = start,
            Count = count,
            Blobs = blobs,
            LenTitle = lenTitle,
            LenKeys = lenKeys,
            LenBody = lenBody,
            Terms = terms,
            Vocab = vocab,
            Exact = exact,
            PositionPool = positionPool,
        };
    }

    private sealed class DocTermAccum
    {
        public int TfT;
        public int TfK;
        public int TfB;
        public readonly List<int> Positions = new(4);

        public void Reset()
        {
            TfT = 0;
            TfK = 0;
            TfB = 0;
            Positions.Clear();
        }
    }

    private static int TokenizeField(
        string text,
        int fieldIndex,
        int basePos,
        bool normalize,
        AnalyzerMode mode,
        Dictionary<string, DocTermAccum> docTermData,
        Stack<DocTermAccum> accumPool,
        Dictionary<string, (string Term, int Count)> vocab)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var tokenCount = 0;
        var pos = basePos;

        void Record(string raw, string term, int position)
        {
            tokenCount++;
            if (vocab.TryGetValue(raw, out var prev))
            {
                vocab[raw] = (prev.Term, prev.Count + 1);
            }
            else
            {
                vocab[raw] = (term, 1);
            }

            if (!docTermData.TryGetValue(term, out var acc))
            {
                acc = accumPool.Count > 0 ? accumPool.Pop() : new DocTermAccum();
                docTermData[term] = acc;
            }

            switch (fieldIndex)
            {
                case 0: acc.TfT++; break;
                case 1: acc.TfK++; break;
                default: acc.TfB++; break;
            }

            if (acc.Positions.Count < MaxStoredPositionsPerDocTerm)
            {
                if (acc.Positions.Count == 0 || position > acc.Positions[^1])
                {
                    acc.Positions.Add(position);
                }
            }
        }

        if (!normalize)
        {
            var sb = new StringBuilder();
            foreach (var c in text)
            {
                if (char.IsLetterOrDigit(c))
                {
                    sb.Append(char.ToLowerInvariant(c));
                }
                else if (sb.Length > 0)
                {
                    var s = sb.ToString();
                    Record(s, s, pos++);
                    sb.Clear();
                }
            }

            if (sb.Length > 0)
            {
                var s = sb.ToString();
                Record(s, s, pos++);
            }

            return tokenCount;
        }

        foreach (var word in TextAnalyzer.Words(text, mode))
        {
            var parts = TextAnalyzer.Parts(word);
            var firstPartPos = pos;
            var emittedParts = 0;

            foreach (var part in parts)
            {
                var lower = TextAnalyzer.Lower(part, mode);
                if (!TextAnalyzer.IsStopWord(lower))
                {
                    Record(lower, TextAnalyzer.Stem(lower, mode), pos++);
                    emittedParts++;
                }
            }

            if (parts.Count > 1)
            {
                var joined = TextAnalyzer.Norm(word, mode);
                Record(joined, TextAnalyzer.Stem(joined, mode), emittedParts > 0 ? firstPartPos : pos++);
            }
        }

        return tokenCount;
    }

    /// <summary>Delete keys per word: itself, plus 1-deletes (length 4+), plus 2-deletes (length 6+).</summary>
    private static int SymPairCount(int len) => 1 + (len >= 4 ? len : 0) + (len >= 6 ? len * (len - 1) / 2 : 0);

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

    private static void EncodeDocBlob(ArrayBufferWriter<byte> w, SearchDocument doc, bool hasMetadata, bool hasLex)
    {
        WriteStr(w, doc.Id);
        WriteStr(w, doc.Kind);
        WriteStr(w, doc.Title);
        WriteStr(w, doc.Open);
        WriteStr(w, doc.Keys);
        WriteStr(w, doc.Body);
        WriteStr(w, doc.Shown);
        WriteStr(w, doc.Parent ?? "");
        w.GetSpan(1)[0] = doc.TitleIsName ? (byte)1 : (byte)0;
        w.Advance(1);

        Varint.WriteUInt32(w, (uint)doc.Names.Length);
        foreach (var n in doc.Names) WriteStr(w, n);

        Varint.WriteUInt32(w, (uint)doc.Tags.Length);
        foreach (var t in doc.Tags) WriteStr(w, t);

        var ticksSpan = w.GetSpan(8);
        BinaryPrimitives.WriteInt64LittleEndian(ticksSpan, doc.TimestampUtc?.UtcTicks ?? -1L);
        w.Advance(8);

        // v4 optional trailer: count, then (key, value) pairs sorted by key (deterministic). Absent when empty, so a
        // document without metadata encodes to exactly the v3 bytes.
        if (hasLex)
        {
            // With lexical keys the trailer is always present: metadata count (may be 0), pairs, then the string.
            var n = hasMetadata ? doc.Metadata.Count : 0;
            Varint.WriteUInt32(w, (uint)n);
            if (n > 0)
            {
                foreach (var kv in doc.Metadata.Select(static kv => (Key: kv.Key.ToLowerInvariant(), kv.Value)).OrderBy(static p => p.Key, StringComparer.Ordinal))
                {
                    WriteStr(w, kv.Key);
                    WriteStr(w, kv.Value ?? "");
                }
            }

            WriteStr(w, doc.LexicalKeys);
        }
        else if (hasMetadata && doc.Metadata.Count > 0)
        {
            var pairs = doc.Metadata
                .Select(static kv => (Key: kv.Key.ToLowerInvariant(), kv.Value))
                .OrderBy(static p => p.Key, StringComparer.Ordinal)
                .ToArray();
            Varint.WriteUInt32(w, (uint)pairs.Length);
            foreach (var (key, value) in pairs)
            {
                WriteStr(w, key);
                WriteStr(w, value ?? "");
            }
        }
    }

    private static void SkipStr(ReadOnlySpan<byte> blob, ref int off)
    {
        var len = (int)Varint.ReadUInt32(blob, ref off);
        off += len;
    }

    /// <summary>Offset of the optional metadata trailer (just past the timestamp), without decoding any text.</summary>
    private static int MetadataOffset(ReadOnlySpan<byte> blob)
    {
        var off = 0;
        for (var i = 0; i < 8; i++) SkipStr(blob, ref off);
        off++; // TitleIsName
        var n = (int)Varint.ReadUInt32(blob, ref off);
        for (var i = 0; i < n; i++) SkipStr(blob, ref off);
        n = (int)Varint.ReadUInt32(blob, ref off);
        for (var i = 0; i < n; i++) SkipStr(blob, ref off);
        return off + 8;
    }

    /// <summary>Reads only the metadata of a stored document blob (no title/body strings are allocated).</summary>
    internal static IReadOnlyDictionary<string, string> DecodeMetadata(ReadOnlySpan<byte> blob)
    {
        var off = MetadataOffset(blob);
        return ReadMetadata(blob, off);
    }

    /// <summary>Reads one metadata value by (lower-case) key without materializing the others.</summary>
    internal static string? DecodeMetadataValue(ReadOnlySpan<byte> blob, ReadOnlySpan<byte> keyUtf8)
    {
        var off = MetadataOffset(blob);
        if (off >= blob.Length) return null;
        var count = (int)Varint.ReadUInt32(blob, ref off);
        for (var i = 0; i < count; i++)
        {
            var kl = (int)Varint.ReadUInt32(blob, ref off);
            var match = blob.Slice(off, kl).SequenceEqual(keyUtf8);
            off += kl;
            if (match) return ReadStr(blob, ref off);
            SkipStr(blob, ref off);
        }

        return null;
    }

    private static IReadOnlyDictionary<string, string> ReadMetadata(ReadOnlySpan<byte> blob, int off)
    {
        if (off >= blob.Length) return SearchDocument.EmptyMetadata;
        var count = (int)Varint.ReadUInt32(blob, ref off);
        var dict = new Dictionary<string, string>(count, StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var k = ReadStr(blob, ref off);
            dict[k] = ReadStr(blob, ref off);
        }

        return dict;
    }

    private static void WriteStr(ArrayBufferWriter<byte> w, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            Varint.WriteUInt32(w, 0);
            return;
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        var tmp = maxBytes <= 512 ? stackalloc byte[512] : new byte[maxBytes];
        var len = Encoding.UTF8.GetBytes(value, tmp);
        Varint.WriteUInt32(w, (uint)len);
        tmp[..len].CopyTo(w.GetSpan(len));
        w.Advance(len);
    }

    internal static SearchDocument DecodeDocBlob(ReadOnlySpan<byte> blob, bool hasLex = false)
    {
        var off = 0;
        var id = ReadStr(blob, ref off);
        var kind = ReadStr(blob, ref off);
        var title = ReadStr(blob, ref off);
        var open = ReadStr(blob, ref off);
        var keys = ReadStr(blob, ref off);
        var body = ReadStr(blob, ref off);
        var shown = ReadStr(blob, ref off);
        var parent = ReadStr(blob, ref off);
        var titleIsName = blob[off++] != 0;

        var nameCount = (int)Varint.ReadUInt32(blob, ref off);
        var names = nameCount == 0 ? [] : new string[nameCount];
        for (var i = 0; i < nameCount; i++) names[i] = ReadStr(blob, ref off);

        var tagCount = (int)Varint.ReadUInt32(blob, ref off);
        var tags = tagCount == 0 ? [] : new string[tagCount];
        for (var i = 0; i < tagCount; i++) tags[i] = ReadStr(blob, ref off);

        var ticks = BinaryPrimitives.ReadInt64LittleEndian(blob[off..]);
        DateTimeOffset? ts = ticks < 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        IReadOnlyDictionary<string, string> metadata;
        var lexKeys = "";
        if (hasLex)
        {
            var moff = off + 8;
            var count = (int)Varint.ReadUInt32(blob, ref moff);
            if (count == 0)
            {
                metadata = SearchDocument.EmptyMetadata;
            }
            else
            {
                var dict = new Dictionary<string, string>(count, StringComparer.Ordinal);
                for (var i = 0; i < count; i++)
                {
                    var k = ReadStr(blob, ref moff);
                    dict[k] = ReadStr(blob, ref moff);
                }

                metadata = dict;
            }

            lexKeys = ReadStr(blob, ref moff);
        }
        else
        {
            metadata = ReadMetadata(blob, off + 8);
        }

        return new SearchDocument
        {
            Id = id,
            Kind = kind,
            Title = title,
            Open = open,
            Keys = keys,
            LexicalKeys = lexKeys,
            Body = body,
            Shown = shown,
            Parent = parent.Length == 0 ? null : parent,
            TitleIsName = titleIsName,
            Names = names,
            Tags = tags,
            TimestampUtc = ts,
            Metadata = metadata,
        };
    }

    private static string ReadStr(ReadOnlySpan<byte> blob, ref int off)
    {
        var len = (int)Varint.ReadUInt32(blob, ref off);
        if (len == 0) return "";
        var s = Encoding.UTF8.GetString(blob.Slice(off, len));
        off += len;
        return s;
    }
}

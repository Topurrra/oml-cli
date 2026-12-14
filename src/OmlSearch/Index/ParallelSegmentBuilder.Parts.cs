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

public static partial class ParallelSegmentBuilder
{
    private static SegmentParts BuildParts(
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
        var compressBody = formatVersion >= 4 && options.CompressStoredText;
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
            shards[0] = BuildShard(0, effectiveDocs, 0, docCount, options, mode, hasMetadata, hasLex, compressBody);
        }
        else
        {
            Parallel.For(0, shardCount, s =>
            {
                var start = s * chunkSize;
                var count = Math.Min(chunkSize, docCount - start);
                shards[s] = count > 0
                    ? BuildShard(s, effectiveDocs, start, count, options, mode, hasMetadata, hasLex, compressBody)
                    : EmptyShard(s, start);
            });
        }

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

        var encodedTerms =
            new (int Df, float TermMax, int BlockCount, byte[] BlockIdxBytes, byte[] PostingsBytes)[sortedTerms.Length];
        var bitpack = formatVersion >= SegmentHeader.BitpackVersion && options.BitpackPostings;
        var posTable = formatVersion >= SegmentHeader.PositionTableVersion && options.PositionTable;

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
            ArrayBufferWriter<byte>? posScratch = null;
            var posEnds = posTable && df >= SegmentHeader.PositionTableMinDocs ? new uint[SegmentHeader.BlockSize] : [];

            for (var bi = 0; bi < blockCount; bi++)
            {
                var startIdx = bi * SegmentHeader.BlockSize;
                var cnt = Math.Min(SegmentHeader.BlockSize, df - startIdx);
                var relBlockOff = pWriter.WrittenCount;

                pWriter.GetSpan(1)[0] = (byte)cnt;
                pWriter.Advance(1);

                var prevDocId = -1;
                double blockMaxDouble = 0;
                var packBlock = bitpack && cnt == SegmentHeader.BlockSize;
                if (packBlock)
                {
                    WritePackedBlock(pWriter, ordered, startIdx);
                }

                for (var j = 0; j < cnt; j++)
                {
                    var p = ordered[startIdx + j];
                    if (!packBlock)
                    {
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
                    }

                    double x = 0;
                    if (p.TfTitle > 0) x += wT * p.TfTitle / (1.0 - bT + bT * allLenT[p.DocId] / avgTitle);
                    if (p.TfKeys > 0) x += wK * p.TfKeys / (1.0 - bK + bK * allLenK[p.DocId] / avgKeys);
                    if (p.TfBody > 0) x += wB * p.TfBody / (1.0 - bB + bB * allLenB[p.DocId] / avgBody);
                    var docScore = idf * x / (k1 + x);
                    if (docScore > blockMaxDouble) blockMaxDouble = docScore;
                }

                var tableBlock = posTable && cnt >= SegmentHeader.PositionTableMinDocs;
                var posWriter = pWriter;
                if (tableBlock)
                {
                    posScratch ??= new ArrayBufferWriter<byte>(1024);
                    posScratch.ResetWrittenCount();
                    posWriter = posScratch;
                }

                for (var j = 0; j < cnt; j++)
                {
                    var p = ordered[startIdx + j];
                    Varint.WriteUInt32(posWriter, (uint)p.PosCount);
                    if (p.PosCount > 0)
                    {
                        var pool = shards[p.ShardIdx].PositionPool;
                        var prevPos = 0;
                        var endPos = p.PosStart + p.PosCount;
                        for (var pi = p.PosStart; pi < endPos; pi++)
                        {
                            var cur = pool[pi];
                            Varint.WriteUInt32(posWriter, (uint)(cur - prevPos));
                            prevPos = cur;
                        }
                    }

                    if (tableBlock)
                    {
                        posEnds[j] = (uint)posScratch!.WrittenCount;
                    }
                }

                if (tableBlock)
                {
                    WritePositionTable(pWriter, posEnds.AsSpan(0, cnt), PositionTableShift);
                    posScratch!.WrittenSpan.CopyTo(pWriter.GetSpan(posScratch.WrittenCount));
                    pWriter.Advance(posScratch.WrittenCount);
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

            if (SymTableBuilder.IsEligible(termId, raw))
            {
                symEligible.Add(vid);
            }
        }

        // The SymSpell delete table is the biggest part of the index; a host that does not want it stored (or wants
        // typo tolerance off) skips it, and a reader can build the identical table on first use (SymTableBuilder).
        var legacy = formatVersion == 2;
        // v9 (the default): the table is left out and every reader builds it on first use.
        var lazySym = formatVersion >= SegmentHeader.LazySymVersion && options.BuildSymSpellTable
            && !options.StoreSymSpellTable;
        var storeSym = formatVersion < 4 || (options.BuildSymSpellTable && !lazySym);
        // Without a table the section holds an empty one (zero buckets, an 8-byte directory), a valid table that older
        // readers open and find no typo candidates in.
        var symTable = SymTableBuilder.Build(
            sortedVocab, vocabCounts, storeSym ? symEligible : [], maxDegreeOfParallelism, legacy);
        var symBucketCount = symTable.BucketCount;
        var symDirBits = symTable.DirBits;
        var symBucketsBytes = symTable.Buckets;

        var sigBytes = string.IsNullOrEmpty(signatureKey) ? [] : Encoding.UTF8.GetBytes(signatureKey);

        // Optional Phase 2 quantized Int8 document embeddings (parallelized across CPU cores). A document's own Vector
        // (an embedding
        // computed elsewhere) takes the place of the embedder's; an index of external vectors alone needs no embedder.
        byte[] vectorDataBytes = [];
        byte[] vectorModelBytes = [];
        byte[] vectorBitsBytes = [];
        var vectorDim = 0;
        var vectorQuantType = 0;
        var embedder = options.Embedder;
        var externalDim = 0;
        if (formatVersion >= 4)
        {
            foreach (var d in effectiveDocs)
            {
                if (d.Vector is { Length: > 0 } v)
                {
                    externalDim = v.Length;
                    break;
                }
            }
        }

        if (embedder is not null || externalDim > 0)
        {
            vectorDim = embedder?.Dimensions ?? externalDim;
            vectorQuantType = 1;
            var modelId = embedder is null ? "external" : embedder.ModelId;
            vectorModelBytes = string.IsNullOrEmpty(modelId) ? [] : Encoding.UTF8.GetBytes(modelId);
            if (docCount > 0 && vectorDim > 0)
            {
                var rowStride = 4 + vectorDim;
                vectorDataBytes = new byte[(long)docCount * rowStride];
                var embedDop = maxDegreeOfParallelism is { } m2 && m2 > 0 ? m2 : Environment.ProcessorCount;

                if (embedDop == 1 || docCount < 32)
                {
                    var floatBuf = new float[vectorDim];
                    var sbyteBuf = new sbyte[vectorDim];
                    for (var d = 0; d < docCount; d++)
                    {
                        EmbedSingleDoc(effectiveDocs[d], embedder, vectorDim, floatBuf, sbyteBuf,
                            vectorDataBytes.AsSpan(d * rowStride, rowStride));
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
                            EmbedSingleDoc(effectiveDocs[d], embedder, vectorDim, local.FloatBuf, local.SByteBuf,
                                vectorDataBytes.AsSpan(d * rowStride, rowStride));
                            return local;
                        },
                        static _ => { });
                }

                if (options.BinaryVectors && formatVersion >= SegmentHeader.VectorBitsVersion)
                {
                    vectorBitsBytes = BuildVectorBits(vectorDataBytes, docCount, vectorDim);
                }
            }
        }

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
            symTable.Pool,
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

        var metaIndex = formatVersion >= SegmentHeader.MetaIndexVersion && options.IndexMetadata && docCount > 0;
        var metaBytes = metaIndex ? MetaColumnsBuilder.Build(effectiveDocs) : [];
        var metaSlice = new SectionSlice(metaIndex ? cursor : 0, metaBytes.Length);
        cursor += metaBytes.Length;

        var bitsSlice = new SectionSlice(vectorBitsBytes.Length > 0 ? cursor : 0, vectorBitsBytes.Length);
        cursor += vectorBitsBytes.Length;

        var flags = SegmentHeader.FlagHasPositions
                    | (options.Normalize ? SegmentHeader.FlagNormalize : 0)
                    | (options.Fields ? SegmentHeader.FlagFields : 0)
                    | (options.GlossaryDocs ? SegmentHeader.FlagGlossaryExpanded : 0)
                    | (vectorDim > 0 ? SegmentHeader.FlagHasVectors : 0)
                    | ((mode & AnalyzerMode.Scripts) != 0 ? SegmentHeader.FlagScripts : 0)
                    | ((mode & AnalyzerMode.FoldDiacritics) != 0 ? SegmentHeader.FlagFoldDiacritics : 0)
                    | (hasMetadata ? SegmentHeader.FlagHasMetadata : 0)
                    | (hasLex ? SegmentHeader.FlagHasLexicalKeys : 0)
                    | (storeSym ? 0 : SegmentHeader.FlagNoSymTable)
                    | (lazySym ? SegmentHeader.FlagLazySymTable : 0)
                    | (compressBody ? SegmentHeader.FlagCompressedBody : 0)
                    | (bitpack ? SegmentHeader.FlagBitpackedPostings : 0)
                    | (posTable ? SegmentHeader.FlagPositionTable : 0)
                    | (metaIndex ? SegmentHeader.FlagMetaIndex : 0)
                    | (vectorBitsBytes.Length > 0 ? SegmentHeader.FlagVectorBits : 0);

        var header = new SegmentHeader
        {
            MagicValue = SegmentHeader.Magic,
            Version = lazySym ? SegmentHeader.LazySymVersion : vectorBitsBytes.Length > 0
                ? SegmentHeader.VectorBitsVersion : metaIndex ? SegmentHeader.MetaIndexVersion : legacy ? 2 : posTable
                ? SegmentHeader.PositionTableVersion : bitpack ? SegmentHeader.BitpackVersion
                : Math.Min(formatVersion, SegmentHeader.FormatVersion),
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
            MetaColumns = metaSlice,
            VectorBits = bitsSlice,
        };

        return new SegmentParts(
            header, payloads, vectorDataBytes, vectorModelBytes, metaBytes, vectorBitsBytes, cursor);
    }

    /// <summary>
    /// A built segment before it is laid out: the header and the section payloads in file order (sections, then vector
    /// data, then the vector model id).
    /// <see cref="BuildBytes(IReadOnlyList{SearchDocument}, SearchOptions?, string?, int?)"/>
    /// copies them into one array; <see cref="BuildToFile"/> writes them one after the other, so the file is never held
    /// a second time in memory and may be larger than an array can be.
    /// </summary>
    private sealed record SegmentParts(
        SegmentHeader Header,
        ReadOnlyMemory<byte>[] Payloads,
        byte[] VectorData,
        byte[] VectorModel,
        byte[] MetaData,
        byte[] VectorBits,
        long TotalBytes);

    private static byte[] AssembleBytes(SegmentParts p)
    {
        if (p.TotalBytes > Array.MaxLength)
        {
            throw new InvalidOperationException(
                $"The index would be {p.TotalBytes / 1048576} MB, more than one in-memory index can hold (about 2 " +
                    "GB). " +
                "Write it to a file with ParallelSegmentBuilder.BuildToFile, or split it: " +
                    "IncrementalSearchStore.AppendDocuments " +
                "(omlsearch index <folder> --out <directory>) builds several segments of bounded size.");
        }

        var output = new byte[p.TotalBytes];
        p.Header.WriteTo(output);
        for (var i = 0; i < SegmentHeader.SectionCount; i++)
        {
            if (p.Payloads[i].Length > 0)
            {
                p.Payloads[i].Span.CopyTo(output.AsSpan((int)p.Header.Sections[i].Offset));
            }
        }

        if (p.VectorData.Length > 0)
        {
            p.VectorData.AsSpan().CopyTo(output.AsSpan((int)p.Header.VectorData.Offset));
        }

        if (p.VectorModel.Length > 0)
        {
            p.VectorModel.AsSpan().CopyTo(output.AsSpan((int)p.Header.VectorModelId.Offset));
        }

        if (p.MetaData.Length > 0)
        {
            p.MetaData.AsSpan().CopyTo(output.AsSpan((int)p.Header.MetaColumns.Offset));
        }

        if (p.VectorBits.Length > 0)
        {
            p.VectorBits.AsSpan().CopyTo(output.AsSpan((int)p.Header.VectorBits.Offset));
        }

        return output;
    }

    private static void WriteParts(SegmentParts p, Stream stream)
    {
        var head = new byte[SegmentHeader.HeaderBytes];
        p.Header.WriteTo(head);
        stream.Write(head);
        // Sections are laid out back to back in this order (see the cursor loop in BuildParts).
        for (var i = 0; i < SegmentHeader.SectionCount; i++)
        {
            stream.Write(p.Payloads[i].Span);
        }

        stream.Write(p.VectorData);
        stream.Write(p.VectorModel);
        stream.Write(p.MetaData);
        stream.Write(p.VectorBits);
    }
}

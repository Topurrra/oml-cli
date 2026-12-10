using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;

namespace OmlSearch.Index;

public sealed partial class SegmentSearchIndex
{
    private sealed partial class TermCursor : IDisposable
    {
        private readonly byte[] _backingCopy; // unused; we access via Segment pointer OR pass ReadOnlySpan on methods? Wait: span cannot be stored in field, so hold raw offsets and pass span OR store pinned pointer!
        private readonly int _docMetaBase;
        private readonly int _blockIndexBase;
        private readonly int _postingsBase;
        private readonly int _blockStart;
        private readonly int _blockCount;
        private readonly double _wq;
        private readonly double _idf;
        private readonly double _termMax;

        // Current decoded block (up to 128 postings) stored in pooled buffers
        private int _blockCursorIdx = -1;
        private int _decodedBlockIdx = -1;
        private int _inBlockCount;
        private int _inBlockPos;
        private int _currentBlockLastDocId = -1;
        private double _currentBlockMax;

        private int[] _docIds;
        private int[] _tfT;
        private int[] _tfK;
        private int[] _tfB;
        private int[] _posOffsets;
        private int[] _posCounts;
        private int[] _posData;
        private int _shallowIdx; // block header ShallowBlockMax last looked at
        private int _posBytesStart; // next undecoded position bytes of the current block
        private int _posDecodedCount; // documents of the current block whose positions are decoded
        private int _posTotal; // positions decoded so far in the current block

        private readonly unsafe byte* _basePtr;
        private readonly int _totalLen;

        // v5 bitpacked full blocks: the frequencies are unpacked on first use (most decoded blocks only serve doc-id
        // leapfrogging). _tfPackedOff is the offset of the block's title group, or -1 once unpacked / not packed.
        private readonly bool _bitpacked;
        private readonly int _docCount;
        private int _tfPackedOff = -1;
        private int _tfBitsT;
        private int _tfBitsK;
        private int _tfBitsB;

        // v6 position table of the current block (FlagPositionTable): parsed on the first positions request of a block.
        private readonly bool _posTable;
        private int _posArea = -1; // offset of the block's positions (after the table), -1 until parsed or without a table
        private int _posAreaLen;
        private int _posTableOff;
        private int _posTableBits;
        private int _posTableShift;

        public unsafe TermCursor(
            ReadOnlySpan<byte> segmentSpan,
            SegmentHeader header,
            int termId,
            double wq,
            double idf,
            TermMetaEntry meta)
        {
            _backingCopy = [];
            fixed (byte* p = segmentSpan)
            {
                _basePtr = p;
            }
            _totalLen = segmentSpan.Length;
            _docMetaBase = (int)header.Section(SegmentSection.DocMeta).Offset;
            _blockIndexBase = (int)header.Section(SegmentSection.BlockIndex).Offset;
            _postingsBase = (int)header.Section(SegmentSection.Postings).Offset + (int)meta.PostingsByteOffset;
            _blockStart = meta.BlockStartIndex;
            _blockCount = meta.BlockCount;
            _wq = wq;
            _idf = idf;
            _termMax = wq * meta.TermMaxScore;
            Df = meta.Df;
            TermId = termId;
            _bitpacked = header.BitpackedPostings;
            _docCount = header.DocCount;
            _posTable = header.PositionTable;

            _docIds = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _tfT = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _tfK = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _tfB = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _posOffsets = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _posCounts = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _posData = ArrayPool<int>.Shared.Rent(256);

            Reset();
        }

        private unsafe ReadOnlySpan<byte> Span => new(_basePtr, _totalLen);

        /// <summary>A fresh cursor on the same posting list (first posting), with the same weights and order.</summary>
        public TermCursor CloneFresh() => new(this) { Order = Order, BoundScale = BoundScale };

        private unsafe TermCursor(TermCursor src)
        {
            _backingCopy = [];
            _basePtr = src._basePtr;
            _totalLen = src._totalLen;
            _docMetaBase = src._docMetaBase;
            _blockIndexBase = src._blockIndexBase;
            _postingsBase = src._postingsBase;
            _blockStart = src._blockStart;
            _blockCount = src._blockCount;
            _wq = src._wq;
            _idf = src._idf;
            _termMax = src._termMax;
            Df = src.Df;
            TermId = src.TermId;
            _bitpacked = src._bitpacked;
            _docCount = src._docCount;
            _posTable = src._posTable;

            _docIds = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _tfT = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _tfK = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _tfB = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _posOffsets = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _posCounts = ArrayPool<int>.Shared.Rent(SegmentHeader.BlockSize);
            _posData = ArrayPool<int>.Shared.Rent(256);

            Reset();
        }

        public double TermMax => _termMax;
        public int CurrentDocId { get; private set; }

        /// <summary>Documents in this term's posting list.</summary>
        public int Df { get; }

        public int TermId { get; }

        /// <summary>Position of this cursor in the query's cursor list (summation order tie-break, see <see cref="LegacyBefore"/>).</summary>
        public int Order { get; set; }

        /// <summary>Multiplier that turns the stored block / term maxima into upper bounds under global statistics.</summary>
        public double BoundScale { get; set; } = 1.0;

        private int[]? _prevDocs;
        private int _prevDocsBlock = -1;
        private int _prevDocsCount;

        /// <summary>
        /// The posting <paramref name="k"/> places before the current one (k &gt;= 1), or -1 when there is none: from the
        /// current block, else from earlier blocks (the last one decoded is cached).
        /// </summary>
        public int DocBefore(int k)
        {
            var idx = _inBlockPos - k;
            if (idx >= 0)
            {
                return _docIds[idx];
            }

            var need = -idx; // 1 = the last posting of the previous block
            var bi = _decodedBlockIdx - 1;
            var s = Span;
            while (bi >= 0)
            {
                var biOff = _blockIndexBase + (_blockStart + bi) * 16;
                if (need == 1)
                {
                    return BinaryPrimitives.ReadInt32LittleEndian(s[biOff..]);
                }

                if (_prevDocsBlock != bi)
                {
                    _prevDocs ??= new int[SegmentHeader.BlockSize];
                    var p = _postingsBase + BinaryPrimitives.ReadInt32LittleEndian(s[(biOff + 8)..]);
                    int cnt = s[p++];
                    var doc = -1;
                    var packed = _bitpacked && cnt == SegmentHeader.BlockSize;
                    if (packed)
                    {
                        UnpackDocs(p - 1, biOff, _prevDocs, 0);
                    }

                    for (var i = 0; i < cnt && !packed; i++)
                    {
                        doc += (int)Varint.ReadUInt32(s, ref p) + 1;
                        _prevDocs[i] = doc;
                        if (s[p++] == 0xFF)
                        {
                            Varint.ReadUInt32(s, ref p);
                            Varint.ReadUInt32(s, ref p);
                            Varint.ReadUInt32(s, ref p);
                        }
                    }

                    _prevDocsBlock = bi;
                    _prevDocsCount = cnt;
                }

                if (need <= _prevDocsCount)
                {
                    return _prevDocs![_prevDocsCount - need];
                }

                need -= _prevDocsCount;
                bi--;
            }

            return -1;
        }

        /// <summary>Every document id of the posting list, in order (does not move the cursor). Pooled array; length is <see cref="Df"/>.</summary>
        public int[] RentAllDocIds()
        {
            var all = ArrayPool<int>.Shared.Rent(Math.Max(1, Df));
            var s = Span;
            var n = 0;
            for (var bi = 0; bi < _blockCount; bi++)
            {
                var biOff = _blockIndexBase + (_blockStart + bi) * 16;
                var p = _postingsBase + BinaryPrimitives.ReadInt32LittleEndian(s[(biOff + 8)..]);
                int cnt = s[p++];
                var doc = -1;
                if (_bitpacked && cnt == SegmentHeader.BlockSize)
                {
                    if (n + cnt > all.Length)
                    {
                        // Only a damaged file has more postings than its document count.
                        throw CorruptBlock();
                    }

                    UnpackDocs(p - 1, biOff, all, n);
                    n += cnt;
                    continue;
                }

                for (var i = 0; i < cnt && n < all.Length; i++)
                {
                    doc += (int)Varint.ReadUInt32(s, ref p) + 1;
                    all[n++] = doc;
                    if (s[p++] == 0xFF)
                    {
                        Varint.ReadUInt32(s, ref p);
                        Varint.ReadUInt32(s, ref p);
                        Varint.ReadUInt32(s, ref p);
                    }
                }
            }

            return all;
        }

        /// <summary>Benchmarks: decodes each block once (see <see cref="DecodeAllBlocksForBench"/>); leaves the cursor exhausted.</summary>
        internal (long Blocks, long Checksum) DecodeEveryBlock(bool withTf)
        {
            long sum = 0;
            for (var bi = 0; bi < _blockCount; bi++)
            {
                DecodeBlock(bi);
                _inBlockPos = _inBlockCount - 1;
                sum += _docIds[_inBlockPos];
                if (withTf) sum += CurrentTf(2);
            }

            CurrentDocId = int.MaxValue;
            _blockCursorIdx = _blockCount;
            return (_blockCount, sum);
        }

        public void Reset()
        {
            if (_blockCount == 0)
            {
                CurrentDocId = int.MaxValue;
                _blockCursorIdx = _blockCount;
                return;
            }

            _blockCursorIdx = 0;
            _shallowIdx = 0;
            LoadBlockHeader(0);
            DecodeBlock(0);
            _inBlockPos = 0;
            CurrentDocId = _inBlockCount > 0 ? _docIds[0] : int.MaxValue;
        }

        private void LoadBlockHeader(int bi)
        {
            var s = Span;
            var off = _blockIndexBase + (_blockStart + bi) * 16;
            _currentBlockLastDocId = BinaryPrimitives.ReadInt32LittleEndian(s[off..]);
            _currentBlockMax = _wq * BinaryPrimitives.ReadSingleLittleEndian(s[(off + 4)..]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public (double BlockMax, int BlockLastDocId) BlockMaxForDoc(int targetDocId)
        {
            if (CurrentDocId == int.MaxValue) return (0, int.MaxValue);
            var bi = _blockCursorIdx;
            var s = Span;
            while (bi < _blockCount)
            {
                var off = _blockIndexBase + (_blockStart + bi) * 16;
                var last = BinaryPrimitives.ReadInt32LittleEndian(s[off..]);
                if (last >= targetDocId)
                {
                    var max = _wq * BinaryPrimitives.ReadSingleLittleEndian(s[(off + 4)..]);
                    return (max, last);
                }

                bi++;
            }

            return (0, int.MaxValue);
        }

        /// <summary>
        /// Like <see cref="BlockMaxForDoc"/>, from block headers only, but remembers how far it looked: for targets that
        /// never decrease (one scan), so skipping block after block costs one header read each.
        /// </summary>
        public (double BlockMax, int BlockLastDocId) ShallowBlockMax(int targetDocId)
        {
            if (CurrentDocId == int.MaxValue) return (0, int.MaxValue);
            var bi = Math.Max(_shallowIdx, _blockCursorIdx);
            var s = Span;
            while (bi < _blockCount)
            {
                var off = _blockIndexBase + (_blockStart + bi) * 16;
                var last = BinaryPrimitives.ReadInt32LittleEndian(s[off..]);
                if (last >= targetDocId)
                {
                    _shallowIdx = bi;
                    return (_wq * BinaryPrimitives.ReadSingleLittleEndian(s[(off + 4)..]), last);
                }

                bi++;
            }

            _shallowIdx = bi;
            return (0, int.MaxValue);
        }

        public unsafe void MoveNext()
        {
            if (CurrentDocId == int.MaxValue) return;
            _inBlockPos++;
            if (_inBlockPos < _inBlockCount)
            {
                CurrentDocId = _docIds[_inBlockPos];
                if (System.Runtime.Intrinsics.X86.Sse.IsSupported && PrefetchAhead > 0 && _inBlockPos + PrefetchAhead < _inBlockCount)
                {
                    // The lengths a later ScoreCurrentDoc reads: on large stores they are a cache miss per document.
                    System.Runtime.Intrinsics.X86.Sse.Prefetch0(_basePtr + _docMetaBase + (long)_docIds[_inBlockPos + PrefetchAhead] * 24 + 12);
                }

                return;
            }

            _blockCursorIdx++;
            if (_blockCursorIdx >= _blockCount)
            {
                CurrentDocId = int.MaxValue;
                return;
            }

            LoadBlockHeader(_blockCursorIdx);
            DecodeBlock(_blockCursorIdx);
            _inBlockPos = 0;
            CurrentDocId = _inBlockCount > 0 ? _docIds[0] : int.MaxValue;
        }

        public void AdvanceTo(int targetDocId)
        {
            if (CurrentDocId >= targetDocId || CurrentDocId == int.MaxValue) return;

            // The target lies in the decoded block when it is not past the block's last decoded id (the header walk
            // below would stop at this block too): then only the in-block search runs.
            if (LegacyAdvance || _decodedBlockIdx != _blockCursorIdx || _inBlockCount == 0 || targetDocId > _docIds[_inBlockCount - 1])
            {
                var s = Span;
                // Skip blocks whose LastDocId < targetDocId without decoding postings!
                while (_blockCursorIdx < _blockCount)
                {
                    var off = _blockIndexBase + (_blockStart + _blockCursorIdx) * 16;
                    var last = BinaryPrimitives.ReadInt32LittleEndian(s[off..]);
                    if (last >= targetDocId)
                    {
                        break;
                    }

                    _blockCursorIdx++;
                }

                if (_blockCursorIdx >= _blockCount)
                {
                    CurrentDocId = int.MaxValue;
                    return;
                }

                if (_decodedBlockIdx != _blockCursorIdx)
                {
                    LoadBlockHeader(_blockCursorIdx);
                    DecodeBlock(_blockCursorIdx);
                    _inBlockPos = 0;
                }
            }

            if (LegacyAdvance)
            {
                while (_inBlockPos < _inBlockCount && _docIds[_inBlockPos] < targetDocId)
                {
                    _inBlockPos++;
                }
            }
            else
            {
                _inBlockPos = SeekInBlock(_inBlockPos, targetDocId);
            }

            CurrentDocId = _inBlockPos < _inBlockCount ? _docIds[_inBlockPos] : int.MaxValue;
        }

        /// <summary>
        /// The first index from <paramref name="pos"/> in the decoded block whose document is at least
        /// <paramref name="target"/> (the block's count when none is): a few steps one by one (most leaps are short), then
        /// eight ids per compare (the ids rise, so the ones below the target are a prefix).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe int SeekInBlock(int pos, int target)
        {
            var ids = _docIds;
            var cnt = Math.Min(_inBlockCount, ids.Length);
            for (var k = 0; k < 4 && pos < cnt; k++, pos++)
            {
                if (ids[pos] >= target) return pos;
            }

            if (System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated)
            {
                var t = System.Runtime.Intrinsics.Vector256.Create(target);
                fixed (int* d = ids)
                {
                    while (pos + 8 <= cnt)
                    {
                        var lt = System.Runtime.Intrinsics.Vector256.ExtractMostSignificantBits(System.Runtime.Intrinsics.Vector256.LessThan(System.Runtime.Intrinsics.Vector256.Load(d + pos), t));
                        if (lt != 0xFFu) return pos + System.Numerics.BitOperations.TrailingZeroCount(~lt);
                        pos += 8;
                    }
                }
            }

            while (pos < cnt && ids[pos] < target) pos++;
            return pos;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        /// <summary>Term frequency of the current document in a field (0 title, 1 keys, 2 body).</summary>
        public int CurrentTf(int field)
        {
            EnsureTf();
            return field == 0 ? _tfT[_inBlockPos] : field == 1 ? _tfK[_inBlockPos] : _tfB[_inBlockPos];
        }

        public double ScoreCurrentDoc(SearchOptions opts, double avgT, double avgK, double avgB)
        {
            EnsureTf();
            var docId = CurrentDocId;
            var lenOff = _docMetaBase + docId * 24 + 12;
            var s = Span;
            var lenT = BinaryPrimitives.ReadInt32LittleEndian(s[lenOff..]);
            var lenK = BinaryPrimitives.ReadInt32LittleEndian(s[(lenOff + 4)..]);
            var lenB = BinaryPrimitives.ReadInt32LittleEndian(s[(lenOff + 8)..]);

            double x = 0;
            var t = _tfT[_inBlockPos];
            var k = _tfK[_inBlockPos];
            var b = _tfB[_inBlockPos];

            if (t > 0) x += opts.TitleWeight * t / (1.0 - opts.TitleB + opts.TitleB * lenT / avgT);
            if (k > 0) x += opts.KeysWeight * k / (1.0 - opts.KeysB + opts.KeysB * lenK / avgK);
            if (b > 0) x += opts.BodyWeight * b / (1.0 - opts.BodyB + opts.BodyB * lenB / avgB);

            return _wq * _idf * x / (opts.K1 + x);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<int> CurrentPositions()
        {
            if (_inBlockPos >= _posDecodedCount)
            {
                DecodePositions(_inBlockPos);
            }

            return _posData.AsSpan(_posOffsets[_inBlockPos], _posCounts[_inBlockPos]);
        }

        public void Dispose()
        {
            ArrayPool<int>.Shared.Return(_docIds);
            ArrayPool<int>.Shared.Return(_tfT);
            ArrayPool<int>.Shared.Return(_tfK);
            ArrayPool<int>.Shared.Return(_tfB);
            ArrayPool<int>.Shared.Return(_posOffsets);
            ArrayPool<int>.Shared.Return(_posCounts);
            ArrayPool<int>.Shared.Return(_posData);
        }
    }
}

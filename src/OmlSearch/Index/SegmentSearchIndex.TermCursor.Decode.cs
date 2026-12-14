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
    private sealed partial class TermCursor : IDisposable
    {
        /// <summary>The documents and frequencies of <paramref name="cnt"/> postings from byte
        /// <paramref name="p"/>; returns the offset after them.</summary>
        private unsafe int DecodeUnchecked(int p, int cnt)
        {
            var b = _basePtr + p;
            var prev = -1;
            fixed (int* docs = _docIds, tt = _tfT, tk = _tfK, tb = _tfB)
            {
                for (var i = 0; i < cnt; i++)
                {
                    prev += (int)ReadVarint(ref b) + 1;
                    docs[i] = prev;
                    uint packed = *b++;
                    if (packed != 0xFF)
                    {
                        tt[i] = (int)(packed >> 6);
                        tk[i] = (int)((packed >> 4) & 0x03);
                        tb[i] = (int)(packed & 0x0F);
                    }
                    else
                    {
                        tt[i] = (int)ReadVarint(ref b);
                        tk[i] = (int)ReadVarint(ref b);
                        tb[i] = (int)ReadVarint(ref b);
                    }
                }
            }

            return (int)(b - _basePtr);
        }

        /// <summary>The same value as <see cref="Varint.ReadUInt32"/> for a varint of at most 5 bytes (it stops
        /// after 5).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe uint ReadVarint(ref byte* b)
        {
            uint v = *b++;
            if (v < 0x80) return v;
            v &= 0x7F;
            var shift = 7;
            while (true)
            {
                uint x = *b++;
                v |= (x & 0x7F) << shift;
                if (x < 0x80 || shift >= 28) return v;
                shift += 7;
            }
        }

        private void DecodeBlock(int bi)
        {
            _decodedBlockIdx = bi;
            var s = Span;
            var biOff = _blockIndexBase + (_blockStart + bi) * 16;
            var relOff = BinaryPrimitives.ReadInt32LittleEndian(s[(biOff + 8)..]);
            var blockOff = _postingsBase + relOff;

            var p = blockOff;
            var cnt = s[p++];
            _inBlockCount = cnt;
            _tfPackedOff = -1;
            _posArea = -1;
            if (_bitpacked && cnt == SegmentHeader.BlockSize)
            {
                _posBytesStart = UnpackDocs(blockOff, biOff, _docIds, 0);
                _posDecodedCount = 0;
                _posTotal = 0;
                PrefetchFirstLengths(cnt);
                return;
            }

            var prevDoc = -1;
            // A posting takes at most 21 bytes (a 5-byte delta, the flag byte, three 5-byte frequencies): when that
            // many per posting fit before the end of the file, decode without bounds checks. The count byte of a
            // damaged file can exceed the block buffers, so it must fit them too (the checked path then throws as
            // before).
            var i0 = 0;
            if (p + cnt * 21L <= _totalLen
                && cnt <= _docIds.Length && cnt <= _tfT.Length && cnt <= _tfK.Length && cnt <= _tfB.Length)
            {
                p = DecodeUnchecked(p, cnt);
                i0 = cnt;
            }

            for (var i = i0; i < cnt; i++)
            {
                var delta = (int)Varint.ReadUInt32(s, ref p);
                prevDoc += delta + 1;
                _docIds[i] = prevDoc;

                var packed = s[p++];
                if (packed != 0xFF)
                {
                    _tfT[i] = packed >> 6;
                    _tfK[i] = (packed >> 4) & 0x03;
                    _tfB[i] = packed & 0x0F;
                }
                else
                {
                    _tfT[i] = (int)Varint.ReadUInt32(s, ref p);
                    _tfK[i] = (int)Varint.ReadUInt32(s, ref p);
                    _tfB[i] = (int)Varint.ReadUInt32(s, ref p);
                }
            }

            PrefetchFirstLengths(cnt);

            // Positions follow the doc/tf entries of the block; most cursors never need them (only phrase and
            // proximity checks do), so they are decoded on the first CurrentPositions() call for this block.
            _posBytesStart = p;
            _posDecodedCount = 0;
            _posTotal = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe void PrefetchFirstLengths(int cnt)
        {
            if (System.Runtime.Intrinsics.X86.Sse.IsSupported)
            {
                var upTo = Math.Min(cnt, PrefetchAhead);
                for (var i = 0; i < upTo; i++)
                    System.Runtime.Intrinsics.X86.Sse.Prefetch0(_basePtr + _docMetaBase + (long)_docIds[i] * 24 + 12);
            }
        }

        /// <summary>The builder's cap on stored positions per document and term
        /// (ParallelSegmentBuilder.MaxStoredPositionsPerDocTerm).</summary>
        private const int MaxPositionsPerPosting = 64;

        private static InvalidDataException CorruptBlock() =>
            new("Corrupted OML2 index: a bitpacked posting block is damaged. Rebuild the index: omlsearch index " +
                "<folder> --out <file>.");

        /// <summary>
        /// The 128 document ids of the full bitpacked block at <paramref name="blockOff"/> (its count byte) into
        /// <paramref name="dest"/> from <paramref name="at"/>; returns the offset of the block's positions.
        /// Everything is checked before a byte is read past the widths: widths at most 32, the packed groups inside
        /// the block and the file, and the decoded ids rising to exactly the block's stored last id, below the
        /// document count. Remembers where the frequency groups are for <see cref="EnsureTf"/> when decoding into the
        /// cursor's own block.
        /// </summary>
        private unsafe int UnpackDocs(int blockOff, int biOff, int[] dest, int at)
        {
            var s = Span;
            var p = blockOff + 1;
            if (p + 4L > _totalLen || at + SegmentHeader.BlockSize > dest.Length)
            {
                throw CorruptBlock();
            }

            int bd = s[p], bt = s[p + 1], bk = s[p + 2], bb = s[p + 3];
            var blockLen = BinaryPrimitives.ReadInt32LittleEndian(s[(biOff + 12)..]);
            var lastDoc = BinaryPrimitives.ReadInt32LittleEndian(s[biOff..]);
            var end = p + 4L + BitPack.PackedBytes(bd) + BitPack.PackedBytes(bt) + BitPack.PackedBytes(bk)
                + BitPack.PackedBytes(bb);
            // A frequency needs at most 31 bits (it is a non-negative int); a delta may use 32.
            if ((uint)bd > 32 || (uint)bt > 31 || (uint)bk > 31 || (uint)bb > 31
                || end > _totalLen || blockLen < 0 || end > (long)blockOff + blockLen)
            {
                throw CorruptBlock();
            }

            p += 4;
            fixed (int* d0 = dest)
            {
                var last = BitPack.UnpackIds(_basePtr + p, bd, d0 + at);
                if (last != lastDoc || (uint)lastDoc >= (uint)_docCount)
                {
                    throw CorruptBlock();
                }
            }

            if (ReferenceEquals(dest, _docIds))
            {
                _tfPackedOff = p + BitPack.PackedBytes(bd);
                _tfBitsT = bt;
                _tfBitsK = bk;
                _tfBitsB = bb;
            }

            return (int)end;
        }

        /// <summary>Unpacks the frequencies of the current bitpacked block if they are still packed.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EnsureTf()
        {
            if (_tfPackedOff >= 0)
            {
                UnpackTf();
            }
        }

        private unsafe void UnpackTf()
        {
            // Bounds were checked with the doc ids (UnpackDocs).
            var p = _basePtr + _tfPackedOff;
            fixed (int* tt = _tfT, tk = _tfK, tb = _tfB)
            {
                BitPack.Unpack(p, _tfBitsT, (uint*)tt);
                p += BitPack.PackedBytes(_tfBitsT);
                BitPack.Unpack(p, _tfBitsK, (uint*)tk);
                p += BitPack.PackedBytes(_tfBitsK);
                BitPack.Unpack(p, _tfBitsB, (uint*)tb);
            }

            _tfPackedOff = -1;
        }

        /// <summary>Decodes the positions of the block's documents up to and including <paramref name="upTo"/>
        /// (they are stored in order).</summary>
        private void DecodePositions(int upTo)
        {
            if (_posTable && _inBlockCount >= SegmentHeader.PositionTableMinDocs)
            {
                if (_posArea < 0)
                {
                    ParsePositionTable();
                }

                try
                {
                    DecodePositionsAt(upTo);
                }
                catch (IndexOutOfRangeException)
                {
                    throw CorruptTable();
                }

                return;
            }

            if (!_bitpacked)
            {
                DecodePositionsCore(upTo);
                return;
            }

            // v5 segments are only written by builds that know this check: a damaged position list (or a damaged
            // frequency width that moved where the positions start) reports invalid data instead of an index error.
            try
            {
                DecodePositionsCore(upTo);
            }
            catch (IndexOutOfRangeException)
            {
                throw CorruptBlock();
            }
        }

        private void DecodePositionsCore(int upTo)
        {
            var s = Span;
            var p = _posBytesStart;
            var totalPos = _posTotal;
            var first = _posDecodedCount;
            if (upTo > first)
            {
                // The cursor never moves back within a block, so the positions of the documents it passed are skipped,
                // not stored: each is a count and that many varints (a varint ends at a byte below 0x80).
                p = SkipPositions(p, upTo - first);
                for (var i = first; i < upTo; i++)
                {
                    _posCounts[i] = 0;
                    _posOffsets[i] = totalPos;
                }

                first = upTo;
            }

            for (var i = first; i <= upTo; i++)
            {
                var pCnt = (int)Varint.ReadUInt32(s, ref p);
                if (_bitpacked && (uint)pCnt > MaxPositionsPerPosting)
                {
                    // The writer stores at most 64 positions per document and term: more is damage, refused before
                    // the position buffer grows for it.
                    throw CorruptBlock();
                }

                if ((uint)pCnt > (uint)Math.Max(0, s.Length - p))
                {
                    // Every position takes at least one byte: a larger count is damage, refused before the buffer
                    // grows.
                    throw new InvalidDataException(
                        "Corrupted OML2 index: a position count exceeds the stored bytes. "
                        + "Rebuild the index: omlsearch index <folder> --out <file>.");
                }

                _posOffsets[i] = totalPos;
                _posCounts[i] = pCnt;

                if (totalPos + pCnt > _posData.Length)
                {
                    var nextCap = Math.Max(_posData.Length * 2, totalPos + pCnt);
                    var grown = ArrayPool<int>.Shared.Rent(nextCap);
                    Array.Copy(_posData, grown, totalPos);
                    ArrayPool<int>.Shared.Return(_posData);
                    _posData = grown;
                }

                var prevPos = 0;
                for (var pi = 0; pi < pCnt; pi++)
                {
                    var posDelta = (int)Varint.ReadUInt32(s, ref p);
                    prevPos += posDelta;
                    _posData[totalPos++] = prevPos;
                }
            }

            _posBytesStart = p;
            _posTotal = totalPos;
            _posDecodedCount = upTo + 1;
        }

        private static InvalidDataException CorruptTable() =>
            new("Corrupted OML2 index: a posting block's position table is damaged. Rebuild the index: omlsearch " +
                "index <folder> --out <file>.");

        /// <summary>
        /// Reads the current block's v6 position table header (at <see cref="_posBytesStart"/>): checks the width,
        /// that the table and at least one byte per posting fit in the block and the file, and that the last end
        /// offset is exactly the length of the positions (the rest of the block). Then
        /// <see cref="_posBytesStart"/> is the first position byte, as in blocks without a table.
        /// </summary>
        private void ParsePositionTable()
        {
            var s = Span;
            var t = _posBytesStart;
            var biOff = _blockIndexBase + (_blockStart + _decodedBlockIdx) * 16;
            var blockEnd = (long)_postingsBase
                + BinaryPrimitives.ReadInt32LittleEndian(s[(biOff + 8)..])
                + BinaryPrimitives.ReadInt32LittleEndian(s[(biOff + 12)..]);
            if ((uint)t + 1L >= (uint)s.Length || blockEnd > _totalLen)
            {
                throw CorruptTable();
            }

            int bits = s[t];
            int shift = s[t + 1];
            var entries = (_inBlockCount + (1 << (shift & 7)) - 1) >> (shift & 7);
            var area = t + 2 + (((long)entries * bits) + 7) / 8;
            // Every posting stores at least its count byte, so the positions take at least cnt (>= 16) bytes: the
            // 8-byte reads of PosEnd stay inside the block.
            if (bits > 32 || shift > 7 || area + _inBlockCount > blockEnd)
            {
                throw CorruptTable();
            }

            _posTableOff = t + 2;
            _posTableBits = bits;
            _posTableShift = shift;
            _posArea = (int)area;
            _posAreaLen = (int)(blockEnd - area);
            if (PosEnd(entries - 1) != _posAreaLen)
            {
                _posArea = -1;
                throw CorruptTable();
            }

            _posBytesStart = (int)area;
        }

        /// <summary>The end offset of posting <paramref name="i"/>'s positions (from the first position byte); table
        /// parsed.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe int PosEnd(int i)
        {
            var bit = i * _posTableBits;
            var x = BinaryPrimitives.ReadUInt64LittleEndian(
                new ReadOnlySpan<byte>(_basePtr + _posTableOff + (bit >> 3), 8));
            return (int)((x >> (bit & 7)) & ((1UL << _posTableBits) - 1));
        }

        /// <summary>
        /// Decodes only posting <paramref name="upTo"/>'s positions, found with the table: a jump to its group, then a
        /// walk over at most the group's earlier postings. Positions must stay inside the group and the group's last
        /// posting must end exactly where the table says; anything else is damage.
        /// </summary>
        private unsafe void DecodePositionsAt(int upTo)
        {
            var g = upTo >> _posTableShift;
            var start = g == 0 ? 0 : PosEnd(g - 1);
            var end = PosEnd(g);
            if ((uint)start >= (uint)end || end > _posAreaLen)
            {
                throw CorruptTable();
            }

            var lim = _posArea + end;
            var skip = upTo & ((1 << _posTableShift) - 1);
            var last = skip == (1 << _posTableShift) - 1 || upTo == _inBlockCount - 1;
            var from = _posArea + start;
            if (skip > 0)
            {
                // SkipPositions reads inside the file; a damaged list that runs past the group is caught here.
                from = SkipPositions(from, skip);
                if (from >= lim)
                {
                    throw CorruptTable();
                }
            }

            int pCnt;
            int endAt;
            if (lim + 5L <= _totalLen)
            {
                // A varint starts only before the limit and reads at most 5 bytes: inside the file.
                var b = _basePtr + from;
                var limPtr = _basePtr + lim;
                pCnt = (int)ReadVarint(ref b);
                if ((uint)pCnt > MaxPositionsPerPosting)
                {
                    throw CorruptTable();
                }

                fixed (int* dst = _posData)
                {
                    var prevPos = 0;
                    for (var pi = 0; pi < pCnt; pi++)
                    {
                        if (b >= limPtr)
                        {
                            throw CorruptTable();
                        }

                        prevPos += (int)ReadVarint(ref b);
                        dst[pi] = prevPos;
                    }
                }

                endAt = (int)(b - _basePtr);
            }
            else
            {
                var s = Span[..lim];
                var p = from;
                try
                {
                    pCnt = (int)Varint.ReadUInt32(s, ref p);
                    if ((uint)pCnt > MaxPositionsPerPosting)
                    {
                        throw CorruptTable();
                    }

                    var prevPos = 0;
                    for (var pi = 0; pi < pCnt; pi++)
                    {
                        prevPos += (int)Varint.ReadUInt32(s, ref p);
                        _posData[pi] = prevPos;
                    }
                }
                catch (IndexOutOfRangeException)
                {
                    throw CorruptTable();
                }

                endAt = p;
            }

            // The group's last posting ends exactly at the table's offset; an earlier one leaves room for the next.
            if (last ? endAt != lim : endAt >= lim)
            {
                throw CorruptTable();
            }

            // The walking path can take over from here.
            _posOffsets[upTo] = 0;
            _posCounts[upTo] = pCnt;
            _posTotal = pCnt;
            _posBytesStart = endAt;
            _posDecodedCount = upTo + 1;
        }

        /// <summary>The offset after the positions of <paramref name="docs"/> documents starting at byte
        /// <paramref name="p"/>.</summary>
        private unsafe int SkipPositions(int p, int docs)
        {
            var s = Span;
            var d = 0;
            if (System.Runtime.Intrinsics.X86.Avx2.IsSupported)
            {
                // 64 bytes per step, one bit per byte that ends a varint, the count varint read without bounds checks.
                // Only while the count varint (at most 5 bytes read) and the step lie in the file.
                while (d < docs && (long)p + 5 + 64 <= _totalLen)
                {
                    var b = _basePtr + p;
                    var cnt = (int)ReadVarint(ref b);
                    var q = (int)(b - _basePtr);
                    while (cnt > 0 && (long)q + 64 <= _totalLen)
                    {
                        var lo = (uint)System.Runtime.Intrinsics.X86.Avx2.MoveMask(
                            System.Runtime.Intrinsics.X86.Avx.LoadVector256(_basePtr + q));
                        var hi = (uint)System.Runtime.Intrinsics.X86.Avx2.MoveMask(
                            System.Runtime.Intrinsics.X86.Avx.LoadVector256(_basePtr + q + 32));
                        var ends = ~(((ulong)hi << 32) | lo);
                        var n = System.Numerics.BitOperations.PopCount(ends);
                        if (n < cnt)
                        {
                            cnt -= n;
                            q += 64;
                            continue;
                        }

                        // The cnt-th end of this step (lowest set bits cleared one by one: no bit deposit, which is
                        // slow on some CPUs).
                        for (var k = 1; k < cnt; k++) ends &= ends - 1;
                        q += System.Numerics.BitOperations.TrailingZeroCount(ends) + 1;
                        cnt = 0;
                    }

                    while (cnt > 0)
                    {
                        if (s[q++] < 0x80) cnt--;
                    }

                    p = q;
                    d++;
                }
            }

            for (; d < docs; d++)
            {
                var cnt = (int)Varint.ReadUInt32(s, ref p);
                // 16 bytes at a time while they lie inside the file: one bit per byte that ends a varint.
                while (cnt > 0 && p + 16 <= _totalLen && System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated)
                {
                    var v = System.Runtime.Intrinsics.Vector128.Load(_basePtr + p);
                    var ends = ~System.Runtime.Intrinsics.Vector128.ExtractMostSignificantBits(v) & 0xFFFFu;
                    var n = System.Numerics.BitOperations.PopCount(ends);
                    if (n < cnt)
                    {
                        cnt -= n;
                        p += 16;
                        continue;
                    }

                    // The cnt-th end inside this chunk.
                    for (var k = 1; k < cnt; k++) ends &= ends - 1;
                    p += System.Numerics.BitOperations.TrailingZeroCount(ends) + 1;
                    cnt = 0;
                }

                while (cnt > 0)
                {
                    if (s[p++] < 0x80) cnt--;
                }
            }

            return p;
        }
    }
}

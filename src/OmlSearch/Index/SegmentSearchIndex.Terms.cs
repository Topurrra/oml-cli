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
    internal int GetTermDf(string term)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var span = _buffer.Span;
        var tid = LookupTermId(span, term);
        return tid >= 0 ? ReadTermMeta(span, tid).Df : 0;
    }

    private int LookupTermId(ReadOnlySpan<byte> span, string term)
    {
        if (string.IsNullOrEmpty(term))
        {
            return SearchTermId(span, term);
        }

        var slot = term.GetHashCode() & (TermIdMemoSize - 1);
        var e = Volatile.Read(ref _termIdMemo[slot]);
        if (e is not null && string.Equals(e.Term, term, StringComparison.Ordinal))
        {
            return e.Id;
        }

        var id = SearchTermId(span, term);
        Volatile.Write(ref _termIdMemo[slot], new TermIdEntry(term, id));
        return id;
    }

    /// <summary>Binary search of the term dictionary: the term's id, or -1.</summary>
    private int SearchTermId(ReadOnlySpan<byte> span, string term)
    {
        if (_header.TermCount == 0 || string.IsNullOrEmpty(term)) return -1;

        var maxBytes = Encoding.UTF8.GetMaxByteCount(term.Length);
        Span<byte> stackBuf = maxBytes <= 256 ? stackalloc byte[256] : new byte[maxBytes];
        var len = Encoding.UTF8.GetBytes(term, stackBuf);
        var needle = stackBuf[..len];

        var idxBase = (int)_header.Section(SegmentSection.TermDictIndex).Offset;
        var bytesBase = (int)_header.Section(SegmentSection.TermDictBytes).Offset;

        int lo = 0, hi = _header.TermCount - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var entryOff = idxBase + mid * 8;
            var uOff = BinaryPrimitives.ReadInt32LittleEndian(span[entryOff..]);
            var uLen = BinaryPrimitives.ReadInt32LittleEndian(span[(entryOff + 4)..]);
            var candidate = span.Slice(bytesBase + uOff, uLen);

            var cmp = candidate.SequenceCompareTo(needle);
            if (cmp == 0) return mid;
            if (cmp < 0) lo = mid + 1;
            else hi = mid - 1;
        }

        return -1;
    }

    private ReadOnlySpan<int> LookupExactPostings(ReadOnlySpan<byte> span, string key)
    {
        if (_header.ExactKeyCount == 0 || string.IsNullOrEmpty(key)) return [];

        var maxBytes = Encoding.UTF8.GetMaxByteCount(key.Length);
        Span<byte> stackBuf = maxBytes <= 256 ? stackalloc byte[256] : new byte[maxBytes];
        var len = Encoding.UTF8.GetBytes(key, stackBuf);
        var needle = stackBuf[..len];

        var idxBase = (int)_header.Section(SegmentSection.ExactIndex).Offset;
        var bytesBase = (int)_header.Section(SegmentSection.ExactBytes).Offset;

        int lo = 0, hi = _header.ExactKeyCount - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var entryOff = idxBase + mid * 16;
            var uOff = BinaryPrimitives.ReadInt32LittleEndian(span[entryOff..]);
            var uLen = BinaryPrimitives.ReadInt32LittleEndian(span[(entryOff + 4)..]);
            var candidate = span.Slice(bytesBase + uOff, uLen);

            var cmp = candidate.SequenceCompareTo(needle);
            if (cmp == 0)
            {
                var pOff = BinaryPrimitives.ReadInt32LittleEndian(span[(entryOff + 8)..]);
                var cnt = BinaryPrimitives.ReadInt32LittleEndian(span[(entryOff + 12)..]);
                var postSec = _header.Section(SegmentSection.ExactPostings);
                if (pOff < 0 || cnt < 0 || (pOff + (long)cnt) * 4 > postSec.Length)
                {
                    // Checked before the result array is sized from the stored count.
                    throw new InvalidDataException(
                        "Corrupted OML2 index: an exact-name posting list lies outside its section.");
                }

                var postBase = (int)postSec.Offset + pOff * 4;
                var result = new int[cnt];
                for (var i = 0; i < cnt; i++)
                {
                    result[i] = BinaryPrimitives.ReadInt32LittleEndian(span[(postBase + i * 4)..]);
                }

                return result;
            }

            if (cmp < 0) lo = mid + 1;
            else hi = mid - 1;
        }

        return [];
    }

    private ReadOnlySpan<byte> GetVocabUtf8(ReadOnlySpan<byte> span, int vid, out int termId, out int count)
    {
        var idxOff = (int)_header.Section(SegmentSection.VocabIndex).Offset + vid * 16;
        var uOff = BinaryPrimitives.ReadInt32LittleEndian(span[idxOff..]);
        var uLen = BinaryPrimitives.ReadInt32LittleEndian(span[(idxOff + 4)..]);
        termId = BinaryPrimitives.ReadInt32LittleEndian(span[(idxOff + 8)..]);
        count = BinaryPrimitives.ReadInt32LittleEndian(span[(idxOff + 12)..]);
        return span.Slice((int)_header.Section(SegmentSection.VocabBytes).Offset + uOff, uLen);
    }

    private string GetTermString(ReadOnlySpan<byte> span, int tid)
    {
        var off = (int)_header.Section(SegmentSection.TermDictIndex).Offset + tid * 8;
        var uOff = BinaryPrimitives.ReadInt32LittleEndian(span[off..]);
        var uLen = BinaryPrimitives.ReadInt32LittleEndian(span[(off + 4)..]);
        return Encoding.UTF8.GetString(
            span.Slice((int)_header.Section(SegmentSection.TermDictBytes).Offset + uOff, uLen));
    }

    private double ComputeIdf(ReadOnlySpan<byte> span, int tid)
    {
        var df = ReadTermMeta(span, tid).Df;
        return Math.Log(1.0 + (_header.DocCount - df + 0.5) / (df + 0.5));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private TermMetaEntry ReadTermMeta(ReadOnlySpan<byte> span, int tid)
    {
        var off = (int)_header.Section(SegmentSection.TermMeta).Offset + tid * 24;
        return new TermMetaEntry(
            BinaryPrimitives.ReadInt32LittleEndian(span[off..]),
            BinaryPrimitives.ReadSingleLittleEndian(span[(off + 4)..]),
            BinaryPrimitives.ReadInt32LittleEndian(span[(off + 8)..]),
            BinaryPrimitives.ReadInt32LittleEndian(span[(off + 12)..]),
            BinaryPrimitives.ReadInt64LittleEndian(span[(off + 16)..]));
    }

    private void CollectAllDocsForTerm(ReadOnlySpan<byte> span, int tid, HashSet<int> dest)
    {
        using var c = new TermCursor(span, _header, tid, 1.0, 1.0, ReadTermMeta(span, tid));
        while (c.CurrentDocId != int.MaxValue)
        {
            dest.Add(c.CurrentDocId);
            c.MoveNext();
        }
    }

    private bool TermContainsDoc(ReadOnlySpan<byte> span, int tid, int docId)
    {
        using var c = new TermCursor(span, _header, tid, 1.0, 1.0, ReadTermMeta(span, tid));
        c.AdvanceTo(docId);
        return c.CurrentDocId == docId;
    }
}

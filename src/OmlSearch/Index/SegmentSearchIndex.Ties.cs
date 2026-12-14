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
    /// The Parent/Open duplicate check of the shown list. Up to <see cref="LinearLimit"/> shown hits it is the plain
    /// scan; past
    /// that (deep result lists, as sorting and grouping ask for) it keeps the shown parents and Open values in hash
    /// sets so
    /// ranking N hits costs O(N), not O(N squared). Same answers either way.
    /// </summary>
    private sealed class ShownDedup
    {
        private const int LinearLimit = 48;
        private HashSet<string>? _parents;
        private HashSet<string>? _opens;

        public bool IsDuplicate(
            List<(SearchDocument Doc, int DocId, double Score, int Tier)> shown, SearchDocument cand)
        {
            if (shown.Count < LinearLimit)
            {
                return IsDuplicateShown(shown, cand);
            }

            if (_parents is null)
            {
                _parents = new HashSet<string>(StringComparer.Ordinal);
                _opens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var s in shown)
                {
                    Added(s.Doc);
                }
            }

            return _parents.Contains(cand.Id) || (cand.Open.Length > 0 && _opens!.Contains(cand.Open));
        }

        public void Added(SearchDocument doc)
        {
            if (_parents is null)
            {
                return;
            }

            if (doc.Parent is not null)
            {
                _parents.Add(doc.Parent);
            }

            if (doc.Open.Length > 0)
            {
                _opens!.Add(doc.Open);
            }
        }
    }

    /// <summary>A candidate of a tie run: its position in the candidate list and where its id sits in the mapped file
    /// (looked up once, then only compared).</summary>
    private readonly record struct TiedCandidate(int Pos, int IdOffset, int IdLength);

    /// <summary>Adds the documents of one run of equal (tier, score) candidates to <paramref name="shown"/> in id
    /// order, until <paramref name="cap"/> is reached.</summary>
    private void AddTiedRun(
        ReadOnlySpan<byte> span,
        List<CandidateDoc> candidateDocs,
        int idx,
        int runEnd,
        List<(SearchDocument Doc, int DocId, double Score, int Tier)> shown,
        ShownDedup shownDedup,
        int cap)
    {
        var runLen = runEnd - idx;
        TiedCandidate[]? rented = null;
        Span<TiedCandidate> tied = runLen <= 32 ? stackalloc TiedCandidate[32]
            : (rented = ArrayPool<TiedCandidate>.Shared.Rent(runLen));
        tied = tied[..runLen];
        try
        {
            ref readonly byte origin = ref MemoryMarshal.GetReference(span);
            for (var r = 0; r < runLen; r++)
            {
                var idSpan = DocIdUtf8(span, candidateDocs[idx + r].DocId);
                tied[r] = new TiedCandidate(
                    idx + r, (int)Unsafe.ByteOffset(in origin, in MemoryMarshal.GetReference(idSpan)), idSpan.Length);
            }

            // Only the first few ids of the run are shown: order them in batches (quickselect the smallest, sort those)
            // instead of sorting the whole run.
            var consumed = 0;
            while (consumed < runLen)
            {
                var rest = tied[consumed..];
                var take = Math.Min(rest.Length, Math.Max(16, (cap - shown.Count) * 2));
                if (take < rest.Length)
                {
                    SelectSmallestIds(rest, take);
                }

                SortTied(rest[..take]);
                for (var t = 0; t < take; t++)
                {
                    var item = candidateDocs[rest[t].Pos];
                    var candDoc = DecodeDoc(span, item.DocId, lazyBody: true);
                    if (!shownDedup.IsDuplicate(shown, candDoc))
                    {
                        shown.Add((candDoc, item.DocId, item.Score, item.Tier));
                        shownDedup.Added(candDoc);
                        if (shown.Count == cap)
                        {
                            return;
                        }
                    }
                }

                consumed += take;
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<TiedCandidate>.Shared.Return(rented);
            }
        }
    }

    private void SortTied(Span<TiedCandidate> a)
    {
        if (a.Length > 24)
        {
            a.Sort(CompareTiedIds);
            return;
        }

        for (var i = 1; i < a.Length; i++)
        {
            var x = a[i];
            var j = i - 1;
            while (j >= 0 && CompareTiedIds(a[j], x) > 0)
            {
                a[j + 1] = a[j];
                j--;
            }

            a[j + 1] = x;
        }
    }

    /// <summary>The stored id of a document as UTF-8 bytes in the mapped file (no string made).</summary>

    /// <summary>Moves the <paramref name="k"/> candidates with the smallest ids to the front (any order): quickselect
    /// with a median-of-three pivot.</summary>
    private void SelectSmallestIds(Span<TiedCandidate> a, int k)
    {
        var kth = k - 1;
        int lo = 0, hi = a.Length - 1;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (CompareTiedIds(a[mid], a[lo]) < 0) (a[mid], a[lo]) = (a[lo], a[mid]);
            if (CompareTiedIds(a[hi], a[lo]) < 0) (a[hi], a[lo]) = (a[lo], a[hi]);
            if (CompareTiedIds(a[hi], a[mid]) < 0) (a[hi], a[mid]) = (a[mid], a[hi]);
            var pivot = a[mid];
            int i = lo, j = hi;
            while (i <= j)
            {
                while (CompareTiedIds(a[i], pivot) < 0) i++;
                while (CompareTiedIds(pivot, a[j]) < 0) j--;
                if (i <= j)
                {
                    (a[i], a[j]) = (a[j], a[i]);
                    i++;
                    j--;
                }
            }

            if (kth <= j) hi = j;
            else if (kth >= i) lo = i;
            else return;
        }
    }

    private int CompareTiedIds(TiedCandidate x, TiedCandidate y)
    {
        var s = _buffer.Span;
        return Utf16Order(s.Slice(x.IdOffset, x.IdLength), s.Slice(y.IdOffset, y.IdLength));
    }

    private ReadOnlySpan<byte> DocIdUtf8(ReadOnlySpan<byte> span, int docId)
    {
        var metaOff = (int)_header.Section(SegmentSection.DocMeta).Offset + docId * 24;
        var blobOff = BinaryPrimitives.ReadInt64LittleEndian(span[metaOff..]);
        var blobLen = BinaryPrimitives.ReadInt32LittleEndian(span[(metaOff + 8)..]);
        var blob = span.Slice((int)_header.Section(SegmentSection.DocBlob).Offset + (int)blobOff, blobLen);
        var p = 0;
        var idLen = (int)Varint.ReadUInt32(blob, ref p);
        return blob.Slice(p, idLen);
    }

    /// <summary>Orders the ids of two documents (of two segments) exactly as <c>string.CompareOrdinal</c> orders their
    /// texts, without decoding either to a string.</summary>
    internal static int CompareIds(SegmentSearchIndex a, int docA, SegmentSearchIndex b, int docB) =>
        Utf16Order(a.DocIdUtf8(a._buffer.Span, docA), b.DocIdUtf8(b._buffer.Span, docB));

    /// <summary>Ids of two documents of this segment, ordered like <c>string.CompareOrdinal</c>.</summary>
    internal int CompareIds(int docA, int docB)
    {
        var span = _buffer.Span;
        return Utf16Order(DocIdUtf8(span, docA), DocIdUtf8(span, docB));
    }

    /// <summary>
    /// UTF-8 text order that equals UTF-16 code unit order (what <c>string.CompareOrdinal</c> uses). Byte order is the
    /// same except where a
    /// supplementary character (a surrogate pair, U+D800.. in UTF-16) meets a character from U+E000 to U+FFFF, so only
    /// the first differing
    /// character of such a pair needs decoding.
    /// </summary>
    internal static int Utf16Order(ReadOnlySpan<byte> x, ReadOnlySpan<byte> y)
    {
        var i = x.CommonPrefixLength(y);
        if (i == x.Length || i == y.Length)
        {
            return x.Length.CompareTo(y.Length);
        }

        if (x[i] < 0xC0 && y[i] < 0xC0 && (x[i] & 0x80) == 0 && (y[i] & 0x80) == 0)
        {
            return x[i].CompareTo(y[i]);
        }

        // Back to the first byte of the differing character (identical in both up to here).
        var j = i;
        while (j > 0 && (x[j] & 0xC0) == 0x80) j--;
        if (System.Text.Rune.DecodeFromUtf8(x[j..], out var rx, out _) != System.Buffers.OperationStatus.Done ||
            System.Text.Rune.DecodeFromUtf8(y[j..], out var ry, out _) != System.Buffers.OperationStatus.Done)
        {
            return x[i].CompareTo(y[i]);
        }

        static int FirstUnit(System.Text.Rune r) => r.Value < 0x10000 ? r.Value : 0xD800 + ((r.Value - 0x10000) >> 10);
        static int SecondUnit(System.Text.Rune r) => r.Value < 0x10000 ? -1 : 0xDC00 + ((r.Value - 0x10000) & 0x3FF);
        var c = FirstUnit(rx).CompareTo(FirstUnit(ry));
        return c != 0 ? c : SecondUnit(rx).CompareTo(SecondUnit(ry));
    }
}

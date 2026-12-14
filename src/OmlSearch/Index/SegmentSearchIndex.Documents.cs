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
    private string? ReadMetadataValue(ReadOnlySpan<byte> span, int docId, ReadOnlySpan<byte> keyUtf8)
    {
        if (!_header.HasMetadata)
        {
            return null;
        }

        return ParallelSegmentBuilder.DecodeMetadataValue(DocBlobSpan(span, docId), keyUtf8);
    }

    private ReadOnlySpan<byte> DocBlobSpan(ReadOnlySpan<byte> span, int docId)
    {
        var metaOff = (int)_header.Section(SegmentSection.DocMeta).Offset + docId * 24;
        var blobOff = BinaryPrimitives.ReadInt64LittleEndian(span[metaOff..]);
        var blobLen = BinaryPrimitives.ReadInt32LittleEndian(span[(metaOff + 8)..]);
        return span.Slice((int)_header.Section(SegmentSection.DocBlob).Offset + (int)blobOff, blobLen);
    }

    /// <summary>
    /// A hit for a document this segment found, with the lazy snippet and matched fields of a search result.
    /// </summary>
    internal SearchHit MakeHit(SearchDocument doc, double score, int tier, HashSet<string> matchedTerms)
    {
        var normalize = _options.Normalize;
        var fields = _options.Fields;
        var mode = Mode;
        return new SearchHit(
            doc,
            Math.Round(score, 2),
            tier,
            () => PassageSnippet.Extract(
                doc.Shown.Length > 0 ? doc.Shown : doc.Body.Length > 0 ? doc.Body : doc.Keys, matchedTerms, normalize,
                int.MaxValue, mode),
            () => MatchedFieldsForDoc(doc, matchedTerms, fields, normalize, mode),
            _options.Highlight is { } ho ? new HighlightSource(matchedTerms, normalize, mode, ho) : null);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDuplicateShown(
        List<(SearchDocument Doc, int DocId, double Score, int Tier)> shown, SearchDocument candDoc)
    {
        for (var i = 0; i < shown.Count; i++)
        {
            var s = shown[i].Doc;
            if (string.Equals(s.Parent, candDoc.Id, StringComparison.Ordinal) ||
                (candDoc.Open.Length > 0 && string.Equals(s.Open, candDoc.Open, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Like <see cref="DecodeDoc"/> but with an empty Body: for readers of kind, tags, ids and metadata only.
    /// </summary>
    private SearchDocument DecodeDocLight(ReadOnlySpan<byte> span, int docId)
    {
        var metaOff = (int)_header.Section(SegmentSection.DocMeta).Offset + docId * 24;
        var blobOff = BinaryPrimitives.ReadInt64LittleEndian(span[metaOff..]);
        var blobLen = BinaryPrimitives.ReadInt32LittleEndian(span[(metaOff + 8)..]);
        var blobBase = (int)_header.Section(SegmentSection.DocBlob).Offset + (int)blobOff;
        return ParallelSegmentBuilder.DecodeDocBlob(
            span.Slice(blobBase, blobLen), _header.HasLexicalKeys, _header.CompressedBody, skipBody: true);
    }

    /// <param name="lazyBody">
    /// Hits to show: a long body is decoded on first read (see <see cref="SearchDocument.PendingBody"/>).
    /// </param>
    private SearchDocument DecodeDoc(ReadOnlySpan<byte> span, int docId, bool lazyBody = false)
    {
        var metaOff = (int)_header.Section(SegmentSection.DocMeta).Offset + docId * 24;
        var blobOff = BinaryPrimitives.ReadInt64LittleEndian(span[metaOff..]);
        var blobLen = BinaryPrimitives.ReadInt32LittleEndian(span[(metaOff + 8)..]);
        var blobBase = (int)_header.Section(SegmentSection.DocBlob).Offset + (int)blobOff;
        return ParallelSegmentBuilder.DecodeDocBlob(
            span.Slice(blobBase, blobLen), _header.HasLexicalKeys, _header.CompressedBody,
            lazyBody: lazyBody);
    }

    internal string DecodeDocIdInternal(ReadOnlySpan<byte> span, int docId) => DecodeDocId(span, docId);

    private string DecodeDocId(ReadOnlySpan<byte> span, int docId)
    {
        var metaOff = (int)_header.Section(SegmentSection.DocMeta).Offset + docId * 24;
        var blobOff = BinaryPrimitives.ReadInt64LittleEndian(span[metaOff..]);
        var blobLen = BinaryPrimitives.ReadInt32LittleEndian(span[(metaOff + 8)..]);
        var blob = span.Slice((int)_header.Section(SegmentSection.DocBlob).Offset + (int)blobOff, blobLen);
        var p = 0;
        var idLen = (int)Varint.ReadUInt32(blob, ref p);
        return idLen == 0 ? "" : Encoding.UTF8.GetString(blob.Slice(p, idLen));
    }

    private string DecodeKind(ReadOnlySpan<byte> span, int docId)
    {
        var metaOff = (int)_header.Section(SegmentSection.DocMeta).Offset + docId * 24;
        var blobOff = BinaryPrimitives.ReadInt64LittleEndian(span[metaOff..]);
        var blobLen = BinaryPrimitives.ReadInt32LittleEndian(span[(metaOff + 8)..]);
        var blob = span.Slice((int)_header.Section(SegmentSection.DocBlob).Offset + (int)blobOff, blobLen);
        var p = 0;
        var idLen = (int)Varint.ReadUInt32(blob, ref p);
        p += idLen;
        var kindLen = (int)Varint.ReadUInt32(blob, ref p);
        return kindLen == 0 ? "" : Encoding.UTF8.GetString(blob.Slice(p, kindLen));
    }

    /// <summary>
    /// Decodes the stored document at <paramref name="docId"/> (0-based internal segment id). In an index of external
    /// vectors
    /// the document carries its stored vector (dequantised) in <see cref="SearchDocument.Vector"/>, so a rebuild keeps
    /// it.
    /// </summary>
    public SearchDocument GetDocument(int docId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)docId >= (uint)_header.DocCount)
        {
            throw new ArgumentOutOfRangeException(nameof(docId));
        }

        try
        {
            var doc = DecodeDoc(_buffer.Span, docId);
            return ExternalVectors && DequantisedVector(_buffer.Span, docId) is { } v ? WithVector(doc, v) : doc;
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    /// <summary>
    /// A document to show as a hit: like <see cref="GetDocument"/>, with a long body decoded on first read.
    /// </summary>
    internal SearchDocument GetHitDocument(int docId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)docId >= (uint)_header.DocCount)
        {
            throw new ArgumentOutOfRangeException(nameof(docId));
        }

        try
        {
            return DecodeDoc(_buffer.Span, docId, lazyBody: true);
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    /// <summary>
    /// Decodes only the external document id at <paramref name="docId"/> without materializing the full document.
    /// </summary>
    public string GetDocumentId(int docId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)docId >= (uint)_header.DocCount)
        {
            throw new ArgumentOutOfRangeException(nameof(docId));
        }

        try
        {
            return DecodeDocId(_buffer.Span, docId);
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    /// <summary>
    /// True when this segment was built with domain glossary expansion materialized into the document set.
    /// </summary>
    public bool GlossaryExpanded => (_header.Flags & SegmentHeader.FlagGlossaryExpanded) != 0;
}

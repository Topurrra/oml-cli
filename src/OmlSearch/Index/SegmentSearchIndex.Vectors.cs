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

    /// <summary>True when the stored vectors came from <see cref="SearchDocument.Vector"/> alone (model id "external"):
    /// a rebuild must hand them back.</summary>
    private bool ExternalVectors
    {
        get
        {
            if (!_header.HasVectors || _header.VectorModelId.Length != 8)
            {
                return false;
            }

            return _buffer.Span.Slice((int)_header.VectorModelId.Offset, 8).SequenceEqual("external"u8);
        }
    }

    private float[]? DequantisedVector(ReadOnlySpan<byte> span, int docId)
    {
        var dim = _header.VectorDim;
        var row = span.Slice((int)(_header.VectorData.Offset + (long)docId * (4 + dim)), 4 + dim);
        var scale = BinaryPrimitives.ReadSingleLittleEndian(row);
        if (scale == 0f)
        {
            return null;
        }

        var v = new float[dim];
        for (var i = 0; i < dim; i++)
        {
            v[i] = (sbyte)row[4 + i] * scale;
        }

        return v;
    }

    private static SearchDocument WithVector(SearchDocument d, float[] vector) => new()
    {
        Id = d.Id,
        Kind = d.Kind,
        Title = d.Title,
        Open = d.Open,
        Keys = d.Keys,
        LexicalKeys = d.LexicalKeys,
        Body = d.Body,
        Shown = d.Shown,
        Parent = d.Parent,
        TitleIsName = d.TitleIsName,
        Names = d.Names,
        Tags = d.Tags,
        TimestampUtc = d.TimestampUtc,
        Metadata = d.Metadata,
        Vector = vector,
        VectorIsStored = true,
    };

    private Dictionary<string, int>? _idToDoc;

    /// <summary>The 0-based internal id of the document with this id (the first one when an id repeats), or -1. Built
    /// on first use.</summary>
    internal int FindDocId(string id)
    {
        var map = Volatile.Read(ref _idToDoc);
        if (map is null)
        {
            var span = _buffer.Span;
            map = new Dictionary<string, int>(_header.DocCount, StringComparer.Ordinal);
            for (var d = 0; d < _header.DocCount; d++)
            {
                map.TryAdd(DecodeDocId(span, d), d);
            }

            Volatile.Write(ref _idToDoc, map);
        }

        return map.TryGetValue(id, out var doc) ? doc : -1;
    }

    /// <summary>True when documents have vectors (an embedder, or <see cref="SearchDocument.Vector"/>, built
    /// them).</summary>
    public bool HasVectors => _header.HasVectors;

    /// <summary>Dimensions of the stored vectors (0 without).</summary>
    public int VectorDimensions => _header.HasVectors ? _header.VectorDim : 0;

    /// <summary>The stored Int8 vector of a document and its scale (null when it has none).</summary>
    internal sbyte[]? StoredVector(int docId, out float scale)
    {
        scale = 0f;
        if (!_header.HasVectors || (uint)docId >= (uint)_header.DocCount)
        {
            return null;
        }

        var dim = _header.VectorDim;
        var row = _buffer.Span.Slice((int)(_header.VectorData.Offset + (long)docId * (4 + dim)), 4 + dim);
        scale = BinaryPrimitives.ReadSingleLittleEndian(row);
        if (scale == 0f)
        {
            return null;
        }

        var q = new sbyte[dim];
        System.Runtime.InteropServices.MemoryMarshal.Cast<byte, sbyte>(row[4..]).CopyTo(q);
        return q;
    }

    /// <summary>Checks, L2-normalises and quantises a query vector (null for the zero vector). Throws a clear <see
    /// cref="ArgumentException"/> for a wrong size or a value that is not a finite number.</summary>
    internal sbyte[]? PrepareQueryVector(ReadOnlySpan<float> queryVector, out float scale)
    {
        scale = 0f;
        if (!_header.HasVectors)
        {
            throw new InvalidOperationException(
                "This index has no vectors. Build it with an embedder (SearchOptions.Embedder) or give its documents " +
                    "a Vector.");
        }

        if (queryVector.Length != _header.VectorDim)
        {
            throw new ArgumentException(
                $"The query vector has {queryVector.Length} dimensions, but the index vectors have " +
                    $"{_header.VectorDim}.", nameof(queryVector));
        }

        var f = queryVector.ToArray();
        foreach (var x in f)
        {
            if (!float.IsFinite(x))
            {
                throw new ArgumentException(
                    "The query vector has a value that is not a finite number.", nameof(queryVector));
            }
        }

        if (SimdVectorMath.NormalizeInPlace(f) == 0f)
        {
            return null;
        }

        var q = new sbyte[f.Length];
        scale = SimdVectorMath.QuantizeInt8(f, q);
        return scale == 0f ? null : q;
    }

    /// <summary>
    /// The documents most similar by cosine to a vector (Int8 quantised, exact unless <see
    /// cref="SearchOptions.BinaryPrefilter"/> picks the
    /// candidates): best first, ties by id. Filters, <see cref="SearchScope.Where"/>, <see
    /// cref="SearchScope.IdFilter"/>, offset, grouping
    /// and sorting of the scope apply; facets are not available. <see cref="SearchHit.Score"/> is the cosine.
    /// </summary>
    public SearchResult SearchByVector(ReadOnlySpan<float> queryVector, SearchScope? scope = null, int top = 10)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        scope ??= new SearchScope();
        ScopedSearch.Validate(scope);
        RejectFacets(scope);
        var q = PrepareQueryVector(queryVector, out var qScale);
        try
        {
            return ScopedSearch.Run(scope, top, Count, (s, n) => VectorSearchResult(q, qScale, s, n, null, null));
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    /// <summary>The documents most similar to the stored vector of document <paramref name="docId"/> (not itself); see
    /// <see cref="SearchByVector"/>. An unknown id or a document without a vector gives no hits and a
    /// warning.</summary>
    public SearchResult SearchSimilar(string docId, SearchScope? scope = null, int top = 10)
    {
        ArgumentNullException.ThrowIfNull(docId);
        ObjectDisposedException.ThrowIf(_disposed, this);
        scope ??= new SearchScope();
        ScopedSearch.Validate(scope);
        RejectFacets(scope);
        if (!_header.HasVectors)
        {
            throw new InvalidOperationException(
                "This index has no vectors. Build it with an embedder (SearchOptions.Embedder) or give its documents " +
                    "a Vector.");
        }

        var d = FindDocId(docId);
        var q = d < 0 ? null : StoredVector(d, out var qs0);
        if (q is null)
        {
            return new SearchResult(
                "", [], true, Count, 0, null, null,
                [d < 0 ? $"No document has the id '{docId}'." : $"The document '{docId}' has no vector."]);
        }

        StoredVector(d, out var qScale);
        try
        {
            return ScopedSearch.Run(scope, top, Count, (s, n) =>
            {
                var r = VectorSearchResult(q, qScale, s, n + 1, null, null);
                var hits = r.Hits.Where(h => !string.Equals(h.Document.Id, docId, StringComparison.Ordinal)).Take(n)
                    .ToList();
                return r with { Hits = hits };
            });
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    private static void RejectFacets(SearchScope scope)
    {
        if (scope.Facets.Count > 0)
        {
            throw new ArgumentException(
                "Facets are not available for vector searches; use a text search for facet counts.", nameof(scope));
        }
    }

    private SearchResult VectorSearchResult(
        sbyte[]? q, float qScale, SearchScope scope, int k, Func<SearchDocument, bool>? filter, Func<string,
        bool>? idMask, long maskVersion = -1)
    {
        var sw = Stopwatch.StartNew();
        var found = q is null ? [] : VectorTop(q, qScale, k, scope, filter, idMask, maskVersion);
        var hits = new List<SearchHit>(found.Count);
        foreach (var (docId, cos) in found)
        {
            hits.Add(VectorHit(docId, cos));
        }

        hits.Sort(static (a, b) =>
        {
            var c = b.Score.CompareTo(a.Score);
            return c != 0 ? c : string.CompareOrdinal(a.Document.Id, b.Document.Id);
        });
        return new SearchResult(
            "", hits, hits.Count == 0, _header.DocCount, Math.Round(sw.Elapsed.TotalMilliseconds, 3));
    }

    /// <summary>A hit of a vector search: the document, its cosine as the score, and a lazy snippet (the first lines of
    /// its text).</summary>
    internal SearchHit VectorHit(int docId, float cos)
    {
        var matched = new HashSet<string>(StringComparer.Ordinal);
        var normalize = _options.Normalize;
        var mode = Mode;
        var doc = DecodeDoc(_buffer.Span, docId, lazyBody: true);
        return new SearchHit(
            doc,
            cos,
            0,
            () => PassageSnippet.Extract(
                doc.Shown.Length > 0 ? doc.Shown : doc.Body.Length > 0 ? doc.Body : doc.Keys, matched, normalize,
                int.MaxValue, mode),
            () => [],
            _options.Highlight is null ? null : new HighlightSource(matched, normalize, mode, _options.Highlight));
    }

    /// <summary>The id of the document at an internal id.</summary>
    internal string IdOfDoc(int docId) => DecodeDocId(_buffer.Span, docId);

    /// <summary>The best <paramref name="k"/> (document, cosine) of this segment for a quantised query, best first;
    /// exact unless the 1-bit prefilter picked the candidates.</summary>
    internal List<(int DocId, float Cos)> VectorTop(
        sbyte[] q, float qScale, int k, SearchScope? scope, Func<SearchDocument, bool>? filter, Func<string,
        bool>? idMask, long maskVersion = -1)
    {
        var docCount = _header.DocCount;
        if (docCount == 0 || k <= 0)
        {
            return [];
        }

        var span = _buffer.Span;
        var parsed = ApplyScope(new ParsedQuery("", "", [], [], [], [], [], [], null), scope);
        var gate = MakeIdGate(idMask, maskVersion, scope);
        var filters = parsed.Filters.Count > 0 ? parsed.Filters : null;
        var anyFilter = filters is not null || filter is not null || (gate is not null && !gate.BitsOnly);
        var rawLimit = anyFilter ? Math.Min(docCount, Math.Max(k * 50, 1024)) : Math.Min(docCount, k);
        while (true)
        {
            var tops = ComputeSemanticTops(q, qScale, rawLimit, float.NegativeInfinity, gate?.DocBits);
            var cutoff = tops.CutoffKey;
            var list = TakeSemanticTops(span, tops, k, null, null, filters, filter, anyFilter ? gate : null);
            // Exact when nothing a shard dropped can outrank the last hit (a shard that kept all its documents has no
            // cutoff).
            var exact = cutoff == 0 || (list.Count >= k && SemOrderKey(list[^1].Cos, list[^1].DocId) >= cutoff);
            if (exact || rawLimit >= docCount)
            {
                return list;
            }

            rawLimit = (int)Math.Min(docCount, (long)rawLimit * 8);
        }
    }
}

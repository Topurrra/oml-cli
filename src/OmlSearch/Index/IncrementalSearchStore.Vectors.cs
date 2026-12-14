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

public sealed partial class IncrementalSearchStore
{

    /// <summary>
    /// The live documents most similar by cosine to a vector, over every segment and the write buffer, best first (ties
    /// by id).
    /// See <see cref="SegmentSearchIndex.SearchByVector"/>. Segments built without vectors are skipped; with none that
    /// have them it throws.
    /// </summary>
    public SearchResult SearchByVector(ReadOnlySpan<float> queryVector, SearchScope? scope = null, int top = 10)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        scope ??= new SearchScope();
        ScopedSearch.Validate(scope);
        RejectVectorFacets(scope);
        var vector = queryVector.ToArray();
        try
        {
            return ScopedSearch.Run(scope, top, Count, (s, n) => VectorSearchLocked(vector, null, s, n));
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    /// <summary>The live documents most similar to document <paramref name="docId"/> (not itself); an unknown id or a
    /// document without a vector gives no hits and a warning.</summary>
    public SearchResult SearchSimilar(string docId, SearchScope? scope = null, int top = 10)
    {
        ArgumentNullException.ThrowIfNull(docId);
        ObjectDisposedException.ThrowIf(_disposed, this);
        scope ??= new SearchScope();
        ScopedSearch.Validate(scope);
        RejectVectorFacets(scope);
        try
        {
            return ScopedSearch.Run(scope, top, Count, (s, n) => VectorSearchLocked(null, docId, s, n));
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    private static void RejectVectorFacets(SearchScope scope)
    {
        if (scope.Facets.Count > 0)
        {
            throw new ArgumentException(
                "Facets are not available for vector searches; use a text search for facet counts.", nameof(scope));
        }
    }

    private SearchResult VectorSearchLocked(float[]? vector, string? similarTo, SearchScope scope, int n)
    {
        var sw = Stopwatch.StartNew();
        _lock.EnterReadLock();
        try
        {
            var liveCount = CountLiveCore();
            var segments = _segments.ToArray();
            var tombstones = _tombstones;
            var bufferIndex = EnsureBufferIndex();
            var sources = new List<(SegmentSearchIndex Index, Func<string, bool>? Mask)>(segments.Length + 1);
            foreach (var seg in segments)
            {
                sources.Add((seg.Index, LiveMask(seg.Id, tombstones)));
            }

            if (bufferIndex is not null)
            {
                sources.Add((bufferIndex, null));
            }

            var withVectors = sources.Where(static s => s.Index.HasVectors).ToList();
            if (withVectors.Count == 0)
            {
                if (liveCount == 0)
                {
                    return new SearchResult("", [], true, 0, 0);
                }

                throw new InvalidOperationException(
                    "This store has no vectors. Build it with an embedder (SearchOptions.Embedder) or give its " +
                        "documents a Vector.");
            }

            sbyte[]? q;
            float qScale;
            var k = n;
            if (similarTo is not null)
            {
                // The live copy of the document: the write buffer first, else the segment the id map names.
                SegmentSearchIndex? holder = null;
                if (_buffer.ContainsKey(similarTo))
                {
                    holder = bufferIndex;
                }
                else if (_docSegment.TryGetValue(similarTo, out var segId))
                {
                    if (!(tombstones.TryGetValue(similarTo, out var t) && t >= segId))
                    {
                        holder = segments.FirstOrDefault(s => s.Id == segId)?.Index;
                    }
                }
                else
                {
                    // A store opened to read has no id map yet: the newest segment holding a live copy wins.
                    foreach (var seg in segments.OrderByDescending(static s => s.Id))
                    {
                        if (seg.Index.FindDocId(similarTo) >= 0
                            && !(tombstones.TryGetValue(similarTo, out var t2) && t2 >= seg.Id))
                        {
                            holder = seg.Index;
                            break;
                        }
                    }
                }

                var at = holder?.FindDocId(similarTo) ?? -1;
                if (holder is null || at < 0)
                {
                    return new SearchResult(
                        "", [], true, liveCount, 0, null, null, [$"No document has the id '{similarTo}'."]);
                }

                q = holder.StoredVector(at, out qScale);
                if (q is null)
                {
                    return new SearchResult(
                        "", [], true, liveCount, 0, null, null, [$"The document '{similarTo}' has no vector."]);
                }

                k = n + 1;
            }
            else
            {
                q = withVectors[0].Index.PrepareQueryVector(vector!, out qScale);
                if (q is null)
                {
                    return new SearchResult("", [], true, liveCount, 0);
                }
            }

            var found = new List<(SegmentSearchIndex Src, int DocId, float Cos, string Id)>();
            foreach (var (index, mask) in withVectors)
            {
                foreach (var (docId, cos) in index.VectorTop(q, qScale, k, scope, null, mask))
                {
                    found.Add((index, docId, cos, index.IdOfDoc(docId)));
                }
            }

            found.Sort(static (a, b) =>
            {
                var c = b.Cos.CompareTo(a.Cos);
                return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
            });
            var hits = new List<SearchHit>(Math.Min(n, found.Count));
            foreach (var f in found)
            {
                if (similarTo is not null && string.Equals(f.Id, similarTo, StringComparison.Ordinal))
                {
                    continue;
                }

                hits.Add(f.Src.VectorHit(f.DocId, f.Cos));
                if (hits.Count == n)
                {
                    break;
                }
            }

            return new SearchResult("", hits, hits.Count == 0, liveCount, Math.Round(sw.Elapsed.TotalMilliseconds, 3));
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }
}

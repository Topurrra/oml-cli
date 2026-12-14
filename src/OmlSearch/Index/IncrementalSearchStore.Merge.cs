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
    private void MergeSuffixSegmentsLocked()
    {
        InvalidateLiveCount();
        // Choose a contiguous suffix [splitIdx .. Count - 1] that reduces count <= MaxSegmentsBeforeMerge
        // while also absorbing comparably small adjacent tiers without touching huge base segments unnecessarily.
        // Segments written by AppendDocuments are never merged: a merge reads every document into memory.
        var firstMergeable = 0;
        while (firstMergeable < _segments.Count && _segments[firstMergeable].Id <= _frozenThroughSegmentId)
            firstMergeable++;
        if (_segments.Count - firstMergeable < 2)
        {
            CommitManifest();
            return;
        }

        var minMergedCount = _segments.Count - MaxSegmentsBeforeMerge + 1;
        var splitIdx = Math.Max(firstMergeable, _segments.Count - Math.Max(2, minMergedCount));

        long mergedDocs = 0;
        for (var i = splitIdx; i < _segments.Count; i++) mergedDocs += _segments[i].DocCount;

        var smallCeiling = Math.Max(AutoFlushThreshold * 2L, mergedDocs * 2L);
        while (splitIdx > firstMergeable && _segments[splitIdx - 1].DocCount <= smallCeiling)
        {
            splitIdx--;
            mergedDocs += _segments[splitIdx].DocCount;
            smallCeiling = Math.Max(smallCeiling, mergedDocs);
        }

        var toMerge = _segments.GetRange(splitIdx, _segments.Count - splitIdx);
        var byId = new Dictionary<string, SearchDocument>(StringComparer.Ordinal);
        foreach (var seg in toMerge)
        {
            for (var d = 0; d < seg.Index.Count; d++)
            {
                var id = seg.Index.GetDocumentId(d);
                if (_tombstones.TryGetValue(id, out var t) && t >= seg.Id)
                {
                    // The merged segment drops this copy; forget where it was, or clearing the tombstones below
                    // would make a deleted document count as live again.
                    if (_docSegment.TryGetValue(id, out var where) && where == seg.Id)
                    {
                        _docSegment.Remove(id);
                    }

                    continue;
                }

                byId[id] = seg.Index.GetDocument(d);
            }
        }

        var mergedList = byId.Values.OrderBy(static d => d.Id, StringComparer.Ordinal).ToList();
        if (_options.GlossaryDocs && _options.DomainPack.Concepts.Count > 0)
        {
            var glossaryIds = _options.DomainPack.BuildGlossaryDocuments(byId)
                .Select(static g => g.Id)
                .ToHashSet(StringComparer.Ordinal);
            if (glossaryIds.Count > 0)
            {
                mergedList = mergedList.Where(d => !glossaryIds.Contains(d.Id)).ToList();
            }
        }

        _segments.RemoveRange(splitIdx, toMerge.Count);

        if (mergedList.Count > 0)
        {
            var mergedEntry = BuildAndOpenSegment(mergedList);
            _segments.Add(mergedEntry);
            for (var d = 0; d < mergedEntry.Index.Count; d++)
            {
                _docSegment[mergedEntry.Index.GetDocumentId(d)] = mergedEntry.Id;
            }
        }

        if (_segments.Count <= 1 && splitIdx == 0)
        {
            // All prior segments were collapsed into at most one live segment; old tombstones no longer apply.
            _tombstones.Clear();
            _tombVersion++;
        }

        CommitManifest();

        foreach (var s in toMerge)
        {
            s.Index.Dispose();
            TryDeleteSegmentFiles(Path.Combine(_directory, s.FileName));
        }
    }

    /// <summary>
    /// Rewrites the live documents (the buffer and every segment, without masked and replaced copies) into new segments
    /// and drops the old ones. The documents are streamed: they are read segment by segment and built into a segment
    /// whenever <see cref="SegmentSplitChars"/> characters are held, so memory is one segment's documents (plus the id
    /// map), not the whole store. A store that fits one segment ends up with one segment, as always; a split store
    /// stays split, and its new segments are frozen like those of <see cref="AppendDocuments"/>. With a domain pack
    /// that builds glossary documents the old in-memory rewrite is used (it needs every document at once).
    /// </summary>
    public void Compact()
    {
        try
        {
            CompactGuarded();
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    private void CompactGuarded()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _lock.EnterWriteLock();
        try
        {
            EnsureIdMap();
            InvalidateLiveCount();
            var entries = new List<SegmentEntry>();
            if (_options.GlossaryDocs && _options.DomainPack.Concepts.Count > 0)
            {
                entries.Add(BuildAndOpenSegment(GatherLiveDocs()));
            }
            else
            {
                var chunk = new ChunkBuffer();
                foreach (var doc in StreamLiveDocs())
                {
                    chunk.Add(doc);
                    if (chunk.Chars >= EffectiveSplitChars)
                    {
                        chunk.Docs.Sort(static (a, b) => string.CompareOrdinal(a.Id, b.Id));
                        entries.AddRange(BuildAndOpenSegments(chunk.Docs));
                        chunk.Reset();
                    }
                }

                if (chunk.Docs.Count > 0 || entries.Count == 0)
                {
                    chunk.Docs.Sort(static (a, b) => string.CompareOrdinal(a.Id, b.Id));
                    entries.AddRange(BuildAndOpenSegments(chunk.Docs));
                }
            }

            var old = _segments.ToArray();
            _segments.Clear();
            _segments.AddRange(entries);
            _tombstones.Clear();
            _tombVersion++;
            _docSegment.Clear();
            _idMapReady = false; // nothing is masked now: the map is built again by the first write
            _frozenThroughSegmentId = entries.Count > 1 ? entries[^1].Id : 0;

            _buffer.Clear();
            InvalidateBufferIndex();
            _generation++;
            CommitManifest();

            foreach (var s in old)
            {
                s.Index.Dispose();
                TryDeleteSegmentFiles(Path.Combine(_directory, s.FileName));
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Every live document once, one at a time: segment by segment (skipping masked copies, copies that a later segment
    /// or the buffer replaces), then the buffer. Callers hold the write lock and the id map is ready.
    /// </summary>
    private IEnumerable<SearchDocument> StreamLiveDocs()
    {
        foreach (var seg in _segments)
        {
            for (var d = 0; d < seg.Index.Count; d++)
            {
                var id = seg.Index.GetDocumentId(d);
                if (_tombstones.TryGetValue(id, out var t) && t >= seg.Id)
                {
                    continue;
                }

                if (_buffer.ContainsKey(id) || (_docSegment.TryGetValue(id, out var last) && last != seg.Id))
                {
                    continue;
                }

                yield return seg.Index.GetDocument(d);
            }
        }

        foreach (var doc in _buffer.Values)
        {
            yield return doc;
        }
    }

    private List<SearchDocument> GatherLiveDocs()
    {
        var byId = new Dictionary<string, SearchDocument>(StringComparer.Ordinal);
        foreach (var seg in _segments)
        {
            for (var d = 0; d < seg.Index.Count; d++)
            {
                var id = seg.Index.GetDocumentId(d);
                if (_tombstones.TryGetValue(id, out var t) && t >= seg.Id)
                {
                    continue;
                }

                byId[id] = seg.Index.GetDocument(d);
            }
        }

        foreach (var (id, doc) in _buffer)
        {
            byId[id] = doc;
        }

        var live = byId.Values.OrderBy(static d => d.Id, StringComparer.Ordinal).ToList();
        if (_options.GlossaryDocs && _options.DomainPack.Concepts.Count > 0)
        {
            var glossaryIds = _options.DomainPack.BuildGlossaryDocuments(byId)
                .Select(static g => g.Id)
                .ToHashSet(StringComparer.Ordinal);
            if (glossaryIds.Count > 0)
            {
                live = live.Where(d => !glossaryIds.Contains(d.Id)).ToList();
            }
        }

        return live;
    }

    /// <summary>The largest segment file that opens as one span (2 GB minus one byte). Tests lower it.</summary>
    internal static long MaxSegmentFileBytes = int.MaxValue;

    /// <summary>
    /// Characters per segment learned from a segment that came out too large (long.MaxValue until then).
    /// </summary>
    private long _learnedSplitChars = long.MaxValue;

    private long EffectiveSplitChars => Math.Min(SegmentSplitChars, _learnedSplitChars);

    /// <summary>
    /// Builds <paramref name="docs"/> (sorted by id) into one segment, or, when its file would pass
    /// <see cref="MaxSegmentFileBytes"/> (text with mostly new words: about 60 bytes of index per character), into
    /// several smaller ones. The size seen sets the characters per segment for the rest of this store's life, so
    /// the next segments close early instead of being built twice. A single document too large still fails.
    /// </summary>
    private List<SegmentEntry> BuildAndOpenSegments(List<SearchDocument> docs)
    {
        try
        {
            return [BuildAndOpenSegment(docs)];
        }
        catch (ParallelSegmentBuilder.SegmentTooLargeException ex) when (docs.Count > 1)
        {
            long chars = 0;
            foreach (var d in docs) chars += CharsOf(d);
            var fit = (long)(chars * 0.8 * MaxSegmentFileBytes / ex.TotalBytes);
            _learnedSplitChars = Math.Min(_learnedSplitChars, Math.Max(fit, 1));
            var entries = new List<SegmentEntry>();
            var piece = new List<SearchDocument>();
            long pieceChars = 0;
            foreach (var d in docs)
            {
                piece.Add(d);
                pieceChars += CharsOf(d);
                if (pieceChars >= _learnedSplitChars)
                {
                    entries.AddRange(BuildAndOpenSegments(piece));
                    piece = new List<SearchDocument>();
                    pieceChars = 0;
                }
            }

            if (piece.Count > 0) entries.AddRange(BuildAndOpenSegments(piece));
            return entries;
        }
        catch (ParallelSegmentBuilder.SegmentTooLargeException ex)
        {
            throw new InvalidOperationException(
                $"One document alone would make a segment file of {ex.TotalBytes / 1048576} MB, more than the 2 GB " +
                    "one segment can be.");
        }
    }

    private SegmentEntry BuildAndOpenSegment(List<SearchDocument> docs)
    {
        var id = _nextSegmentId;
        var fileName = $"seg_{id:D6}.oml2";
        var path = Path.Combine(_directory, fileName);

        ParallelSegmentBuilder.BuildToFileLimited(docs, path, _options, null, null, MaxSegmentFileBytes);
        var index = SegmentSearchIndex.OpenFile(path, SegmentOptions());
        _nextSegmentId++;
        return new SegmentEntry
        {
            Id = id,
            FileName = fileName,
            Index = index,
            DocCount = index.Count,
            CreatedUtc = DateTimeOffset.UtcNow,
        };
    }
}

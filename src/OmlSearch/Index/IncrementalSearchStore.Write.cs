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
    public void Upsert(SearchDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _lock.EnterWriteLock();
        try
        {
            UpsertCore(doc);
            if (_buffer.Count >= AutoFlushThreshold)
            {
                FlushCore();
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public void UpsertBatch(IReadOnlyList<SearchDocument> docs)
    {
        ArgumentNullException.ThrowIfNull(docs);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _lock.EnterWriteLock();
        try
        {
            foreach (var doc in docs)
            {
                UpsertCore(doc);
                if (_buffer.Count >= AutoFlushThreshold)
                {
                    FlushCore();
                }
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Buffers all supplied documents and flushes them as a single consolidated segment instead of
    /// emitting multiple intermediate <see cref="AutoFlushThreshold"/> segments.
    /// </summary>
    public void BulkUpsert(IReadOnlyList<SearchDocument> docs)
    {
        ArgumentNullException.ThrowIfNull(docs);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (docs.Count == 0) return;

        _lock.EnterWriteLock();
        try
        {
            foreach (var doc in docs)
            {
                UpsertCore(doc);
            }

            FlushCore();
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Indexes an arbitrarily large stream of new documents, one bounded segment at a time: documents are read until
    /// they hold <see cref="SegmentSplitChars"/> characters, built into a segment file (sorted by id, written straight
    /// to disk), opened, committed to the manifest, and dropped from memory before the next ones are read. Memory
    /// stays at one
    /// segment's build however large the whole index gets, and a store is not limited to 2 GB (each segment is, and
    /// searches combine segments with global term statistics, so scores do not depend on where the splits fall).
    /// The segments are never merged by later upserts. An id that is already in the store, or comes twice in the
    /// stream, is replaced like an upsert does: the last document with that id wins and the earlier copy is masked
    /// (counted
    /// once by <see cref="Count"/>, never returned by a search). Detecting it needs the document-id map, so the first
    /// append to a store that was opened with segments decodes every stored id once.
    /// A crash leaves the store as of the last committed segment. Returns the number of documents indexed (a document
    /// that replaces another counts once here as well).
    /// </summary>
    /// <param name="progress">Called after each segment with (documents so far, segments so far).</param>
    public int AppendDocuments(IEnumerable<SearchDocument> docs, Action<long, int>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(docs);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _lock.EnterWriteLock();
        try
        {
            FlushCore();
            EnsureIdMap();
            var chunk = new ChunkBuffer();
            long total = 0;
            var segments = 0;
            foreach (var doc in docs)
            {
                if (!chunk.Contains(doc.Id) && _docSegment.TryGetValue(doc.Id, out var oldSeg))
                {
                    // Already stored in an earlier segment: mask that copy, the new one lands in a later segment.
                    _tombstones[doc.Id] = Math.Max(_tombstones.GetValueOrDefault(doc.Id), oldSeg);
                    _tombVersion++;
                }

                chunk.Add(doc);
                if (chunk.Chars >= EffectiveSplitChars)
                {
                    total += AppendChunkLocked(chunk.Docs);
                    chunk.Reset();
                    segments++;
                    if (CollectAfterSegment)
                    {
                        // The finished segment's arrays are garbage now; without this the collector may let them
                        // pile up beside the next segment's (peak memory about twice one segment for text with
                        // many terms).
                        System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                            System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                    }

                    progress?.Invoke(total, segments);
                }
            }

            if (chunk.Docs.Count > 0)
            {
                total += AppendChunkLocked(chunk.Docs);
                segments++;
                progress?.Invoke(total, segments);
            }

            return (int)Math.Min(int.MaxValue, total);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Documents waiting to become a segment, at most one per id (a later one replaces an earlier one), and their
    /// characters counted as <see cref="CharsOf"/> against <see cref="SegmentSplitChars"/>.
    /// </summary>
    private sealed class ChunkBuffer
    {
        private readonly Dictionary<string, int> _position = new(StringComparer.Ordinal);

        public List<SearchDocument> Docs { get; private set; } = new();

        public long Chars { get; private set; }

        public bool Contains(string id) => _position.ContainsKey(id);

        public void Add(SearchDocument doc)
        {
            if (_position.TryGetValue(doc.Id, out var at))
            {
                Chars += CharsOf(doc) - CharsOf(Docs[at]);
                Docs[at] = doc;
                return;
            }

            _position[doc.Id] = Docs.Count;
            Docs.Add(doc);
            Chars += CharsOf(doc);
        }

        /// <summary>Forgets the documents (the list was cleared by the build; its memory is released).</summary>
        public void Reset()
        {
            _position.Clear();
            _position.TrimExcess();
            Docs = new List<SearchDocument>();
            Chars = 0;
        }
    }

    private int AppendChunkLocked(List<SearchDocument> chunk)
    {
        chunk.Sort(static (a, b) => string.CompareOrdinal(a.Id, b.Id));
        var built = BuildAndOpenSegments(chunk);
        chunk.Clear();
        chunk.TrimExcess();
        InvalidateLiveCount();
        var count = 0;
        foreach (var entry in built)
        {
            _segments.Add(entry);
            if (_idMapReady)
            {
                for (var d = 0; d < entry.Index.Count; d++)
                {
                    _docSegment[entry.Index.GetDocumentId(d)] = entry.Id;
                }
            }

            _frozenThroughSegmentId = entry.Id;
            count += entry.DocCount;
        }

        _generation++;
        CommitManifest();
        return count;
    }

    private void UpsertCore(SearchDocument doc)
    {
        EnsureIdMap();
        var before = _liveCount >= 0 ? LiveContribution(doc.Id) : 0;
        if (_docSegment.TryGetValue(doc.Id, out var segId))
        {
            _tombstones[doc.Id] = Math.Max(_tombstones.GetValueOrDefault(doc.Id), segId);
            _tombVersion++;
        }

        _buffer[doc.Id] = doc;
        if (_liveCount >= 0)
        {
            _liveCount += 1 - before;
        }

        InvalidateBufferIndex();
    }

    public bool Delete(string docId)
    {
        ArgumentException.ThrowIfNullOrEmpty(docId);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _lock.EnterWriteLock();
        try
        {
            var removed = DeleteCore(docId);
            if (removed)
            {
                CommitManifest();
            }

            return removed;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public int DeleteBatch(IEnumerable<string> docIds)
    {
        ArgumentNullException.ThrowIfNull(docIds);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _lock.EnterWriteLock();
        try
        {
            var n = 0;
            foreach (var id in docIds)
            {
                if (!string.IsNullOrEmpty(id) && DeleteCore(id))
                {
                    n++;
                }
            }

            if (n > 0)
            {
                CommitManifest();
            }

            return n;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private bool DeleteCore(string docId)
    {
        EnsureIdMap();
        var before = _liveCount >= 0 ? LiveContribution(docId) : 0;
        var removed = DeleteCoreInner(docId);
        if (removed && _liveCount >= 0)
        {
            _liveCount += LiveContribution(docId) - before;
        }

        return removed;
    }

    private bool DeleteCoreInner(string docId)
    {
        var inBuffer = _buffer.Remove(docId);
        var inSegment = _docSegment.TryGetValue(docId, out var segId) &&
                        !(_tombstones.TryGetValue(docId, out var t) && t >= segId);

        if (!inBuffer && !inSegment)
        {
            return false;
        }

        if (inSegment)
        {
            var newest = _nextSegmentId - 1;
            _tombstones[docId] = Math.Max(_tombstones.GetValueOrDefault(docId), newest);
            _tombVersion++;
        }

        InvalidateBufferIndex();
        return true;
    }

    public void Flush()
    {
        try
        {
            FlushGuarded();
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    private void FlushGuarded()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _lock.EnterWriteLock();
        try
        {
            FlushCore();
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private void FlushCore()
    {
        if (_buffer.Count == 0)
        {
            return;
        }

        InvalidateLiveCount();
        var docs = _buffer.Values.OrderBy(static d => d.Id, StringComparer.Ordinal).ToList();
        var entry = BuildAndOpenSegment(docs);

        _segments.Add(entry);
        for (var d = 0; d < entry.Index.Count; d++)
        {
            _docSegment[entry.Index.GetDocumentId(d)] = entry.Id;
        }

        _buffer.Clear();
        InvalidateBufferIndex();
        _generation++;

        if (MaxSegmentsBeforeMerge > 0 && _segments.Count > MaxSegmentsBeforeMerge)
        {
            MergeSuffixSegmentsLocked();
            return;
        }

        CommitManifest();
    }
}

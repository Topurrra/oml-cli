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
    private SegmentSearchIndex? EnsureBufferIndex()
    {
        if (_buffer.Count == 0)
        {
            return null;
        }

        var existing = Volatile.Read(ref _bufferIndex);
        if (existing is not null)
        {
            return existing;
        }

        lock (_bufferIndexLock)
        {
            if (_bufferIndex is not null)
            {
                return _bufferIndex;
            }

            var docs = _buffer.Values.OrderBy(static d => d.Id, StringComparer.Ordinal).ToList();
            var opts = SegmentOptions();
            if (opts.Embedder is { } inner)
            {
                // The buffer index is rebuilt after every write; reuse the vectors of documents already embedded.
                _bufferEmbedder ??= new CachingEmbedder(inner);
                _bufferEmbedder.Trim(4 * docs.Count + 256);
                opts = opts with { Embedder = _bufferEmbedder };
            }

            var index = SegmentSearchIndex.Build(docs, opts);
            Volatile.Write(ref _bufferIndex, index);
            return index;
        }
    }

    private void InvalidateBufferIndex()
    {
        var old = _bufferIndex;
        _bufferIndex = null;
        old?.Dispose();
    }

    /// <summary>
    /// Live document count, kept up to date: upserts and deletes adjust it by the change of the one id they touch;
    /// flushes, merges, compaction and loading (rare, and already O(n)) recount it. Same value as a full recount.
    /// </summary>
    private int CountLiveCore()
    {
        if (_liveCount < 0)
        {
            _liveCount = RecountLive();
        }

        return _liveCount;
    }

    /// <summary>
    /// 1 when <paramref name="id"/> counts as live (in the buffer, or in a segment and not masked), else 0.
    /// </summary>
    private int LiveContribution(string id)
    {
        if (_buffer.ContainsKey(id))
        {
            return 1;
        }

        return _docSegment.TryGetValue(id, out var segId) && !(_tombstones.TryGetValue(id, out var t) && t >= segId)
            ? 1
            : 0;
    }

    private void InvalidateLiveCount() => _liveCount = -1;

    private int RecountLive()
    {
        if (!_idMapReady)
        {
            // Never written to since it was opened, and nothing masked: every stored document is live.
            var n = 0;
            foreach (var seg in _segments) n += seg.DocCount;
            return n;
        }

        var live = _buffer.Count;
        foreach (var (id, segId) in _docSegment)
        {
            if (!_buffer.ContainsKey(id) && !(_tombstones.TryGetValue(id, out var t) && t >= segId))
            {
                live++;
            }
        }

        return live;
    }

    public StoreStats GetStats()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _lock.EnterReadLock();
        try
        {
            long bytes = 0;
            foreach (var seg in _segments)
            {
                var path = Path.Combine(_directory, seg.FileName);
                if (File.Exists(path))
                {
                    bytes += new FileInfo(path).Length;
                }
            }

            return new StoreStats(_segments.Count, _buffer.Count, CountLiveCore(), _tombstones.Count, bytes);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public bool IsWeak(IReadOnlyList<SearchHit> hits, string query) =>
        hits.Count == 0 || (hits[0].Score < _options.WeakScore
            && Coverage(hits[0].Document, query) < _options.WeakCoverage);

    public double Coverage(SearchDocument doc, string query)
    {
        try
        {
            return CoverageOf(doc, query);
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }
}

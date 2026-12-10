using System.Diagnostics;
using System.Text;
using System.Text.Json;
using OmlSearch.Models;
using OmlSearch.Query;
using OmlSearch.Text;

namespace OmlSearch.Index;

/// <summary>
/// Thread-safe, crash-safe, multi-segment LSM search store. Immutable OML2 segments are merged with an
/// in-memory write buffer; deletes are masked by tombstones until <see cref="Compact"/> consolidates them.
/// The on-disk <c>manifest.json</c> is committed atomically and is the single source of truth on reopen.
/// </summary>
public sealed class IncrementalSearchStore : ISearchEngine
{
    private const int ManifestVersion = 1;
    private const string ManifestFileName = "manifest.json";

    private sealed class SegmentEntry
    {
        public required int Id;
        public required string FileName;
        public required SegmentSearchIndex Index;
        public required int DocCount;
        public required DateTimeOffset CreatedUtc;
    }

    private readonly string _directory;
    private readonly SearchOptions _options;
    private readonly ReaderWriterLockSlim _lock = new(LockRecursionPolicy.NoRecursion);
    private readonly object _bufferIndexLock = new();

    private readonly List<SegmentEntry> _segments = new();
    private readonly Dictionary<string, SearchDocument> _buffer = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _tombstones = new(StringComparer.Ordinal);

    // Bumped (under the write lock) on every change to _tombstones: segments remember their mask answers per version.
    private long _tombVersion;
    private readonly Dictionary<string, int> _docSegment = new(StringComparer.Ordinal);

    // The document-id to segment map is needed by writes (upsert, delete, merge, compaction) and by the live count when
    // documents are masked. A store that is only searched never builds it: opening a store of millions of documents
    // would otherwise decode every id. True once the map is filled; it is filled in full or not at all.
    private bool _idMapReady = true;

    // Segments with an id up to this one came from AppendDocuments and are never rewritten by a merge (0 = none).
    private int _frozenThroughSegmentId;

    private int _nextSegmentId = 1;
    private long _generation;
    private SegmentSearchIndex? _bufferIndex;
    private int _liveCount = -1;
    private CachingEmbedder? _bufferEmbedder;
    private bool _disposed;

    /// <summary>
    /// Embedder wrapper for the write-buffer index: remembers the vector of each text it embedded, so rebuilding the
    /// buffer index after a write embeds only new or changed documents. Embedding is deterministic, so the vectors (and
    /// every result) are the same as without it. The wrapped embedder belongs to the caller and is not disposed.
    /// </summary>
    private sealed class CachingEmbedder(Semantic.ITextEmbedder inner) : Semantic.ITextEmbedder
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, float[]> _cache = new(StringComparer.Ordinal);

        public string ModelId => inner.ModelId;

        public int Dimensions => inner.Dimensions;

        public void Embed(ReadOnlySpan<char> text, Span<float> destination)
        {
            var key = text.ToString();
            if (!_cache.TryGetValue(key, out var vec))
            {
                vec = new float[inner.Dimensions];
                inner.Embed(text, vec);
                _cache.TryAdd(key, vec);
            }

            vec.AsSpan().CopyTo(destination);
        }

        public void EmbedBatch(IReadOnlyList<string> texts, float[] destinationFlat, int maxDegreeOfParallelism = -1) =>
            inner.EmbedBatch(texts, destinationFlat, maxDegreeOfParallelism);

        /// <summary>Drops everything when the cache outgrew <paramref name="maxEntries"/> (stale texts of replaced documents, queries).</summary>
        public void Trim(int maxEntries)
        {
            if (_cache.Count > maxEntries)
            {
                _cache.Clear();
            }
        }

        public void Dispose()
        {
        }
    }

    private IncrementalSearchStore(string directory, SearchOptions options)
    {
        _directory = directory;
        _options = options;
    }

    /// <summary>Number of buffered documents that triggers an automatic segment flush.</summary>
    public int AutoFlushThreshold { get; set; } = 256;

    /// <summary>Maximum number of segments before triggering a size-tiered suffix merge (&lt;= 0 disables auto-merge).</summary>
    public int MaxSegmentsBeforeMerge { get; set; } = 4;

    /// <summary>
    /// <see cref="AppendDocuments"/> starts a new segment once the documents it holds have this many characters (title,
    /// keys and body together). One segment is built in memory and must stay under about 2 GB; an index is about
    /// 2.4 times the text it indexes with stored text and the typo table (measured on Wikipedia, RESULTS.md S7), so the
    /// default of 300 million characters gives segments of about 0.7 GB. The build peaks at about 0.2 GB plus 26
    /// bytes of memory per character up to about 65 million characters, then stays near 2 GiB (see <see cref="BuildMemory"/>),
    /// so lower it on a small machine.
    /// </summary>
    public long SegmentSplitChars { get; set; } = DefaultSegmentSplitChars;

    /// <summary>
    /// When true, <see cref="AppendDocuments"/> runs a full compacting collection after each segment it builds, so a long
    /// build of many segments peaks at about one segment's memory, not two. Off by default (a collection costs a few
    /// milliseconds to a second); the CLI turns it on for a split build.
    /// </summary>
    public bool CollectAfterSegment { get; set; }

    /// <summary>The default of <see cref="SegmentSplitChars"/>: 300 million characters.</summary>
    public const long DefaultSegmentSplitChars = 300_000_000;

    /// <summary>The characters <see cref="AppendDocuments"/> counts for one document against <see cref="SegmentSplitChars"/>.</summary>
    public static long CharsOf(SearchDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return (long)doc.Title.Length + doc.Keys.Length + doc.Body.Length + doc.Open.Length + doc.LexicalKeys.Length;
    }

    public int Count
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _lock.EnterReadLock();
            try
            {
                return CountLiveCore();
            }
            finally
            {
                _lock.ExitReadLock();
            }
        }
    }

    public static IncrementalSearchStore OpenOrCreate(string directory, SearchOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        var full = Path.GetFullPath(directory);
        Directory.CreateDirectory(full);
        var store = new IncrementalSearchStore(full, options ?? new SearchOptions());
        store.LoadOrCreate();
        return store;
    }

    private void LoadOrCreate()
    {
        var manifestPath = Path.Combine(_directory, ManifestFileName);
        if (File.Exists(manifestPath))
        {
            LoadManifest(manifestPath);
        }
        else
        {
            _nextSegmentId = 1;
            _generation = 0;
            CommitManifest();
        }

        CleanupOrphans();
        InvalidateLiveCount();
    }

    private void LoadManifest(string manifestPath)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Corrupted store manifest: {ex.Message}", ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("Corrupted store manifest: root is not an object.");
            }

            var version = root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : -1;
            if (version != ManifestVersion)
            {
                throw new InvalidDataException($"Unsupported store manifest version {version}.");
            }

            _generation = root.TryGetProperty("generation", out var g) && g.ValueKind == JsonValueKind.Number ? g.GetInt64() : 0;
            _nextSegmentId = root.TryGetProperty("nextSegmentId", out var ns) && ns.ValueKind == JsonValueKind.Number ? ns.GetInt32() : 1;

            var manifestModelId = root.TryGetProperty("modelId", out var mid) && mid.ValueKind == JsonValueKind.String ? mid.GetString() : null;
            var manifestDim = root.TryGetProperty("vectorDim", out var vd) && vd.ValueKind == JsonValueKind.Number ? vd.GetInt32() : 0;
            if (_options.Embedder is { } embedder)
            {
                if (manifestDim > 0 && embedder.Dimensions != manifestDim)
                {
                    throw new InvalidOperationException($"Store vectors use dimension {manifestDim}, but the configured embedder uses {embedder.Dimensions}.");
                }

                if (!string.IsNullOrEmpty(manifestModelId) && !string.IsNullOrEmpty(embedder.ModelId) &&
                    !string.Equals(manifestModelId, embedder.ModelId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Store vectors were built with model '{manifestModelId}', which does not match embedder '{embedder.ModelId}'.");
                }
            }

            if (root.TryGetProperty("segments", out var segs) && segs.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in segs.EnumerateArray())
                {
                    var id = s.GetProperty("id").GetInt32();
                    var fileName = s.GetProperty("fileName").GetString() ?? throw new InvalidDataException("Manifest segment missing fileName.");
                    var docCount = s.GetProperty("docCount").GetInt32();
                    var createdUtc = s.TryGetProperty("createdUtc", out var cu) && cu.ValueKind == JsonValueKind.String
                        ? DateTimeOffset.Parse(cu.GetString()!, System.Globalization.CultureInfo.InvariantCulture)
                        : DateTimeOffset.UtcNow;

                    var path = Path.Combine(_directory, fileName);
                    if (!File.Exists(path))
                    {
                        throw new InvalidDataException($"Store segment file missing: {fileName}");
                    }

                    var index = SegmentSearchIndex.OpenFile(path, SegmentOptions());
                    _segments.Add(new SegmentEntry { Id = id, FileName = fileName, Index = index, DocCount = docCount, CreatedUtc = createdUtc });
                }
            }

            _idMapReady = false;
            _frozenThroughSegmentId = root.TryGetProperty("frozenThroughSegmentId", out var fz) && fz.ValueKind == JsonValueKind.Number ? fz.GetInt32() : 0;

            _segments.Sort(static (a, b) => a.Id.CompareTo(b.Id));

            if (root.TryGetProperty("tombstones", out var tombs) && tombs.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tombs.EnumerateArray())
                {
                    var docId = t.GetProperty("docId").GetString() ?? "";
                    var at = t.GetProperty("deletedAtSegmentId").GetInt32();
                    if (docId.Length > 0)
                    {
                        _tombstones[docId] = at;
                        _tombVersion++;
                    }
                }
            }

            if (_segments.Count > 0 && _nextSegmentId <= _segments[^1].Id)
            {
                _nextSegmentId = _segments[^1].Id + 1;
            }

            // Masked documents need the map to be counted. Searches run under a read lock, so it cannot be filled lazily there.
            if (_tombstones.Count > 0)
            {
                EnsureIdMap();
            }
        }
    }

    /// <summary>Fills the id map from the segments (decodes every document id once). Callers hold the write lock or are loading.</summary>
    private void EnsureIdMap()
    {
        if (_idMapReady)
        {
            return;
        }

        foreach (var seg in _segments)
        {
            for (var d = 0; d < seg.Index.Count; d++)
            {
                _docSegment[seg.Index.GetDocumentId(d)] = seg.Id;
            }
        }

        _idMapReady = true;
    }

    private void CleanupOrphans()
    {
        var referenced = new HashSet<string>(_segments.Select(static s => s.FileName), StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(_directory))
        {
            var name = Path.GetFileName(file);
            var isTmp = name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
            var isSegment = name.StartsWith("seg_", StringComparison.Ordinal) && name.EndsWith(".oml2", StringComparison.Ordinal);
            if ((isTmp || isSegment) && !referenced.Contains(name))
            {
                try { File.Delete(file); } catch (IOException) { /* leave locked orphan for next open */ }
            }
        }
    }

    private SearchOptions SegmentOptions() => _options with { Reranker = null };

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
    /// Indexes an arbitrarily large stream of new documents, one bounded segment at a time: documents are read until they
    /// hold <see cref="SegmentSplitChars"/> characters, built into a segment file (sorted by id, written straight to disk),
    /// opened, committed to the manifest, and dropped from memory before the next ones are read. Memory stays at one
    /// segment's build however large the whole index gets, and a store is not limited to 2 GB (each segment is, and
    /// searches combine segments with global term statistics, so scores do not depend on where the splits fall).
    /// The segments are never merged by later upserts. An id that is already in the store, or comes twice in the stream,
    /// is replaced like an upsert does: the last document with that id wins and the earlier copy is masked (counted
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
                        // The finished segment's arrays are garbage now; without this the collector may let them pile up
                        // beside the next segment's (peak memory about twice one segment for text with many terms).
                        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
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

    private void MergeSuffixSegmentsLocked()
    {
        InvalidateLiveCount();
        // Choose a contiguous suffix [splitIdx .. Count - 1] that reduces count <= MaxSegmentsBeforeMerge
        // while also absorbing comparably small adjacent tiers without touching huge base segments unnecessarily.
        // Segments written by AppendDocuments are never merged: a merge reads every document into memory.
        var firstMergeable = 0;
        while (firstMergeable < _segments.Count && _segments[firstMergeable].Id <= _frozenThroughSegmentId) firstMergeable++;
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
            TryDeleteFile(Path.Combine(_directory, s.FileName));
        }
    }

    /// <summary>
    /// Rewrites the live documents (the buffer and every segment, without masked and replaced copies) into new segments
    /// and drops the old ones. The documents are streamed: they are read segment by segment and built into a segment
    /// whenever <see cref="SegmentSplitChars"/> characters are held, so memory is one segment's documents (plus the id
    /// map), not the whole store. A store that fits one segment ends up with one segment, as always; a split store
    /// stays split, and its new segments are frozen like those of <see cref="AppendDocuments"/>. With a domain pack that
    /// builds glossary documents the old in-memory rewrite is used (it needs every document at once).
    /// </summary>
    public void Compact()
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
                TryDeleteFile(Path.Combine(_directory, s.FileName));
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

    /// <summary>Characters per segment learned from a segment that came out too large (long.MaxValue until then).</summary>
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
            throw new InvalidOperationException($"One document alone would make a segment file of {ex.TotalBytes / 1048576} MB, more than the 2 GB one segment can be.");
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

    public SearchResult Search(string query, int top = 10, Func<SearchDocument, bool>? filter = null) =>
        SearchCore(query, top, filter, null);

    /// <summary>
    /// Search with metadata filters (applied before scoring) and facets (counts over the full lexical match set of all
    /// live documents, after all filters; a document replaced by an upsert is counted once). See <see cref="SearchScope"/>.
    /// </summary>
    public SearchResult Search(string query, SearchScope scope, int top = 10, Func<SearchDocument, bool>? filter = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return SearchCore(query, top, filter, scope);
    }

    /// <summary>
    /// Number of live documents the query matches, without scoring: the set facets count (a document replaced by an
    /// upsert counted once). See <see cref="SegmentSearchIndex.CountMatches"/>.
    /// </summary>
    public int CountMatches(string query, SearchScope? scope = null, Func<SearchDocument, bool>? filter = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(query))
        {
            return 0;
        }

        _lock.EnterReadLock();
        try
        {
            var segments = _segments.ToArray();
            var bufferIndex = EnsureBufferIndex();
            var sourceCount = segments.Length + (bufferIndex is not null ? 1 : 0);

            // A query with nothing left to match (stop words only, say) counts 0 in every source: answered here, without
            // the fan-out (S17). Every source decides from its own options and header, as its count would.
            if (!LegacyCountFanOut && CannotMatchAll(segments, bufferIndex, query))
            {
                return 0;
            }

            // Store statistics only change which terms a query matches through typo corrections and synonyms (both read
            // global document counts) and the substring mode; without them every segment expands the query the same way.
            var countNeedsStats = _options.Typos || _options.Synonyms || _options.Substring || LegacyCountStats;
            var globalStats = sourceCount > 1 && countNeedsStats ? BuildGlobalStats(segments, bufferIndex, query) : null;
            var tombstones = _tombstones;
            var total = 0;
            void CountSegment(int i)
            {
                var seg = segments[i];
                Interlocked.Add(ref total, seg.Index.CountMatchesCore(query, scope, filter, LiveMask(seg.Id, tombstones), globalStats));
            }

            // Many segments (a split store): count them in parallel.
            if (segments.Length >= 4)
            {
                Parallel.For(0, segments.Length, CountSegment);
            }
            else
            {
                for (var i = 0; i < segments.Length; i++) CountSegment(i);
            }

            if (bufferIndex is not null)
            {
                total += bufferIndex.CountMatchesCore(query, scope, filter, null, globalStats);
            }

            return total;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <summary>Tests and benchmarks: CountMatches fans out even when no source can match (before S17).</summary>
    internal static bool LegacyCountFanOut { get; set; }

    private static bool CannotMatchAll(SegmentEntry[] segments, SegmentSearchIndex? bufferIndex, string query)
    {
        foreach (var s in segments)
        {
            if (!s.Index.CountCannotMatch(query)) return false;
        }

        return bufferIndex is null || bufferIndex.CountCannotMatch(query);
    }

    private SearchResult SearchCore(string query, int top, Func<SearchDocument, bool>? filter, SearchScope? scope)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var sw = Stopwatch.StartNew();
        top = Math.Max(1, top);
        _lock.EnterReadLock();
        try
        {
            var liveCount = CountLiveCore();
            if (liveCount == 0 || string.IsNullOrWhiteSpace(query))
            {
                sw.Stop();
                var emptyAnalyzed = string.IsNullOrWhiteSpace(query)
                    ? new AnalyzedQuery(query ?? "", "", [], [], new Dictionary<string, double>(), [])
                    : AnalyzeQueryLocked(query, _segments.ToArray(), EnsureBufferIndex(), globalStats: null);
                return new SearchResult(query ?? "", [], true, liveCount, Math.Round(sw.Elapsed.TotalMilliseconds, 3), emptyAnalyzed);
            }

            var segments = _segments.ToArray();
            var tombstones = _tombstones;
            var bufferIndex = EnsureBufferIndex();
            var perSegTop = Math.Max(top * 4, 32);

            var sourceCount = segments.Length + (bufferIndex is not null ? 1 : 0);
            if (sourceCount > 1 && !_options.Substring)
            {
                // The statistics are built inside the sources' parallel collection (see StatsJob): one fan-out, not two.
                StatsJob stats;
                if (SeparateStatsPass)
                {
                    var tStats = QueryProfiler.Start();
                    stats = StatsJob.Done(BuildGlobalStats(segments, bufferIndex, query));
                    QueryProfiler.Stop(QueryProfiler.StoreStats, tStats);
                }
                else
                {
                    stats = new StatsJob(this, SourcesOf(segments, bufferIndex), query);
                }

                return SearchMerged(query, top, filter, scope, segments, bufferIndex, tombstones, stats, liveCount, sw);
            }

            GlobalSearchStats? globalStats = null;
            if (sourceCount > 1)
            {
                var tStats = QueryProfiler.Start();
                globalStats = BuildGlobalStats(segments, bufferIndex, query);
                QueryProfiler.Stop(QueryProfiler.StoreStats, tStats);
            }

            var wantFacets = scope is { Facets.Count: > 0 };
            var segmentHits = new List<(SearchHit Hit, double RawScore)>[segments.Length];
            var segmentSinks = new FacetAccumulator?[segments.Length];
            if (segments.Length >= 2)
            {
                Parallel.For(0, segments.Length, i =>
                {
                    segmentSinks[i] = wantFacets ? new FacetAccumulator(scope!.Facets) : null;
                    segmentHits[i] = SearchSegment(segments[i], query, perSegTop, tombstones, filter, globalStats, scope, segmentSinks[i]);
                });
            }
            else
            {
                for (var i = 0; i < segments.Length; i++)
                {
                    segmentSinks[i] = wantFacets ? new FacetAccumulator(scope!.Facets) : null;
                    segmentHits[i] = SearchSegment(segments[i], query, perSegTop, tombstones, filter, globalStats, scope, segmentSinks[i]);
                }
            }

            var all = new List<(SearchHit Hit, double RawScore)>();
            foreach (var hits in segmentHits)
            {
                all.AddRange(hits);
            }

            var facetTotal = wantFacets ? new FacetAccumulator(scope!.Facets) : null;
            foreach (var s in segmentSinks)
            {
                if (s is not null) facetTotal!.Merge(s);
            }

            if (bufferIndex is not null)
            {
                var bufSink = wantFacets ? new FacetAccumulator(scope!.Facets) : null;
                bufferIndex.SearchWithGlobalStatsRaw(query, perSegTop, filter, globalStats, out var bufRaw, scope, bufSink);
                all.AddRange(bufRaw);
                if (bufSink is not null) facetTotal!.Merge(bufSink);
            }

            all.Sort(static (a, b) =>
            {
                var cmp = b.Hit.Tier.CompareTo(a.Hit.Tier);
                if (cmp != 0) return cmp;
                cmp = b.RawScore.CompareTo(a.RawScore);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Hit.Document.Id, b.Hit.Document.Id);
            });

            var rerankCap = _options.Reranker is not null ? Math.Max(top * 3, 24) : top;
            var shown = new List<SearchHit>(rerankCap);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (hit, _) in all)
            {
                if (!seenIds.Add(hit.Document.Id))
                {
                    continue;
                }

                if (IsDuplicate(shown, hit.Document))
                {
                    continue;
                }

                shown.Add(hit);
                if (shown.Count >= rerankCap)
                {
                    break;
                }
            }

            if (_options.Reranker is { } reranker && shown.Count > 1)
            {
                var reranked = reranker.Rerank(query, shown.Select(static h => h.Document).ToArray());
                shown = reranked
                    .Where(r => (uint)r.CandidateIndex < (uint)shown.Count)
                    .OrderByDescending(static r => r.Score)
                    .Take(top)
                    .Select(r => shown[r.CandidateIndex])
                    .ToList();
            }
            else if (shown.Count > top)
            {
                shown.RemoveRange(top, shown.Count - top);
            }

            var weak = shown.Count == 0 ||
                       (shown[0].Score < _options.WeakScore && CoverageOf(shown[0].Document, query) < _options.WeakCoverage);

            var analyzed = AnalyzeQueryLocked(query, segments, bufferIndex, globalStats);
            sw.Stop();
            var warnings = Query.QueryParser.Parse(query, _options.ParseOperators).Warnings;
            return new SearchResult(
                query,
                shown,
                weak,
                liveCount,
                Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                analyzed,
                facetTotal?.ToResults(scope!.MaxFacetValues),
                warnings is { Count: > 0 } ? warnings : null);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public AnalyzedQuery AnalyzeQuery(string query)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _lock.EnterReadLock();
        try
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return new AnalyzedQuery(query ?? "", "", [], [], new Dictionary<string, double>(), []);
            }

            var segments = _segments.ToArray();
            var bufferIndex = EnsureBufferIndex();
            var globalStats = (segments.Length + (bufferIndex is not null ? 1 : 0)) > 1
                ? BuildGlobalStats(segments, bufferIndex, query)
                : null;
            return AnalyzeQueryLocked(query, segments, bufferIndex, globalStats);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    private static SegmentSearchIndex[] SourcesOf(SegmentEntry[] segments, SegmentSearchIndex? bufferIndex)
    {
        var n = segments.Length + (bufferIndex is not null ? 1 : 0);
        var sources = new SegmentSearchIndex[n];
        for (var i = 0; i < segments.Length; i++) sources[i] = segments[i].Index;
        if (bufferIndex is not null) sources[n - 1] = bufferIndex;
        return sources;
    }

    private GlobalSearchStats BuildGlobalStats(SegmentEntry[] segments, SegmentSearchIndex? bufferIndex, string query)
    {
        var sources = SourcesOf(segments, bufferIndex);
        var n = sources.Length;

        // Every source expands the query on its own terms (typo corrections, prefixes, synonyms differ) and counts the
        // documents of each term it found; a term another source found is looked up later only where it is missing.
        var terms = new HashSet<string>[n];
        var dfs = new Dictionary<string, int>[n];
        void Expand(int i) => ExpandForStats(sources[i], query, out terms[i], out dfs[i]);

        if (n >= 4)
        {
            Parallel.For(0, n, Expand);
        }
        else
        {
            for (var i = 0; i < n; i++) Expand(i);
        }

        return FinishGlobalStats(sources, terms, dfs, query);
    }

    /// <summary>One source's part of the store statistics: the terms it expands the query to and their document counts.</summary>
    private static void ExpandForStats(SegmentSearchIndex source, string query, out HashSet<string> terms, out Dictionary<string, int> dfs)
    {
        terms = new HashSet<string>(StringComparer.Ordinal);
        source.CollectQueryTerms(query, terms);
        dfs = new Dictionary<string, int>(terms.Count, StringComparer.Ordinal);
        foreach (var t in terms) dfs[t] = source.GetTermDf(t);
    }

    /// <summary>The store statistics from every source's part (<see cref="ExpandForStats"/>).</summary>
    private GlobalSearchStats FinishGlobalStats(SegmentSearchIndex[] sources, HashSet<string>[] terms, Dictionary<string, int>[] dfs, string query)
    {
        var n = sources.Length;
        var totalDocs = 0;
        double sumTitle = 0, sumKeys = 0, sumBody = 0;
        foreach (var s in sources)
        {
            var c = s.Count;
            totalDocs += c;
            sumTitle += c * s.AvgLenTitle;
            sumKeys += c * s.AvgLenKeys;
            sumBody += c * s.AvgLenBody;
        }

        var candidateTerms = new HashSet<string>(terms[0], StringComparer.Ordinal);
        var allSame = true;
        for (var i = 1; i < n; i++)
        {
            candidateTerms.UnionWith(terms[i]);
        }

        for (var i = 0; i < n; i++)
        {
            allSame &= terms[i].Count == candidateTerms.Count;
        }

        if (!allSame)
        {
            void Fill(int i)
            {
                foreach (var t in candidateTerms)
                {
                    if (!dfs[i].ContainsKey(t)) dfs[i][t] = sources[i].GetTermDf(t);
                }
            }

            if (n >= 4) Parallel.For(0, n, Fill);
            else for (var i = 0; i < n; i++) Fill(i);
        }

        var denom = Math.Max(1, totalDocs);
        var avgT = Math.Max(1.0, sumTitle / denom);
        var avgK = Math.Max(1.0, sumKeys / denom);
        var avgB = Math.Max(1.0, sumBody / denom);

        var globalDf = new Dictionary<string, int>(candidateTerms.Count, StringComparer.Ordinal);
        foreach (var term in candidateTerms)
        {
            var df = 0;
            for (var i = 0; i < n; i++) df += dfs[i][term];
            globalDf[term] = df;
        }

        var stats = new GlobalSearchStats(totalDocs, avgT, avgK, avgB, globalDf);
        if (n >= 2 && !LocalTypoChoice && _options.Typos)
        {
            PickGlobalTypos(sources, query, stats);
        }

        return stats;
    }

    /// <summary>
    /// A query of one plain word, in a store with at most this many live documents, runs its sources one after the
    /// other on the calling thread: its work (an early-stopping walk of one posting list per segment) is smaller than
    /// the cost of the fan-out (Parallel.For). Every other query keeps the fan-out: measured at 300k, a sequential
    /// multi-term query is 1.3 to 2.4 times slower, even when the terms are rare. Decided from the query text and the
    /// document count only, never from timing, so the result does not depend on which path ran. 0 or less: always
    /// parallel (before S16a).
    /// </summary>
    internal static int SequentialMaxDocs = 400_000;

    /// <summary>True for a query of a single plain word (letters and digits, no operator).</summary>
    private static bool IsSingleWord(ParsedQuery parsed)
    {
        if (parsed.FreeTerms.Count != 1 || parsed.HasOperators)
        {
            return false;
        }

        foreach (var c in parsed.FreeTerms[0])
        {
            if (!char.IsLetterOrDigit(c)) return false;
        }

        return true;
    }

    private static bool RunSequential(int n, int liveCount, ParsedQuery parsed) =>
        n > 1 && liveCount <= SequentialMaxDocs && IsSingleWord(parsed);

    /// <summary>Runs <paramref name="body"/> for 0..n-1: in order on this thread, or in parallel.</summary>
    private static void ForEachSource(int n, bool sequential, Action<int> body)
    {
        if (n <= 1 || sequential)
        {
            for (var i = 0; i < n; i++) body(i);
        }
        else
        {
            Parallel.For(0, n, body);
        }
    }

    /// <summary>Tests: every segment picks its own typo corrections (before S12).</summary>
    internal static bool LocalTypoChoice { get; set; }

    /// <summary>Tests and benchmarks: CountMatches builds store statistics even when they cannot change the count (before S15a).</summary>
    internal static bool LegacyCountStats { get; set; }

    /// <summary>Tests and benchmarks: lexical sources prune against the k-th best of perSegTop, not of the shown count (before S13).</summary>
    internal static bool LegacyPerSegTopBound { get; set; }

    /// <summary>
    /// A query word that no source knows is corrected by the best three candidates over all sources, ordered by edit
    /// distance, then global document count, then spelling: what one segment holding every document picks. The picks
    /// (and their document counts) go into the statistics every segment then uses.
    /// </summary>
    private static void PickGlobalTypos(SegmentSearchIndex[] sources, string query, GlobalSearchStats stats)
    {
        var byRaw = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        if (sources.Length >= 4) Parallel.For(0, sources.Length, i => sources[i].GatherTypoCandidates(query, stats, byRaw));
        else foreach (var s in sources) s.GatherTypoCandidates(query, stats, byRaw);
        if (byRaw.Count == 0) return;

        var picks = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (raw, cands) in byRaw)
        {
            var ranked = cands
                .Select(c => (Term: c.Key, Dist: c.Value, Df: sources.Sum(s => s.GetTermDf(c.Key))))
                .Where(static c => c.Df > 0)
                .OrderBy(static c => c.Dist)
                .ThenByDescending(static c => c.Df)
                .ThenBy(static c => c.Term, StringComparer.Ordinal)
                .Take(3)
                .ToList();
            picks[raw] = ranked.Select(static c => c.Term).ToArray();
            foreach (var c in ranked) stats.GlobalDf[c.Term] = c.Df;
        }

        stats.TypoPicks = picks;
    }

    private AnalyzedQuery AnalyzeQueryLocked(
        string query,
        SegmentEntry[] segments,
        SegmentSearchIndex? bufferIndex,
        GlobalSearchStats? globalStats)
    {
        var parsed = Query.QueryParser.Parse(query, _options.ParseOperators);
        var rawTerms = TextAnalyzer.Tokens(parsed.PositiveText, _options.Normalize, _options.Analyzer)
            .Select(static t => t.Raw)
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToArray();
        var stems = TextAnalyzer.Tokens(parsed.PositiveText, _options.Normalize, _options.Analyzer)
            .Select(static t => t.Term)
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToArray();

        if (segments.Length == 0 && bufferIndex is null)
        {
            var fallbackWeights = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var s in stems) fallbackWeights[s] = 1.0;
            return new AnalyzedQuery(query, parsed.PositiveText, rawTerms, stems, fallbackWeights, []);
        }

        var parts = new List<AnalyzedQuery>(segments.Length + 1);
        foreach (var seg in segments)
        {
            parts.Add(seg.Index.AnalyzeQueryInternal(query, globalStats));
        }

        if (bufferIndex is not null)
        {
            parts.Add(bufferIndex.AnalyzeQueryInternal(query, globalStats));
        }

        return MergeAnalyses(query, parsed.PositiveText, rawTerms, stems, parts);
    }

    /// <summary>One analysis from the analyses of every source: the largest weight of each term, the concepts once.</summary>
    private static AnalyzedQuery MergeAnalyses(string query, string positiveText, string[] rawTerms, string[] stems, IReadOnlyList<AnalyzedQuery> parts)
    {
        var mergedWeights = new Dictionary<string, double>(StringComparer.Ordinal);
        var mergedConcepts = new List<string>();
        var conceptSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in parts)
        {
            foreach (var (k, v) in a.WeightedTerms)
            {
                if (v > mergedWeights.GetValueOrDefault(k))
                {
                    mergedWeights[k] = v;
                }
            }

            foreach (var c in a.ConceptAdditions)
            {
                if (conceptSeen.Add(c)) mergedConcepts.Add(c);
            }
        }

        return new AnalyzedQuery(query, positiveText, rawTerms, stems, mergedWeights, mergedConcepts);
    }

    private readonly record struct MergedEntry(int Src, int DocId, int Tier, double Score);

    /// <summary>Tests and benchmarks: store statistics in their own parallel pass before the collection (before S15a).</summary>
    internal static bool SeparateStatsPass { get; set; }

    /// <summary>
    /// Store statistics built by the workers of the sources' parallel collection: a worker first expands its own source,
    /// then any source no worker has claimed yet, then waits only for parts other running workers have claimed (a few
    /// microseconds; never for work nobody runs, so it cannot deadlock), and the first to get there finishes the
    /// statistics once. The parts and the finish are those of <see cref="BuildGlobalStats"/>, so the result is the same.
    /// </summary>
    private sealed class StatsJob
    {
        private readonly IncrementalSearchStore? _store;
        private readonly SegmentSearchIndex[] _sources;
        private readonly string _query;
        private readonly HashSet<string>[] _terms;
        private readonly Dictionary<string, int>[] _dfs;
        private readonly int[] _claimed;
        private readonly object _gate = new();
        private int _done;
        private Exception? _failure;
        private GlobalSearchStats? _stats;

        public StatsJob(IncrementalSearchStore store, SegmentSearchIndex[] sources, string query)
        {
            _store = store;
            _sources = sources;
            _query = query;
            _terms = new HashSet<string>[sources.Length];
            _dfs = new Dictionary<string, int>[sources.Length];
            _claimed = new int[sources.Length];
        }

        private StatsJob(GlobalSearchStats stats)
        {
            _sources = [];
            _query = "";
            _terms = [];
            _dfs = [];
            _claimed = [];
            _stats = stats;
        }

        /// <summary>Statistics built beforehand.</summary>
        public static StatsJob Done(GlobalSearchStats stats) => new(stats);

        /// <summary>The statistics; <paramref name="preferred"/> is the caller's own source (expanded first), or -1.</summary>
        public GlobalSearchStats Get(int preferred)
        {
            if (Volatile.Read(ref _stats) is { } ready)
            {
                return ready;
            }

            if ((uint)preferred < (uint)_sources.Length)
            {
                TryRun(preferred);
            }

            for (var i = 0; i < _sources.Length; i++)
            {
                TryRun(i);
            }

            var spin = new SpinWait();
            while (Volatile.Read(ref _done) < _sources.Length)
            {
                spin.SpinOnce(sleep1Threshold: -1);
            }

            lock (_gate)
            {
                if (_failure is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(_failure);
                }

                if (_stats is null)
                {
                    Volatile.Write(ref _stats, _store!.FinishGlobalStats(_sources, _terms, _dfs, _query));
                }

                return _stats!;
            }
        }

        private void TryRun(int i)
        {
            if (Interlocked.CompareExchange(ref _claimed[i], 1, 0) != 0)
            {
                return;
            }

            try
            {
                ExpandForStats(_sources[i], _query, out _terms[i], out _dfs[i]);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref _failure, ex, null);
            }
            finally
            {
                Interlocked.Increment(ref _done);
            }
        }
    }

    private static Func<string, bool>? LiveMask(int segmentId, Dictionary<string, int> tombstones)
    {
        foreach (var t in tombstones.Values)
        {
            if (t >= segmentId)
            {
                return id => !(tombstones.TryGetValue(id, out var tt) && tt >= segmentId);
            }
        }

        return null;
    }

    /// <summary>
    /// Search over several sources (segments and the write buffer) whose scores must be comparable: every source finds
    /// its candidates under the store's global statistics (and, for hybrid, its semantic hits), then the candidates are
    /// merged, fused once when hybrid, and only the documents that are shown are decoded. Sources prune against one
    /// shared k-th best score. Gives what a single segment holding the same documents gives.
    /// </summary>
    private SearchResult SearchMerged(
        string query,
        int top,
        Func<SearchDocument, bool>? filter,
        SearchScope? scope,
        SegmentEntry[] segments,
        SegmentSearchIndex? bufferIndex,
        Dictionary<string, int> tombstones,
        StatsJob stats,
        int liveCount,
        Stopwatch sw)
    {
        var parsed = QueryMemo.Parse(query, _options.ParseOperators);
        var n = segments.Length + (bufferIndex is not null ? 1 : 0);
        var sources = new SegmentSearchIndex[n];
        var masks = new Func<string, bool>?[n];
        var tombVersion = _tombVersion;
        for (var i = 0; i < segments.Length; i++)
        {
            sources[i] = segments[i].Index;
            masks[i] = LiveMask(segments[i].Id, tombstones);
        }

        if (bufferIndex is not null)
        {
            sources[n - 1] = bufferIndex;
        }

        var hybrid = !string.IsNullOrWhiteSpace(parsed.PositiveText) && sources.All(static s => s.CanSearchHybrid);
        var scoreFusion = _options.Fusion != HybridFusion.Rrf;
        var candidateLimit = Math.Max(top * (scoreFusion ? Math.Max(1, _options.FusionDepthFactor) : 8), 64);
        var perSegTop = Math.Max(top * 4, 32);
        var mode = hybrid ? PartialMode.GlobalHybrid : PartialMode.GlobalLexical;
        var srcTop = hybrid ? top : perSegTop;
        // Lexical: sources keep perSegTop candidates (the wider list read when duplicates leave too few shown) but
        // prune against the k-th best of the shown count; documents left out that way trigger the exact fallback below.
        var shownCount = _options.Reranker is not null ? Math.Max(top * 3, 24) : top;
        var shared = new SharedTopK(hybrid ? candidateLimit : (LegacyPerSegTopBound ? perSegTop : shownCount));
        var shownTop = hybrid || LegacyPerSegTopBound ? 0 : top;

        var wantFacets = scope is { Facets.Count: > 0 };
        var sinks = new FacetAccumulator?[n];
        var ps = new SourcePartial[n];
        var forceExhaustive = false;
        void Collect(int i)
        {
            var globalStats = stats.Get(i);
            sinks[i] = wantFacets ? new FacetAccumulator(scope!.Facets) : null;
            ps[i] = sources[i].CollectPartialCore(query, srcTop, filter, globalStats, scope, sinks[i], masks[i], forceExhaustive, mode, shared, tombVersion, shownTop);
        }

        var sequential = RunSequential(n, liveCount, parsed);
        var tCollect = QueryProfiler.Start();
        ForEachSource(n, sequential, Collect);
        if (ps.Any(static p => p.Ranked) && !ps.All(static p => p.Ranked))
        {
            // The ranked fusion needs every source ranked: redo the whole collection the exhaustive way.
            foreach (var p in ps) p.ReleaseDense();
            forceExhaustive = true;
            ForEachSource(n, sequential, Collect);
        }

        QueryProfiler.Stop(QueryProfiler.StoreCollect, tCollect);
        var tMerge = QueryProfiler.Start();

        var facetTotal = wantFacets ? new FacetAccumulator(scope!.Facets) : null;
        foreach (var s in sinks)
        {
            if (s is not null) facetTotal!.Merge(s);
        }

        var rerankCap = _options.Reranker is not null ? Math.Max(top * 3, 24) : top;
        var matched = new HashSet<string>?[n];
        List<SearchHit> shown;
        if (hybrid)
        {
            var fused = FuseMerged(ps, sources, top, candidateLimit, scoreFusion, out var rankedTruncated, out var rankedAtMost);
            SortMerged(fused, sources);
            shown = ConsumeMerged(fused, sources, ps, matched, rerankCap, double.NaN, rankedTruncated ? rankedAtMost : double.NaN, out var rankedFallback);
            if (rankedFallback)
            {
                // A plain match outside the ranked candidates could rank among the shown ones: the full lists decide.
                RankedRrf.CountFallback();
                forceExhaustive = true;
                ForEachSource(n, sequential, Collect);
                matched = new HashSet<string>?[n];
                fused = FuseMerged(ps, sources, top, candidateLimit, scoreFusion, out _, out _);
                SortMerged(fused, sources);
                shown = ConsumeMerged(fused, sources, ps, matched, rerankCap, double.NaN, double.NaN, out _);
            }
        }
        else
        {
            // Each source's best rerankCap candidates are enough unless duplicates among them leave too few shown;
            // then the wider list (perSegTop each) is used.
            var width = Math.Min(rerankCap, perSegTop);
            while (true)
            {
                var entries = new List<MergedEntry>();
                var below = double.NaN;
                var atMost = double.NaN;
                var cut = false;
                for (var i = 0; i < n; i++)
                {
                    var c = ps[i].Candidates;
                    var take = Math.Min(width, c.Count);
                    cut |= take < c.Count;
                    while (take > 0 && take < c.Count && c[take].Tier == c[take - 1].Tier && c[take].Score == c[take - 1].Score)
                    {
                        take++;
                    }

                    for (var j = 0; j < take; j++)
                    {
                        entries.Add(new MergedEntry(i, c[j].DocId, c[j].Tier, c[j].Score));
                    }

                    if (!double.IsNaN(ps[i].LeftOutBelow)) below = double.IsNaN(below) ? ps[i].LeftOutBelow : Math.Max(below, ps[i].LeftOutBelow);
                    if (!double.IsNaN(ps[i].LeftOutAtMost)) atMost = double.IsNaN(atMost) ? ps[i].LeftOutAtMost : Math.Max(atMost, ps[i].LeftOutAtMost);
                }

                SortMerged(entries, sources);
                shown = ConsumeMerged(entries, sources, ps, matched, rerankCap, below, atMost, out var fallback);
                if (shown.Count < rerankCap && cut && width < perSegTop)
                {
                    width = perSegTop;
                    continue;
                }

                if (!fallback)
                {
                    break;
                }

                // Documents a pruned scan left out could interleave with the ones shown: rescan those sources in full.
                for (var i = 0; i < n; i++)
                {
                    if (!double.IsNaN(ps[i].LeftOutBelow) || !double.IsNaN(ps[i].LeftOutAtMost))
                    {
                        ps[i] = sources[i].CollectPartialCore(query, srcTop, filter, stats.Get(-1), scope, null, masks[i], true, mode, null, tombVersion);
                    }
                }
            }
        }

        QueryProfiler.Stop(QueryProfiler.StoreMerge, tMerge);
        var tFinish = QueryProfiler.Start();
        shown = ApplyRerank(query, shown, top);
        var weak = shown.Count == 0 ||
                   (shown[0].Score < _options.WeakScore && CoverageOf(shown[0].Document, query) < _options.WeakCoverage);
        var analyzed = MergeAnalyses(
            query,
            parsed.PositiveText,
            QueryMemo.Tokens(parsed.PositiveText, _options.Normalize, _options.Analyzer).Select(static t => t.Raw).Distinct(StringComparer.Ordinal).Take(64).ToArray(),
            QueryMemo.Tokens(parsed.PositiveText, _options.Normalize, _options.Analyzer).Select(static t => t.Term).Distinct(StringComparer.Ordinal).Take(64).ToArray(),
            ps.Select(static p => p.Analyzed).ToArray());
        QueryProfiler.Stop(QueryProfiler.StoreFinish, tFinish);
        sw.Stop();
        return new SearchResult(
            query,
            shown,
            weak,
            liveCount,
            Math.Round(sw.Elapsed.TotalMilliseconds, 3),
            analyzed,
            facetTotal?.ToResults(scope!.MaxFacetValues),
            parsed.Warnings is { Count: > 0 } w ? w : null);
    }

    /// <summary>Orders entries by tier, then score, then external document id (the order a single segment shows).</summary>
    private static void SortMerged(List<MergedEntry> entries, SegmentSearchIndex[] sources) =>
        entries.Sort((a, b) =>
        {
            var cmp = b.Tier.CompareTo(a.Tier);
            if (cmp != 0) return cmp;
            cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(sources[a.Src].GetDocumentId(a.DocId), sources[b.Src].GetDocumentId(b.DocId));
        });

    /// <summary>
    /// Decodes entries in order until <paramref name="rerankCap"/> documents are shown, skipping ids already shown and
    /// documents a shown one makes a duplicate. <paramref name="fallback"/> is set when a document the pruned scans left
    /// out (bounds <paramref name="below"/> and <paramref name="atMost"/>) could rank among the ones shown.
    /// </summary>
    private List<SearchHit> ConsumeMerged(
        List<MergedEntry> entries,
        SegmentSearchIndex[] sources,
        SourcePartial[] ps,
        HashSet<string>?[] matched,
        int rerankCap,
        double below,
        double atMost,
        out bool fallback)
    {
        fallback = false;
        var truncated = !double.IsNaN(below) || !double.IsNaN(atMost);
        var shown = new List<SearchHit>(rerankCap);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (truncated && e.Tier == 0 && (e.Score < below || e.Score <= atMost))
            {
                fallback = true;
                return shown;
            }

            var doc = sources[e.Src].GetHitDocument(e.DocId);
            if (!seenIds.Add(doc.Id) || IsDuplicate(shown, doc))
            {
                continue;
            }

            matched[e.Src] ??= ps[e.Src].Weights.Keys.ToHashSet(StringComparer.Ordinal);
            shown.Add(sources[e.Src].MakeHit(doc, e.Score, e.Tier, matched[e.Src]!));
            if (shown.Count >= rerankCap)
            {
                break;
            }
        }

        fallback = truncated && shown.Count < rerankCap;
        return shown;
    }

    /// <summary>
    /// Hybrid fusion over the candidates of every source, as one segment fuses its own: the best lexical candidates of
    /// the store (by score before the proximity bonus) plus every exact-name match, the best semantic hits of the
    /// store, one normalisation (best lexical score, minimum and maximum cosine) for all of them.
    /// </summary>
    private List<MergedEntry> FuseMerged(SourcePartial[] ps, SegmentSearchIndex[] sources, int top, int candidateLimit, bool scoreFusion, out bool truncated, out double atMost)
    {
        static long Key(int src, int docId) => ((long)src << 32) | (uint)docId;

        var plain = new List<(int Src, CandidateDoc C, double Pre)>();
        var lexical = new List<(int Src, CandidateDoc C)>();
        var limited = false;
        for (var i = 0; i < ps.Length; i++)
        {
            limited |= ps[i].HeapLimited;
            foreach (var c in ps[i].Candidates)
            {
                if (ps[i].ExactMap is { } em && em.ContainsKey(c.DocId))
                {
                    lexical.Add((i, c));
                }
                else
                {
                    plain.Add((i, c, ps[i].PreScores is { } pre && pre.TryGetValue(c.DocId, out var v) ? v : c.Score));
                }
            }
        }

        if (limited && plain.Count > candidateLimit)
        {
            plain.Sort(static (a, b) =>
            {
                var cmp = b.Pre.CompareTo(a.Pre);
                if (cmp != 0) return cmp;
                cmp = a.Src.CompareTo(b.Src);
                return cmp != 0 ? cmp : a.C.DocId.CompareTo(b.C.DocId);
            });
            plain.RemoveRange(candidateLimit, plain.Count - candidateLimit);
        }

        foreach (var p in plain) lexical.Add((p.Src, p.C));
        lexical.Sort(static (a, b) =>
        {
            var cmp = b.C.Tier.CompareTo(a.C.Tier);
            if (cmp != 0) return cmp;
            cmp = b.C.Score.CompareTo(a.C.Score);
            if (cmp != 0) return cmp;
            cmp = a.Src.CompareTo(b.Src);
            return cmp != 0 ? cmp : a.C.DocId.CompareTo(b.C.DocId);
        });

        var semLimit = Math.Max(top * 6, 48);
        var sem = new List<(int Src, int DocId, float Cos)>();
        sbyte[]? qVec = null;
        var qScale = 0f;
        for (var i = 0; i < ps.Length; i++)
        {
            foreach (var (docId, cos) in ps[i].Sem) sem.Add((i, docId, cos));
            if (qVec is null && ps[i].QVec is not null)
            {
                qVec = ps[i].QVec;
                qScale = ps[i].QScale;
            }
        }

        sem.Sort(static (a, b) =>
        {
            var cmp = b.Cos.CompareTo(a.Cos);
            if (cmp != 0) return cmp;
            cmp = a.Src.CompareTo(b.Src);
            return cmp != 0 ? cmp : a.DocId.CompareTo(b.DocId);
        });
        if (sem.Count > semLimit)
        {
            sem.RemoveRange(semLimit, sem.Count - semLimit);
        }

        List<FusedDoc> fused;
        truncated = false;
        atMost = double.NaN;
        if (ps.Length > 0 && ps.All(static p => p.Ranked))
        {
            try
            {
                fused = RankedRrf.Fuse(_options, ps, sem, out truncated, out atMost);
            }
            finally
            {
                foreach (var p in ps) p.ReleaseDense();
            }
        }
        else if (scoreFusion)
        {
            if (qVec is null)
            {
                fused = lexical.Select(static l => new FusedDoc(Key(l.Src, l.C.DocId), l.C.Tier, l.C.Score)).ToList();
            }
            else
            {
                var items = new List<FuseItem>(lexical.Count + sem.Count);
                var inLex = new HashSet<long>(lexical.Count);
                foreach (var (src, c) in lexical)
                {
                    inLex.Add(Key(src, c.DocId));
                    items.Add(new FuseItem(Key(src, c.DocId), c.Tier, c.Score, sources[src].CosineOfDoc(c.DocId, qVec, qScale)));
                }

                if (_options.Fusion == HybridFusion.Linear)
                {
                    foreach (var (src, docId, cos) in sem)
                    {
                        if (inLex.Contains(Key(src, docId))) continue;
                        var tier = ps[src].ExactMap is { } em && em.TryGetValue(docId, out var ex) ? ex.Tier : 0;
                        items.Add(new FuseItem(Key(src, docId), tier, 0.0, cos));
                    }
                }

                fused = items.Count == 0
                    ? []
                    : HybridFuser.ByScore(_options, items, lexical.Count);
            }
        }
        else
        {
            fused = HybridFuser.Rrf(
                _options,
                lexical.Select(static l => (Key(l.Src, l.C.DocId), l.C.Tier, l.C.Score)).ToList(),
                sem.Select(static s => (Key(s.Src, s.DocId), s.Cos)).ToList(),
                key =>
                {
                    var src = (int)(key >> 32);
                    var docId = (int)(key & 0xFFFFFFFFL);
                    return ps[src].ExactMap is { } em && em.TryGetValue(docId, out var ex) ? ex : null;
                });
        }

        return fused.Select(static f => new MergedEntry((int)(f.Key >> 32), (int)(f.Key & 0xFFFFFFFFL), f.Tier, f.Score)).ToList();
    }

    private List<SearchHit> ApplyRerank(string query, List<SearchHit> shown, int top)
    {
        if (_options.Reranker is { } reranker && shown.Count > 1)
        {
            var reranked = reranker.Rerank(query, shown.Select(static h => h.Document).ToArray());
            return reranked
                .Where(r => (uint)r.CandidateIndex < (uint)shown.Count)
                .OrderByDescending(static r => r.Score)
                .Take(top)
                .Select(r => shown[r.CandidateIndex])
                .ToList();
        }

        if (shown.Count > top)
        {
            shown.RemoveRange(top, shown.Count - top);
        }

        return shown;
    }

    private List<(SearchHit Hit, double RawScore)> SearchSegment(
        SegmentEntry seg,
        string query,
        int perSegTop,
        Dictionary<string, int> tombstones,
        Func<SearchDocument, bool>? filter,
        GlobalSearchStats? globalStats,
        SearchScope? scope = null,
        FacetAccumulator? facetSink = null)
    {
        var hasMasking = false;
        foreach (var t in tombstones.Values)
        {
            if (t >= seg.Id)
            {
                hasMasking = true;
                break;
            }
        }

        // Tombstones are checked on the id alone (no document decode); the caller's filter still sees whole documents.
        Func<string, bool>? live = null;
        if (hasMasking)
        {
            var segId = seg.Id;
            live = id => !(tombstones.TryGetValue(id, out var t) && t >= segId);
        }

        seg.Index.SearchWithGlobalStatsRaw(query, perSegTop, filter, globalStats, out var rawHits, scope, facetSink, live);
        return rawHits;
    }

    private static bool IsDuplicate(List<SearchHit> shown, SearchDocument cand)
    {
        foreach (var s in shown)
        {
            if (string.Equals(s.Document.Parent, cand.Id, StringComparison.Ordinal) ||
                (cand.Open.Length > 0 && string.Equals(s.Document.Open, cand.Open, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private double CoverageOf(SearchDocument doc, string query)
    {
        var terms = TextAnalyzer.Terms(query, _options.Normalize, _options.Analyzer).Distinct(StringComparer.Ordinal).Take(64).ToArray();
        if (terms.Length == 0)
        {
            return 0;
        }

        var fields = _options.Fields
            ? new[] { doc.Title, doc.IndexedKeys, doc.Body }
            : new[] { doc.Title + "\n" + doc.IndexedKeys + "\n" + doc.Body };
        // The share of query terms the document holds; reading stops once every one was seen.
        var missing = new HashSet<string>(terms, StringComparer.Ordinal);
        foreach (var f in fields)
        {
            if (TextAnalyzer.RemoveTerms(f, _options.Normalize, _options.Analyzer, missing))
            {
                break;
            }
        }

        return (terms.Length - missing.Count) / (double)terms.Length;
    }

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

    /// <summary>1 when <paramref name="id"/> counts as live (in the buffer, or in a segment and not masked), else 0.</summary>
    private int LiveContribution(string id)
    {
        if (_buffer.ContainsKey(id))
        {
            return 1;
        }

        return _docSegment.TryGetValue(id, out var segId) && !(_tombstones.TryGetValue(id, out var t) && t >= segId) ? 1 : 0;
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
        hits.Count == 0 || (hits[0].Score < _options.WeakScore && CoverageOf(hits[0].Document, query) < _options.WeakCoverage);

    public double Coverage(SearchDocument doc, string query) => CoverageOf(doc, query);

    private void CommitManifest()
    {
        var path = Path.Combine(_directory, ManifestFileName);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

        using (var stream = File.Create(temp))
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", ManifestVersion);
            w.WriteNumber("generation", _generation);
            w.WriteNumber("nextSegmentId", _nextSegmentId);
            if (_frozenThroughSegmentId > 0)
            {
                w.WriteNumber("frozenThroughSegmentId", _frozenThroughSegmentId);
            }

            if (_options.Embedder is { } embedder)
            {
                w.WriteString("modelId", embedder.ModelId);
                w.WriteNumber("vectorDim", embedder.Dimensions);
            }
            else
            {
                w.WriteNull("modelId");
                w.WriteNumber("vectorDim", 0);
            }

            w.WriteStartArray("segments");
            foreach (var seg in _segments)
            {
                w.WriteStartObject();
                w.WriteNumber("id", seg.Id);
                w.WriteString("fileName", seg.FileName);
                w.WriteNumber("docCount", seg.DocCount);
                w.WriteString("createdUtc", seg.CreatedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteStartArray("tombstones");
            foreach (var (docId, at) in _tombstones.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                w.WriteStartObject();
                w.WriteString("docId", docId);
                w.WriteNumber("deletedAtSegmentId", at);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        File.Move(temp, path, overwrite: true);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException) { /* superseded file still locked; cleaned on next open */ }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lock.EnterWriteLock();
        try
        {
            foreach (var seg in _segments)
            {
                seg.Index.Dispose();
            }

            _segments.Clear();
            _bufferIndex?.Dispose();
            _bufferIndex = null;
        }
        finally
        {
            _lock.ExitWriteLock();
        }

        _lock.Dispose();
    }
}

/// <summary>Point-in-time statistics for an <see cref="IncrementalSearchStore"/>.</summary>
public sealed record StoreStats(
    int SegmentCount,
    int BufferedCount,
    int TotalLiveDocuments,
    int TombstoneCount,
    long TotalDiskBytes);

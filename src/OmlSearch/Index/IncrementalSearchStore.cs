using System.Text.Json;
using OmlSearch.Models;

namespace OmlSearch.Index;

/// <summary>
/// Thread-safe, crash-safe, multi-segment LSM search store. Immutable OML2 segments are merged with an
/// in-memory write buffer; deletes are masked by tombstones until <see cref="Compact"/> consolidates them.
/// The on-disk <c>manifest.json</c> is committed atomically and is the single source of truth on reopen.
/// </summary>
public sealed partial class IncrementalSearchStore : ISearchEngine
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

    // The document-id to segment map is needed by writes (upsert, delete, merge, compaction) and by the live count
    // when documents are masked. A store that is only searched never builds it: opening a store of millions of
    // documents would otherwise decode every id. True once the map is filled; it is filled in full or not at all.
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
    /// buffer index after a write embeds only new or changed documents. Embedding is deterministic, so the vectors
    /// (and every result) are the same as without it. The wrapped embedder belongs to the caller and is not disposed.
    /// </summary>
    private sealed class CachingEmbedder(Semantic.ITextEmbedder inner) : Semantic.ITextEmbedder
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, float[]> _cache =
            new(StringComparer.Ordinal);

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

        public void EmbedBatch(
            IReadOnlyList<string> texts,
            float[] destinationFlat,
            int maxDegreeOfParallelism = -1) =>
            inner.EmbedBatch(texts, destinationFlat, maxDegreeOfParallelism);

        /// <summary>
        /// Drops everything when the cache outgrew <paramref name="maxEntries"/> (stale texts of replaced documents,
        /// queries).
        /// </summary>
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

    /// <summary>
    /// Maximum number of segments before triggering a size-tiered suffix merge (&lt;= 0 disables auto-merge).
    /// </summary>
    public int MaxSegmentsBeforeMerge { get; set; } = 4;

    /// <summary>
    /// <see cref="AppendDocuments"/> starts a new segment once the documents it holds have this many characters
    /// (title, keys and body together). One segment is built in memory and must stay under about 2 GB; an index is
    /// about 2.4 times the text it indexes with stored text and the typo table (measured on Wikipedia, RESULTS.md S7),
    /// so the default of 300 million characters gives segments of about 0.7 GB. The build peaks at about 0.2 GB plus
    /// 26 bytes of memory per character up to about 65 million characters, then stays near 2 GiB (see
    /// <see cref="BuildMemory"/>), so lower it on a small machine.
    /// </summary>
    public long SegmentSplitChars { get; set; } = DefaultSegmentSplitChars;

    /// <summary>
    /// When true, <see cref="AppendDocuments"/> runs a full compacting collection after each segment it builds, so a
    /// long build of many segments peaks at about one segment's memory, not two. Off by default (a collection costs a
    /// few milliseconds to a second); the CLI turns it on for a split build.
    /// </summary>
    public bool CollectAfterSegment { get; set; }

    /// <summary>The default of <see cref="SegmentSplitChars"/>: 300 million characters.</summary>
    public const long DefaultSegmentSplitChars = 300_000_000;

    /// <summary>
    /// The characters <see cref="AppendDocuments"/> counts for one document against <see cref="SegmentSplitChars"/>.
    /// </summary>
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

            var version = root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Number
                ? v.GetInt32()
                : -1;
            if (version != ManifestVersion)
            {
                throw new InvalidDataException($"Unsupported store manifest version {version}.");
            }

            _generation = root.TryGetProperty("generation", out var g) && g.ValueKind == JsonValueKind.Number
                ? g.GetInt64()
                : 0;
            _nextSegmentId = root.TryGetProperty("nextSegmentId", out var ns) && ns.ValueKind == JsonValueKind.Number
                ? ns.GetInt32()
                : 1;

            var manifestModelId = root.TryGetProperty("modelId", out var mid) && mid.ValueKind == JsonValueKind.String
                ? mid.GetString()
                : null;
            var manifestDim = root.TryGetProperty("vectorDim", out var vd) && vd.ValueKind == JsonValueKind.Number
                ? vd.GetInt32()
                : 0;
            if (_options.Embedder is { } embedder)
            {
                if (manifestDim > 0 && embedder.Dimensions != manifestDim)
                {
                    throw new InvalidOperationException(
                        $"Store vectors use dimension {manifestDim}, but the configured embedder uses {embedder.Dimensions}.");
                }

                if (!string.IsNullOrEmpty(manifestModelId) && !string.IsNullOrEmpty(embedder.ModelId) &&
                    !string.Equals(manifestModelId, embedder.ModelId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Store vectors were built with model '{manifestModelId}', which does not match embedder '{embedder.ModelId}'.");
                }
            }

            if (root.TryGetProperty("segments", out var segs) && segs.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in segs.EnumerateArray())
                {
                    var id = s.GetProperty("id").GetInt32();
                    var fileName = s.GetProperty("fileName").GetString()
                        ?? throw new InvalidDataException("Manifest segment missing fileName.");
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
                    _segments.Add(new SegmentEntry
                    {
                        Id = id,
                        FileName = fileName,
                        Index = index,
                        DocCount = docCount,
                        CreatedUtc = createdUtc
                    });
                }
            }

            _idMapReady = false;
            _frozenThroughSegmentId = root.TryGetProperty("frozenThroughSegmentId", out var fz)
                && fz.ValueKind == JsonValueKind.Number
                    ? fz.GetInt32()
                    : 0;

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

            // Masked documents need the map to be counted. Searches run under a read lock, so it cannot be filled
            // lazily there.
            if (_tombstones.Count > 0)
            {
                EnsureIdMap();
            }
        }
    }

    /// <summary>
    /// Fills the id map from the segments (decodes every document id once). Callers hold the write lock or are
    /// loading.
    /// </summary>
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
            var isSegment = name.StartsWith("seg_", StringComparison.Ordinal)
                && name.EndsWith(".oml2", StringComparison.Ordinal);
            if ((isTmp || isSegment) && !referenced.Contains(name))
            {
                BestEffortFile.Delete(file); // a locked orphan stays for the next open
            }
        }
    }

    private SearchOptions SegmentOptions() => _options with { Reranker = null };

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
                w.WriteString(
                    "createdUtc",
                    seg.CreatedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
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
        BestEffortFile.Delete(path); // a superseded file still locked is cleaned on the next open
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

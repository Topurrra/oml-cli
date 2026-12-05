using System.Diagnostics;
using System.Text;
using System.Text.Json;
using OmlSearch.Models;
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
    private readonly Dictionary<string, int> _docSegment = new(StringComparer.Ordinal);

    private int _nextSegmentId = 1;
    private long _generation;
    private SegmentSearchIndex? _bufferIndex;
    private bool _disposed;

    private IncrementalSearchStore(string directory, SearchOptions options)
    {
        _directory = directory;
        _options = options;
    }

    /// <summary>Number of buffered documents that triggers an automatic segment flush.</summary>
    public int AutoFlushThreshold { get; set; } = 256;

    /// <summary>Maximum number of segments before triggering a size-tiered suffix merge (&lt;= 0 disables auto-merge).</summary>
    public int MaxSegmentsBeforeMerge { get; set; } = 4;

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
                    for (var d = 0; d < index.Count; d++)
                    {
                        _docSegment[index.GetDocumentId(d)] = id;
                    }
                }
            }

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
                    }
                }
            }

            if (_segments.Count > 0 && _nextSegmentId <= _segments[^1].Id)
            {
                _nextSegmentId = _segments[^1].Id + 1;
            }
        }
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

    private void UpsertCore(SearchDocument doc)
    {
        if (_docSegment.TryGetValue(doc.Id, out var segId))
        {
            _tombstones[doc.Id] = Math.Max(_tombstones.GetValueOrDefault(doc.Id), segId);
        }

        _buffer[doc.Id] = doc;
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
        // Choose a contiguous suffix [splitIdx .. Count - 1] that reduces count <= MaxSegmentsBeforeMerge
        // while also absorbing comparably small adjacent tiers without touching huge base segments unnecessarily.
        var minMergedCount = _segments.Count - MaxSegmentsBeforeMerge + 1;
        var splitIdx = Math.Max(0, _segments.Count - Math.Max(2, minMergedCount));

        long mergedDocs = 0;
        for (var i = splitIdx; i < _segments.Count; i++) mergedDocs += _segments[i].DocCount;

        var smallCeiling = Math.Max(AutoFlushThreshold * 2L, mergedDocs * 2L);
        while (splitIdx > 0 && _segments[splitIdx - 1].DocCount <= smallCeiling)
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
        }

        CommitManifest();

        foreach (var s in toMerge)
        {
            s.Index.Dispose();
            TryDeleteFile(Path.Combine(_directory, s.FileName));
        }
    }

    public void Compact()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _lock.EnterWriteLock();
        try
        {
            var live = GatherLiveDocs();
            var entry = BuildAndOpenSegment(live);

            var old = _segments.ToArray();
            _segments.Clear();
            _segments.Add(entry);
            _tombstones.Clear();
            _docSegment.Clear();
            for (var d = 0; d < entry.Index.Count; d++)
            {
                _docSegment[entry.Index.GetDocumentId(d)] = entry.Id;
            }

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

    private SegmentEntry BuildAndOpenSegment(List<SearchDocument> docs)
    {
        var id = _nextSegmentId;
        var fileName = $"seg_{id:D6}.oml2";
        var path = Path.Combine(_directory, fileName);

        ParallelSegmentBuilder.BuildToFile(docs, path, _options, null, null);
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
            GlobalSearchStats? globalStats = null;
            if (sourceCount > 1)
            {
                globalStats = BuildGlobalStats(segments, bufferIndex, query);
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

    private GlobalSearchStats BuildGlobalStats(SegmentEntry[] segments, SegmentSearchIndex? bufferIndex, string query)
    {
        var totalDocs = 0;
        double sumTitle = 0, sumKeys = 0, sumBody = 0;
        var candidateTerms = new HashSet<string>(StringComparer.Ordinal);

        foreach (var seg in segments)
        {
            var c = seg.Index.Count;
            totalDocs += c;
            sumTitle += c * seg.Index.AvgLenTitle;
            sumKeys += c * seg.Index.AvgLenKeys;
            sumBody += c * seg.Index.AvgLenBody;
            seg.Index.CollectQueryTerms(query, candidateTerms);
        }

        if (bufferIndex is not null)
        {
            var c = bufferIndex.Count;
            totalDocs += c;
            sumTitle += c * bufferIndex.AvgLenTitle;
            sumKeys += c * bufferIndex.AvgLenKeys;
            sumBody += c * bufferIndex.AvgLenBody;
            bufferIndex.CollectQueryTerms(query, candidateTerms);
        }

        var denom = Math.Max(1, totalDocs);
        var avgT = Math.Max(1.0, sumTitle / denom);
        var avgK = Math.Max(1.0, sumKeys / denom);
        var avgB = Math.Max(1.0, sumBody / denom);

        var globalDf = new Dictionary<string, int>(candidateTerms.Count, StringComparer.Ordinal);
        foreach (var term in candidateTerms)
        {
            var df = 0;
            foreach (var seg in segments) df += seg.Index.GetTermDf(term);
            if (bufferIndex is not null) df += bufferIndex.GetTermDf(term);
            globalDf[term] = df;
        }

        return new GlobalSearchStats(totalDocs, avgT, avgK, avgB, globalDf);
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

        var mergedWeights = new Dictionary<string, double>(StringComparer.Ordinal);
        var mergedConcepts = new List<string>();
        var conceptSeen = new HashSet<string>(StringComparer.Ordinal);

        void MergeFrom(AnalyzedQuery a)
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

        foreach (var seg in segments)
        {
            MergeFrom(seg.Index.AnalyzeQueryInternal(query, globalStats));
        }

        if (bufferIndex is not null)
        {
            MergeFrom(bufferIndex.AnalyzeQueryInternal(query, globalStats));
        }

        return new AnalyzedQuery(query, parsed.PositiveText, rawTerms, stems, mergedWeights, mergedConcepts);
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

        Func<SearchDocument, bool>? segFilter;
        if (!hasMasking)
        {
            segFilter = filter;
        }
        else
        {
            var segId = seg.Id;
            segFilter = doc =>
                !(tombstones.TryGetValue(doc.Id, out var t) && t >= segId) &&
                (filter is null || filter(doc));
        }

        seg.Index.SearchWithGlobalStatsRaw(query, perSegTop, segFilter, globalStats, out var rawHits, scope, facetSink);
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
        var docTerms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in fields)
        {
            foreach (var t in TextAnalyzer.Terms(f, _options.Normalize, _options.Analyzer))
            {
                docTerms.Add(t);
            }
        }

        return terms.Count(docTerms.Contains) / (double)terms.Length;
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
            var index = SegmentSearchIndex.Build(docs, SegmentOptions());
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

    private int CountLiveCore()
    {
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
                w.WriteString("createdUtc", seg.CreatedUtc.ToString("O"));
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
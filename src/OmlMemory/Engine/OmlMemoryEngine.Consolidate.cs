using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using OmlMemory.Compression;
using OmlMemory.Extraction;
using OmlMemory.Graph;
using OmlMemory.Models;
using OmlMemory.Security;
using OmlMemory.Storage;
using OmlSearch.Models;
using OmlSearch.Text;

namespace OmlMemory.Engine;

public sealed partial class OmlMemoryEngine
{
    public ConsolidationResult Consolidate(ConsolidationOptions? options = null, IMemorySummarizer? summarizer = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        options ??= new ConsolidationOptions();

        return _wal.WithLock(() =>
        {
            _rwLock.EnterWriteLock();
            try
            {
                var sealOk = BeginOwnWrite();
                var seqBefore = _nextExpectedSeq;
                EnsureAllRecordsLoaded();
                var now = DateTime.UtcNow;
                var candidates = _liveBySeq.Values
                    .Where(r => IsLiveAt(r, now) &&
                                (options.IncludeLogs || r.Kind != MemoryKinds.Log))
                    .OrderBy(static r => r.Seq)
                    .ToList();

                var clusters = new List<List<MemoryRecord>>();
                foreach (var group in candidates.GroupBy(static r => (Scope: r.Scope.ToLowerInvariant(), r.Kind)))
                {
                    var thresh = group.Key.Kind is MemoryKinds.Trap or MemoryKinds.Decision
                        ? Math.Max(0.85, options.SimilarityThreshold)
                        : options.SimilarityThreshold;

                    var items = group.ToList();
                    var terms = items
                        .Select(r => TextAnalyzer.Terms(r.Text).ToHashSet(StringComparer.Ordinal))
                        .ToArray();
                    var assigned = new bool[items.Count];

                    for (var i = 0; i < items.Count; i++)
                    {
                        if (assigned[i] || terms[i].Count < 2) continue;
                        var cluster = new List<MemoryRecord> { items[i] };

                        for (var j = i + 1; j < items.Count; j++)
                        {
                            if (assigned[j]) continue;
                            if (!_options.ContradictionDetector.WindowsOverlap(
                                    items[i].ValidFrom,
                                    items[i].ValidUntil,
                                    items[j].ValidFrom,
                                    items[j].ValidUntil))
                                continue;
                            if (MemoryContextCompressor.Jaccard(terms[i], terms[j]) >= thresh)
                            {
                                assigned[j] = true;
                                cluster.Add(items[j]);
                            }
                        }

                        if (cluster.Count >= options.MinClusterSize)
                        {
                            assigned[i] = true;
                            clusters.Add(cluster);
                        }
                    }
                }

                var reported = new List<ConsolidationCluster>(clusters.Count);
                var totalSuperseded = 0;
                var tokensSaved = 0;

                foreach (var cluster in clusters)
                {
                    var scope = cluster[0].Scope;
                    var rawMerged = summarizer?.SummarizeCluster(scope, cluster) ?? ExtractiveMerge(cluster);
                    var cleanMerged = LegacyLogFormat.Sanitize(rawMerged);
                    if (_options.Redactor.FindFirst(cleanMerged) is not null)
                    {
                        continue;
                    }

                    var mergedEntities = cluster
                        .SelectMany(static r => r.Entities)
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                    var mergedTags = cluster.SelectMany(static r => r.Tags).Distinct(StringComparer.Ordinal).ToArray();
                    var mergedWhy = string.Join(
                        "; ",
                        cluster
                            .Select(static r => r.Why)
                            .Where(static w => w.Length > 0)
                            .Distinct(StringComparer.Ordinal));

                    var beforeTokens = cluster.Sum(
                        static r => MemoryContextCompressor.EstimateTokens(r.Text + " " + r.Why));
                    var afterTokens = MemoryContextCompressor.EstimateTokens(cleanMerged + " " + mergedWhy);
                    tokensSaved += Math.Max(0, beforeTokens - afterTokens);

                    var newest = cluster[^1];
                    var canonicalSeq = newest.Seq;

                    if (!options.DryRun)
                    {
                        var nextSeq = _nextExpectedSeq;
                        var canonical = new MemoryRecord
                        {
                            Seq = nextSeq,
                            TimestampUtc = LegacyLogFormat.NowIso(),
                            Kind = newest.Kind,
                            Confidence = cluster.Max(static r => r.Confidence),
                            Supersedes = newest.Seq,
                            Source = "dream",
                            Method = "consolidate",
                            Scope = newest.Scope,
                            ScopeTier = newest.ScopeTier,
                            Entities = mergedEntities,
                            Tags = mergedTags,
                            ValidFrom = newest.ValidFrom,
                            ValidUntil = newest.ValidUntil,
                            Text = cleanMerged,
                            Why = mergedWhy,
                        };

                        (_lastHash, _lastFrameOffset, _prevOfLastHash) = _wal.AppendTracked(canonical, _lastHash);
                        _nextExpectedSeq = canonical.Seq + 1;
                        _snapshotDirty = true;
                        ApplyRecordToState(canonical, updateSearchIndex: true);
                        if (_search is not null) _lastSyncedSeq = canonical.Seq;
                        canonicalSeq = canonical.Seq;
                        totalSuperseded++;

                        for (var ci = 0; ci < cluster.Count - 1; ci++)
                        {
                            var old = cluster[ci];
                            var rSeq = _nextExpectedSeq;
                            var retractRec = new MemoryRecord
                            {
                                Seq = rSeq,
                                TimestampUtc = LegacyLogFormat.NowIso(),
                                Kind = MemoryKinds.Retract,
                                Confidence = 100,
                                Supersedes = old.Seq,
                                Source = "dream",
                                Method = "consolidate",
                                Scope = old.Scope,
                                ScopeTier = old.ScopeTier,
                                Entities = old.Entities,
                                Tags = old.Tags,
                                Text = "consolidated into #" + canonicalSeq,
                                Why = "Merged redundant memories into #" + canonicalSeq,
                            };

                            (_lastHash, _lastFrameOffset, _prevOfLastHash) = _wal.AppendTracked(retractRec, _lastHash);
                            _nextExpectedSeq = retractRec.Seq + 1;
                            _snapshotDirty = true;
                            ApplyRecordToState(retractRec, updateSearchIndex: true);
                            if (_search is not null) _lastSyncedSeq = retractRec.Seq;
                            totalSuperseded++;
                        }
                    }
                    else
                    {
                        totalSuperseded += cluster.Count - 1;
                    }

                    reported.Add(new ConsolidationCluster(
                        canonicalSeq,
                        cluster.Select(static r => r.Seq).ToArray(),
                        scope,
                        cleanMerged));
                }

                if (_nextExpectedSeq != seqBefore)
                {
                    SealOwnWrite(sealOk);
                }

                if (!options.DryRun && reported.Count > 0)
                {
                    if (_search is { } s)
                    {
                        _indexEpoch++;
                        s.Flush();
                        SaveSyncMeta();
                    }

                    SaveSnapshot();
                }

                return new ConsolidationResult(
                    candidates.Count,
                    reported.Count,
                    totalSuperseded,
                    tokensSaved,
                    reported);
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        });
    }

    private static string ExtractiveMerge(IReadOnlyList<MemoryRecord> cluster)
    {
        var newest = cluster[^1];
        var baseText = newest.Text.Trim();
        var seenTerms = TextAnalyzer.Terms(baseText).ToHashSet(StringComparer.Ordinal);
        var extras = new List<string>();

        foreach (var r in cluster)
        {
            if (r.Seq == newest.Seq) continue;
            var novel = TextAnalyzer.Words(r.Text)
                .Where(w => char.IsDigit(w[0]) || w.Any(char.IsUpper))
                .Where(w => !baseText.Contains(w, StringComparison.OrdinalIgnoreCase)
                    && seenTerms.Add(TextAnalyzer.Norm(w)))
                .ToArray();
            if (novel.Length > 0)
            {
                extras.Add(string.Join(", ", novel));
            }
        }

        return extras.Count == 0
            ? baseText
            : $"{baseText} ({string.Join("; ", extras)})";
    }

    private static bool MatchesScopeKind(MemoryRecord rec, string? scope, string? kind) =>
        (scope is null
            || rec.Scope.Length == 0
            || string.Equals(rec.Scope, scope, StringComparison.OrdinalIgnoreCase)) &&
        (kind is null || string.Equals(rec.Kind, kind, StringComparison.OrdinalIgnoreCase));

    private static bool HasTrapIntent(string query)
    {
        foreach (var w in TextAnalyzer.Words(query))
        {
            if (TrapIntentWords.Contains(w)) return true;
        }

        return false;
    }

    /// <summary>
    /// A placeholder written for an unreadable legacy record. It is not live, but a person may acknowledge it
    /// with <see cref="Retract"/> or annotate/replace it with <c>Add(supersedes: seq)</c> (for example the recovered
    /// text).
    /// </summary>
    private static bool IsLegacyTombstone(MemoryRecord r) =>
        string.Equals(r.Method, MemoryWalStore.LegacyTombstoneMethod, StringComparison.Ordinal);

    private static MemoryRecord MaskRecord(MemoryRecord r, IRedactionProvider redactor) => new()
    {
        Seq = r.Seq,
        TimestampUtc = r.TimestampUtc,
        Kind = r.Kind,
        Confidence = r.Confidence,
        Supersedes = r.Supersedes,
        Source = r.Source,
        Method = r.Method,
        Scope = redactor.Mask(r.Scope),
        ScopeTier = r.ScopeTier,
        Entities = r.Entities.Select(redactor.Mask).ToArray(),
        Tags = r.Tags,
        ValidFrom = r.ValidFrom,
        ValidUntil = r.ValidUntil,
        Hash = r.Hash,
        Text = redactor.Mask(r.Text),
        Why = redactor.Mask(r.Why),
        StableId = r.StableId,
    };
}

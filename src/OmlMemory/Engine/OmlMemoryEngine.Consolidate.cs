using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using OmlMemory.Compression;
using OmlMemory.Extraction;
using OmlMemory.Graph;
using OmlMemory.Models;
using OmlMemory.Security;
using OmlMemory.Storage;
using OmlSearch.Models;
using OmlSearch.Semantic;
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
                        // Redact mode keeps the merge with explicit markers; anything unredactable is still skipped.
                        var redacted = _options.SecretMode == SecretMode.Redact ? TryRedactSpans(cleanMerged) : null;
                        if (redacted is null)
                        {
                            continue;
                        }

                        cleanMerged = redacted;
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
                            Evidence = cluster.Select(static cr => cr.Seq).ToArray(),
                            AsOfSeq = nextSeq + cluster.Count - 1,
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

                // Pages-lite (Phase 5): with ScopeSummaries, one canonical summary record per scope with enough live
                // material, superseding the scope's previous summary, inside the same locked transaction.
                var summariesWritten = options.ScopeSummaries && !options.DryRun ? WriteScopeSummaries(options, now)
                    : 0;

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
                    candidates.Count, reported.Count, totalSuperseded, tokensSaved, reported, summariesWritten);
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        });
    }

    /// <summary>
    /// Pages-lite (Phase 5): writes one canonical summary record per scope that holds at least
    /// <see cref="ConsolidationOptions.SummaryMinRecords"/> live records, superseding the scope's previous summary.
    /// The digest is deterministic and extractive: newest live record first, one trimmed sentence each, duplicates
    /// dropped, capped by lines and characters. Each summary carries its source seqs as evidence and is current as
    /// of its own seq, so the recall staleness flag fires as soon as the scope receives anything newer.
    /// </summary>
    private int WriteScopeSummaries(ConsolidationOptions options, DateTime now)
    {
        var byScope = _liveBySeq.Values
            .Where(r => IsLiveAt(r, now) &&
                        r.Kind != MemoryKinds.Summary &&
                        r.Kind != MemoryKinds.Retract &&
                        (options.IncludeLogs || r.Kind != MemoryKinds.Log))
            .GroupBy(r => r.Scope, StringComparer.OrdinalIgnoreCase)
            .OrderBy(static g => g.Key, StringComparer.Ordinal)
            .ToList();

        var written = 0;
        foreach (var group in byScope)
        {
            var live = group.OrderByDescending(static r => r.Seq).ToList();
            if (live.Count < options.SummaryMinRecords) continue;

            var text = BuildScopeSummaryText(live, options);
            if (text.Length == 0) continue;
            if (_options.Redactor.FindFirst(text) is not null)
            {
                var redacted = _options.SecretMode == SecretMode.Redact ? TryRedactSpans(text) : null;
                if (redacted is null) continue;
                text = redacted;
            }

            var previous = _liveBySeq.Values.FirstOrDefault(r =>
                r.Kind == MemoryKinds.Summary &&
                string.Equals(r.Scope, group.Key, StringComparison.OrdinalIgnoreCase));

            var nextSeq = _nextExpectedSeq;
            var summary = new MemoryRecord
            {
                Seq = nextSeq,
                TimestampUtc = LegacyLogFormat.NowIso(),
                Kind = MemoryKinds.Summary,
                Confidence = 70,
                Supersedes = previous?.Seq ?? -1,
                Source = "dream",
                Method = "summarize",
                Scope = group.Key,
                ScopeTier = live[0].ScopeTier,
                Entities = live.SelectMany(static r => r.Entities).Distinct(StringComparer.Ordinal).Take(32).ToArray(),
                Text = text,
                Why = "Scope summary of " + live.Count.ToString(CultureInfo.InvariantCulture) + " live records",
                Evidence = live.Select(static r => r.Seq).ToArray(),
                AsOfSeq = nextSeq,
            };

            (_lastHash, _lastFrameOffset, _prevOfLastHash) = _wal.AppendTracked(summary, _lastHash);
            _nextExpectedSeq = summary.Seq + 1;
            _snapshotDirty = true;
            ApplyRecordToState(summary, updateSearchIndex: true);
            if (_search is not null) _lastSyncedSeq = summary.Seq;
            written++;
        }

        return written;
    }

    private static string BuildScopeSummaryText(List<MemoryRecord> newestFirst, ConsolidationOptions options)
    {
        var lines = new List<string>(Math.Min(newestFirst.Count, options.SummaryMaxLines));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in newestFirst)
        {
            var line = FirstSummaryLine(r.Text);
            if (line.Length == 0 || !seen.Add(NormText(line))) continue;
            lines.Add(line);
            if (lines.Count >= options.SummaryMaxLines) break;
        }

        if (lines.Count == 0) return "";
        var text = string.Join("; ", lines);
        return text.Length <= options.SummaryMaxChars
            ? text
            : string.Concat(text.AsSpan(0, options.SummaryMaxChars).TrimEnd(), " …");
    }

    private static string FirstSummaryLine(string text)
    {
        var trimmed = text.Trim();
        var end = trimmed.IndexOfAny(['.', '!', '?', ';', '\n']);
        var line = (end >= 0 ? trimmed[..end] : trimmed).Trim();
        return line.Length > 160 ? string.Concat(line.AsSpan(0, 160).TrimEnd(), "…") : line;
    }

    /// <summary>
    /// Pages-lite (Phase 5): the canonical summary record of each scope that has one, newest first, with its
    /// staleness flag. A null scope lists every page (and loads the whole store when it was snapshot-lazy).
    /// </summary>
    public IReadOnlyList<MemoryPage> Pages(string? scope = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _rwLock.EnterReadLock();
        try
        {
            if (_lazyFromSnap)
            {
                if (scope is { Length: > 0 }) EnsureScopeHydrated(scope);
                else EnsureAllRecordsLoaded();
            }

            var pages = new List<MemoryPage>();
            foreach (var r in _liveBySeq.Values)
            {
                if (r.Kind != MemoryKinds.Summary) continue;
                if (scope is { Length: > 0 }
                    && !string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)) continue;
                pages.Add(new MemoryPage(r.Scope, MaskRecord(r, _options.Redactor), IsStaleConsolidated(r)));
            }

            return pages
                .OrderByDescending(static p => p.Summary.Seq)
                .ToList();
        }
        finally
        {
            _rwLock.ExitReadLock();
        }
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
        Evidence = r.Evidence,
        AsOfSeq = r.AsOfSeq,
    };
    /// <summary>
    /// A consolidated record (one with an <see cref="MemoryRecord.AsOfSeq"/>) is stale when its scope+kind group
    /// received any record after the consolidation transaction: the merge no longer covers everything the store
    /// knows about that group. O(1) from the group high-water mark; conservative (not stale) while a lazy snapshot
    /// has not hydrated the record's scope.
    /// </summary>
    private bool IsStaleConsolidated(MemoryRecord r)
    {
        if (r.AsOfSeq < 0) return false;
        var scope = r.Scope.ToLowerInvariant();
        return r.Kind == MemoryKinds.Summary
            ? _maxSeqByScope.TryGetValue(scope, out var scopeMax) && scopeMax > r.AsOfSeq
            : _maxSeqByScopeKind.TryGetValue((scope, r.Kind), out var groupMax) && groupMax > r.AsOfSeq;
    }

    /// <summary>
    /// Replaces every secret span with an explicit <c>[REDACTED:kind]</c> marker and re-scans the result; null when
    /// the text is unscannable (a scan timeout marks the whole text) or a residue survives, so the caller can keep
    /// failing closed. Overlapping findings keep the first span, like the read-side mask.
    /// </summary>
    private string? TryRedactSpans(string value)
    {
        var findings = _options.Redactor.Scan(value);
        if (findings.Count == 0) return value;

        var sb = new StringBuilder(value.Length + 32);
        var pos = 0;
        foreach (var f in findings.OrderBy(static f => f.Start).ThenBy(static f => f.End))
        {
            if (f.Start < pos || f.Start >= f.End || f.End > value.Length) continue;
            sb.Append(value, pos, f.Start - pos).Append("[REDACTED:").Append(f.Kind).Append(']');
            pos = f.End;
        }

        sb.Append(value, pos, value.Length - pos);
        var redacted = sb.ToString();
        return _options.Redactor.FindFirst(redacted) is null ? redacted : null;
    }

    /// <summary>Cheap character scan: does the query hold a token shaped like a folded entity alias (an inner '_' or
    /// '-' between letters, or a lower-to-upper case boundary)? Only consulted when EntityAliases is on, so the graph
    /// gate keeps skipping traversal with zero overhead otherwise.</summary>
    private static bool QueryMayHoldEntityAlias(string query)
    {
        for (var i = 1; i + 1 < query.Length; i++)
        {
            var c = query[i];
            if ((c is '_' or '-') && char.IsLetter(query[i - 1]) && char.IsLetter(query[i + 1])) return true;
            if (char.IsUpper(c) && char.IsLower(query[i - 1])) return true;
        }

        return false;
    }

    /// <summary><see cref="TryRedactSpans"/> as a fail-closed write guard: throws the usual refusal when redaction
    /// cannot clear the value.</summary>
    private string RedactSpans(string field, string value) =>
        TryRedactSpans(value) ?? throw new MemoryException(
            $"The {field} holds what looks like a secret that cannot be redacted cleanly. Memory refuses storing " +
                "secrets.",
            2,
            "Write the environment variable name instead (e.g. 'API token is read from SERVICE_API_TOKEN').");

    /// <summary>Redact mode for short structural fields (entities, tags): a secret-bearing entry is dropped whole,
    /// since a marker would break their name form.</summary>
    private string[] DropSecretEntries(string[] entries) =>
        entries.Where(e => _options.Redactor.FindFirst(e) is null).ToArray();
}

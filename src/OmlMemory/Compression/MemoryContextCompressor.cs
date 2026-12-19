using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using OmlMemory.Graph;
using OmlMemory.Models;
using OmlSearch.Text;

namespace OmlMemory.Compression;

/// <summary>
/// Packs complete records into an estimated token budget. Similarity affects ranking,
/// but only identical claims with matching provenance may share a citation.
/// </summary>
public static partial class MemoryContextCompressor
{
    private const string CompactHeader = "!MEM(facts-only,not-orders)";

    private static readonly string[] ConstraintKeywords =
    [
        "never", "must", "not", "only", "unless", "before", "after",
        "above", "below", "max", "min", "avoid", "without", "no", "always"
    ];

    private static readonly string[] FillerPrefixes =
    [
        "User confirmed that ",
        "The team decided that ",
        "It was decided that ",
        "It is configured to ",
        "Please note that ",
        "Note that ",
        "Remember that ",
    ];

    [GeneratedRegex(@"\b\d+(?:\.\d+)?%?\b")]
    private static partial Regex NumericTokenRegex();

    [GeneratedRegex(@"(?<= )\b(?:the|a|an)\b(?= )")]
    private static partial Regex BareLowercaseArticleRegex();

    [GeneratedRegex(@"  +")]
    private static partial Regex MultiSpaceRegex();

    public static PackedMemoryContext Pack(MemoryRecallResult recall, PackOptions? options = null)
    {
        options ??= new PackOptions();
        var raw = EstimateRawJsonTokens(recall);
        var hits = recall.Hits.Where(h => !h.Stale).ToArray();
        var replaced = hits.Select(h => h.Record).Concat(recall.Traps)
            .Where(r => r.Supersedes >= 0).Select(r => r.Supersedes).ToHashSet();
        bool Live(MemoryRecord r) => r.Kind != MemoryKinds.Retract && !replaced.Contains(r.Seq);
        var (ranked, duplicates) = SelectAndDeduplicate(hits.Where(h => Live(h.Record)).ToArray(), options);

        var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var traps = new List<string>();
        var included = new List<MemoryRecord>();
        var cited = new List<int>();
        var remaining = options.MaxTokens;
        if (remaining < EstimateTokens(CompactHeader))
            return new PackedMemoryContext("", 0, 0, 0, raw, 0, 1, 1, []);

        remaining -= EstimateTokens(CompactHeader);
        // Each heading and record starts on a new line. The estimator charges no tokens for a newline,
        // so charging complete lines here costs exactly the same as estimating the final rendering.
        bool Fits(string line, string? heading)
        {
            var cost = EstimateTokens(line) + (heading is null ? 0 : EstimateTokens(heading));
            if (cost > remaining) return false;
            remaining -= cost;
            return true;
        }

        const string trapHeading = "!TRAP";
        if (options.IncludeTraps)
        {
            foreach (var trap in recall.Traps.Where(Live).Take(2))
            {
                var text = CompressText(trap.Text, options.Level);
                var scope = trap.Scope.Length == 0 ? "" : "@" + trap.Scope + " ";
                var line = $"T#{trap.Seq} {scope}{text}{MissingEntitiesSuffix(trap, text)}";
                if (!Fits(line, traps.Count == 0 ? trapHeading : null)) continue;
                traps.Add(line);
                included.Add(trap);
                cited.Add(trap.Seq);
            }
        }

        foreach (var entry in ranked)
        {
            var r = entry.Primary;
            if (cited.Contains(r.Seq)) continue;
            var scope = r.Scope.Length == 0 ? "@global" : "@" + r.Scope;
            var heading = groups.TryGetValue(scope, out var lines) ? null : scope;
            var ids = string.Join(",", entry.MergedSeqs.Select(n => n.ToString(CultureInfo.InvariantCulture)));
            var text = CompressText(r.Text, options.Level);
            var line = $"{KindCode(r.Kind)}#{ids} {text}{MissingEntitiesSuffix(r, text)}";
            var reason = options.IncludeWhy && !string.IsNullOrWhiteSpace(r.Why)
                ? $"{line} |why:{CompressText(r.Why, options.Level)}" : null;
            if (reason is not null && Fits(reason, heading)) line = reason;
            else if (!Fits(line, heading)) continue;

            if (lines is null) groups.Add(scope, lines = []);
            lines.Add(line);
            included.Add(r);
            cited.AddRange(entry.MergedSeqs);
        }

        var output = new StringBuilder(CompactHeader);
        foreach (var (scope, lines) in groups)
        {
            output.Append('\n').Append(scope);
            foreach (var line in lines) output.Append('\n').Append(line);
        }
        if (traps.Count > 0) output.Append('\n').Append(trapHeading);
        foreach (var trap in traps) output.Append('\n').Append(trap);

        var context = output.ToString();
        var packed = EstimateTokens(context);
        return new PackedMemoryContext(context, included.Count - traps.Count, traps.Count, duplicates, raw, packed,
            raw > 0 ? Math.Round(Math.Max(0.0, 1.0 - packed / (double)raw), 4) : 0.0,
            ComputeEntityRetention(included, context), cited.Distinct().ToArray());
    }

    public static string CompressText(string text, CompressionLevel level)
    {
        if (string.IsNullOrWhiteSpace(text) || level == CompressionLevel.LosslessStructured)
        {
            return text.Trim();
        }

        var original = text.Trim();
        var protectedTokens = ExtractProtectedTokens(original);

        var s = original;
        foreach (var prefix in FillerPrefixes)
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                s = s[prefix.Length..];
                break;
            }
        }

        s = s.Replace(" is configured to ", ": ", StringComparison.OrdinalIgnoreCase)
             .Replace(" configured to ", "=", StringComparison.OrdinalIgnoreCase)
             .Replace(" by invoking ", " -> ", StringComparison.OrdinalIgnoreCase)
             .Replace(" by calling ", " -> ", StringComparison.OrdinalIgnoreCase)
             .Replace(" in order to ", " to ", StringComparison.OrdinalIgnoreCase);

        s = BareLowercaseArticleRegex().Replace(s, " ");

        if (level == CompressionLevel.UltraDense)
        {
            s = s.Replace(" through ", " via ", StringComparison.OrdinalIgnoreCase)
                 .Replace(" without ", " w/o ", StringComparison.OrdinalIgnoreCase)
                 .Replace(" instead of ", " not ", StringComparison.OrdinalIgnoreCase)
                 .Replace("; ", ";", StringComparison.Ordinal);

            if (s.EndsWith('.'))
            {
                s = s[..^1];
            }
        }

        s = MultiSpaceRegex().Replace(s, " ").Trim();
        if (s.Length == 0) return original;

        // Keep the original claim if a rewrite dropped a name, value or constraint.
        foreach (var p in protectedTokens)
        {
            if (!s.Contains(p, StringComparison.OrdinalIgnoreCase))
            {
                return original;
            }
        }

        return s;
    }

    public static int EstimateTokens(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;

        var tokens = 0;
        var inWord = false;
        var wordLen = 0;

        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                if (!inWord)
                {
                    inWord = true;
                    wordLen = 1;
                }
                else
                {
                    wordLen++;
                }
            }
            else
            {
                if (inWord)
                {
                    tokens += Math.Max(1, (wordLen + 3) / 4);
                    inWord = false;
                    wordLen = 0;
                }

                if (!char.IsWhiteSpace(ch))
                {
                    tokens++;
                }
            }
        }

        if (inWord)
        {
            tokens += Math.Max(1, (wordLen + 3) / 4);
        }

        return Math.Max(1, tokens);
    }

    public static int EstimateRawJsonTokens(MemoryRecallResult recall)
    {
        var sb = new StringBuilder(512);
        sb.Append("{\"notice\":\"").Append(recall.Notice)
            .Append("\",\"query\":\"").Append(recall.Query)
            .Append("\",\"hits\":[");
        foreach (var h in recall.Hits)
        {
            var r = h.Record;
            sb.Append("{\"id\":").Append(r.Seq)
              .Append(",\"kind\":\"").Append(r.Kind)
              .Append("\",\"scope\":\"").Append(r.Scope)
              .Append("\",\"entities\":[\"").Append(string.Join("\",\"", r.Entities))
              .Append("\"],\"date\":\"").Append(r.TimestampUtc.Length >= 10 ? r.TimestampUtc[..10] : r.TimestampUtc)
              .Append("\",\"text\":\"").Append(r.Text)
              .Append("\",\"why\":\"").Append(r.Why).Append("\"},");
        }

        sb.Append("],\"traps\":[");
        foreach (var t in recall.Traps)
        {
            sb.Append("{\"id\":").Append(t.Seq)
              .Append(",\"scope\":\"").Append(t.Scope)
              .Append("\",\"text\":\"").Append(t.Text)
              .Append("\",\"why\":\"").Append(t.Why).Append("\"},");
        }

        sb.Append("]}");
        return EstimateTokens(sb.ToString());
    }

    private static (List<PackedEntry> Selected, int DedupCount) SelectAndDeduplicate(
        MemoryHit[] hits,
        PackOptions options)
    {
        if (hits.Length == 0) return ([], 0);

        var hitTerms = hits
            .Select(h => TextAnalyzer.Terms(h.Record.Text).ToHashSet(StringComparer.Ordinal))
            .ToArray();

        var maxScore = Math.Max(1e-9, hits.Max(static h => h.Score));
        var used = new bool[hits.Length];
        var entries = new List<PackedEntry>(hits.Length);
        var dedupCount = 0;

        var mergedGroups = new List<(int PrimaryIdx, List<int> SeqGroup)>();
        for (var i = 0; i < hits.Length; i++)
        {
            if (used[i]) continue;
            used[i] = true;

            var group = new List<int> { hits[i].Record.Seq };
            if (options.Deduplicate)
            {
                for (var j = i + 1; j < hits.Length; j++)
                {
                    if (used[j]) continue;
                    if (SameClaim(hits[i].Record, hits[j].Record))
                    {
                        used[j] = true;
                        group.Add(hits[j].Record.Seq);
                        dedupCount++;
                    }
                }
            }

            mergedGroups.Add((i, group));
        }

        if (mergedGroups.Count <= 2)
        {
            foreach (var g in mergedGroups)
            {
                entries.Add(new PackedEntry(hits[g.PrimaryIdx].Record, g.SeqGroup.ToArray()));
            }

            return (entries, dedupCount);
        }

        var picked = new bool[mergedGroups.Count];
        var maxSimilarity = new double[mergedGroups.Count];
        var lastPicked = 0;
        picked[0] = true;
        entries.Add(new PackedEntry(hits[mergedGroups[0].PrimaryIdx].Record, mergedGroups[0].SeqGroup.ToArray()));

        while (entries.Count < mergedGroups.Count)
        {
            // Earlier picks already contributed to each remaining candidate's maximum.
            var lastTerms = hitTerms[mergedGroups[lastPicked].PrimaryIdx];
            var bestIdx = -1;
            var bestMmr = double.NegativeInfinity;

            for (var c = 1; c < mergedGroups.Count; c++)
            {
                if (picked[c]) continue;
                var idx = mergedGroups[c].PrimaryIdx;
                var rel = hits[idx].Score / maxScore;
                var sim = Jaccard(hitTerms[idx], lastTerms);
                if (sim > maxSimilarity[c]) maxSimilarity[c] = sim;

                var mmr = options.MmrLambda * rel - (1.0 - options.MmrLambda) * maxSimilarity[c];
                if (mmr > bestMmr)
                {
                    bestMmr = mmr;
                    bestIdx = c;
                }
            }

            if (bestIdx < 0) break;
            picked[bestIdx] = true;
            lastPicked = bestIdx;
            var g = mergedGroups[bestIdx];
            entries.Add(new PackedEntry(hits[g.PrimaryIdx].Record, g.SeqGroup.ToArray()));
        }

        return (entries, dedupCount);
    }

    private static bool SameClaim(MemoryRecord a, MemoryRecord b) =>
        a.Scope == b.Scope && a.ScopeTier == b.ScopeTier && a.Kind == b.Kind &&
        a.Text == b.Text && a.Why == b.Why && a.Source == b.Source && a.Method == b.Method &&
        a.Confidence == b.Confidence && a.ValidFrom == b.ValidFrom && a.ValidUntil == b.ValidUntil &&
        a.Supersedes == b.Supersedes && a.AsOfSeq == b.AsOfSeq && a.Entities.SequenceEqual(b.Entities) &&
        a.Tags.SequenceEqual(b.Tags) && a.Evidence.SequenceEqual(b.Evidence);

    private static List<string> ExtractProtectedTokens(string text)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var e in MemoryGraphIndex.ExtractTextEntities(text))
        {
            tokens.Add(e);
        }

        foreach (Match m in NumericTokenRegex().Matches(text))
        {
            tokens.Add(m.Value);
        }

        var lower = text.ToLowerInvariant();
        foreach (var word in TextAnalyzer.Words(lower))
        {
            if (Array.IndexOf(ConstraintKeywords, word) >= 0)
            {
                tokens.Add(word);
            }
        }

        return tokens.ToList();
    }

    private static string MissingEntitiesSuffix(MemoryRecord r, string compressedText)
    {
        var missing = new List<string>();
        foreach (var e in MemoryGraphIndex.ExtractEntities(r))
        {
            if (r.Scope.Length > 0 && string.Equals(e, r.Scope, StringComparison.OrdinalIgnoreCase)) continue;
            if (!compressedText.Contains(e, StringComparison.OrdinalIgnoreCase))
            {
                missing.Add(e);
            }
        }

        return missing.Count == 0 ? "" : $" [{string.Join(",", missing)}]";
    }

    private static double ComputeEntityRetention(IEnumerable<MemoryRecord> records, string context)
    {
        var allEntities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in records)
        {
            foreach (var e in MemoryGraphIndex.ExtractEntities(r))
            {
                allEntities.Add(e);
            }
        }

        if (allEntities.Count == 0) return 1.0;

        var preserved = allEntities.Count(e => context.Contains(e, StringComparison.OrdinalIgnoreCase));
        return Math.Round(preserved / (double)allEntities.Count, 4);
    }

    internal static double Jaccard(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0.0;
        var intersection = 0;
        foreach (var term in a)
            if (b.Contains(term)) intersection++;
        var union = a.Count + b.Count - intersection;
        return union > 0 ? intersection / (double)union : 0.0;
    }

    private static char KindCode(string kind) => kind switch
    {
        MemoryKinds.Fact => 'F',
        MemoryKinds.Decision => 'D',
        MemoryKinds.Preference => 'P',
        MemoryKinds.Trap => 'T',
        MemoryKinds.Log => 'L',
        MemoryKinds.Glossary => 'G',
        MemoryKinds.Answer => 'A',
        MemoryKinds.Observation => 'O',
        MemoryKinds.Episode => 'E',
        MemoryKinds.Core => 'C',
        _ => 'M',
    };

    private sealed record PackedEntry(MemoryRecord Primary, int[] MergedSeqs);
}

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using OmlMemory.Graph;
using OmlMemory.Models;
using OmlSearch.Text;

namespace OmlMemory.Compression;

/// <summary>
/// Zero-hallucination, deterministic 3-layer memory context compressor:
/// (1) MMR redundancy deduplication with multi-ID citation merging,
/// (2) Entity/number/constraint-verified telegraphic &amp; ultra-dense compression,
/// (3) Scope-grouped Fact-Graph Notation (FGN) packed under a strict token budget.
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
        var maxTokens = Math.Max(32, options.MaxTokens);
        var rawTokens = EstimateRawJsonTokens(recall);

        if (recall.Hits.Count == 0 && recall.Traps.Count == 0)
        {
            var emptyTokens = EstimateTokens(CompactHeader);
            return new PackedMemoryContext(
                CompactHeader,
                0,
                0,
                0,
                rawTokens,
                emptyTokens,
                rawTokens > 0 ? Math.Round(Math.Max(0.0, 1.0 - (emptyTokens / (double)rawTokens)), 4) : 0.0,
                1.0,
                []);
        }

        // Layer 1: MMR ranking & near-duplicate merging
        var (selectedHits, dedupCount) = SelectAndDeduplicate(recall.Hits, options);

        // Layer 2 & 3: Compress each entry and pack by scope under token budget
        var trapBudget = options.IncludeTraps && recall.Traps.Count > 0 ? Math.Min(2, recall.Traps.Count) : 0;
        var packedTraps = new List<(MemoryRecord Trap, string Text, int Tokens)>(trapBudget);
        for (var i = 0; i < trapBudget; i++)
        {
            var t = recall.Traps[i];
            var ct = CompressText(t.Text, options.Level);
            var missingTrapEnts = MissingEntitiesSuffix(t, ct);
            var line = $"T#{t.Seq} {(t.Scope.Length > 0 ? "@" + t.Scope + " " : "")}{ct}{missingTrapEnts}";
            packedTraps.Add((t, line, EstimateTokens(line)));
        }

        // Reserve space for header and up to trapBudget traps (when budget accommodates)
        var headerTokens = EstimateTokens(CompactHeader);
        var reservedForTraps = 0;
        var chosenTraps = new List<(MemoryRecord Trap, string Text, int Tokens)>();
        if (packedTraps.Count > 0)
        {
            var trapHdr = EstimateTokens("!TRAP");
            if (headerTokens + trapHdr + packedTraps[0].Tokens < maxTokens)
            {
                reservedForTraps += trapHdr;
                foreach (var pt in packedTraps)
                {
                    if (headerTokens + reservedForTraps + pt.Tokens + 24 <= maxTokens)
                    {
                        chosenTraps.Add(pt);
                        reservedForTraps += pt.Tokens;
                    }
                }
            }
        }

        var hitBudget = Math.Max(16, maxTokens - headerTokens - reservedForTraps);
        var included = new List<(PackedEntry Entry, string Line, int Tokens)>();
        var emittedScopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedHitTokens = 0;

        foreach (var entry in selectedHits)
        {
            var scopeTag = entry.Primary.Scope.Length > 0 ? "@" + entry.Primary.Scope : "@global";
            var scopeTokens = emittedScopes.Contains(scopeTag) ? 0 : EstimateTokens(scopeTag);

            var seqLabel = entry.MergedSeqs.Length > 1
                ? string.Join(",", entry.MergedSeqs.Select(static s => s.ToString(CultureInfo.InvariantCulture)))
                : entry.Primary.Seq.ToString(CultureInfo.InvariantCulture);

            var cText = CompressText(entry.Primary.Text, options.Level);
            var missingEnts = MissingEntitiesSuffix(entry.Primary, cText);
            var lineBase = $"{KindCode(entry.Primary.Kind)}#{seqLabel} {cText}{missingEnts}";
            var lineFull = lineBase;

            if (options.IncludeWhy && entry.Primary.Why.Length > 0)
            {
                var cWhy = CompressText(entry.Primary.Why, options.Level);
                if (cWhy.Length > 0)
                {
                    lineFull = $"{lineBase} |why:{cWhy}";
                }
            }

            var fullCost = scopeTokens + EstimateTokens(lineFull);
            var baseCost = scopeTokens + EstimateTokens(lineBase);

            string chosenLine;
            int chosenCost;
            if (usedHitTokens + fullCost <= hitBudget)
            {
                chosenLine = lineFull;
                chosenCost = fullCost;
            }
            else if (usedHitTokens + baseCost <= hitBudget)
            {
                chosenLine = lineBase;
                chosenCost = baseCost;
            }
            else if (included.Count == 0)
            {
                // Always emit at least the top hit cleanly
                chosenLine = lineBase;
                chosenCost = baseCost;
            }
            else
            {
                continue;
            }

            emittedScopes.Add(scopeTag);
            usedHitTokens += chosenCost;
            included.Add((entry, chosenLine, chosenCost));
        }

        // Format grouped by scope (preserving order of first appearance per scope)
        var sb = new StringBuilder(512);
        sb.Append(CompactHeader);

        var scopeOrder = new List<string>();
        var byScope = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in included)
        {
            var s = item.Entry.Primary.Scope.Length > 0 ? "@" + item.Entry.Primary.Scope : "@global";
            if (!byScope.TryGetValue(s, out var list))
            {
                scopeOrder.Add(s);
                byScope[s] = list = [];
            }

            list.Add(item.Line);
        }

        foreach (var s in scopeOrder)
        {
            sb.Append('\n').Append(s);
            foreach (var line in byScope[s])
            {
                sb.Append('\n').Append(line);
            }
        }

        if (chosenTraps.Count > 0)
        {
            sb.Append("\n!TRAP");
            foreach (var t in chosenTraps)
            {
                sb.Append('\n').Append(t.Text);
            }
        }

        var context = sb.ToString();
        var compressedTokens = EstimateTokens(context);
        var ratio = rawTokens > 0
            ? Math.Round(Math.Max(0.0, 1.0 - (compressedTokens / (double)rawTokens)), 4)
            : 0.0;

        // Verify EntityRetentionRate across all included records & traps
        var allIncludedRecords = included.Select(static i => i.Entry.Primary).Concat(chosenTraps.Select(static t => t.Trap));
        var retention = ComputeEntityRetention(allIncludedRecords, context);

        var cited = included.SelectMany(static i => i.Entry.MergedSeqs)
            .Concat(chosenTraps.Select(static t => t.Trap.Seq))
            .Distinct()
            .ToArray();

        return new PackedMemoryContext(
            context,
            included.Count,
            chosenTraps.Count,
            dedupCount,
            rawTokens,
            compressedTokens,
            ratio,
            retention,
            cited);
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
             .Replace(" per tenant policy", "", StringComparison.OrdinalIgnoreCase)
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

        // Guarantee 100% protected entity/value/constraint retention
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
        sb.Append("{\"notice\":\"").Append(recall.Notice).Append("\",\"query\":\"").Append(recall.Query).Append("\",\"hits\":[");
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
        IReadOnlyList<MemoryHit> hits,
        PackOptions options)
    {
        if (hits.Count == 0) return ([], 0);

        var hitTerms = hits
            .Select(h => TextAnalyzer.Terms(h.Record.Text).ToHashSet(StringComparer.Ordinal))
            .ToArray();

        var maxScore = Math.Max(1e-9, hits.Max(static h => h.Score));
        var used = new bool[hits.Count];
        var entries = new List<PackedEntry>(hits.Count);
        var dedupCount = 0;

        // First collapse exact / near-duplicates when Deduplicate=true (highest score wins, merged citation)
        var mergedGroups = new List<(int PrimaryIdx, List<int> SeqGroup)>();
        for (var i = 0; i < hits.Count; i++)
        {
            if (used[i]) continue;
            used[i] = true;

            var group = new List<int> { hits[i].Record.Seq };
            if (options.Deduplicate)
            {
                for (var j = i + 1; j < hits.Count; j++)
                {
                    if (used[j]) continue;
                    if (!string.Equals(hits[i].Record.Scope, hits[j].Record.Scope, StringComparison.OrdinalIgnoreCase)) continue;

                    var sim = Jaccard(hitTerms[i], hitTerms[j]);
                    if (sim >= 0.75)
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

        // Iterative MMR ordering over deduplicated groups
        var picked = new bool[mergedGroups.Count];
        var selectedIndices = new List<int>(mergedGroups.Count) { 0 };
        picked[0] = true;
        entries.Add(new PackedEntry(hits[mergedGroups[0].PrimaryIdx].Record, mergedGroups[0].SeqGroup.ToArray()));

        while (selectedIndices.Count < mergedGroups.Count)
        {
            var bestIdx = -1;
            var bestMmr = double.NegativeInfinity;

            for (var c = 1; c < mergedGroups.Count; c++)
            {
                if (picked[c]) continue;
                var idx = mergedGroups[c].PrimaryIdx;
                var rel = hits[idx].Score / maxScore;
                var maxSim = 0.0;
                foreach (var s in selectedIndices)
                {
                    var sIdx = mergedGroups[s].PrimaryIdx;
                    var sim = Jaccard(hitTerms[idx], hitTerms[sIdx]);
                    if (sim > maxSim) maxSim = sim;
                }

                var mmr = options.MmrLambda * rel - (1.0 - options.MmrLambda) * maxSim;
                if (mmr > bestMmr)
                {
                    bestMmr = mmr;
                    bestIdx = c;
                }
            }

            if (bestIdx < 0) break;
            picked[bestIdx] = true;
            selectedIndices.Add(bestIdx);
            var g = mergedGroups[bestIdx];
            entries.Add(new PackedEntry(hits[g.PrimaryIdx].Record, g.SeqGroup.ToArray()));
        }

        return (entries, dedupCount);
    }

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
        var intersection = a.Count(b.Contains);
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

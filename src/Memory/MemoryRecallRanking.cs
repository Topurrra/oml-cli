using System.Globalization;
using OmlCli.Evolve;
using OmlCli.Shared.Search;

namespace OmlCli.Memory;

static partial class MemoryCommand
{
    static void RankRecall(MemStore store, string query, string? requested, bool adaptive, bool explain,
        List<(MemRecord Record, double Score, int[] Overrides)> hits, List<(MemRecord Record, double Score)> raw,
        int top, ref bool weak, Dictionary<string, object?> result, Dictionary<int, Evidence.Use> use)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim('.', '?', '!', ',', ':', ';', '(', ')', '"', '\'', '`')).ToArray();
        var names = words.ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Exact(MemRecord r) => r.Elements.Any(names.Contains);
        var intent = requested == "auto" ? words.FirstOrDefault()?.ToLowerInvariant() switch
        {
            "why" => "why",
            "when" => "when",
            _ => hits.Any(h => Exact(h.Record)) ? "entity" : "general",
        } : requested ?? "general";
        static HashSet<string> Topic(string text) => SearchText.Terms(text).Where(t => t is not
            ("when" or "why" or "did" or "was" or "the" or "we" or "reason" or "because" or "for"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var topic = Topic(query);
        // A CamelCase element may generate several tokens. They identify the subject, not its event.
        HashSet<string>? qualifiers = null;
        if (intent is "why" or "when" && hits.Any(h => Exact(h.Record)))
        {
            var elements = hits.SelectMany(h => h.Record.Elements).ToHashSet(StringComparer.OrdinalIgnoreCase);
            qualifiers = Topic(string.Join(' ', words.Where(w => !elements.Contains(w))));
        }
        var coverage = new Dictionary<int, double>();
        var signals = new Dictionary<int, string>();
        var missingQualifier = new HashSet<int>();
        foreach (var (r, _, _) in hits)
        {
            var terms = SearchText.Terms(string.Join(' ', new[] { r.Text, r.Why }.Concat(r.Elements).Concat(r.Tags)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var share = topic.Count == 0 ? 0 : topic.Count(terms.Contains) / (double)topic.Count;
            coverage[r.Seq] = share;
            if (qualifiers is { Count: > 0 } && !terms.Overlaps(qualifiers))
            {
                missingQualifier.Add(r.Seq);
                continue;
            }
            // A date or a decision alone cannot promote an unrelated graph neighbor.
            if (intent != "entity" && share <= 0.5) continue;
            var signal = intent switch
            {
                "why" when r.Kind == "decision" && r.Why.Length > 0 => "decisionWithReason",
                "when" when HasEventDate(r.Text) => "datedText",
                "entity" when Exact(r) => "exactElement",
                _ => null,
            };
            if (signal is not null) signals[r.Seq] = signal;
        }
        if (requested is not null)
        {
            result["intent"] = intent;
            if (signals.Count == 0 && intent != "general") result["fallback"] = true;
        }
        var factors = adaptive && !weak && intent == "general" && hits.Any(h => MemoryRetention.Temporary(h.Record))
            ? MemoryRetention.Adaptive(store, hits.Select(h => h.Record), use) : null;
        double Factor(MemRecord r) => coverage[r.Seq] > 0.5 && factors is not null
            ? factors.GetValueOrDefault(r.Seq, 1) : 1;
        if (signals.Count > 0 || factors is not null)
        {
            var ordered = hits.OrderByDescending(h => signals.ContainsKey(h.Record.Seq))
                .ThenByDescending(h => h.Score * Factor(h.Record)).ToArray();
            hits.Clear();
            hits.AddRange(ordered);
        }
        if (requested is not null && hits.Count > 0)
        {
            var best = hits[0].Record;
            if (intent == "entity" ? !Exact(best) : coverage[best.Seq] <= 0.5 || missingQualifier.Contains(best.Seq))
                weak = true;
        }
        if (!explain) return;
        result["ranking"] = hits.Take(top).Select(h => new
        {
            id = h.Record.Seq,
            logicalId = store.LogicalId(h.Record),
            revision = store.Revision(h.Record),
            engine = Math.Round(raw.First(x => x.Record.Seq == h.Record.Seq).Score, 5),
            learned = Math.Round(h.Score, 5),
            adaptiveFactor = Math.Round(Factor(h.Record), 4),
            coverage = Math.Round(coverage[h.Record.Seq], 3),
            missingQualifier = missingQualifier.Contains(h.Record.Seq),
            signal = signals.GetValueOrDefault(h.Record.Seq, "general"),
        }).ToArray();
    }

    // A note's creation timestamp need not be the date of the event it describes.
    static bool HasEventDate(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .Any(w => DateOnly.TryParseExact(w.Trim('.', ',', ';', '(', ')'), "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
}

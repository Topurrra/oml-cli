using OmlMemory.Models;

namespace OmlMemory.Engine;

public sealed partial class OmlMemoryEngine
{
    private const int ChatSessionTop = 20;

    /// <summary>
    /// <see cref="MemoryOptions.ChatContext"/>: the speaker boost, the session boost and the next-turn neighbours,
    /// applied to the candidates of a global recall before overrides are resolved. Does nothing while the option is
    /// off.
    /// </summary>
    private void ApplyChatLevers(
        List<(MemoryRecord Record, double Score, string Snippet)> scored,
        string query,
        DateTime at,
        string? scope,
        string? kind)
    {
        if (!_options.ChatContext || scored.Count == 0) return;

        if (_options.ChatSpeakerBoost > 1.0)
        {
            var names = QueryNames(query);
            if (names.Count > 0)
            {
                for (var i = 0; i < scored.Count; i++)
                {
                    var sp = ChatSpeaker(scored[i].Record.Text);
                    if (sp is not null && names.Contains(sp))
                    {
                        scored[i] = (scored[i].Record, scored[i].Score * _options.ChatSpeakerBoost, scored[i].Snippet);
                    }
                }
            }
        }

        if (_options.ChatSessionBoost > 0)
        {
            // The sessions' share of the best candidates' score, by timestamp (one per session in a chat import).
            var agg = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var s in scored.OrderByDescending(static s => s.Score).Take(ChatSessionTop))
            {
                agg[s.Record.TimestampUtc] = agg.GetValueOrDefault(s.Record.TimestampUtc) + s.Score;
            }

            var max = agg.Values.Max();
            for (var i = 0; i < scored.Count; i++)
            {
                if (agg.TryGetValue(scored[i].Record.TimestampUtc, out var a))
                {
                    scored[i] = (
                        scored[i].Record,
                        scored[i].Score * (1 + _options.ChatSessionBoost * a / max),
                        scored[i].Snippet);
                }
            }
        }

        if (_options.ChatNeighbourWeight > 0 && _options.ChatNeighbourSeeds > 0)
        {
            var seeds = scored.OrderByDescending(static s => s.Score).Take(_options.ChatNeighbourSeeds).ToList();
            var bySeq = new Dictionary<int, int>(scored.Count);
            for (var i = 0; i < scored.Count; i++) bySeq[scored[i].Record.Seq] = i;
            foreach (var s in seeds)
            {
                if (!_liveBySeq.TryGetValue(s.Record.Seq + 1, out var next)
                    || !IsLiveAt(next, at)
                    || !MatchesScopeKind(next, scope, kind)
                    || next.TimestampUtc != s.Record.TimestampUtc
                    || next.Kind != s.Record.Kind)
                {
                    continue;
                }

                var v = s.Score * _options.ChatNeighbourWeight;
                if (bySeq.TryGetValue(next.Seq, out var idx))
                {
                    if (v > scored[idx].Score) scored[idx] = (scored[idx].Record, v, scored[idx].Snippet);
                }
                else
                {
                    bySeq[next.Seq] = scored.Count;
                    scored.Add((next, v, next.Text));
                }
            }
        }
    }

    /// <summary>
    /// The speaker of a chat turn written as "Name: text" (one word of 1 to 24 letters), lower case; null otherwise.
    /// </summary>
    internal static string? ChatSpeaker(string text)
    {
        var c = text.IndexOf(':');
        if (c < 1 || c > 24) return null;
        for (var i = 0; i < c; i++)
        {
            if (!char.IsLetter(text[i])) return null;
        }

        return text[..c].ToLowerInvariant();
    }

    /// <summary>The words of the query that start with a capital letter, except the first word, lower case.</summary>
    internal static HashSet<string> QueryNames(string query)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var i = 0;
        var first = true;
        while (i < query.Length)
        {
            while (i < query.Length && !char.IsLetter(query[i])) i++;
            var start = i;
            while (i < query.Length && char.IsLetter(query[i])) i++;
            if (i > start)
            {
                if (!first && char.IsUpper(query[start])) set.Add(query[start..i].ToLowerInvariant());
                first = false;
            }
        }

        return set;
    }
}

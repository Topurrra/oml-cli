using System.Text.RegularExpressions;
using OmlMemory.Models;

namespace OmlMemory.Graph;

public sealed record GraphNeighbor(string Entity, int Hops, int[] SupportingSeqs, double Score);

/// <summary>
/// In-memory typed bi-temporal entity &amp; co-occurrence graph updated incrementally with the WAL.
/// Supports 2-hop hub-damped Personalized PageRank / Spreading Activation and temporal edge filtering.
/// </summary>
public sealed partial class MemoryGraphIndex
{
    private const int MaxEntityDegreeExpansion = 64;

    private readonly Dictionary<string, HashSet<int>> _entityToRecords = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _canonicalNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, string[]> _recordToEntities = [];
    private readonly Dictionary<string, Dictionary<string, HashSet<int>>> _entityEdges = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"\b(?:[A-Z][a-z0-9]+(?:[A-Z0-9][a-zA-Z0-9]*)+|[a-z]+(?:[A-Z][a-zA-Z0-9]+)+|[A-Za-z][A-Za-z0-9]*(?:_[A-Za-z0-9]+)+|[a-zA-Z]+(?:-[a-zA-Z0-9]+)*-\d+[a-zA-Z0-9-]*)\b")]
    private static partial Regex EntityIdentifierRegex();

    public int EntityCount => _entityToRecords.Count;

    public void Clear()
    {
        _entityToRecords.Clear();
        _canonicalNames.Clear();
        _recordToEntities.Clear();
        _entityEdges.Clear();
    }

    public static string[] ExtractEntities(MemoryRecord r)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>(r.Entities.Length + 4);

        void TryAdd(string raw)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length < 2) return;
            if (seen.Add(trimmed))
            {
                list.Add(trimmed);
            }
        }

        foreach (var e in r.Entities)
        {
            TryAdd(e);
        }

        foreach (Match m in EntityIdentifierRegex().Matches(r.Text))
        {
            TryAdd(m.Value);
        }

        return list.Count == 0 ? [] : list.ToArray();
    }

    public static string[] ExtractTextEntities(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (Match m in EntityIdentifierRegex().Matches(text))
        {
            if (seen.Add(m.Value))
            {
                list.Add(m.Value);
            }
        }

        return list.ToArray();
    }

    public void IndexRecord(MemoryRecord r)
    {
        if (_recordToEntities.ContainsKey(r.Seq))
        {
            RemoveRecord(r.Seq);
        }

        var entities = ExtractEntities(r);
        if (entities.Length == 0)
        {
            return;
        }

        _recordToEntities[r.Seq] = entities;
        foreach (var e in entities)
        {
            _canonicalNames.TryAdd(e, e);
            if (!_entityToRecords.TryGetValue(e, out var set))
            {
                _entityToRecords[e] = set = [];
            }

            set.Add(r.Seq);
        }

        for (var i = 0; i < entities.Length; i++)
        {
            for (var j = i + 1; j < entities.Length; j++)
            {
                AddEdge(entities[i], entities[j], r.Seq);
                AddEdge(entities[j], entities[i], r.Seq);
            }
        }
    }

    public void RemoveRecord(int seq)
    {
        if (!_recordToEntities.Remove(seq, out var entities))
        {
            return;
        }

        foreach (var e in entities)
        {
            if (_entityToRecords.TryGetValue(e, out var set))
            {
                set.Remove(seq);
                if (set.Count == 0)
                {
                    _entityToRecords.Remove(e);
                    _canonicalNames.Remove(e);
                }
            }
        }

        for (var i = 0; i < entities.Length; i++)
        {
            for (var j = i + 1; j < entities.Length; j++)
            {
                RemoveEdge(entities[i], entities[j], seq);
                RemoveEdge(entities[j], entities[i], seq);
            }
        }
    }

    public IReadOnlyList<string> ExtractQueryEntities(string query)
    {
        if (string.IsNullOrWhiteSpace(query) || _entityToRecords.Count == 0)
        {
            return [];
        }

        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryMatch(string token)
        {
            if (token.Length < 2) return;
            var clean = token.Trim().Trim('.', ',', ':', ';', '!', '?', '(', ')', '[', ']', '"', '\'');
            if (clean.Length < 2) return;

            if (_canonicalNames.TryGetValue(clean, out var canon) && seen.Add(canon))
            {
                found.Add(canon);
                return;
            }

            var sep = clean.LastIndexOfAny(['/', '.']);
            if (sep >= 0 && sep + 1 < clean.Length)
            {
                var suffix = clean[(sep + 1)..];
                if (_canonicalNames.TryGetValue(suffix, out var canonSuffix) && seen.Add(canonSuffix))
                {
                    found.Add(canonSuffix);
                }
            }
        }

        foreach (Match m in EntityIdentifierRegex().Matches(query))
        {
            TryMatch(m.Value);
        }

        foreach (var tok in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            TryMatch(tok);
        }

        return found;
    }

    public IReadOnlyList<GraphNeighbor> GetNeighbors(
        string entity,
        Func<int, bool> isLivePredicate,
        int maxDepth = 2,
        int top = 20)
    {
        if (string.IsNullOrWhiteSpace(entity) || !_canonicalNames.TryGetValue(entity.Trim(), out var rootCanon))
        {
            return [];
        }

        maxDepth = Math.Clamp(maxDepth, 1, 3);
        var visitedDepth = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [rootCanon] = 0 };
        var result = new Dictionary<string, (int Hops, HashSet<int> Seqs, double Score)>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string Entity, int Depth, double Score)>();
        queue.Enqueue((rootCanon, 0, 1.0));

        while (queue.Count > 0)
        {
            var (cur, depth, score) = queue.Dequeue();
            if (depth >= maxDepth) continue;
            if (!_entityEdges.TryGetValue(cur, out var neighbors)) continue;

            var damp = 1.0 / Math.Sqrt(Math.Max(1, neighbors.Count));
            var expanded = 0;

            foreach (var (next, seqs) in neighbors)
            {
                var liveSeqs = seqs.Where(isLivePredicate).ToList();
                if (liveSeqs.Count == 0) continue;

                var nextDepth = depth + 1;
                var edgeScore = score * 0.65 * damp * Math.Log2(1.0 + liveSeqs.Count);
                var nextCanon = _canonicalNames.GetValueOrDefault(next, next);

                if (result.TryGetValue(nextCanon, out var existing))
                {
                    foreach (var s in liveSeqs) existing.Seqs.Add(s);
                    result[nextCanon] = (Math.Min(existing.Hops, nextDepth), existing.Seqs, existing.Score + edgeScore);
                }
                else
                {
                    result[nextCanon] = (nextDepth, [.. liveSeqs], edgeScore);
                }

                if (!visitedDepth.ContainsKey(nextCanon))
                {
                    visitedDepth[nextCanon] = nextDepth;
                    if (nextDepth < maxDepth)
                    {
                        queue.Enqueue((nextCanon, nextDepth, edgeScore));
                    }
                }

                if (++expanded >= MaxEntityDegreeExpansion) break;
            }
        }

        return result
            .OrderBy(static kv => kv.Value.Hops)
            .ThenByDescending(static kv => kv.Value.Score)
            .ThenBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Take(top)
            .Select(static kv => new GraphNeighbor(kv.Key, kv.Value.Hops, kv.Value.Seqs.Order().ToArray(), Math.Round(kv.Value.Score, 4)))
            .ToList();
    }

    public IReadOnlyDictionary<int, double> SpreadActivation(
        IReadOnlyList<string> seedEntities,
        IReadOnlyList<int> seedRecords,
        Func<int, MemoryRecord?> getLiveRecord,
        bool trapIntent,
        double damping = 0.65)
    {
        var entityScores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var directSeeds = new HashSet<string>(seedEntities, StringComparer.OrdinalIgnoreCase);

        foreach (var e in seedEntities)
        {
            if (_entityToRecords.ContainsKey(e))
            {
                entityScores[e] = entityScores.GetValueOrDefault(e) + 1.0;
            }
        }

        foreach (var seq in seedRecords)
        {
            if (!_recordToEntities.TryGetValue(seq, out var ents)) continue;
            foreach (var e in ents)
            {
                if (directSeeds.Contains(e)) continue;
                entityScores[e] = entityScores.GetValueOrDefault(e) + 0.55;
            }
        }

        if (entityScores.Count == 0)
        {
            return new Dictionary<int, double>();
        }

        var recordScores = new Dictionary<int, double>();
        var hop1Entities = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        // Hop 1: activate directly attached live records + propagate along live temporal edges
        foreach (var (e, score) in entityScores)
        {
            if (!_entityToRecords.TryGetValue(e, out var recSeqs)) continue;
            var degree = Math.Max(1, recSeqs.Count);
            var damp = 1.0 / Math.Sqrt(degree);

            var activated = 0;
            foreach (var seq in recSeqs)
            {
                var rec = getLiveRecord(seq);
                if (rec is null) continue;

                var kindMult = trapIntent && rec.Kind == MemoryKinds.Trap ? 1.5 : 1.0;
                recordScores[seq] = recordScores.GetValueOrDefault(seq) + score * damp * 0.45 * kindMult;
                if (++activated >= MaxEntityDegreeExpansion) break;
            }

            if (_entityEdges.TryGetValue(e, out var neighbors))
            {
                var expanded = 0;
                foreach (var (nbr, edgeSeqs) in neighbors)
                {
                    var hasLiveEdge = false;
                    foreach (var s in edgeSeqs)
                    {
                        if (getLiveRecord(s) is not null)
                        {
                            hasLiveEdge = true;
                            break;
                        }
                    }

                    if (!hasLiveEdge) continue;
                    hop1Entities[nbr] = hop1Entities.GetValueOrDefault(nbr) + score * damping * damp;
                    if (++expanded >= MaxEntityDegreeExpansion) break;
                }
            }
        }

        // Hop 2: activate downstream records reachable through neighbor entities
        foreach (var (e2, score2) in hop1Entities)
        {
            if (directSeeds.Contains(e2)) continue;
            if (!_entityToRecords.TryGetValue(e2, out var recSeqs2)) continue;

            var damp2 = 1.0 / Math.Sqrt(Math.Max(1, recSeqs2.Count));
            var activated = 0;
            foreach (var seq in recSeqs2)
            {
                var rec = getLiveRecord(seq);
                if (rec is null) continue;

                // Bridge bonus when reaching downstream record that did not already hold only direct seed
                var touchesDirectSeed = _recordToEntities.TryGetValue(seq, out var recEnts) &&
                                        recEnts.Any(directSeeds.Contains);
                var bridgeBonus = touchesDirectSeed ? 0.40 : 1.15;
                var kindMult = trapIntent && rec.Kind == MemoryKinds.Trap ? 2.0 : 1.0;

                recordScores[seq] = recordScores.GetValueOrDefault(seq) + score2 * damp2 * 0.85 * bridgeBonus * kindMult;
                if (++activated >= MaxEntityDegreeExpansion) break;
            }
        }

        return recordScores
            .Where(static kv => kv.Value > 0)
            .OrderByDescending(static kv => kv.Value)
            .Take(24)
            .ToDictionary(static kv => kv.Key, static kv => kv.Value);
    }

    private void AddEdge(string a, string b, int seq)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return;
        if (!_entityEdges.TryGetValue(a, out var map))
        {
            _entityEdges[a] = map = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        }

        if (!map.TryGetValue(b, out var set))
        {
            map[b] = set = [];
        }

        set.Add(seq);
    }

    private void RemoveEdge(string a, string b, int seq)
    {
        if (!_entityEdges.TryGetValue(a, out var map)) return;
        if (!map.TryGetValue(b, out var set)) return;

        set.Remove(seq);
        if (set.Count == 0)
        {
            map.Remove(b);
            if (map.Count == 0)
            {
                _entityEdges.Remove(a);
            }
        }
    }
}

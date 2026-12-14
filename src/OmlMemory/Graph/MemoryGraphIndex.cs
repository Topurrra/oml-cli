using System.Text;
using System.Text.RegularExpressions;
using OmlMemory.Models;

namespace OmlMemory.Graph;

public sealed record GraphNeighbor(string Entity, int Hops, int[] SupportingSeqs, double Score);

/// <summary>One spreading-activation result (record sequence and raw score).</summary>
internal sealed class GraphActivation(int seq, double score)
{
    public int Seq { get; } = seq;

    public double Score { get; } = score;
}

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
    private readonly Dictionary<string, Dictionary<string, HashSet<int>>> _entityEdges =
        new(StringComparer.OrdinalIgnoreCase);

    // Phase 3 (opt-in, MemoryOptions.EntityAliases): deterministic alias resolution by case/separator folding —
    // "order_submitter", "order-submitter" and "OrderSubmitter" name the same node. The index is derived, rebuilt
    // lazily whenever the canonical-name set changes, and never persisted.
    private readonly object _aliasLock = new();
    private Dictionary<string, string>? _aliasIndex;
    private int _aliasIndexVersion = -1;
    private int _canonicalVersion;

    [GeneratedRegex(@"\b(?:[A-Z][a-z0-9]+(?:[A-Z0-9][a-zA-Z0-9]*)+|[a-z]+(?:[A-Z][a-zA-Z0-9]+)+|[A-Za-z][A-Za-z0-9]*(?:_[A-Za-z0-9]+)+|[a-zA-Z]+(?:-[a-zA-Z0-9]+)*-\d+[a-zA-Z0-9-]*)\b")]
    private static partial Regex EntityIdentifierRegex();

    /// <summary>
    /// The identifier matches of <paramref name="text"/>. Every alternative of
    /// <see cref="EntityIdentifierRegex"/> needs an ASCII capital, an underscore or a hyphen, so text without one (a
    /// plain lower-case question) cannot match and the regex (a few milliseconds the first time it runs in a process)
    /// is not run at all.
    /// </summary>
    private static IEnumerable<Match> IdentifierMatches(string text)
    {
        foreach (var c in text)
        {
            if (c is >= 'A' and <= 'Z' or '_' or '-')
            {
                return EntityIdentifierRegex().Matches(text);
            }
        }

        return [];
    }

    public int EntityCount => _entityToRecords.Count;
    public IReadOnlyCollection<string> KnownEntityNames => _canonicalNames.Keys;

    public static bool HasAnyMatchingEntity(string query, IReadOnlySet<string> knownEntities)
    {
        if (string.IsNullOrWhiteSpace(query) || knownEntities.Count == 0)
        {
            return false;
        }

        bool CheckToken(string token)
        {
            if (token.Length < 2) return false;
            var clean = token.Trim().Trim('.', ',', ':', ';', '!', '?', '(', ')', '[', ']', '"', '\'');
            if (clean.Length < 2) return false;

            if (knownEntities.Contains(clean))
            {
                return true;
            }

            var sep = clean.LastIndexOfAny(['/', '.']);
            if (sep >= 0 && sep + 1 < clean.Length)
            {
                var suffix = clean[(sep + 1)..];
                if (knownEntities.Contains(suffix))
                {
                    return true;
                }
            }

            return false;
        }

        foreach (var m in IdentifierMatches(query))
        {
            if (CheckToken(m.Value)) return true;
        }

        foreach (var tok in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (CheckToken(tok)) return true;
        }

        return false;
    }

    internal List<(int Seq, string[] Entities)> ExportCompact()
    {
        var list = new List<(int Seq, string[] Entities)>(_recordToEntities.Count);
        foreach (var (seq, ents) in _recordToEntities)
        {
            list.Add((seq, ents));
        }

        return list;
    }

    internal void LoadCompact(IReadOnlyList<(int Seq, string[] Entities)> entries)
    {
        Clear();
        foreach (var (seq, entities) in entries)
        {
            if (entities.Length == 0) continue;

            _recordToEntities[seq] = entities;
            foreach (var e in entities)
            {
                if (_canonicalNames.TryAdd(e, e)) _canonicalVersion++;
                if (!_entityToRecords.TryGetValue(e, out var set))
                {
                    _entityToRecords[e] = set = [];
                }

                set.Add(seq);
            }

            for (var i = 0; i < entities.Length; i++)
            {
                for (var j = i + 1; j < entities.Length; j++)
                {
                    AddEdge(entities[i], entities[j], seq);
                    AddEdge(entities[j], entities[i], seq);
                }
            }
        }
    }

    public void Clear()
    {
        _entityToRecords.Clear();
        _canonicalNames.Clear();
        _recordToEntities.Clear();
        _entityEdges.Clear();
        _aliasIndex = null;
        _canonicalVersion++;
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

        foreach (var m in IdentifierMatches(r.Text))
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
        foreach (var m in IdentifierMatches(text))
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
        var entities = ExtractEntities(r);
        IndexRecordWithEntities(r.Seq, entities);
    }

    internal void IndexRecordPreExtracted(int seq, string[] entities)
    {
        IndexRecordWithEntities(seq, entities);
    }

    private void IndexRecordWithEntities(int seq, string[] entities)
    {
        if (_recordToEntities.ContainsKey(seq))
        {
            RemoveRecord(seq);
        }

        if (entities.Length == 0)
        {
            return;
        }

        _recordToEntities[seq] = entities;
        foreach (var e in entities)
        {
            if (_canonicalNames.TryAdd(e, e)) _canonicalVersion++;
            if (!_entityToRecords.TryGetValue(e, out var set))
            {
                _entityToRecords[e] = set = [];
            }

            set.Add(seq);
        }

        for (var i = 0; i < entities.Length; i++)
        {
            for (var j = i + 1; j < entities.Length; j++)
            {
                AddEdge(entities[i], entities[j], seq);
                AddEdge(entities[j], entities[i], seq);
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
                    if (_canonicalNames.Remove(e)) _canonicalVersion++;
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

    /// <summary>Case/separator-folded form of an entity name: "OrderSubmitter", "order_submitter" and
    /// "order-submitter" all fold to "ordersubmitter".</summary>
    internal static string FoldEntityName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (c is '_' or '-' or '.' or ' ') continue;
            sb.Append(char.ToLowerInvariant(c));
        }

        return sb.ToString();
    }

    private void EnsureAliasIndex()
    {
        if (_aliasIndex is not null && _aliasIndexVersion == _canonicalVersion) return;
        lock (_aliasLock)
        {
            if (_aliasIndex is not null && _aliasIndexVersion == _canonicalVersion) return;
            var index = new Dictionary<string, string>(_canonicalNames.Count, StringComparer.Ordinal);
            // Sorted so a fold shared by several spellings deterministically picks the same canonical name.
            foreach (var name in _canonicalNames.Keys.OrderBy(static n => n, StringComparer.OrdinalIgnoreCase))
            {
                var folded = FoldEntityName(name);
                if (folded.Length < 4 || string.Equals(folded, name, StringComparison.Ordinal)) continue;
                index.TryAdd(folded, name);
            }

            _aliasIndex = index;
            _aliasIndexVersion = _canonicalVersion;
        }
    }

    private bool TryResolveAlias(string token, out string canonical)
    {
        canonical = "";
        var folded = FoldEntityName(token);
        if (folded.Length < 4) return false;
        EnsureAliasIndex();
        return _aliasIndex!.TryGetValue(folded, out canonical!);
    }

    /// <summary>The canonical entity name <paramref name="name"/> points at under the deterministic alias rules
    /// (case/separator folding); null when it names no known entity.</summary>
    public string? ResolveAlias(string name) =>
        !string.IsNullOrWhiteSpace(name) && TryResolveAlias(name.Trim(), out var canon) ? canon : null;

    /// <summary>The known entities <paramref name="query"/> names. With <paramref name="aliases"/>, tokens that are
    /// not a known spelling also match under case/separator folding (see <see cref="FoldEntityName"/>).</summary>
    public IReadOnlyList<string> ExtractQueryEntities(string query, bool aliases = false)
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

            if (aliases && TryResolveAlias(clean, out var aliasCanon) && seen.Add(aliasCanon))
            {
                found.Add(aliasCanon);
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
                else if (aliases && TryResolveAlias(suffix, out var aliasSuffix) && seen.Add(aliasSuffix))
                {
                    found.Add(aliasSuffix);
                }
            }
        }

        foreach (var m in IdentifierMatches(query))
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
        int top = 20,
        bool aliases = false)
    {
        if (string.IsNullOrWhiteSpace(entity))
        {
            return [];
        }

        if (!_canonicalNames.TryGetValue(entity.Trim(), out var rootCanon))
        {
            if (!aliases || ResolveAlias(entity) is not { } aliased)
            {
                return [];
            }

            rootCanon = aliased;
        }

        maxDepth = Math.Clamp(maxDepth, 1, 3);
        var visitedDepth = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [rootCanon] = 0 };
        var result = new Dictionary<string, (int Hops, HashSet<int> Seqs, double Score)>(
            StringComparer.OrdinalIgnoreCase);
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
            .Select(static kv => new GraphNeighbor(
                kv.Key,
                kv.Value.Hops,
                kv.Value.Seqs.Order().ToArray(),
                Math.Round(kv.Value.Score, 4)))
            .ToList();
    }

    public IReadOnlyDictionary<int, double> SpreadActivation(
        IReadOnlyList<string> seedEntities,
        IReadOnlyList<int> seedRecords,
        Func<int, MemoryRecord?> getLiveRecord,
        bool trapIntent,
        double damping = 0.65)
    {
        var ranked = SpreadActivationRanked(seedEntities, seedRecords, getLiveRecord, trapIntent, damping);
        var result = new Dictionary<int, double>(ranked.Count);
        foreach (var a in ranked)
        {
            result.Add(a.Seq, a.Score);
        }

        return result;
    }

    /// <summary>A mutable score accumulator: keeps dictionary values a reference type, so the cold path reuses
    /// shared generic code instead of JIT-compiling value-type instantiations.</summary>
    private sealed class ScoreCell
    {
        public double Value;
    }

    /// <summary>
    /// Same scores and order as <see cref="SpreadActivation"/> (top 24 positive scores, highest first, ties in
    /// activation order), returned as a list so callers avoid dictionary and LINQ instantiations over doubles.
    /// </summary>
    internal List<GraphActivation> SpreadActivationRanked(
        IReadOnlyList<string> seedEntities,
        IReadOnlyList<int> seedRecords,
        Func<int, MemoryRecord?> getLiveRecord,
        bool trapIntent,
        double damping = 0.65)
    {
        var entityScores = new Dictionary<string, ScoreCell>(StringComparer.OrdinalIgnoreCase);
        var directSeeds = new HashSet<string>(seedEntities, StringComparer.OrdinalIgnoreCase);

        static void AddTo<TKey>(Dictionary<TKey, ScoreCell> map, TKey key, double delta) where TKey : notnull
        {
            if (!map.TryGetValue(key, out var cell))
            {
                map[key] = cell = new ScoreCell();
            }

            cell.Value += delta;
        }

        foreach (var e in seedEntities)
        {
            if (_entityToRecords.ContainsKey(e))
            {
                AddTo(entityScores, e, 1.0);
            }
        }

        foreach (var seq in seedRecords)
        {
            if (!_recordToEntities.TryGetValue(seq, out var ents)) continue;
            foreach (var e in ents)
            {
                if (directSeeds.Contains(e)) continue;
                AddTo(entityScores, e, 0.55);
            }
        }

        if (entityScores.Count == 0)
        {
            return [];
        }

        var recordScores = new Dictionary<int, ScoreCell>();
        var hop1Entities = new Dictionary<string, ScoreCell>(StringComparer.OrdinalIgnoreCase);

        // Hop 1: records attached directly to a seed entity, then along live temporal edges.
        foreach (var entry in entityScores)
        {
            var e = entry.Key;
            var score = entry.Value.Value;
            if (!_entityToRecords.TryGetValue(e, out var recSeqs)) continue;
            var degree = Math.Max(1, recSeqs.Count);
            var damp = 1.0 / Math.Sqrt(degree);

            var activated = 0;
            foreach (var seq in recSeqs)
            {
                var rec = getLiveRecord(seq);
                if (rec is null) continue;

                var kindMult = trapIntent && rec.Kind == MemoryKinds.Trap ? 1.5 : 1.0;
                AddTo(recordScores, seq, score * damp * 0.45 * kindMult);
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
                    AddTo(hop1Entities, nbr, score * damping * damp);
                    if (++expanded >= MaxEntityDegreeExpansion) break;
                }
            }
        }

        // Hop 2: records reachable through neighbour entities.
        foreach (var hop1 in hop1Entities)
        {
            var e2 = hop1.Key;
            var score2 = hop1.Value.Value;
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

                AddTo(recordScores, seq, score2 * damp2 * 0.85 * bridgeBonus * kindMult);
                if (++activated >= MaxEntityDegreeExpansion) break;
            }
        }

        // Top 24 positive scores, highest first; equal scores keep activation (insertion) order, exactly like the
        // stable OrderByDescending(...).Take(24) this replaces.
        const int TopActivations = 24;
        var top = new List<GraphActivation>(TopActivations + 1);
        foreach (var entry in recordScores)
        {
            var v = entry.Value.Value;
            if (!(v > 0)) continue;
            var pos = top.Count;
            while (pos > 0 && top[pos - 1].Score.CompareTo(v) < 0)
            {
                pos--;
            }

            if (pos >= TopActivations) continue;
            top.Insert(pos, new GraphActivation(entry.Key, v));
            if (top.Count > TopActivations)
            {
                top.RemoveAt(TopActivations);
            }
        }

        return top;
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

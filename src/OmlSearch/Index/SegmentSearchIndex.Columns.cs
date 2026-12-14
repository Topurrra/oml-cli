using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;
namespace OmlSearch.Index;

public sealed partial class SegmentSearchIndex
{

    [ThreadStatic]
    private static long t_columnSorts;

    /// <summary>Tests and benchmarks: how many sort searches the calling thread ran from the columns.</summary>
    internal static long ColumnSorts => t_columnSorts;

    /// <summary>
    /// Sort, group and page a lexical search from the metadata columns: every match is scored, ordered by the column
    /// ranks (and
    /// the relevance then id tie-breaks of <see cref="ScopedSearch"/>), grouped on the column codes, and only the page
    /// is decoded.
    /// Returns null (nothing was run) when it cannot give exactly the generic answer: no column index, hybrid or
    /// reranked
    /// searches, a field the columns do not hold (id, title, parent, tag), or documents the Parent/Open de-duplication
    /// could drop.
    /// </summary>
    internal SearchResult? TrySearchByColumns(
        string query, SearchScope scope, int top, Func<SearchDocument, bool>? filter, FacetAccumulator? facetSink)
    {
        if (_meta is not { } meta || _options.Substring || _options.Reranker is not null || _header.DocCount == 0 ||
            string.IsNullOrWhiteSpace(query)
                || (_options.Hybrid && _options.Embedder is not null && _header.HasVectors))
        {
            return null;
        }

        var span = _buffer.Span;
        var sortCols = new List<(int Col, bool Desc)>(); // Col -1: relevance
        foreach (var sf in scope.SortBy)
        {
            var name = sf.Field.Trim().ToLowerInvariant();
            if (name == SortField.ScoreField)
            {
                sortCols.Add((-1, sf.Descending));
                continue;
            }

            if (name is "id" or "title" or "parent" or "tag" || !meta.CanHandle(name))
            {
                return null;
            }

            var col = meta.Find(name);
            if (col >= 0)
            {
                sortCols.Add((col, sf.Descending)); // a key no document has never separates two documents
            }
        }

        var groupCol = -2; // -2: no grouping, -1: a field no document has (nothing is ever merged)
        if (scope.GroupBy is { } g)
        {
            var gname = g.Trim().ToLowerInvariant();
            if (gname is "id" or "title" or "parent" or "tag" || !meta.CanHandle(gname))
            {
                return null;
            }

            groupCol = meta.Find(gname);
        }

        if (!DedupeFree())
        {
            return null;
        }

        t_columnSorts++;
        var sw = Stopwatch.StartNew();
        var parsed = ApplyScope(QueryMemo.Parse(query, _options.ParseOperators), scope);
        var gate = MakeIdGate(null, -1, scope);
        var partial = CollectPartial(
            span, parsed, query, _header.DocCount, filter, null, scope, facetSink, gate, forceExhaustive: true,
            PartialMode.Local, null);
        var cands = partial.Candidates;
        var n = cands.Count;

        var rounded = new double[n];
        for (var i = 0; i < n; i++) rounded[i] = Math.Round(cands[i].Score, 2);
        var ranks = new int[sortCols.Count][];
        for (var f = 0; f < sortCols.Count; f++)
        {
            if (sortCols[f].Col < 0) continue;
            var table = meta.Ranks(span, sortCols[f].Col);
            var r = new int[n];
            for (var i = 0; i < n; i++) r[i] = table[meta.Code(span, sortCols[f].Col, cands[i].DocId)];
            ranks[f] = r;
        }

        var order = new int[n];
        for (var i = 0; i < n; i++) order[i] = i;
        if (sortCols.Count > 0 && n > 1)
        {
            Array.Sort(order, (a, b) =>
            {
                for (var f = 0; f < sortCols.Count; f++)
                {
                    int c;
                    if (ranks[f] is null)
                    {
                        c = rounded[a].CompareTo(rounded[b]);
                        if (c != 0) return sortCols[f].Desc ? -c : c;
                        continue;
                    }

                    var ra = ranks[f][a];
                    var rb = ranks[f][b];
                    if (ra < 0 || rb < 0)
                    {
                        if (ra == rb) continue;
                        return ra < 0 ? 1 : -1;
                    }

                    c = ra.CompareTo(rb);
                    if (c != 0) return sortCols[f].Desc ? -c : c;
                }

                var byScore = rounded[b].CompareTo(rounded[a]);
                return byScore != 0 ? byScore : CompareIds(cands[a].DocId, cands[b].DocId);
            });
        }
        else if (n > 1)
        {
            // Relevance order of a plain search: tier, raw score, then the id for equal ones.
            Array.Sort(order, (a, b) =>
            {
                var byTier = cands[b].Tier.CompareTo(cands[a].Tier);
                if (byTier != 0) return byTier;
                var byScore = cands[b].Score.CompareTo(cands[a].Score);
                return byScore != 0 ? byScore : CompareIds(cands[a].DocId, cands[b].DocId);
            });
        }

        var want = (long)scope.Offset + top;
        var kept = new List<int>((int)Math.Min(n, Math.Min(want, 1 << 20)));
        var perGroup = groupCol >= 0 ? new Dictionary<int, int>() : null;
        foreach (var i in order)
        {
            if (perGroup is not null)
            {
                var code = meta.Code(span, groupCol, cands[i].DocId);
                if (code != 0)
                {
                    var c = perGroup.GetValueOrDefault(code);
                    if (c >= scope.GroupLimit) continue;
                    perGroup[code] = c + 1;
                }
            }

            kept.Add(i);
            if (kept.Count >= want) break;
        }

        var matchedTerms = partial.Weights.Keys.ToHashSet(StringComparer.Ordinal);
        var hits = new List<SearchHit>(top);
        for (var k = scope.Offset; k < kept.Count && hits.Count < top; k++)
        {
            var c = cands[kept[k]];
            hits.Add(MakeHit(DecodeDoc(span, c.DocId, lazyBody: true), c.Score, c.Tier, matchedTerms));
        }

        // Weak follows the best match by relevance (the lowest id among the best-scored), wherever the sort put it.
        var weak = true;
        if (n > 0)
        {
            var first = 0;
            for (var i = 1; i < n && cands[i].Tier == cands[0].Tier && cands[i].Score == cands[0].Score; i++)
            {
                if (CompareIds(cands[i].DocId, cands[first].DocId) < 0) first = i;
            }

            var bc = cands[first];
            weak = IsWeakInternal(
                [MakeHit(DecodeDoc(span, bc.DocId, lazyBody: true), bc.Score, bc.Tier, matchedTerms)], partial.Own);
        }

        sw.Stop();
        return new SearchResult(
            query, hits, weak, _header.DocCount, Math.Round(sw.Elapsed.TotalMilliseconds, 3), partial.Analyzed, null,
            partial.Warnings);
    }
    /// <summary>
    /// Runs several queries, each with its own top and optional scope, and returns the results in query order. The same
    /// as
    /// calling <c>Search</c> once per query; <paramref name="maxParallelism"/> above 1 runs queries on that many
    /// threads
    /// (results do not depend on it).
    /// </summary>
    public IReadOnlyList<SearchResult> SearchBatch(IReadOnlyList<BatchQuery> queries, int maxParallelism = 1) =>
        ScopedSearch.Batch(queries, maxParallelism, q => q.Scope is null ? Search(q.Query, q.Top)
            : Search(q.Query, q.Scope, q.Top));

    /// <summary>What the metadata column index does for one scope: the document bit set of every filter it can answer,
    /// and the rest.</summary>
    private sealed record MetaPlan(ulong[]? Bits, IReadOnlyList<MetadataFilter> LeftoverFilters, bool WhereHandled);

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SearchScope, MetaPlan> _plans = new();
    private readonly Dictionary<string, (ulong[]? Bits, bool WhereHandled)> _bitsCache = new(StringComparer.Ordinal);

    /// <summary>Null without a column index (or in substring mode, which reads documents), when nothing is
    /// filtered.</summary>
    private MetaPlan? PlanMeta(SearchScope? scope)
    {
        if (scope is null || _meta is not { } meta || _options.Substring
            || (scope.Filters.Count == 0 && scope.Where is null))
        {
            return null;
        }

        if (_plans.TryGetValue(scope, out var cached))
        {
            return cached;
        }

        var handled = new List<MetadataFilter>();
        var leftover = new List<MetadataFilter>();
        foreach (var f in scope.Filters)
        {
            (meta.CanHandle(f.Field) ? handled : leftover).Add(f);
        }

        var key = string.Join(
            '\u0001', handled.Select(static f => FilterExpression.LeafExpression.Render(f))) + '\u0002' + scope.Where;
        (ulong[]? Bits, bool WhereHandled) entry;
        lock (_bitsCache)
        {
            if (!_bitsCache.TryGetValue(key, out entry))
            {
                var span = _buffer.Span;
                ulong[]? acc = null;
                foreach (var f in handled)
                {
                    var b = meta.EvaluateFilter(span, f)!;
                    acc = acc is null ? b : MetaColumns.And(acc, b);
                }

                var whereHandled = false;
                if (scope.Where is { } where && meta.TryEvaluate(span, where) is { } wb)
                {
                    acc = acc is null ? wb : MetaColumns.And(acc, wb);
                    whereHandled = true;
                }

                entry = (acc, whereHandled);
                if (_bitsCache.Count >= 32)
                {
                    _bitsCache.Clear();
                }

                _bitsCache[key] = entry;
            }
        }

        var plan = new MetaPlan(entry.Bits, leftover, entry.WhereHandled);
        _plans.AddOrUpdate(scope, plan);
        return plan;
    }
}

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

/// <summary>
/// Pagination, grouping and sorting over any engine's ranked list (<see cref="SearchScope.Offset"/>,
/// <see cref="SearchScope.GroupBy"/>, <see cref="SearchScope.SortBy"/>), plus batched queries. A scope that asks for
/// none of
/// the first three goes straight to the engine, so default results are unchanged.
/// </summary>
internal static class ScopedSearch
{
    /// <summary>Hits a sorted search may score at most (every match is scored; this only guards the fusion-depth
    /// multiplications).</summary>
    private const int MaxFetch = int.MaxValue / 32;

    /// <summary>
    /// Runs <paramref name="core"/>(scope, n), which must return the top <c>n</c> hits of the scope's match set
    /// (filters
    /// and facets included), and applies sort, group and offset on top of it.
    /// </summary>
    public static SearchResult Run(
        SearchScope scope, int top, int docCount, Func<SearchScope, int, SearchResult> core, Func<SearchScope, int,
        SearchResult?>? columnar = null)
    {
        Validate(scope);
        if (!scope.NeedsPostProcessing)
        {
            return core(scope, top);
        }

        // An engine with a metadata column index may sort, group and page without decoding every match (null: it
        // cannot).
        // (Grouping alone does not need every match: the generic path ranks deeper only as far as it must.)
        if (columnar is not null && scope.SortBy.Count > 0 && columnar(scope, Math.Max(1, top)) is { } direct)
        {
            return direct;
        }

        top = Math.Max(1, top);
        var sw = Stopwatch.StartNew();
        var inner = scope with { Offset = 0, GroupBy = null, GroupLimit = 1, SortBy = [] };
        var want = (long)scope.Offset + top;
        if (scope.StablePaging)
        {
            var pool = 64L;
            while (pool < want) pool <<= 1;
            want = pool;
        }

        var all = Math.Clamp(docCount, 1, MaxFetch);
        SearchResult result;
        IReadOnlyList<SearchHit> kept;

        if (scope.SortBy.Count > 0)
        {
            // Every match is needed to sort, so score them all, then order, group and cut.
            result = core(inner, all);
            var sorted = Sort(result.Hits, scope.SortBy);
            kept = scope.GroupBy is null ? sorted : Group(sorted, scope.GroupBy, scope.GroupLimit);
        }
        else if (scope.GroupBy is null)
        {
            result = core(inner, (int)Math.Min(want, all));
            kept = result.Hits;
        }
        else
        {
            // Rank deeper until enough groups survive or the matches run out.
            var depth = (int)Math.Min(Math.Max(want * Math.Max(scope.GroupLimit, 2), 64), all);
            while (true)
            {
                result = core(inner, depth);
                kept = Group(result.Hits, scope.GroupBy, scope.GroupLimit);
                if (kept.Count >= want || result.Hits.Count < depth || depth >= all)
                {
                    break;
                }

                depth = (int)Math.Min((long)depth * 4, all);
            }
        }

        var page = Page(kept, scope.Offset, top);
        return result with { Hits = page, ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3) };
    }

    /// <summary>Runs every query in order (or on up to <paramref name="maxParallelism"/> threads) and returns the
    /// results in query order.</summary>
    public static SearchResult[] Batch(
        IReadOnlyList<BatchQuery> queries, int maxParallelism, Func<BatchQuery, SearchResult> one)
    {
        ArgumentNullException.ThrowIfNull(queries);
        var results = new SearchResult[queries.Count];
        for (var i = 0; i < queries.Count; i++)
        {
            if (queries[i] is null)
            {
                throw new ArgumentException($"Batch query {i} is null.", nameof(queries));
            }
        }

        if (maxParallelism <= 1 || queries.Count < 2)
        {
            for (var i = 0; i < queries.Count; i++)
            {
                results[i] = one(queries[i]);
            }

            return results;
        }

        try
        {
            Parallel.For(0, queries.Count, new ParallelOptions { MaxDegreeOfParallelism = maxParallelism }, i =>
                results[i] = one(queries[i]));
        }
        catch (AggregateException ex) when (ex.InnerExceptions.Count > 0)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerExceptions[0]).Throw();
        }

        return results;
    }

    /// <summary>Rejects a scope with a negative offset, a group limit below 1, or an empty group or sort field (before
    /// any index code runs, so the error is never mistaken for a damaged file).</summary>
    public static void Validate(SearchScope scope)
    {
        if (scope.Offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scope), scope.Offset, "SearchScope.Offset must be 0 or more.");
        }

        if (scope.GroupLimit < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(scope), scope.GroupLimit, "SearchScope.GroupLimit must be 1 or more.");
        }

        if (scope.GroupBy is not null && string.IsNullOrWhiteSpace(scope.GroupBy))
        {
            throw new ArgumentException("SearchScope.GroupBy must name a field or be null.", nameof(scope));
        }

        foreach (var s in scope.SortBy)
        {
            if (s is null || string.IsNullOrWhiteSpace(s.Field))
            {
                throw new ArgumentException("SearchScope.SortBy holds an empty sort key.", nameof(scope));
            }
        }
    }

    private static IReadOnlyList<SearchHit> Page(IReadOnlyList<SearchHit> hits, int offset, int top)
    {
        if (offset >= hits.Count || top <= 0)
        {
            return [];
        }

        var take = Math.Min(top, hits.Count - offset);
        if (offset == 0 && take == hits.Count)
        {
            return hits;
        }

        var page = new SearchHit[take];
        for (var i = 0; i < take; i++)
        {
            page[i] = hits[offset + i];
        }

        return page;
    }

    private static List<SearchHit> Group(IReadOnlyList<SearchHit> hits, string field, int limit)
    {
        var name = field.Trim().ToLowerInvariant();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var kept = new List<SearchHit>(hits.Count);
        foreach (var h in hits)
        {
            var key = DocFields.Get(h.Document, name);
            if (key is not null)
            {
                var n = counts.GetValueOrDefault(key);
                if (n >= limit)
                {
                    continue;
                }

                counts[key] = n + 1;
            }

            kept.Add(h);
        }

        return kept;
    }

    private static IReadOnlyList<SearchHit> Sort(IReadOnlyList<SearchHit> hits, IReadOnlyList<SortField> fields)
    {
        var n = hits.Count;
        if (n < 2)
        {
            return hits;
        }

        var keys = new SortKey[fields.Count][];
        var names = new string[fields.Count];
        for (var f = 0; f < fields.Count; f++)
        {
            names[f] = fields[f].Field.Trim().ToLowerInvariant();
            if (names[f] == SortField.ScoreField)
            {
                continue;
            }

            var column = new SortKey[n];
            for (var i = 0; i < n; i++)
            {
                column[i] = SortKeys.Make(DocFields.Get(hits[i].Document, names[f]));
            }

            keys[f] = column;
        }

        var order = new int[n];
        for (var i = 0; i < n; i++)
        {
            order[i] = i;
        }

        Array.Sort(order, (a, b) =>
        {
            for (var f = 0; f < fields.Count; f++)
            {
                int c;
                if (keys[f] is null)
                {
                    c = hits[a].Score.CompareTo(hits[b].Score);
                    if (c != 0)
                    {
                        return fields[f].Descending ? -c : c;
                    }

                    continue;
                }

                var ka = keys[f][a];
                var kb = keys[f][b];
                if (ka.Kind == KeyKind.Missing || kb.Kind == KeyKind.Missing)
                {
                    if (ka.Kind == kb.Kind)
                    {
                        continue;
                    }

                    return ka.Kind == KeyKind.Missing ? 1 : -1;
                }

                c = SortKeys.Compare(ka, kb);
                if (c != 0)
                {
                    return fields[f].Descending ? -c : c;
                }
            }

            var byScore = hits[b].Score.CompareTo(hits[a].Score);
            return byScore != 0 ? byScore : string.CompareOrdinal(hits[a].Document.Id, hits[b].Document.Id);
        });

        var sorted = new SearchHit[n];
        for (var i = 0; i < n; i++)
        {
            sorted[i] = hits[order[i]];
        }

        return sorted;
    }
}

/// <summary>Reads a named field of a document for grouping and sorting.</summary>
internal static class DocFields
{
    /// <summary>The value of a built-in (<c>kind</c>, <c>id</c>, <c>title</c>, <c>parent</c>) or metadata field (key
    /// matched ignoring case); null when absent.</summary>
    public static string? Get(SearchDocument doc, string field)
    {
        switch (field)
        {
            case "kind": return doc.Kind;
            case "id": return doc.Id;
            case "title": return doc.Title;
            case "parent": return doc.Parent;
        }

        if (doc.Metadata.TryGetValue(field, out var direct))
        {
            return direct;
        }

        foreach (var (k, v) in doc.Metadata)
        {
            if (string.Equals(k, field, StringComparison.OrdinalIgnoreCase))
            {
                return v;
            }
        }

        return null;
    }
}

/// <summary>What a sort key of a value is: a number, a date, text, or missing.</summary>
internal enum KeyKind : byte { Number = 0, Date = 1, Text = 2, Missing = 3 }

internal readonly record struct SortKey(KeyKind Kind, double Number, long Ticks, string? Text);

/// <summary>Typed comparison of metadata values for sorting: numbers, then dates, then text (ignoring case first, then
/// ordinal).</summary>
internal static class SortKeys
{
    public static SortKey Make(string? value)
    {
        if (value is null)
        {
            return new SortKey(KeyKind.Missing, 0, 0, null);
        }

        if (MetadataFilter.TryNumber(value, out var d))
        {
            return new SortKey(KeyKind.Number, d, 0, null);
        }

        if (MetadataFilter.TryDate(value, out var t))
        {
            return new SortKey(KeyKind.Date, 0, t, null);
        }

        return new SortKey(KeyKind.Text, 0, 0, value);
    }

    public static int Compare(SortKey a, SortKey b)
    {
        if (a.Kind != b.Kind)
        {
            return a.Kind.CompareTo(b.Kind);
        }

        return a.Kind switch
        {
            KeyKind.Number => a.Number.CompareTo(b.Number),
            KeyKind.Date => a.Ticks.CompareTo(b.Ticks),
            _ => CompareText(a.Text!, b.Text!),
        };
    }

    public static int CompareText(string a, string b)
    {
        var c = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        return c != 0 ? c : string.CompareOrdinal(a, b);
    }
}

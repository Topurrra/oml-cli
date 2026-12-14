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

    /// <summary>
    /// Number of documents the query matches, without scoring or ranking: every document that holds at least one
    /// expanded query term (or is an exact-name match) and passes required words, phrases, exclusions and filters.
    /// The same set facets count (<see cref="Search(string, SearchScope, int, Func{SearchDocument, bool}?)"/>), at a
    /// fraction of the cost. In substring (grep) mode it is the number of hits of an unbounded search.
    /// </summary>
    public int CountMatches(string query, SearchScope? scope = null, Func<SearchDocument, bool>? filter = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        query = Query.QueryGuard.Cap(query, _options.MaxQueryLength, out _)!;
        try
        {
            return CountMatchesCore(query, scope, SegmentCorruption.Guard(filter), null, null);
        }
        catch (Exception ex) when (SegmentCorruption.Handles(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    /// <summary>
    /// True when <see cref="CountMatchesCore"/> must return 0 for this query whatever the filters and statistics: no
    /// query word is left after analysis (stop words only, or only excluded words), no prefix, no phrase or required
    /// word, and no exact-name match is possible. Read from the query text and the header only, so a store answers
    /// such a count without its fan-out.
    /// </summary>
    internal bool CountCannotMatch(string query)
    {
        if (_header.DocCount == 0 || string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        if (_options.Substring || (_options.ConceptWeight > 0 && _domain.Concepts.Count > 0))
        {
            return false;
        }

        var parsed = QueryMemo.Parse(query, _options.ParseOperators);
        if (parsed.PrefixTerms.Count > 0 || parsed.PositivePhrases.Count > 0 || LastPrefixToken(parsed) is not null)
        {
            return false;
        }

        if (_options.Exact && _header.ExactKeyCount > 0 && !string.IsNullOrWhiteSpace(parsed.PositiveText))
        {
            return false;
        }

        foreach (var _ in QueryMemo.Tokens(parsed.PositiveText, _options.Normalize, Mode))
        {
            return false;
        }

        return true;
    }

    internal int CountMatchesCore(
        string query,
        SearchScope? scope,
        Func<SearchDocument, bool>? filter,
        Func<string, bool>? idFilter,
        GlobalSearchStats? globalStats)
    {
        if (_header.DocCount == 0 || string.IsNullOrWhiteSpace(query))
        {
            return 0;
        }

        var gate = MakeIdGate(idFilter, -1, scope);
        idFilter = CombineIdFilters(idFilter, scope?.IdFilter);
        var span = _buffer.Span;
        var parsed = ApplyScope(QueryMemo.Parse(query, _options.ParseOperators), scope);
        if (_options.Substring)
        {
            var sub = SearchWithGlobalStatsCore(
                query, _header.DocCount, filter, globalStats, out _, scope, null, idFilter);
            return sub.Hits.Count;
        }

        var (_, weights, _, _) = ExpandQuery(span, parsed, globalStats);
        var exactMap = _options.Exact ? CollectExactMatches(span, parsed.PositiveText) : null;
        using var excludedDocs = ComputeExcludedDocs(span, parsed);
        return VisitMatches(span, parsed, weights, exactMap, excludedDocs, filter, gate, null);
    }

    /// <summary>
    /// Walks the full lexical match set in document order (union of the weighted terms plus exact-name matches, or the
    /// conjunction of required terms when there are any; then exclusions, phrases and filters) and returns its size,
    /// adding each document's facet values to <paramref name="sink"/> when given.
    /// </summary>
    private int VisitMatches(
        ReadOnlySpan<byte> span,
        ParsedQuery parsed,
        Dictionary<string, double> weights,
        Dictionary<int, (int Tier, double Boost)>? exactMap,
        DocExclusion? excludedDocs,
        Func<SearchDocument, bool>? filter,
        IdGate? idFilter,
        FacetAccumulator? sink)
    {
        byte[][]? keyBytes = null;
        if (sink is not null)
        {
            keyBytes = new byte[sink.Fields.Length][];
            for (var i = 0; i < keyBytes.Length; i++) keyBytes[i] = Encoding.UTF8.GetBytes(sink.Fields[i]);
        }

        var filters = parsed.Filters.Count > 0 ? parsed.Filters : null;
        var hasFilters = filters is not null || filter is not null || idFilter is not null;

        var cursorList = new List<TermCursor>(weights.Count);
        foreach (var term in weights.Keys)
        {
            var tid = LookupTermId(span, term);
            if (tid < 0) continue;
            var meta = ReadTermMeta(span, tid);
            if (meta.Df <= 0 || meta.BlockCount <= 0) continue;
            cursorList.Add(new TermCursor(span, _header, tid, 1.0, 1.0, meta));
        }

        var cursors = cursorList.ToArray();
        var exact = exactMap is { Count: > 0 } ? exactMap.Keys.Order().ToArray() : [];
        using var required = parsed.PositivePhrases.Count > 0
            ? RequiredMatcher.Create(this, span, parsed.PositivePhrases, cursors)
            : null;
        var count = 0;
        try
        {
            if (required is { Impossible: true })
            {
                return 0;
            }

            // Counts from document counts alone where the match set is one or two posting lists (no facets, filters,
            // exact-name matches or phrases): no document walk. The same number as the walk below.
            if (sink is null && !hasFilters && exact.Length == 0)
            {
                var noExclusion = excludedDocs is null || excludedDocs.Count == 0;
                var single = noExclusion ? null : excludedDocs!.SingleUnmovedTerm;
                if (required is { Cursors.Length: 1, HasPhrases: false }
                    && Array.IndexOf(cursors, required.Cursors[0]) >= 0
                    && (noExclusion || single is not null))
                {
                    // Every match holds the one required term, which is also in the union: its documents, less the
                    // excluded ones.
                    var r = required.Cursors[0];
                    return r.Df - (single is null ? 0 : CountCommon(r, single));
                }

                if (required is not { Cursors.Length: > 0 } && noExclusion && cursors.Length <= 2)
                {
                    return cursors.Length switch
                    {
                        0 => 0,
                        1 => cursors[0].Df,
                        _ => cursors[0].Df + cursors[1].Df - CountCommon(cursors[0], cursors[1]),
                    };
                }
            }

            bool Passes(ReadOnlySpan<byte> s, int d) =>
                (excludedDocs is null || !excludedDocs.Contains(d)) &&
                (!hasFilters || PassesFilters(s, d, filters, filter, idFilter));

            if (required is { Cursors.Length: > 0 })
            {
                for (var d = required.Next(0); d != int.MaxValue; d = required.Next(d + 1))
                {
                    var inUnion = Array.BinarySearch(exact, d) >= 0;
                    for (var i = 0; !inUnion && i < cursors.Length; i++)
                    {
                        cursors[i].AdvanceTo(d);
                        inUnion = cursors[i].CurrentDocId == d;
                    }

                    if (inUnion && required.PhrasesMatch() && Passes(span, d))
                    {
                        count++;
                        if (sink is not null) AddFacets(span, d, sink, keyBytes!);
                    }
                }

                return count;
            }

            var ep = 0;
            while (true)
            {
                var d = ep < exact.Length ? exact[ep] : int.MaxValue;
                foreach (var c in cursors)
                {
                    if (c.CurrentDocId < d) d = c.CurrentDocId;
                }

                if (d == int.MaxValue) break;
                if (Passes(span, d))
                {
                    count++;
                    if (sink is not null) AddFacets(span, d, sink, keyBytes!);
                }

                if (ep < exact.Length && exact[ep] == d) ep++;
                foreach (var c in cursors)
                {
                    if (c.CurrentDocId == d) c.MoveNext();
                }
            }

            return count;
        }
        finally
        {
            foreach (var c in cursors) c.Dispose();
        }
    }

    /// <summary>
    /// Documents in both posting lists (both cursors at their start; the rarer one drives, the other skips).
    /// </summary>
    private static int CountCommon(TermCursor a, TermCursor b)
    {
        if (a.Df > b.Df)
        {
            (a, b) = (b, a);
        }

        var n = 0;
        var d = a.CurrentDocId;
        while (d != int.MaxValue)
        {
            b.AdvanceTo(d);
            var e = b.CurrentDocId;
            if (e == int.MaxValue)
            {
                break;
            }

            if (e == d)
            {
                n++;
                a.MoveNext();
            }
            else
            {
                a.AdvanceTo(e);
            }

            d = a.CurrentDocId;
        }

        return n;
    }
}

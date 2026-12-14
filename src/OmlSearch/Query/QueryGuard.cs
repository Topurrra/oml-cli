using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;
namespace OmlSearch.Query;

/// <summary>Bounds the size of a query before it is parsed and expanded (<see
/// cref="Models.SearchOptions.MaxQueryLength"/>).</summary>
internal static class QueryGuard
{
    /// <summary>Default cap, in UTF-16 characters.</summary>
    public const int DefaultMaxLength = 4096;

    /// <summary>
    /// Returns <paramref name="query"/> unchanged when it fits (the same instance), otherwise a prefix of at most
    /// <paramref name="max"/> characters: cut at the last white space in the final quarter when there is one, else
    /// exactly
    /// at the cap, never between the two halves of a surrogate pair. <paramref name="warning"/> says what happened.
    /// A <paramref name="max"/> of zero or less means no cap.
    /// </summary>
    public static string? Cap(string? query, int max, out string? warning)
    {
        warning = null;
        if (query is null || max <= 0 || query.Length <= max)
        {
            return query;
        }

        var end = max;
        if (char.IsHighSurrogate(query[end - 1]) && char.IsLowSurrogate(query[end]))
        {
            end--;
        }

        var floor = max - (max >> 2);
        for (var i = end - 1; i >= floor && !(end < query.Length && char.IsWhiteSpace(query[end])); i--)
        {
            if (char.IsWhiteSpace(query[i]))
            {
                end = i;
                break;
            }
        }

        var cut = query.AsSpan(0, end).TrimEnd().ToString();
        warning = $"The query has {query.Length} characters; only the first {cut.Length} were searched (limit {max}, " +
            "set SearchOptions.MaxQueryLength or --max-query-length to change it).";
        return cut;
    }

    /// <summary>The result with <paramref name="warning"/> put first in its warnings (unchanged when the warning is
    /// null).</summary>
    public static Models.SearchResult WithWarning(Models.SearchResult result, string? warning)
    {
        if (warning is null)
        {
            return result;
        }

        var merged = new List<string>(1 + (result.Warnings?.Count ?? 0)) { warning };
        if (result.Warnings is not null)
        {
            merged.AddRange(result.Warnings);
        }

        return result with { Warnings = merged };
    }
}

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;
namespace OmlSearch.Models;

/// <summary>A matched word inside <see cref="SearchHit.Snippet"/>: UTF-16 offset and length.</summary>
public readonly record struct HighlightSpan(int Start, int Length)
{
    public int End => Start + Length;
}

/// <summary>
/// Opt-in match highlighting (<see cref="SearchOptions.Highlight"/>). The hit's <see cref="SearchHit.Snippet"/> is
/// unchanged; its
/// <see cref="SearchHit.Highlights"/> say where the matched words are in it, and <see
/// cref="SearchHit.HighlightedSnippet"/> is the
/// same text with <see cref="PreTag"/> and <see cref="PostTag"/> put around each of them.
/// </summary>
public sealed record HighlightOptions
{
    /// <summary>Put before each matched word in <see cref="SearchHit.HighlightedSnippet"/>.</summary>
    public string PreTag { get; init; } = "<mark>";

    /// <summary>Put after each matched word.</summary>
    public string PostTag { get; init; } = "</mark>";
}

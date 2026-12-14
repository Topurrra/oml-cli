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

/// <summary>
/// Query analysis breakdown exposing normalized surface terms, stems, expanded term weights, and concept additions.
/// </summary>
public sealed record AnalyzedQuery(
    string RawQuery,
    string PositiveText,
    IReadOnlyList<string> Terms,
    IReadOnlyList<string> Stems,
    IReadOnlyDictionary<string, double> WeightedTerms,
    IReadOnlyList<string> ConceptAdditions);

/// <summary>
/// Complete search response including hits, weak-confidence signal, timing telemetry, and optional analyzed query
/// breakdown.
/// </summary>
public sealed record SearchResult(
    string Query,
    IReadOnlyList<SearchHit> Hits,
    bool Weak,
    int TotalDocuments,
    double ElapsedMs,
    AnalyzedQuery? Analyzed = null,
    IReadOnlyList<FacetResult>? Facets = null,
    IReadOnlyList<string>? Warnings = null);

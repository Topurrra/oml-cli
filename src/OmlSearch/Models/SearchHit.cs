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
/// A ranked hit returned by a search engine query.
/// </summary>
/// <remarks>
/// The engine computes <see cref="Snippet"/> and <see cref="MatchedFields"/> on first access (they tokenize the whole
/// document, which dominated query time for deep result lists); the values are the same as when computed eagerly.
/// </remarks>
public sealed record SearchHit
{
    private string? _snippet;
    private int[]? _matchedFields;
    private Func<string>? _snippetFactory;
    private Func<int[]>? _fieldsFactory;

    public SearchHit(SearchDocument Document, double Score, string Snippet, int[] MatchedFields, int Tier = 0)
    {
        this.Document = Document;
        this.Score = Score;
        _snippet = Snippet;
        _matchedFields = MatchedFields;
        this.Tier = Tier;
    }

    internal SearchHit(
        SearchDocument document,
        double score,
        int tier,
        Func<string> snippetFactory,
        Func<int[]> fieldsFactory)
    {
        Document = document;
        Score = score;
        Tier = tier;
        _snippetFactory = snippetFactory;
        _fieldsFactory = fieldsFactory;
    }

    public SearchDocument Document { get; init; }

    public double Score { get; init; }

    public string Snippet
    {
        // Benign race: two threads may both compute the same value; the factory is never cleared, so no null read.
        // The factory captures the original document, so a `with { Document = ... }` copy keeps the original snippet.
        get => _snippet ??= _snippetFactory!();
        init
        {
            _snippet = value;
            _snippetFactory = null;
        }
    }

    public int[] MatchedFields
    {
        get => _matchedFields ??= _fieldsFactory!();
        init
        {
            _matchedFields = value;
            _fieldsFactory = null;
        }
    }

    public int Tier { get; init; }

    public void Deconstruct(
        out SearchDocument Document,
        out double Score,
        out string Snippet,
        out int[] MatchedFields,
        out int Tier)
    {
        Document = this.Document;
        Score = this.Score;
        Snippet = this.Snippet;
        MatchedFields = this.MatchedFields;
        Tier = this.Tier;
    }

    public bool Equals(SearchHit? other) =>
        other is not null &&
        (ReferenceEquals(this, other) ||
         (EqualityComparer<SearchDocument>.Default.Equals(Document, other.Document) &&
          Score.Equals(other.Score) &&
          string.Equals(Snippet, other.Snippet, StringComparison.Ordinal) &&
          ReferenceEquals(MatchedFields, other.MatchedFields) &&
          Tier == other.Tier));

    public override int GetHashCode() => HashCode.Combine(Document, Score, Snippet, MatchedFields, Tier);
}

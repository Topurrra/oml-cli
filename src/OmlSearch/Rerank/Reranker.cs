using OmlSearch.Models;

namespace OmlSearch.Rerank;

/// <summary>
/// Opt-in second stage: rescoring the top hits of any <see cref="SearchResult"/> with a cross-encoder. Nothing is
/// loaded until the first <see cref="Rerank"/> call. Ask the engine for at least <see cref="RerankOptions.TopN"/> hits
/// first.
/// </summary>
public sealed class Reranker : IDisposable
{
    private readonly RerankOptions _options;
    private readonly CrossEncoder _encoder;

    public Reranker(RerankOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.TopN < 1 || options.TopN > 1000)
        {
            throw new ArgumentException("RerankOptions.TopN must be from 1 to 1000.", nameof(options));
        }

        if (options.MaxTokens < 8)
        {
            throw new ArgumentException("RerankOptions.MaxTokens must be at least 8.", nameof(options));
        }

        _options = options;
        _encoder = CrossEncoder.Open(options.ModelPath);
    }

    /// <summary>
    /// The first <c>TopN</c> hits reordered by cross-encoder logit (their <see cref="SearchHit.Score"/> becomes that
    /// logit, ties broken by the old rank); the hits after them keep their order and score. Same hits, same count.
    /// </summary>
    public SearchResult Rerank(SearchResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var n = Math.Min(_options.TopN, result.Hits.Count);
        if (n < 2)
        {
            return result;
        }

        var scores = new float[n];
        for (var i = 0; i < n; i++)
        {
            scores[i] = _encoder.Score(result.Query, Passage(result.Hits[i]), _options.MaxTokens);
        }

        var order = Enumerable.Range(0, n).OrderByDescending(i => scores[i]).ThenBy(i => i).ToArray();
        var hits = new List<SearchHit>(result.Hits.Count);
        foreach (var i in order)
        {
            hits.Add(result.Hits[i] with { Score = scores[i] });
        }

        for (var i = n; i < result.Hits.Count; i++)
        {
            hits.Add(result.Hits[i]);
        }

        return result with { Hits = hits };
    }

    /// <summary>
    /// Cross-encoder logit of one pair; exposed for hosts and benchmarks that rank their own candidates.
    /// </summary>
    public float Score(string query, SearchDocument document) =>
        _encoder.Score(query, DefaultPassage(document), _options.MaxTokens);

    private string Passage(SearchHit hit) =>
        _options.PassageSelector is { } sel ? sel(hit) : DefaultPassage(hit.Document);

    private static string DefaultPassage(SearchDocument d) =>
        d.Body.Length == 0 ? d.Title : d.Title.Length == 0 ? d.Body : d.Title + " " + d.Body;

    public void Dispose() => _encoder.Dispose();
}

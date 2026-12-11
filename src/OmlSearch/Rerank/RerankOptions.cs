namespace OmlSearch.Rerank;

/// <summary>
/// Settings for the opt-in cross-encoder reranker. Reranking is off unless a host (or the CLI flag
/// <c>--rerank &lt;model-dir&gt;</c>) passes these to <see cref="Reranker.Rerank"/>;
/// <see cref="SearchOptions"/> and the index format are untouched.
/// </summary>
public sealed record RerankOptions
{
    /// <summary>
    /// Folder of a BERT cross-encoder in HuggingFace layout: <c>config.json</c>, <c>vocab.txt</c> and a single-logit
    /// <c>model.safetensors</c> (for example cross-encoder/ms-marco-MiniLM-L-6-v2, Apache-2.0).
    /// </summary>
    public required string ModelPath { get; init; }

    /// <summary>How many of the top hits are rescored. Hits below that keep their order. Default 20.</summary>
    public int TopN { get; init; } = 20;

    /// <summary>
    /// Longest query+passage input in tokens (the rest of the longer side is cut, as HuggingFace's default "longest
    /// first"). Cost grows with this, so 256 is the default rather than the model's 512.
    /// </summary>
    public int MaxTokens { get; init; } = 256;

    /// <summary>
    /// Text of a hit that is shown to the model: title, a space, then body (the BEIR reranking convention). Override to
    /// score something else.
    /// </summary>
    public Func<Models.SearchHit, string>? PassageSelector { get; init; }
}

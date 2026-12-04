using OmlSearch.Models;

namespace OmlSearch.Semantic;

/// <summary>
/// Produces L2-normalized dense embeddings in pure managed code or custom backends.
/// </summary>
public interface ITextEmbedder : IDisposable
{
    string ModelId { get; }
    int Dimensions { get; }

    /// <summary>
    /// Writes an L2-normalized embedding vector of length <see cref="Dimensions"/> into <paramref name="destination"/>.
    /// </summary>
    void Embed(ReadOnlySpan<char> text, Span<float> destination);

    float[] Embed(string text)
    {
        var vec = new float[Dimensions];
        Embed(text.AsSpan(), vec);
        return vec;
    }

    void EmbedBatch(IReadOnlyList<string> texts, float[] destinationFlat, int maxDegreeOfParallelism = -1);
}

/// <summary>
/// Optional second-stage reranker applied to top decoded candidates in hybrid mode.
/// </summary>
public interface IReranker
{
    IReadOnlyList<(int CandidateIndex, double Score)> Rerank(string query, IReadOnlyList<SearchDocument> candidates);
}

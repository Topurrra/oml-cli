using OmlMemory.Contradiction;
using OmlMemory.Security;
using OmlSearch.Models;

namespace OmlMemory.Engine;

/// <summary>
/// Configuration and pluggable security, contradiction, and retrieval providers for an OmlMemory engine.
/// </summary>
public sealed record MemoryOptions
{
    public IRedactionProvider Redactor { get; init; } = DefaultSecretRedactor.Instance;
    /// <summary>
    /// What Add/Retract/Consolidate do when the redactor finds a secret: refuse the write (the fail-closed default)
    /// or store it with the secret spans replaced by <c>[REDACTED:kind]</c> markers (see <see cref="SecretMode"/>).
    /// </summary>
    public SecretMode SecretMode { get; init; } = SecretMode.Refuse;
    public IContradictionDetector ContradictionDetector { get; init; } = LexicalContradictionDetector.Instance;
    /// <summary>
    /// Search options. Fusion is pinned to RRF, the ranking the memory quality suite was tuned on; OmlSearch's own
    /// default became Linear in S3, which measured no better on memory's non-blind splits (see RESULTS.md, M1 step 0).
    /// </summary>
    public SearchOptions SearchOptions { get; init; } = new() { Fusion = HybridFusion.Rrf };
    /// Maximum bytes for reusable embedded scope indexes. Zero disables disk reuse.
    public long ScopedIndexDiskBytes { get; init; } = 64L << 20;
    public int AutoFlushThreshold { get; init; } = 512;
    public double SemanticStrongThreshold { get; init; } = 0.38;
    /// <summary>Hybrid weak check: top-hit lexical coverage at or above this (but above 0) counts as lexical
    /// agreement.</summary>
    public double LexicalAgreementFloor { get; init; } = 0.25;
    /// <summary>Hybrid weak check: extra cosine required when the top hit shares a few query terms but under
    /// <see cref="LexicalAgreementFloor"/> of them.</summary>
    public double LexicalDisagreementMargin { get; init; } = 0.15;
    public bool FlushOnDispose { get; init; } = true;
    public bool FastContradictionCheck { get; init; } = true;
    public bool EnableGraphRecall { get; init; } = true;
    /// <summary>
    /// The graph co-activation boost of a record that also matched the query's words is at most this fraction of its
    /// own direct (lexical) score (0.05 = up to 5 percent): a tie-breaker between comparable direct matches, never a
    /// way for a weaker match to overtake a clearly stronger one. Records found only through the graph, and the
    /// explicit trap
    /// intent of a query, are not limited by it. A negative value turns the limit off.
    /// </summary>
    public double GraphBoostCap { get; init; } = 0.05;
}

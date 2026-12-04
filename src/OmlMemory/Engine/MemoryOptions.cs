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
    public IContradictionDetector ContradictionDetector { get; init; } = LexicalContradictionDetector.Instance;
    public SearchOptions SearchOptions { get; init; } = new();
    public int AutoFlushThreshold { get; init; } = 512;
    public double SemanticStrongThreshold { get; init; } = 0.38;
    public bool FlushOnDispose { get; init; } = true;
    public bool FastContradictionCheck { get; init; } = true;
    public bool EnableGraphRecall { get; init; } = true;
}

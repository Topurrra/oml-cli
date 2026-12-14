namespace OmlMemory.Models;

public enum CompressionLevel
{
    LosslessStructured = 0,
    Telegraphic = 1,
    UltraDense = 2,
}

public sealed record PackOptions(
    int MaxTokens = 250,
    CompressionLevel Level = CompressionLevel.Telegraphic,
    bool IncludeWhy = true,
    bool IncludeTraps = true,
    bool Deduplicate = true,
    double MmrLambda = 0.72);

public sealed record PackedMemoryContext(
    string Context,
    int IncludedHits,
    int IncludedTraps,
    int DeduplicatedCount,
    int RawEstimatedTokens,
    int CompressedEstimatedTokens,
    double CompressionRatio,
    double EntityRetentionRate,
    int[] CitedSeqs);

public sealed record ConsolidationOptions(
    double SimilarityThreshold = 0.78,
    int MinClusterSize = 2,
    bool IncludeLogs = true,
    bool DryRun = false,
    bool ScopeSummaries = false,
    int SummaryMinRecords = 3,
    int SummaryMaxLines = 24,
    int SummaryMaxChars = 1400);

public sealed record ConsolidationCluster(
    int CanonicalSeq,
    int[] MergedSeqs,
    string Scope,
    string MergedText);

public sealed record ConsolidationResult(
    int ScannedRecords,
    int ClustersMerged,
    int RecordsSuperseded,
    int EstimatedTokensSaved,
    IReadOnlyList<ConsolidationCluster> Clusters,
    int SummariesWritten = 0);

/// <summary>
/// Optional hook allowing callers to plug an external LLM or domain summarizer
/// into <see cref="Engine.OmlMemoryEngine.Consolidate"/>; defaults to deterministic extractive merging.
/// </summary>
public interface IMemorySummarizer
{
    string SummarizeCluster(string scope, IReadOnlyList<MemoryRecord> cluster);
}

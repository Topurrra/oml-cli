namespace OmlMemory.Models;

/// <summary>
/// Structured error with CLI exit code and actionable next-step hint.
/// </summary>
public sealed class MemoryException(string message, int exitCode = 2, string? hint = null) : Exception(message)
{
    public int ExitCode { get; } = exitCode;
    public string? Hint { get; } = hint;
}

public sealed record MemoryHit(
    MemoryRecord Record,
    double Score,
    int[] Overrides,
    string Snippet);

public sealed record MemoryRecallResult(
    string Query,
    IReadOnlyList<MemoryHit> Hits,
    IReadOnlyList<MemoryRecord> Traps,
    bool Weak,
    int TotalSearched,
    double ElapsedMs,
    string Notice,
    string? Warning = null);

/// <summary>
/// How well a recall's hits fit its question (see <c>OmlMemoryEngine.ExplainRecall</c>). Coverages and
/// <see cref="MissingIdf"/> count the question's analyzed terms; <see cref="TopCosine"/> is 0 without an embedder.
/// </summary>
/// <param name="QueryTerms">Distinct analyzed terms of the question.</param>
/// <param name="TopCoverage">Share of those terms the top hit contains.</param>
/// <param name="AnyCoverage">Share of those terms that any of the first five hits contains.</param>
/// <param name="MissingIdf">Rarity (0..1 idf) of the rarest question term that no shown hit contains; 1 = no record
/// has it, 0 = none missing.</param>
/// <param name="TopCosine">Embedding cosine of the question and the top hit.</param>
/// <param name="TopGap">(top score - second score) / top score.</param>
/// <param name="AnswerProbability">Calibrated chance that the store holds the answer (fitted on a dev split, see
/// RESULTS.md M9).</param>
public sealed record MemoryRecallSignals(
    int QueryTerms,
    double TopCoverage,
    double AnyCoverage,
    double MissingIdf,
    double TopCosine,
    double TopGap,
    double AnswerProbability)
{
    internal static MemoryRecallSignals Empty(int queryTerms) =>
        new(queryTerms, 0, 0, queryTerms == 0 ? 0 : 1, 0, 0, 0);
}

public sealed record MemoryAddResult(
    MemoryRecord Record,
    bool Duplicate,
    IReadOnlyList<MemoryRecord> Contradicts,
    IReadOnlyList<MemoryRecord> Similar,
    string? RepairedFile = null,
    long RepairedBytes = 0);

public sealed record MemoryDoctorResult(
    int TotalRecords,
    int LiveRecords,
    int RetractedOrSuperseded,
    int BadRecords,
    int FirstBadRecord,
    long TailBytes,
    string[] TornFiles,
    IReadOnlyList<(int Seq, string Reason)> Problems);

public sealed record TrapMatch(
    MemoryRecord Trap,
    string[] MatchedTerms,
    int Score);

public sealed record LegacyImportProblem(
    int Seq,
    string Reason);

public sealed record LegacyImportResult(
    int ImportedCount,
    int TotalLegacyRecords,
    IReadOnlyList<LegacyImportProblem> Problems,
    long TailBytes);

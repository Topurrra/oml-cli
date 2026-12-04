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

namespace OmlMemory.Models;

/// <summary>
/// Structured error with CLI exit code and actionable next-step hint.
/// </summary>
public sealed class MemoryException(string message, int exitCode = 2, string? hint = null) : Exception(message)
{
    public int ExitCode { get; } = exitCode;
    public string? Hint { get; } = hint;
}

/// <param name="Stale">True on a consolidated record whose scope+kind group received new records after its
/// <see cref="MemoryRecord.AsOfSeq"/>: the merge no longer covers everything the store knows (re-run
/// consolidate).</param>
public sealed record MemoryHit(
    MemoryRecord Record,
    double Score,
    int[] Overrides,
    string Snippet,
    bool Stale = false);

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
    IReadOnlyList<(int Seq, string Reason)> Problems,
    long SkippedBytes = 0);

public sealed record TrapMatch(
    MemoryRecord Trap,
    string[] MatchedTerms,
    int Score);

/// <summary>One pages-lite entry (Phase 5): the canonical summary record of a scope and whether the scope moved
/// since.</summary>
public sealed record MemoryPage(string Scope, MemoryRecord Summary, bool Stale);

public sealed record LegacyImportProblem(
    int Seq,
    string Reason);

public sealed record LegacyImportResult(
    int ImportedCount,
    int TotalLegacyRecords,
    IReadOnlyList<LegacyImportProblem> Problems,
    long TailBytes,
    long SkippedBytes = 0);

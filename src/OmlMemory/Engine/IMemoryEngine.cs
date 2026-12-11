using OmlMemory.Models;

namespace OmlMemory.Engine;

/// <summary>
/// Unified contract across Phase 0 baseline memory and Phases 1-3 cognitive graph memory engines.
/// </summary>
public interface IMemoryEngine : IDisposable
{
    MemoryAddResult Add(
        string text,
        string? kind = null,
        string? scope = null,
        string[]? entities = null,
        string[]? tags = null,
        string? why = null,
        int supersedes = -1,
        int confidence = 80,
        string source = "agent",
        DateTime? validFrom = null,
        DateTime? validUntil = null,
        MemoryScopeTier scopeTier = MemoryScopeTier.Project,
        DateTime? timestampUtc = null);

    MemoryRecord Retract(int seq, string why = "", string source = "agent");

    MemoryRecallResult Recall(
        string query,
        string? scope = null,
        string? kind = null,
        int top = 3,
        DateTime? asOfUtc = null);

    IReadOnlyList<(MemoryRecord Record, string Status)> List(
        string? scope = null, string? kind = null, bool includeAll = false, int top = 200);

    (MemoryRecord Record, string Status)? Show(int seq);

    IReadOnlyList<(MemoryRecord Record, string Status)> History(int seq);

    MemoryDoctorResult Doctor();

    IReadOnlyList<TrapMatch> FindTraps(string command, string? scope = null);
}

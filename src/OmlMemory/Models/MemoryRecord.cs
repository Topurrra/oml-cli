using System.Globalization;

namespace OmlMemory.Models;

/// <summary>
/// Visibility tier from ephemeral working memory up to organization-wide policy.
/// </summary>
public enum MemoryScopeTier
{
    Working = 0,
    Session = 1,
    Personal = 2,
    Project = 3,
    Org = 4,
}

/// <summary>
/// Domain-neutral memory entry with bi-temporal validity windows and tamper-evident hash chain metadata.
/// </summary>
public sealed class MemoryRecord
{
    public int Seq { get; set; }
    public string TimestampUtc { get; set; } = "";
    public string Kind { get; set; } = MemoryKinds.Fact;
    public int Confidence { get; set; } = 80;
    public int Supersedes { get; set; } = -1;
    public string Source { get; set; } = "agent";
    public string Method { get; set; } = "add";
    public string Scope { get; set; } = "";
    public MemoryScopeTier ScopeTier { get; set; } = MemoryScopeTier.Project;
    public string[] Entities { get; set; } = [];
    public string[] Tags { get; set; } = [];
    public DateTime? ValidFrom { get; set; }
    public DateTime? ValidUntil { get; set; }
    public string Hash { get; set; } = "";
    public string Text { get; set; } = "";
    public string Why { get; set; } = "";

    /// <summary>
    /// Explicit stable id that never changes when the record is exported, merged or renumbered.
    /// Empty means "use the deterministic content-derived id" (see <c>StableRecordIds</c>); it is only
    /// stored in the WAL when it differs from the derived one (for example a duplicate-suffixed id).
    /// </summary>
    public string StableId { get; set; } = "";

    public string Id => Seq.ToString(CultureInfo.InvariantCulture);
}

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

    /// <summary>
    /// Seqs of the source records a consolidated (merge) record was built from — its evidence. Empty for ordinary
    /// records. Stored in the WAL's optional trailer; frames without it are byte-identical to the old format.
    /// </summary>
    public int[] Evidence { get; set; } = [];

    /// <summary>
    /// Highest seq written by the consolidation transaction that created this record ("current as of here"); -1 for
    /// ordinary records. A recall flags the record stale when its scope+kind group received any later record, i.e.
    /// the merge no longer covers everything the store knows (Hindsight-style freshness, computed in O(1)).
    /// </summary>
    public int AsOfSeq { get; set; } = -1;

    public string Id => Seq.ToString(CultureInfo.InvariantCulture);
}

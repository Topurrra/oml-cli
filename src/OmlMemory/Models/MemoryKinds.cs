namespace OmlMemory.Models;

/// <summary>
/// Canonical epistemic memory record kinds across legacy and cognitive layers.
/// </summary>
public static class MemoryKinds
{
    public const string Fact = "fact";
    public const string Decision = "decision";
    public const string Preference = "pref";
    public const string Trap = "trap";
    public const string Log = "log";
    public const string Glossary = "glossary";
    public const string Answer = "answer";

    public const string Observation = "observation";
    public const string Opinion = "opinion";
    public const string Episode = "episode";
    public const string Core = "core";

    /// <summary>Internal-only: the canonical per-scope summary written by <c>Consolidate(ScopeSummaries: true)</c>
    /// (Phase 5, pages-lite). Not a valid user add kind; superseded by the next summary of its scope.</summary>
    public const string Summary = "summary";

    public const string Retract = "retract";

    public static readonly string[] LegacyKinds =
    [
        Fact, Decision, Preference, Trap, Log, Glossary, Answer,
    ];

    public static readonly string[] AllAddKinds =
    [
        Fact, Decision, Preference, Trap, Log, Glossary, Answer,
        Observation, Opinion, Episode, Core,
    ];

    private static readonly HashSet<string> ValidAddSet = new(AllAddKinds, StringComparer.Ordinal);
    private static readonly HashSet<string> LegacySet = new(LegacyKinds, StringComparer.Ordinal);

    public static bool IsValidAddKind(string kind) => ValidAddSet.Contains(kind);
    public static bool IsLegacyKind(string kind) => LegacySet.Contains(kind);
}

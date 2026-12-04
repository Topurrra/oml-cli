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

    // Cognitive / episodic / reflective kinds used across Phases 1-3
    public const string Observation = "observation";
    public const string Opinion = "opinion";
    public const string Episode = "episode";
    public const string Core = "core";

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

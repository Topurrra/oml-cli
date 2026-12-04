namespace OmlMemory.Contradiction;

public enum ContradictionRelation
{
    Entailment,
    Neutral,
    Contradiction,
}

/// <summary>
/// Pluggable contradiction and temporal overlap classifier.
/// </summary>
public interface IContradictionDetector
{
    ContradictionRelation Classify(string newerText, string olderText);
    bool WindowsOverlap(DateTime? aFrom, DateTime? aUntil, DateTime? bFrom, DateTime? bUntil);
}

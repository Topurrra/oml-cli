using System.Text.RegularExpressions;

namespace OmlMemory.Contradiction;

/// <summary>
/// Phase 0 domain-neutral lexical contradiction classifier (Jaccard subject overlap + antonyms + negations).
/// Preserved as the Phase 0 baseline oracle before Phase 2 structured SPO conflict detection.
/// </summary>
public sealed partial class LexicalContradictionDetector : IContradictionDetector
{
    public static readonly LexicalContradictionDetector Instance = new();

    private const double MinSubjectOverlap = 0.2;
    private const double EntailOverlap = 0.6;

    private static readonly string[] Negations = ["not", "never", "no", "none", "n't", "cannot", "false"];

    private static readonly (string A, string B)[] Antonyms =
    [
        ("likes", "hates"), ("likes", "dislikes"), ("loves", "hates"), ("love", "hate"),
        ("on", "off"), ("open", "closed"), ("true", "false"), ("yes", "no"),
        ("married", "single"), ("alive", "dead"),
        ("public", "private"), ("allow", "forbid"), ("enable", "disable"),
        ("enabled", "disabled"), ("required", "optional"),
    ];

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordTokenRegex();

    private LexicalContradictionDetector() { }

    public ContradictionRelation Classify(string newerText, string olderText) =>
        Classify(new PreparedText(newerText), new PreparedText(olderText));

    /// <summary>
    /// A text tokenized once for repeated pairwise <see cref="Classify(PreparedText, PreparedText)"/> calls
    /// (recall deduplication compares every candidate with every kept one). Same result as the string overload.
    /// </summary>
    internal sealed class PreparedText
    {
        private int _negation = -1;

        internal PreparedText(string text)
        {
            Text = text;
            TokenSet = Tokens(text);
        }

        internal string Text { get; }

        internal HashSet<string> TokenSet { get; }

        internal bool Negation
        {
            get
            {
                var n = _negation;
                if (n < 0)
                {
                    // Benign race: the value is a pure function of Text.
                    n = HasNegation(Text.ToLowerInvariant()) ? 1 : 0;
                    _negation = n;
                }

                return n == 1;
            }
        }
    }

    internal static ContradictionRelation Classify(PreparedText newer, PreparedText older)
    {
        var (ta, tb) = (newer.TokenSet, older.TokenSet);
        var overlap = Overlap(ta, tb);
        var sameSubject = overlap >= MinSubjectOverlap;
        if (!sameSubject && ta.Count(tb.Contains) < 2)
        {
            return ContradictionRelation.Neutral;
        }

        foreach (var (x, y) in Antonyms)
        {
            if ((ta.Contains(x) && tb.Contains(y)) || (ta.Contains(y) && tb.Contains(x)))
            {
                return ContradictionRelation.Contradiction;
            }
        }

        if (!sameSubject)
        {
            return ContradictionRelation.Neutral;
        }

        if (newer.Negation != older.Negation)
        {
            return ContradictionRelation.Contradiction;
        }

        return overlap >= EntailOverlap ? ContradictionRelation.Entailment : ContradictionRelation.Neutral;
    }

    public bool WindowsOverlap(DateTime? aFrom, DateTime? aUntil, DateTime? bFrom, DateTime? bUntil) =>
        !(aUntil is { } au && bFrom is { } bf && au <= bf) &&
        !(bUntil is { } bu && aFrom is { } af && bu <= af);

    private static HashSet<string> Tokens(string s) =>
        Words(s).Where(static t => t.Length >= 2).Select(static t => t.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<string> Words(string s) =>
        WordTokenRegex().Matches(s).Select(static m => m.Value);

    private static double Overlap(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        var inter = a.Count(b.Contains);
        return inter / (double)(a.Count + b.Count - inter);
    }

    private static bool HasNegation(string lower)
    {
        var words = Words(lower).ToArray();
        return Negations.Any(n => n is "n't" or "cannot"
            ? lower.Contains(n, StringComparison.Ordinal)
            : words.Contains(n));
    }
}

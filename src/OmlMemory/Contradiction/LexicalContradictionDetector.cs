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

    /// <summary>Longest text (distinct tokens) still treated as one claim; longer texts never contradict by words alone.</summary>
    internal const int MaxClaimTokens = 48;

    private static readonly HashSet<string> FunctionWords = new(StringComparer.Ordinal)
    {
        "the", "is", "are", "was", "were", "be", "been", "to", "of", "in", "on", "at", "for", "and", "or", "it", "we", "he",
        "she", "they", "you", "my", "me", "an", "as", "by", "do", "does", "did", "this", "that", "with", "from", "has",
        "have", "had", "if", "so", "up", "its",
    };

    private static readonly string[] Negations = ["not", "never", "no", "none", "n't", "cannot", "false"];

    private static readonly (string A, string B)[] Antonyms =
    [
        ("likes", "hates"), ("likes", "dislikes"), ("loves", "hates"), ("love", "hate"),
        ("on", "off"), ("open", "closed"), ("true", "false"), ("yes", "no"),
        ("married", "single"), ("alive", "dead"),
        ("public", "private"), ("allow", "forbid"), ("enable", "disable"),
        ("enabled", "disabled"), ("required", "optional"),
    ];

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

        // A contradiction is a claim against a claim. A long text (a conversation, a document) holds many claims and
        // always contains words such as "on", "off", "no", "not" somewhere, so word-level antonym/negation tests say
        // nothing about it: two long, loosely related records must never hide each other.
        if (ta.Count > MaxClaimTokens || tb.Count > MaxClaimTokens)
        {
            return ContradictionRelation.Neutral;
        }

        var inter = Intersection(ta, tb);
        var overlap = ta.Count == 0 || tb.Count == 0 ? 0 : inter / (double)(ta.Count + tb.Count - inter);
        if (overlap < MinSubjectOverlap && inter < 2)
        {
            return ContradictionRelation.Neutral; // the common case: nothing in common
        }

        var shared = SharedContentTokens(ta, tb);
        var sameSubject = overlap >= MinSubjectOverlap && shared >= 1;
        if (!sameSubject && shared < 2)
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

    /// <summary>
    /// The runs of letters and digits (what the regex <c>[\p{L}\p{N}]+</c> matched: letter and number categories,
    /// i.e. <see cref="char.IsLetter(char)"/> or <see cref="char.IsNumber(char)"/>), scanned by hand: the first regex use
    /// in a process costs a few milliseconds, more than all the work of a scoped recall.
    /// </summary>
    private static List<string> Words(string s)
    {
        var words = new List<string>();
        var start = -1;
        for (var i = 0; i <= s.Length; i++)
        {
            if (i < s.Length && (char.IsLetter(s[i]) || char.IsNumber(s[i])))
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                words.Add(s.Substring(start, i - start));
                start = -1;
            }
        }

        return words;
    }

    /// <summary>Shared tokens that carry meaning (function words such as "the" and "is" do not count).</summary>
    private static int SharedContentTokens(HashSet<string> a, HashSet<string> b)
    {
        var n = 0;
        foreach (var t in a)
        {
            if (b.Contains(t) && !FunctionWords.Contains(t)) n++;
        }

        return n;
    }

    /// <summary>Size of the intersection, counted from the smaller set.</summary>
    private static int Intersection(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count > b.Count) (a, b) = (b, a);
        var n = 0;
        foreach (var t in a)
        {
            if (b.Contains(t)) n++;
        }

        return n;
    }

    private static bool HasNegation(string lower)
    {
        var words = Words(lower);
        return Negations.Any(n => n is "n't" or "cannot"
            ? lower.Contains(n, StringComparison.Ordinal)
            : words.Contains(n));
    }
}

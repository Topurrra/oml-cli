namespace OmlMemory.Contradiction;

// Pieces of Classify that the engine's add-time scan evaluates on interned token ids instead of string sets: what a
// single token is worth to the pair test (function word, polarity word, which antonym pair sides it holds), the
// negation test of a whole text, and the one place where the pair decision's last step (the claim core) is written
// down in numbers.
public sealed partial class LexicalContradictionDetector
{
    internal const byte TokenFunction = 1;

    internal const byte TokenPolarity = 2;

    /// <summary>The smallest Jaccard share at which two claims are about one subject (the constant Classify
    /// uses).</summary>
    internal const double SubjectOverlap = MinSubjectOverlap;

    private static Dictionary<string, (ulong A, ulong B)>? _antonymMasks;

    // Built on first use (not in a static initializer: the other partial file's tables must exist first). Immutable
    // once built, so a race only builds it twice.
    private static Dictionary<string, (ulong A, ulong B)> AntonymMasks => _antonymMasks ??= BuildAntonymMasks();

    private static Dictionary<string, (ulong A, ulong B)> BuildAntonymMasks()
    {
        var map = new Dictionary<string, (ulong A, ulong B)>(StringComparer.Ordinal);
        if (!PairsFitSignature) return map;

        void Put(string word, ulong a, ulong b)
        {
            map.TryGetValue(word, out var cur);
            map[word] = (cur.A | a, cur.B | b);
        }

        for (var i = 0; i < Antonyms.Length; i++)
        {
            Put(Antonyms[i].A, 1UL << i, 0);
            Put(Antonyms[i].B, 0, 1UL << i);
        }

        for (var j = 0; j < ScriptAntonyms.Length; j++)
        {
            var i = Antonyms.Length + j;
            Put(ScriptAntonyms[j].A, 1UL << i, 0);
            Put(ScriptAntonyms[j].B, 0, 1UL << i);
        }

        return map;
    }

    /// <summary>
    /// False if the antonym pairs do not fit the 64-bit masks (then <see cref="TokenInfo"/> has nothing to say and the
    /// engine takes the string path).
    /// </summary>
    internal static bool MasksAvailable => PairsFitSignature;

    /// <summary>
    /// What one claim token is worth to the pair test: its flags (<see cref="TokenFunction"/>,
    /// <see cref="TokenPolarity"/>) and the bit masks of the antonym pair sides it is (bit i of
    /// <paramref name="a"/> = it is word A of pair i, as in
    /// <see cref="PolaritySignature"/>). A text's masks are the OR over its distinct tokens.
    /// </summary>
    internal static byte TokenInfo(string token, out ulong a, out ulong b)
    {
        a = 0;
        b = 0;
        if (AntonymMasks.TryGetValue(token, out var ab))
        {
            (a, b) = ab;
        }

        byte flags = 0;
        if (FunctionWords.Contains(token)) flags |= TokenFunction;
        if (PolarityTokens.Contains(token)) flags |= TokenPolarity;
        return flags;
    }

    /// <summary>Whether a text holds a negation (what <see cref="PreparedText.Negation"/> says of it).</summary>
    internal static bool TextHasNegation(string text) => HasNegation(text.ToLowerInvariant());

    /// <summary>
    /// The last test of <see cref="Classify(PreparedText, PreparedText)"/> before it says Contradiction, from counts:
    /// the two texts with the polarity words taken out are nearly the same text (<c>SameClaimCore</c>). The counts are
    /// the distinct tokens of each text (<paramref name="aCount"/>, <paramref name="bCount"/>), those that are not
    /// polarity words (<paramref name="aCore"/>, <paramref name="bCore"/>) and the non-polarity tokens they share.
    /// </summary>
    internal static bool SameClaimCoreCounts(int aCount, int bCount, int aCore, int bCore, int sharedCore)
    {
        if (aCount <= CoreMinTokens && bCount <= CoreMinTokens) return true;
        var union = aCore + bCore - sharedCore;
        return union == 0 || sharedCore / (double)union >= MinCoreOverlap;
    }
}

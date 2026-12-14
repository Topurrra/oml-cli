using OmlSearch.Text;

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

    /// <summary>Longest text (distinct tokens) still treated as one claim; longer texts never contradict by words
    /// alone.</summary>
    internal const int MaxClaimTokens = 48;

    private static readonly HashSet<string> FunctionWords = new(StringComparer.Ordinal)
    {
        "the", "is", "are", "was", "were", "be", "been", "to", "of", "in", "on", "at", "for", "and", "or", "it", "we",
        "he", "she", "they", "you", "my", "me", "an", "as", "by", "do", "does", "did", "this", "that", "with", "from",
        "has", "have", "had", "if", "so", "up", "its",
    };

    /// <summary>
    /// Whole-word negations, compared with the lower-cased words of a text. English first (the original list), then
    /// Georgian (არ "not", არა "no", ვერ "cannot", ნუ "don't", არც "neither", აღარ / ვეღარ "no longer"), Greek
    /// (δεν, μην, μη, όχι, with and without the accent) and Russian (не, нет, никогда), plus Korean 안 ("not").
    /// </summary>
    private static readonly HashSet<string> NegationWords = new(StringComparer.Ordinal)
    {
        "not", "never", "no", "none", "false",
        "არ", "არა", "ვერ", "ნუ", "არც", "აღარ", "ვეღარ",
        "δεν", "μην", "μη", "όχι", "οχι",
        "не", "нет", "никогда",
        "안",
    };

    /// <summary>English contractions found inside words.</summary>
    private static readonly string[] NegationInfixes = ["n't", "cannot"];

    /// <summary>
    /// Negation markers in scripts without spaces between words, found anywhere in the text: Chinese 不 没 沒 無 无 未 非,
    /// Japanese ない and ません, Korean 않 (않다), 없 (없다), 못.
    /// </summary>
    private static readonly string[] CjkNegations = ["不", "没", "沒", "無", "无", "未", "非", "ない", "ません", "않", "없", "못"];

    private static readonly (string A, string B)[] Antonyms =
    [
        ("likes", "hates"), ("likes", "dislikes"), ("loves", "hates"), ("love", "hate"),
        ("on", "off"), ("open", "closed"), ("true", "false"), ("yes", "no"),
        ("married", "single"), ("alive", "dead"),
        ("public", "private"), ("allow", "forbid"), ("enable", "disable"),
        ("enabled", "disabled"), ("required", "optional"),
    ];

    /// <summary>
    /// Antonym pairs in other scripts, written as plain words and compared after the same analysis as the claim tokens
    /// (Georgian case suffixes, Greek final sigma, CJK bigrams), so an inflected form still matches. A pair whose word
    /// does not analyze to exactly one token is left out (<see cref="BuildScriptAntonyms"/>).
    /// </summary>
    private static readonly (string A, string B)[] ScriptAntonymWords =
    [
        // Georgian: on/off (enabled/disabled), open/closed, public/private, alive/dead, love/hate, required/optional,
        // yes/no
        ("ჩართული", "გამორთული"), ("ღია", "დახურული"), ("საჯარო", "პირადი"), ("ცოცხალი", "მკვდარი"),
        ("მიყვარს", "მძულს"), ("სავალდებულო", "არჩევითი"), ("დიახ", "არა"),
        // Greek: open/closed, enabled/disabled, public/private, alive/dead, love/hate, required/optional, yes/no
        ("ανοιχτό", "κλειστό"), ("ενεργό", "ανενεργό"), ("δημόσιο", "ιδιωτικό"), ("ζωντανός", "νεκρός"),
        ("αγαπώ", "μισώ"), ("υποχρεωτικό", "προαιρετικό"), ("ναι", "όχι"),
        // Russian: on/off, open/closed, public/private, yes/no
        ("включено", "выключено"), ("открыт", "закрыт"), ("публичный", "приватный"), ("да", "нет"),
        // Chinese (simplified and traditional): open/closed, like/hate, enable/disable, allow/forbid, public/private
        ("打开", "关闭"), ("開啟", "關閉"), ("喜欢", "讨厌"), ("启用", "禁用"), ("允许", "禁止"), ("公开", "私有"),
        // Japanese: enabled/disabled, allowed/forbidden
        ("有効", "無効"), ("許可", "禁止"),
        // Korean: on/off, open/closed, allow/forbid
        ("켜짐", "꺼짐"), ("열림", "닫힘"), ("허용", "금지"),
    ];

    private static readonly (string A, string B)[] ScriptAntonyms = BuildScriptAntonyms();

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

        /// <summary>A text with its token set already made by
        /// <see cref="Tokens(string, Dictionary{string, string[]})"/>.</summary>
        internal PreparedText(string text, HashSet<string> tokenSet)
        {
            Text = text;
            TokenSet = tokenSet;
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

    /// <summary>
    /// What of a text can make <see cref="Classify(PreparedText, PreparedText)"/> say Contradiction: which side of each
    /// antonym pair its token set holds (bit i of <see cref="A"/> / <see cref="B"/> = word A / B of pair i, English
    /// pairs first, then the script pairs) and whether it has a negation. A pair of texts can only contradict when one
    /// holds the A word and the other the B word of some pair, or when exactly one of them is negated (the only two
    /// ways Classify reaches Contradiction), so <see cref="MayContradict"/> false means Classify is not Contradiction.
    /// <see cref="Complete"/> is false if there are more than 64 pairs: then every pair may contradict.
    /// </summary>
    internal sealed record PolaritySignature(ulong A, ulong B, bool Negation, bool Complete)
    {
        internal static bool MayContradict(PolaritySignature x, PolaritySignature y) =>
            !x.Complete || !y.Complete || ((x.A & y.B) | (x.B & y.A)) != 0 || x.Negation != y.Negation;
    }

    private static readonly bool PairsFitSignature = Antonyms.Length + ScriptAntonyms.Length <= 64;

    /// <summary>The <see cref="PolaritySignature"/> of a text from its distinct claim tokens.</summary>
    internal static PolaritySignature Signature(
        IReadOnlyCollection<string> tokenSet, string text, bool? negation = null)
    {
        var neg = negation ?? HasNegation(text.ToLowerInvariant());
        if (!PairsFitSignature) return new PolaritySignature(0, 0, neg, Complete: false);
        ulong a = 0, b = 0;
        var set = tokenSet as HashSet<string> ?? new HashSet<string>(tokenSet, StringComparer.Ordinal);
        for (var i = 0; i < Antonyms.Length; i++)
        {
            if (set.Contains(Antonyms[i].A)) a |= 1UL << i;
            if (set.Contains(Antonyms[i].B)) b |= 1UL << i;
        }

        for (var j = 0; j < ScriptAntonyms.Length; j++)
        {
            var i = Antonyms.Length + j;
            if (set.Contains(ScriptAntonyms[j].A)) a |= 1UL << i;
            if (set.Contains(ScriptAntonyms[j].B)) b |= 1UL << i;
        }

        return new PolaritySignature(a, b, neg, Complete: true);
    }

    /// <summary>The <see cref="PolaritySignature"/> of a prepared text (its negation flag is cached on it).</summary>
    internal static PolaritySignature Signature(PreparedText text) =>
        Signature(text.TokenSet, text.Text, text.Negation);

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
                return SameClaimCore(ta, tb) ? ContradictionRelation.Contradiction : ContradictionRelation.Neutral;
            }
        }

        foreach (var (x, y) in ScriptAntonyms)
        {
            if ((ta.Contains(x) && tb.Contains(y)) || (ta.Contains(y) && tb.Contains(x)))
            {
                return SameClaimCore(ta, tb) ? ContradictionRelation.Contradiction : ContradictionRelation.Neutral;
            }
        }

        if (!sameSubject)
        {
            return ContradictionRelation.Neutral;
        }

        if (newer.Negation != older.Negation)
        {
            return SameClaimCore(ta, tb) ? ContradictionRelation.Contradiction : ContradictionRelation.Neutral;
        }

        return overlap >= EntailOverlap ? ContradictionRelation.Entailment : ContradictionRelation.Neutral;
    }

    /// <summary>Smallest overlap (Jaccard) of two texts once the polarity words are taken out for them to be one
    /// claim said both ways.</summary>
    internal const double MinCoreOverlap = 0.5;

    /// <summary>
    /// The core test applies when either text has more distinct tokens than this. A shorter pair is one terse claim
    /// each ("the cache is on", "the cache is not on"), where the polarity word is a large share of the text and, in
    /// scripts without spaces or with suffixes, a negation cannot be taken out by token at all.
    /// </summary>
    internal const int CoreMinTokens = 10;

    /// <summary>
    /// A contradiction says the same thing with the opposite polarity ("the cache is on" against "the cache is off",
    /// "X does not cache" against "X does cache"): taking the negation and antonym words out, what is left is nearly
    /// the same text.
    /// Two chat turns that merely share a speaker, a greeting and one "not" or "on" are not such a pair.
    /// </summary>
    private static bool SameClaimCore(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count <= CoreMinTokens && b.Count <= CoreMinTokens) return true;
        var (ca, cb, ci) = (0, 0, 0);
        foreach (var t in a)
        {
            if (PolarityTokens.Contains(t)) continue;
            ca++;
            if (b.Contains(t)) ci++;
        }

        foreach (var t in b)
        {
            if (!PolarityTokens.Contains(t)) cb++;
        }

        var union = ca + cb - ci;
        return union == 0 || ci / (double)union >= MinCoreOverlap;
    }

    private static readonly HashSet<string> PolarityTokens = BuildPolarityTokens();

    private static HashSet<string> BuildPolarityTokens()
    {
        var set = new HashSet<string>(NegationWords, StringComparer.Ordinal);
        foreach (var (x, y) in Antonyms)
        {
            set.Add(x);
            set.Add(y);
        }

        foreach (var (x, y) in ScriptAntonyms)
        {
            set.Add(x);
            set.Add(y);
        }

        return set;
    }

    /// <summary>
    /// <see cref="Classify(PreparedText, PreparedText)"/> with the older text given as its distinct tokens (the members
    /// of its token set, as an array): the two early exits (a text longer than a claim, nothing in common) are decided
    /// from the counts alone, and only a pair that passes them builds the older text's set for the full test. Same
    /// result.
    /// </summary>
    internal static ContradictionRelation Classify(PreparedText newer, string[] olderTokens, string olderText) =>
        PassesEarlyExits(newer, olderTokens)
            ? Classify(newer, new PreparedText(olderText, new HashSet<string>(olderTokens, StringComparer.Ordinal)))
            : ContradictionRelation.Neutral;

    /// <summary>
    /// Same result as <see cref="Classify(PreparedText, string[], string)"/> with a caller-owned scratch set
    /// (Ordinal comparer) instead of a fresh HashSet per pair: the scratch is cleared and refilled with the
    /// distinct <paramref name="olderTokens"/>, so the older text's token set has identical contents. The caller
    /// must own the scratch exclusively for the duration of the call and must not use the returned relation's
    /// inputs afterwards (the PreparedText keeps referencing the scratch).
    /// </summary>
    internal static ContradictionRelation Classify(
        PreparedText newer, string[] olderTokens, string olderText, HashSet<string> scratch)
    {
        if (!PassesEarlyExits(newer, olderTokens))
        {
            return ContradictionRelation.Neutral;
        }

        scratch.Clear();
        foreach (var t in olderTokens)
        {
            scratch.Add(t);
        }

        return Classify(newer, new PreparedText(olderText, scratch));
    }

    /// <summary>
    /// The two early exits of <see cref="Classify(PreparedText, PreparedText)"/> decided from counts alone (a text
    /// longer
    /// than a claim; nothing in common): false means Classify is Neutral for the pair.
    /// </summary>
    internal static bool PassesEarlyExits(PreparedText newer, string[] olderTokens)
    {
        var ta = newer.TokenSet;
        var tbCount = olderTokens.Length;
        if (ta.Count > MaxClaimTokens || tbCount > MaxClaimTokens)
        {
            return false;
        }

        var inter = 0;
        foreach (var t in olderTokens)
        {
            if (ta.Contains(t)) inter++;
        }

        var overlap = ta.Count == 0 || tbCount == 0 ? 0 : inter / (double)(ta.Count + tbCount - inter);
        return !(overlap < MinSubjectOverlap && inter < 2);
    }

    /// <summary>
    /// The two early exits of <see cref="Classify(PreparedText, PreparedText)"/> from the token counts of the two texts
    /// and the size of their intersection: false means Classify is Neutral for the pair.
    /// </summary>
    internal static bool PassesEarlyExits(int countA, int countB, int inter)
    {
        if (countA > MaxClaimTokens || countB > MaxClaimTokens)
        {
            return false;
        }

        var overlap = countA == 0 || countB == 0 ? 0 : inter / (double)(countA + countB - inter);
        return !(overlap < MinSubjectOverlap && inter < 2);
    }

    public bool WindowsOverlap(DateTime? aFrom, DateTime? aUntil, DateTime? bFrom, DateTime? bUntil) =>
        !(aUntil is { } au && bFrom is { } bf && au <= bf) &&
        !(bUntil is { } bu && aFrom is { } af && bu <= af);

    /// <summary>
    /// The lower-cased words of a text. Latin and Cyrillic words are exactly what they always were. With the script
    /// rules of <see cref="TextAnalyzer"/> (<see cref="AnalyzerMode.Scripts"/>): CJK runs become overlapping character
    /// bigrams (a lone character stays one token), Georgian words fold Mtavruli and lose a case suffix, Greek final
    /// sigma folds to sigma, so a changed claim in those scripts is compared like an English one.
    /// </summary>
    private static HashSet<string> Tokens(string s)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var w in Words(s))
        {
            AddWordTokens(set, w);
        }

        return set;
    }

    /// <summary>
    /// The same set as <see cref="Tokens(string)"/>: the words are found the same way (runs of letters and digits), but
    /// each distinct word's tokens are made once and kept in <paramref name="wordCache"/> (word to its tokens), and
    /// words are looked up as spans, so a record of known words costs lookups instead of new strings. The caller owns
    /// the cache and its locking.
    /// </summary>
    internal static HashSet<string> Tokens(string s, Dictionary<string, string[]> wordCache)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var lookup = wordCache.GetAlternateLookup<ReadOnlySpan<char>>();
        var start = -1;
        for (var i = 0; i <= s.Length; i++)
        {
            if (i < s.Length && (char.IsLetter(s[i]) || char.IsNumber(s[i])))
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                var span = s.AsSpan(start, i - start);
                if (!lookup.TryGetValue(span, out var tokens))
                {
                    var word = span.ToString();
                    var one = new HashSet<string>(StringComparer.Ordinal);
                    AddWordTokens(one, word);
                    tokens = [.. one];
                    wordCache[word] = tokens;
                }

                foreach (var t in tokens) set.Add(t);
                start = -1;
            }
        }

        return set;
    }

    /// <summary>The tokens of one word (a run of letters and digits), as <see cref="Tokens(string)"/> adds
    /// them.</summary>
    private static void AddWordTokens(HashSet<string> set, string w)
    {
        if (!w.AsSpan().ContainsAnyExceptInRange('\0', 'ͯ'))
        {
            if (w.Length >= 2) set.Add(w.ToLowerInvariant());
            return;
        }

        var i = 0;
        while (i < w.Length)
        {
            var j = i;
            var cjk = ScriptText.IsCjk(w[i]);
            while (j < w.Length && ScriptText.IsCjk(w[j]) == cjk) j++;
            if (!cjk) AddScriptWord(set, w[i..j]);
            else if (j - i == 1) set.Add(w.Substring(i, 1));
            else for (var k = i; k < j - 1; k++) set.Add(w.Substring(k, 2));
            i = j;
        }
    }

    private static void AddScriptWord(HashSet<string> set, string word)
    {
        if (word.Length < 2) return;
        set.Add(TextAnalyzer.Stem(TextAnalyzer.Lower(word, AnalyzerMode.Scripts), AnalyzerMode.Scripts));
    }

    /// <summary>
    /// The runs of letters and digits (what the regex <c>[\p{L}\p{N}]+</c> matched: letter and number categories,
    /// i.e. <see cref="char.IsLetter(char)"/> or <see cref="char.IsNumber(char)"/>), scanned by hand: the first regex
    /// use in a process costs a few milliseconds, more than all the work of a scoped recall.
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
        foreach (var n in NegationInfixes)
        {
            if (lower.Contains(n, StringComparison.Ordinal)) return true;
        }

        foreach (var w in Words(lower))
        {
            if (NegationWords.Contains(w)) return true;
        }

        // CJK, kana and Hangul (U+3000 and up) write negation inside a run with no spaces.
        if (lower.AsSpan().ContainsAnyInRange('　', '￯'))
        {
            foreach (var n in CjkNegations)
            {
                if (lower.Contains(n, StringComparison.Ordinal)) return true;
            }
        }

        return false;
    }

    private static (string A, string B)[] BuildScriptAntonyms()
    {
        var list = new List<(string, string)>(ScriptAntonymWords.Length);
        foreach (var (a, b) in ScriptAntonymWords)
        {
            if (Single(a) is { } x && Single(b) is { } y) list.Add((x, y));
        }

        return list.ToArray();

        static string? Single(string word)
        {
            var t = Tokens(word);
            return t.Count == 1 ? t.First() : null;
        }
    }

    /// <summary>Script antonym pairs after analysis (tests check that none of the listed pairs was dropped).</summary>
    internal static int ScriptAntonymCount => ScriptAntonyms.Length;

    internal static int ScriptAntonymWordCount => ScriptAntonymWords.Length;
}

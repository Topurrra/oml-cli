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

    /// <summary>Longest text (distinct tokens) still treated as one claim; longer texts never contradict by words alone.</summary>
    internal const int MaxClaimTokens = 48;

    private static readonly HashSet<string> FunctionWords = new(StringComparer.Ordinal)
    {
        "the", "is", "are", "was", "were", "be", "been", "to", "of", "in", "on", "at", "for", "and", "or", "it", "we", "he",
        "she", "they", "you", "my", "me", "an", "as", "by", "do", "does", "did", "this", "that", "with", "from", "has",
        "have", "had", "if", "so", "up", "its",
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
        // Georgian: on/off (enabled/disabled), open/closed, public/private, alive/dead, love/hate, required/optional, yes/no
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

        foreach (var (x, y) in ScriptAntonyms)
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
            if (!w.AsSpan().ContainsAnyExceptInRange('\0', 'ͯ'))
            {
                if (w.Length >= 2) set.Add(w.ToLowerInvariant());
                continue;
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

        return set;
    }

    private static void AddScriptWord(HashSet<string> set, string word)
    {
        if (word.Length < 2) return;
        set.Add(TextAnalyzer.Stem(TextAnalyzer.Lower(word, AnalyzerMode.Scripts), AnalyzerMode.Scripts));
    }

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

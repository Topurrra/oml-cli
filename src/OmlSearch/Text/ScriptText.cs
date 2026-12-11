using System.Text;

namespace OmlSearch.Text;

/// <summary>
/// Optional, script-aware analysis steps. Both flags only ever touch words that contain a non-ASCII character
/// (and CJK runs), so plain English / ASCII text is tokenized and stemmed exactly as before whatever the mode.
/// </summary>
[Flags]
public enum AnalyzerMode
{
    /// <summary>Legacy behaviour: whole-word tokens, English stemmer only.</summary>
    None = 0,

    /// <summary>
    /// Script handling: CJK (Han, Hiragana, Katakana) runs become overlapping character bigrams (a lone character
    /// stays a unigram); Georgian words get a light suffix stripper; Greek final sigma folds to sigma.
    /// </summary>
    Scripts = 1,

    /// <summary>
    /// Diacritic folding of the stem form: Latin accents (Latin-1 and Latin Extended-A, plus sharp s, ae, oe, thorn),
    /// Greek tonos and dialytika, Cyrillic yo to ye. Raw (surface) terms keep their accents.
    /// </summary>
    FoldDiacritics = 2,
}

/// <summary>Script detection, diacritic folding and the Georgian suffix stripper.</summary>
public static class ScriptText
{
    /// <summary>Han, Hiragana, Katakana (not Hangul, which is written with spaces).</summary>
    public static bool IsCjk(char c) =>
        c >= '぀' && (c <= 'ヿ' || (c >= 'ㇰ' && c <= 'ㇿ') || (c >= '㐀' && c <= '䶿')
                          || (c >= '一' && c <= '鿿') || (c >= '豈' && c <= '﫿'));

    /// <summary>Georgian letters: Mkhedruli (U+10D0..U+10FF) and Mtavruli (U+1C90..U+1CBF).</summary>
    public static bool IsGeorgian(char c) =>
        (c >= 'ა' && c <= 'ჿ') || (c >= 'Ა' && c <= 'Ჿ');

    /// <summary>Lower-cases a single character, mapping Georgian Mtavruli onto Mkhedruli explicitly.</summary>
    public static char LowerGeorgian(char c) =>
        c >= 'Ა' && c <= 'Ჿ' ? (char)(c - 0x1C90 + 0x10D0) : c;

    private const string Latin1Fold =
        "aaaaaaæ" + "c" + "eeee" + "iiii" + "d" + "n" + "ooooo" + "÷" + "o" + "uuuu" + "y" + "þ" + "y";

    private const string LatinExtAFold =
        "aaaaaa" + "cccccccc" + "dddd" + "eeeeeeeeee" + "gggggggg" + "hhhh" + "iiiiiiiiii" + "ĳĳ" + "jj" + "kkk"
        + "llllllllll" + "nnnnnnnnn" + "oooooo" + "œœ" + "rrrrrr" + "ssssssss" + "tttttt" + "uuuuuuuuuuuu"
        + "ww" + "yyy" + "zzzzzz" + "s";

    /// <summary>
    /// Folds diacritics out of a lower-case word (Latin-1, Latin Extended-A, Greek tonos, Cyrillic yo). Returns the
    /// same instance when nothing changes. Cyrillic short i and other Cyrillic letters are left alone on purpose.
    /// </summary>
    public static string FoldDiacritics(string w)
    {
        StringBuilder? sb = null;
        for (var i = 0; i < w.Length; i++)
        {
            var c = w[i];
            string? rep = null;
            if (c >= 'ß')
            {
                if (c == 'ß')
                {
                    rep = "ss";
                }
                else if (c <= 'ÿ')
                {
                    rep = FoldFromTable(Latin1Fold[c - 0xE0], c);
                }
                else if (c >= 'Ā' && c <= 'ſ')
                {
                    rep = FoldFromTable(LatinExtAFold[c - 0x100], c);
                }
                else if (c is >= 'ΐ' and <= 'ώ')
                {
                    rep = c switch
                    {
                        'ά' => "α",
                        'έ' => "ε",
                        'ή' => "η",
                        'ί' or 'ϊ' or 'ΐ' => "ι",
                        'ό' => "ο",
                        'ύ' or 'ϋ' or 'ΰ' => "υ",
                        'ώ' => "ω",
                        _ => null,
                    };
                }
                else if (c == 'ё')
                {
                    rep = "е";
                }
            }

            if (rep is null)
            {
                sb?.Append(c);
                continue;
            }

            if (sb is null)
            {
                sb = new StringBuilder(w.Length + 2);
                sb.Append(w, 0, i);
            }

            sb.Append(rep);
        }

        return sb is null ? w : sb.ToString();
    }

    private static string? FoldFromTable(char mapped, char original) =>
        mapped switch
        {
            'æ' => "ae",
            'þ' => "th",
            'ĳ' => "ij",
            'œ' => "oe",
            _ => mapped == original ? null : mapped.ToString(),
        };

    // Georgian suffix layers, applied in this order (each at most once, longest suffix first within a layer), keeping
    // at least MinStem letters. Layer 1: postpositions. Layer 2: case endings. Layer 3: plural -eb-.
    // Nouns only; verb conjugation is not handled (see README). Derived from standard Georgian grammar tables.
    private const int MinStem = 3;

    private static readonly string[] Postpositions =
    [
        "ისთვის", // ისთვის
        "ისგან",       // ისგან
        "თვის",             // თვის
        "გან",                   // გან
        "დან",                   // დან
        "თან",                   // თან
        "ზე",                         // ზე
        "ში",                         // ში
    ];

    private static readonly string[] Cases =
    [
        "ით",   // ით
        "ად",   // ად
        "ის",   // ის
        "მა",   // მა
        "ები", // ები
        "ს",         // ს
        "ი",         // ი
    ];

    private const string Plural = "ებ";

    /// <summary>
    /// Light Georgian suffix stripper for lower-case Mkhedruli words: postposition, then case ending, then the plural
    /// marker. Words shorter than <c>MinStem + 1</c> letters, and words with non-Georgian letters, are returned
    /// unchanged.
    /// </summary>
    public static string StemGeorgian(string w)
    {
        if (w.Length <= MinStem)
        {
            return w;
        }

        foreach (var ch in w)
        {
            if (!IsGeorgian(ch))
            {
                return w;
            }
        }

        var span = w.AsSpan();
        span = StripOne(span, Postpositions);
        span = StripOne(span, Cases);
        if (span.Length - Plural.Length >= MinStem && span.EndsWith(Plural.AsSpan(), StringComparison.Ordinal))
        {
            span = span[..^Plural.Length];
        }

        // Layer 4: the bare a-stem nominative (baza, daqva) carries no case ending, but its other forms (bazis, bazas,
        // bazit) lose the vowel, so drop a final -a to land on the same stem.
        if (span.Length - 1 >= MinStem && span[^1] == 'ა')
        {
            span = span[..^1];
        }

        return span.Length == w.Length ? w : span.ToString();
    }

    private static ReadOnlySpan<char> StripOne(ReadOnlySpan<char> span, string[] suffixes)
    {
        foreach (var s in suffixes)
        {
            if (span.Length - s.Length >= MinStem && span.EndsWith(s.AsSpan(), StringComparison.Ordinal))
            {
                return span[..^s.Length];
            }
        }

        return span;
    }
}

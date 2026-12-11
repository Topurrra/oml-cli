using System.Globalization;
using System.Text;
using OmlSearch.Semantic.Model2Vec;

namespace OmlSearch.Rerank;

/// <summary>
/// BERT "uncased" tokenizer from a vocab.txt: clean, split CJK, lower-case, strip accents, split on punctuation, then
/// greedy longest-match WordPiece. Same behaviour as HuggingFace BertTokenizer with do_lower_case (the models used
/// here).
/// </summary>
internal sealed class BertWordPiece
{
    private const int MaxCharsPerWord = 100;
    private readonly Dictionary<string, int> _vocab;

    public int ClsId { get; }
    public int SepId { get; }
    public int UnkId { get; }
    public int PadId { get; }
    public int VocabSize => _vocab.Count;

    public BertWordPiece(Dictionary<string, int> vocab)
    {
        _vocab = vocab;
        ClsId = Id("[CLS]");
        SepId = Id("[SEP]");
        UnkId = Id("[UNK]");
        PadId = vocab.TryGetValue("[PAD]", out var p) ? p : 0;
    }

    public static BertWordPiece LoadVocabFile(string path)
    {
        var vocab = new Dictionary<string, int>(32768, StringComparer.Ordinal);
        var i = 0;
        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            vocab[line.TrimEnd('\r', '\n')] = i++;
        }

        if (vocab.Count == 0)
        {
            throw new InvalidDataException("vocab.txt is empty.");
        }

        return new BertWordPiece(vocab);
    }

    private int Id(string token) =>
        _vocab.TryGetValue(token, out var id) ? id : throw new InvalidDataException($"vocab.txt has no {token} token.");

    /// <summary>Token ids of one text (no special tokens).</summary>
    public List<int> Tokenize(string text)
    {
        var ids = new List<int>();
        var clean = Clean(HfTokenizer.ReplaceInvalidUnicode(text));
        foreach (var word in SplitWords(clean))
        {
            WordPiece(word, ids);
        }

        return ids;
    }

    /// <summary>
    /// [CLS] a [SEP] b [SEP] with segment ids 0/1, cut to <paramref name="maxTokens"/> by removing from the longer side
    /// first.
    /// </summary>
    public (int[] Ids, int[] Types) EncodePair(string a, string b, int maxTokens)
    {
        var ta = Tokenize(a);
        var tb = Tokenize(b);
        var budget = Math.Max(3, maxTokens) - 3;
        while (ta.Count + tb.Count > budget)
        {
            if (ta.Count > tb.Count) { ta.RemoveAt(ta.Count - 1); }
            else { tb.RemoveAt(tb.Count - 1); }
        }

        var ids = new int[ta.Count + tb.Count + 3];
        var types = new int[ids.Length];
        var n = 0;
        ids[n++] = ClsId;
        foreach (var t in ta) { ids[n++] = t; }
        ids[n++] = SepId;
        var firstOfB = n;
        foreach (var t in tb) { ids[n++] = t; }
        ids[n++] = SepId;
        for (var i = firstOfB; i < n; i++) { types[i] = 1; }
        return (ids, types);
    }

    /// <summary>
    /// Drops control characters, maps all whitespace to a space, lower-cases, strips accents, spaces out CJK.
    /// </summary>
    private static string Clean(string text)
    {
        var sb = new StringBuilder(text.Length + 8);
        var decomposed = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var cp = rune.Value;
            if (cp == 0 || cp == 0xFFFD)
            {
                continue;
            }

            if (IsWhitespace(cp))
            {
                decomposed.Append(' ');
                continue;
            }

            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse or UnicodeCategory.Surrogate)
            {
                continue;
            }

            if (IsCjk(cp))
            {
                decomposed.Append(' ').Append(rune.ToString()).Append(' ');
            }
            else
            {
                decomposed.Append(rune.ToString());
            }
        }

        var lower = decomposed.ToString().ToLowerInvariant();
        string formD;
        try
        {
            formD = lower.Normalize(NormalizationForm.FormD);
        }
        catch (ArgumentException)
        {
            formD = lower;
        }

        foreach (var ch in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    private static IEnumerable<string> SplitWords(string clean)
    {
        var cur = new StringBuilder();
        foreach (var rune in clean.EnumerateRunes())
        {
            if (rune.Value == ' ')
            {
                if (cur.Length > 0) { yield return cur.ToString(); cur.Clear(); }
            }
            else if (IsPunctuation(rune))
            {
                if (cur.Length > 0) { yield return cur.ToString(); cur.Clear(); }
                yield return rune.ToString();
            }
            else
            {
                cur.Append(rune.ToString());
            }
        }

        if (cur.Length > 0) { yield return cur.ToString(); }
    }

    private void WordPiece(string word, List<int> output)
    {
        if (word.Length > MaxCharsPerWord)
        {
            output.Add(UnkId);
            return;
        }

        var start = 0;
        var mark = output.Count;
        while (start < word.Length)
        {
            var end = word.Length;
            var found = -1;
            while (start < end)
            {
                var piece = start == 0 ? word[start..end] : "##" + word[start..end];
                if (_vocab.TryGetValue(piece, out var id))
                {
                    found = id;
                    break;
                }

                end--;
            }

            if (found < 0)
            {
                output.RemoveRange(mark, output.Count - mark);
                output.Add(UnkId);
                return;
            }

            output.Add(found);
            start = end;
        }
    }

    private static bool IsWhitespace(int cp) =>
        cp is ' ' or '\t' or '\n' or '\r'
        || (cp > 127 && Rune.GetUnicodeCategory(new Rune(cp)) == UnicodeCategory.SpaceSeparator);

    private static bool IsPunctuation(Rune r)
    {
        var cp = r.Value;
        if ((cp >= 33 && cp <= 47) || (cp >= 58 && cp <= 64) || (cp >= 91 && cp <= 96) || (cp >= 123 && cp <= 126))
        {
            return true;
        }

        return Rune.GetUnicodeCategory(r) is UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation
            or UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation
            or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation
            or UnicodeCategory.OtherPunctuation;
    }

    private static bool IsCjk(int cp) =>
        (cp >= 0x4E00 && cp <= 0x9FFF) || (cp >= 0x3400 && cp <= 0x4DBF) || (cp >= 0x20000 && cp <= 0x2A6DF) ||
        (cp >= 0x2A700 && cp <= 0x2B73F) || (cp >= 0x2B740 && cp <= 0x2B81F) || (cp >= 0x2B820 && cp <= 0x2CEAF) ||
        (cp >= 0xF900 && cp <= 0xFAFF) || (cp >= 0x2F800 && cp <= 0x2FA1F);
}

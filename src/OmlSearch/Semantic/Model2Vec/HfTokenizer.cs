using System.Globalization;
using System.Text;
using System.Text.Json;

namespace OmlSearch.Semantic.Model2Vec;

/// <summary>
/// Pure-C# NativeAOT-safe HuggingFace tokenizer.json loader and subword encoder
/// supporting WordPiece (BGE/BERT), Unigram/SentencePiece (▁), and BPE/WordLevel vocabularies.
/// </summary>
public sealed class HfTokenizer
{
    private readonly Dictionary<string, int> _vocab;
    private readonly HashSet<int> _specialIds;
    private readonly int _unkId;
    private readonly string _subwordPrefix;
    private readonly bool _isUnigram;
    private readonly bool _lowercase;
    private readonly bool _stripAccents;
    private readonly int _maxWordLength;

    private HfTokenizer(
        Dictionary<string, int> vocab,
        HashSet<int> specialIds,
        int unkId,
        string subwordPrefix,
        bool isUnigram,
        bool lowercase,
        bool stripAccents,
        int maxWordLength = 100)
    {
        _vocab = vocab;
        _specialIds = specialIds;
        _unkId = unkId;
        _subwordPrefix = subwordPrefix;
        _isUnigram = isUnigram;
        _lowercase = lowercase;
        _stripAccents = stripAccents;
        _maxWordLength = maxWordLength;
    }

    public int VocabSize => _vocab.Count;
    public int UnkId => _unkId;
    public bool IsSpecial(int id) => _specialIds.Contains(id);

    public static HfTokenizer CreateInMemory(
        Dictionary<string, int> vocab,
        string subwordPrefix = "##",
        bool isUnigram = false,
        bool lowercase = true,
        bool stripAccents = true,
        int unkId = -1,
        IEnumerable<int>? specialIds = null)
    {
        var copy = new Dictionary<string, int>(vocab, StringComparer.Ordinal);
        if (unkId < 0 && copy.TryGetValue("[UNK]", out var u)) unkId = u;
        return new HfTokenizer(
            copy,
            specialIds is not null ? new HashSet<int>(specialIds) : [],
            unkId,
            subwordPrefix,
            isUnigram,
            lowercase,
            stripAccents);
    }

    public static HfTokenizer LoadFromFile(string tokenizerJsonPath)
    {
        ArgumentNullException.ThrowIfNull(tokenizerJsonPath);
        var bytes = File.ReadAllBytes(Path.GetFullPath(tokenizerJsonPath));
        return ParseJson(bytes);
    }

    public static HfTokenizer ParseJson(ReadOnlySpan<byte> utf8Json)
    {
        using var doc = JsonDocument.Parse(utf8Json.ToArray());
        var root = doc.RootElement;

        if (!root.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("tokenizer.json is missing 'model' object.");
        }

        var modelType = model.TryGetProperty("type", out var mt) ? mt.GetString() ?? "WordPiece" : "WordPiece";
        var isUnigram = string.Equals(modelType, "Unigram", StringComparison.OrdinalIgnoreCase);
        var subwordPrefix = model.TryGetProperty("continuing_subword_prefix", out var csp) && csp.ValueKind == JsonValueKind.String
            ? csp.GetString() ?? "##"
            : (isUnigram ? "\u2581" : "##");
        var maxChars = model.TryGetProperty("max_input_chars_per_word", out var mc) && mc.ValueKind == JsonValueKind.Number
            ? mc.GetInt32()
            : 100;

        var vocab = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!model.TryGetProperty("vocab", out var vocabEl))
        {
            throw new InvalidDataException("tokenizer.json is missing 'model.vocab'.");
        }

        if (vocabEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in vocabEl.EnumerateObject())
            {
                vocab[p.Name] = p.Value.GetInt32();
            }
        }
        else if (vocabEl.ValueKind == JsonValueKind.Array)
        {
            var idx = 0;
            foreach (var item in vocabEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() >= 1)
                {
                    var tok = item[0].GetString();
                    if (tok is not null) vocab[tok] = idx;
                }

                idx++;
            }
        }
        else
        {
            throw new InvalidDataException("Unsupported 'model.vocab' shape in tokenizer.json.");
        }

        var unkId = -1;
        if (model.TryGetProperty("unk_token", out var ut) && ut.ValueKind == JsonValueKind.String && ut.GetString() is { } unkTok)
        {
            vocab.TryGetValue(unkTok, out unkId);
        }
        else if (model.TryGetProperty("unk_id", out var ui) && ui.ValueKind == JsonValueKind.Number)
        {
            unkId = ui.GetInt32();
        }
        else if (vocab.TryGetValue("[UNK]", out var fallbackUnk))
        {
            unkId = fallbackUnk;
        }
        else if (vocab.TryGetValue("<unk>", out var fallbackUnk2))
        {
            unkId = fallbackUnk2;
        }

        var specialIds = new HashSet<int>();
        if (unkId >= 0) specialIds.Add(unkId);

        if (root.TryGetProperty("added_tokens", out var added) && added.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in added.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt32() : -1;
                var content = item.TryGetProperty("content", out var ctEl) ? ctEl.GetString() : null;
                var isSpecial = item.TryGetProperty("special", out var spEl) && spEl.ValueKind == JsonValueKind.True;

                if (content is not null && id >= 0)
                {
                    vocab.TryAdd(content, id);
                    if (isSpecial) specialIds.Add(id);
                }
            }
        }

        var lowercase = true;
        var stripAccents = true;
        if (root.TryGetProperty("normalizer", out var norm) && norm.ValueKind == JsonValueKind.Object)
        {
            ReadNormalizerFlags(norm, ref lowercase, ref stripAccents);
        }

        return new HfTokenizer(vocab, specialIds, unkId, subwordPrefix, isUnigram, lowercase, stripAccents, maxChars);
    }

    private static void ReadNormalizerFlags(JsonElement norm, ref bool lowercase, ref bool stripAccents)
    {
        if (norm.TryGetProperty("lowercase", out var lc))
        {
            lowercase = lc.ValueKind == JsonValueKind.True;
        }

        if (norm.TryGetProperty("strip_accents", out var sa) && sa.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            stripAccents = sa.ValueKind == JsonValueKind.True;
        }

        if (norm.TryGetProperty("type", out var tp) && tp.GetString() == "Lowercase")
        {
            lowercase = true;
        }

        if (norm.TryGetProperty("normalizers", out var nested) && nested.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in nested.EnumerateArray())
            {
                if (child.ValueKind == JsonValueKind.Object)
                {
                    ReadNormalizerFlags(child, ref lowercase, ref stripAccents);
                }
            }
        }
    }

    /// <summary>
    /// Tokenizes input text into subword token IDs (excluding special/[UNK] padding when omitted by caller).
    /// Returns count written to <paramref name="outputIds"/>.
    /// </summary>
    public int Tokenize(ReadOnlySpan<char> text, Span<int> outputIds, bool skipSpecial = true)
    {
        if (text.IsEmpty || outputIds.IsEmpty)
        {
            return 0;
        }

        // Normalize string once cleanly
        var normalized = Normalize(text);
        var count = 0;

        // BertPreTokenizer style: split on whitespace and punctuation (each punctuation mark is its own token)
        var span = normalized.AsSpan();
        var i = 0;
        while (i < span.Length && count < outputIds.Length)
        {
            if (char.IsWhiteSpace(span[i]))
            {
                i++;
                continue;
            }

            if (IsBertPunctuation(span[i]))
            {
                EncodeWord(span.Slice(i, 1), outputIds, ref count, skipSpecial);
                i++;
                continue;
            }

            var start = i;
            while (i < span.Length && !char.IsWhiteSpace(span[i]) && !IsBertPunctuation(span[i]))
            {
                i++;
            }

            EncodeWord(span[start..i], outputIds, ref count, skipSpecial);
        }

        return count;
    }

    private void EncodeWord(ReadOnlySpan<char> word, Span<int> outputIds, ref int count, bool skipSpecial)
    {
        if (word.IsEmpty || count >= outputIds.Length) return;

        if (_isUnigram)
        {
            // Try "▁" + word first, then greedy subwords
            var withPrefix = "\u2581" + word.ToString();
            if (_vocab.TryGetValue(withPrefix, out var fullId))
            {
                if (!skipSpecial || !_specialIds.Contains(fullId)) outputIds[count++] = fullId;
                return;
            }

            EncodeGreedySubwords(withPrefix.AsSpan(), "", outputIds, ref count, skipSpecial);
            return;
        }

        if (word.Length > _maxWordLength)
        {
            if (!skipSpecial && _unkId >= 0 && count < outputIds.Length) outputIds[count++] = _unkId;
            return;
        }

        // Direct lookup fast-path (hits most whole words!)
        var wordStr = word.ToString();
        if (_vocab.TryGetValue(wordStr, out var directId))
        {
            if (!skipSpecial || !_specialIds.Contains(directId)) outputIds[count++] = directId;
            return;
        }

        EncodeGreedySubwords(word, _subwordPrefix, outputIds, ref count, skipSpecial);
    }

    private void EncodeGreedySubwords(
        ReadOnlySpan<char> chars,
        string prefix,
        Span<int> outputIds,
        ref int count,
        bool skipSpecial)
    {
        var start = 0;
        Span<int> tempIds = stackalloc int[Math.Min(64, chars.Length + 1)];
        var tempCount = 0;

        while (start < chars.Length)
        {
            var end = chars.Length;
            var foundId = -1;

            while (start < end)
            {
                var sub = chars[start..end].ToString();
                if (start > 0 && prefix.Length > 0) sub = prefix + sub;

                if (_vocab.TryGetValue(sub, out var id))
                {
                    foundId = id;
                    break;
                }

                end--;
            }

            if (foundId < 0)
            {
                if (!skipSpecial && _unkId >= 0 && count < outputIds.Length) outputIds[count++] = _unkId;
                return;
            }

            if (tempCount < tempIds.Length)
            {
                tempIds[tempCount++] = foundId;
            }

            start = end;
        }

        for (var i = 0; i < tempCount && count < outputIds.Length; i++)
        {
            var id = tempIds[i];
            if (!skipSpecial || !_specialIds.Contains(id))
            {
                outputIds[count++] = id;
            }
        }
    }

    private string Normalize(ReadOnlySpan<char> text)
    {
        var s = _lowercase ? text.ToString().ToLowerInvariant() : text.ToString();
        if (!_stripAccents) return s;

        var formD = ReplaceInvalidUnicode(s).Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (var ch in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// string.Normalize throws on lone surrogates and on noncharacters (U+FFFE, U+FFFF, U+FDD0-U+FDEF and the last two
    /// code points of every plane). One such char in one document must not fail an index build, so they become U+FFFD.
    /// Returns <paramref name="s"/> itself when it is clean (the common case: one pass, no allocation).
    /// </summary>
    internal static string ReplaceInvalidUnicode(string s)
    {
        // Vectorised pre-check: nothing in the surrogate range, FDD0-FDEF or FFFE-FFFF means nothing to replace.
        var span = s.AsSpan();
        if (span.IndexOfAnyInRange('\uD800', '\uDFFF') < 0
            && span.IndexOfAnyInRange('﷐', '﷯') < 0
            && span.IndexOfAnyInRange('￾', '￿') < 0)
        {
            return s;
        }

        int i = 0;
        for (; i < s.Length; i++)
        {
            if (InvalidAt(s, i, out int width)) break;
            i += width - 1;
        }

        if (i == s.Length) return s;

        var sb = new StringBuilder(s.Length);
        sb.Append(s, 0, i);
        for (; i < s.Length; i++)
        {
            if (InvalidAt(s, i, out int width))
            {
                sb.Append('�');
            }
            else
            {
                sb.Append(s, i, width);
            }

            i += width - 1;
        }

        return sb.ToString();
    }

    private static bool InvalidAt(string s, int i, out int width)
    {
        char c = s[i];
        width = 1;
        int cp;
        if (char.IsHighSurrogate(c))
        {
            if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return true;
            width = 2;
            cp = char.ConvertToUtf32(c, s[i + 1]);
        }
        else if (char.IsLowSurrogate(c))
        {
            return true;
        }
        else
        {
            cp = c;
        }

        return (cp >= 0xFDD0 && cp <= 0xFDEF) || (cp & 0xFFFE) == 0xFFFE;
    }

    private static bool IsBertPunctuation(char c)
    {
        if ((c >= 33 && c <= 47) || (c >= 58 && c <= 64) || (c >= 91 && c <= 96) || (c >= 123 && c <= 126))
        {
            return true;
        }

        return char.IsPunctuation(c);
    }

    internal void WriteBinary(BinaryWriter w)
    {
        w.Write(_subwordPrefix);
        w.Write(_isUnigram);
        w.Write(_lowercase);
        w.Write(_stripAccents);
        w.Write(_unkId);
        w.Write(_maxWordLength);

        w.Write(_specialIds.Count);
        foreach (var id in _specialIds.Order()) w.Write(id);

        w.Write(_vocab.Count);
        foreach (var (tok, id) in _vocab.OrderBy(static p => p.Value).ThenBy(static p => p.Key, StringComparer.Ordinal))
        {
            w.Write(tok);
            w.Write(id);
        }
    }

    internal static HfTokenizer ReadBinary(BinaryReader r, long streamLength)
    {
        string ReadStr()
        {
            var len = r.Read7BitEncodedInt();
            if (len < 0 || len > streamLength) throw new InvalidDataException("Corrupt tokenizer string length.");
            var bytes = r.ReadBytes(len);
            if (bytes.Length != len) throw new InvalidDataException("Truncated tokenizer string.");
            return System.Text.Encoding.UTF8.GetString(bytes);
        }

        var prefix = ReadStr();
        var isUnigram = r.ReadBoolean();
        var lc = r.ReadBoolean();
        var sa = r.ReadBoolean();
        var unkId = r.ReadInt32();
        var maxLen = r.ReadInt32();

        var spCount = r.ReadInt32();
        if (spCount < 0 || spCount > streamLength) throw new InvalidDataException("Corrupt tokenizer specialIds.");
        var special = new HashSet<int>(spCount);
        for (var i = 0; i < spCount; i++) special.Add(r.ReadInt32());

        var vCount = r.ReadInt32();
        if (vCount < 0 || vCount > streamLength) throw new InvalidDataException("Corrupt tokenizer vocab count.");
        var vocab = new Dictionary<string, int>(vCount, StringComparer.Ordinal);
        for (var i = 0; i < vCount; i++)
        {
            var tok = ReadStr();
            var id = r.ReadInt32();
            vocab[tok] = id;
        }

        return new HfTokenizer(vocab, special, unkId, prefix, isUnigram, lc, sa, maxLen);
    }
}

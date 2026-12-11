using OmlSearch.Models;
using OmlSearch.Text;

namespace OmlSearch.Index;

/// <summary>
/// Measures, on a sample at the start of the input, how many different terms the text has per character, and how many
/// typo-table keys (SymSpell delete keys) those terms make. The memory a segment build needs grows with these, not only
/// with the characters, so <see cref="BuildMemory.ChooseSplitChars(long, TextDensity)"/> takes them.
/// </summary>
/// <remarks>
/// Words are runs of letters and digits, lower-cased; a run of Han, Hiragana or Katakana counts as its character pairs
/// (what the indexer makes of it). A word of 3 to 22 letters is eligible for the typo table and adds the key count the
/// table builder gives it (<c>1 + (len &gt;= 4 ? len : 0) + (len &gt;= 6 ? len * (len - 1) / 2 : 0)</c>). This is a
/// count of terms, not the indexer's exact tokens (no stemming, no splitting of identifiers), which is enough to tell
/// Wikipedia-like text from CJK text or random identifiers. Distinct words are counted with a fixed 512 KB bit table
/// (linear counting): no allocation grows with the input, the answer depends only on the text, and the same text always
/// gives the same estimate.
/// </remarks>
public sealed class TermDensitySampler
{
    /// <summary>How many characters of the input the CLI samples.</summary>
    public const long DefaultSampleChars = 2_000_000;

    private const int Bits = 1 << 22;
    private readonly ulong[] _table = new ulong[Bits / 64];
    private long _setBits;
    private long _symKeys;
    private long _termChars;

    /// <summary>
    /// The three densities of what was added, for <see cref="BuildMemory.ChooseSplitChars(long, TextDensity)"/>.
    /// </summary>
    public TextDensity Density => new(TermsPerChar, SymKeysPerChar, TermCharsPerChar);

    /// <summary>Characters added so far.</summary>
    public long Chars { get; private set; }

    /// <summary>Estimated distinct terms in what was added (linear counting over the bit table).</summary>
    public double DistinctTerms
    {
        get
        {
            var zeros = Bits - _setBits;
            return zeros <= 0 ? Bits * Math.Log(Bits) : -(double)Bits * Math.Log((double)zeros / Bits);
        }
    }

    /// <summary>Distinct terms per character; 0 when nothing was added.</summary>
    public double TermsPerChar => Chars <= 0 ? 0 : DistinctTerms / Chars;

    /// <summary>Characters of the distinct terms per character of text.</summary>
    public double TermCharsPerChar => Chars <= 0 || _setBits == 0 ? 0 : _termChars * (DistinctTerms / _setBits) / Chars;

    /// <summary>Typo-table keys the distinct eligible terms make, per character; 0 when nothing was added.</summary>
    public double SymKeysPerChar
    {
        get
        {
            if (Chars <= 0 || _setBits == 0)
            {
                return 0;
            }

            // _symKeys counts a key set for each word that set a new bit; scale from set bits to distinct terms.
            return _symKeys * (DistinctTerms / _setBits) / Chars;
        }
    }

    /// <summary>Adds the text fields of a document.</summary>
    public void Add(SearchDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        Add(doc.Title);
        Add(doc.Keys);
        Add(doc.Body);
        Add(doc.Open);
        Add(doc.LexicalKeys);
    }

    /// <summary>Adds a piece of text.</summary>
    public void Add(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Chars += text.Length;
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var h = offset;
        var len = 0;
        var letters = true;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (ScriptText.IsCjk(c))
            {
                if (len > 0)
                {
                    SetWord(h, len, letters);
                    len = 0;
                }

                if (i + 1 < text.Length && ScriptText.IsCjk(text[i + 1]))
                {
                    Set((((offset ^ c) * prime) ^ text[i + 1]) * prime, 0, 2);
                }
                else if (i == 0 || !ScriptText.IsCjk(text[i - 1]))
                {
                    Set((offset ^ c) * prime, 0, 1);
                }

                continue;
            }

            if (char.IsLetterOrDigit(c))
            {
                if (len == 0)
                {
                    h = offset;
                    letters = true;
                }

                letters &= char.IsLetter(c);
                h = (h ^ char.ToLowerInvariant(c)) * prime;
                len++;
            }
            else if (len > 0)
            {
                SetWord(h, len, letters);
                len = 0;
            }
        }

        if (len > 0)
        {
            SetWord(h, len, letters);
        }
    }

    private void SetWord(ulong hash, int len, bool letters) =>
        Set(
            hash,
            letters && len is >= 3 and <= 22 ? 1 + (len >= 4 ? len : 0) + (len >= 6 ? len * (len - 1) / 2 : 0) : 0,
            len);

    private void Set(ulong hash, int symKeys, int len)
    {
        hash ^= hash >> 29;
        hash *= 0xBF58476D1CE4E5B9UL;
        hash ^= hash >> 32;
        var bit = (int)(hash & (Bits - 1));
        ref var word = ref _table[bit >> 6];
        var mask = 1UL << (bit & 63);
        if ((word & mask) == 0)
        {
            word |= mask;
            _setBits++;
            _symKeys += symKeys;
            _termChars += len;
        }
    }
}

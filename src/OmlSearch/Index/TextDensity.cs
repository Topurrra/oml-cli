namespace OmlSearch.Index;

/// <summary>
/// How many different terms a text has, per character of text (measured by <see cref="TermDensitySampler"/> on a
/// sample). Wikipedia-like text is about 0.015 terms, 0.48 typo-table keys and 0.11 term characters per character; CJK
/// text is
/// about 0.8 terms per character, random identifiers 0.08 terms and 5.6 typo-table keys per character.
/// </summary>
/// <param name="TermsPerChar">Distinct terms per character.</param>
/// <param name="SymKeysPerChar">
/// Typo-table (SymSpell delete) keys of the distinct eligible terms, per character.
/// </param>
/// <param name="TermCharsPerChar">Characters of the distinct terms, per character.</param>
public readonly record struct TextDensity(double TermsPerChar, double SymKeysPerChar, double TermCharsPerChar)
{
    /// <summary>
    /// A density no higher than Wikipedia-like text: <see cref="BuildMemory.BytesPerChar"/> applies unchanged.
    /// </summary>
    public static TextDensity Normal => default;
}

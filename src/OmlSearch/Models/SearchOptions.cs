using OmlSearch.Domain;
using OmlSearch.Semantic;

namespace OmlSearch.Models;

/// <summary>Hybrid fusion strategy.</summary>
public enum HybridFusion
{
    /// <summary>Weighted reciprocal rank fusion of the lexical and semantic lists (legacy default).</summary>
    Rrf = 0,

    /// <summary>
    /// Score fusion: (1 - SemanticWeight) * lexical score / best lexical score + SemanticWeight * min-max cosine,
    /// over the lexical candidates plus the semantic top list.
    /// </summary>
    Linear = 1,

    /// <summary>Like Linear, but only the lexical candidates are reordered; semantic-only documents are not added.</summary>
    Rerank = 2,
}

/// <summary>
/// Configurable BM25F weights, expansion rules, confidence thresholds, and hybrid semantic options.
/// </summary>
public sealed record SearchOptions
{
    public bool Normalize { get; init; } = true;
    public bool Fields { get; init; } = true;
    public bool Synonyms { get; init; } = true;
    public bool Typos { get; init; } = true;
    public bool Exact { get; init; } = true;
    public bool Substring { get; init; }
    public bool GlossaryDocs { get; init; } = true;
    public bool ParseOperators { get; init; } = true;

    /// <summary>
    /// Script-aware tokenization (default on): CJK bigrams, Georgian suffix stripper, Greek final sigma. It only changes
    /// words with non-Latin letters, so English/ASCII results are identical whether it is on or off. Stored in the index.
    /// </summary>
    public bool ScriptAware { get; init; } = true;

    /// <summary>
    /// Fold accents out of stems ("cafe" matches the accented spelling; Greek tonos, Cyrillic yo). Off by default so Latin text with accents
    /// keeps its legacy terms. Stored in the index: queries follow the index, not this option.
    /// </summary>
    public bool FoldDiacritics { get; init; }

    /// <summary>The analyzer mode these options index and query with, for hosts that tokenize text the same way.</summary>
    public Text.AnalyzerMode Analyzer =>
        (ScriptAware ? Text.AnalyzerMode.Scripts : Text.AnalyzerMode.None) |
        (FoldDiacritics ? Text.AnalyzerMode.FoldDiacritics : Text.AnalyzerMode.None);

    public double TitleWeight { get; init; } = 5.0;
    public double KeysWeight { get; init; } = 1.5;
    public double BodyWeight { get; init; } = 1.0;
    public double K1 { get; init; } = 1.6;
    public double TitleB { get; init; } = 0.6;
    public double KeysB { get; init; } = 0.5;
    public double BodyB { get; init; } = 0.5;

    public double SynonymWeight { get; init; } = 0.4;
    public double TypoWeight { get; init; } = 0.7;
    public double ExactQuery { get; init; } = 25.0;
    public double ExactWord { get; init; } = 6.0;
    public double SynonymMinIdf { get; init; } = 2.5;
    public double ConceptWeight { get; init; } = 0.2;
    public int ConceptMinWords { get; init; } = 2;

    public double WeakCoverage { get; init; } = 0.6;
    public double WeakScore { get; init; } = 5.0;
    public double ProximityWeight { get; init; } = 0.35;

    public ITextEmbedder? Embedder { get; init; }
    public IReranker? Reranker { get; init; }
    public bool Hybrid { get; init; } = true;
    public double HybridRrfK { get; init; } = 40.0;
    public double LexicalRrfWeight { get; init; } = 1.0;
    public double SemanticRrfWeight { get; init; } = 1.15;
    public double SemanticFloor { get; init; } = 0.26;
    public double SemanticStrongThreshold { get; init; } = 0.44;

    /// <summary>
    /// How lexical and semantic results are combined when an embedder is set. Linear (default since S3) was chosen on
    /// SciFact train + the repo quality suite: unlike RRF it never fell below lexical-only there. Rrf keeps the old ranking.
    /// </summary>
    public HybridFusion Fusion { get; init; } = HybridFusion.Linear;

    /// <summary>Linear/Rerank fusion: weight of the normalised cosine (lexical gets 1 - this).</summary>
    public double SemanticWeight { get; init; } = 0.5;

    /// <summary>Linear/Rerank fusion: how many lexical candidates are kept, as a multiple of top (at least 64).</summary>
    public int FusionDepthFactor { get; init; } = 8;

    /// <summary>
    /// Linear/Rerank fusion: when the best lexical score leads the second by at least this fraction of itself,
    /// the lexical order is kept for the top result (0 disables the gate).
    /// </summary>
    public double LexicalConfidenceGap { get; init; }

    public ISearchDomainPack DomainPack { get; init; } = EmptyDomainPack.Instance;

    public static SearchOptions Mode(string mode, ISearchDomainPack? domainPack = null)
    {
        var pack = domainPack ?? EmptyDomainPack.Instance;
        return mode switch
        {
            "full" => new() { DomainPack = pack },
            "typos" => new() { ConceptWeight = 0, GlossaryDocs = false, DomainPack = pack },
            "synonyms" => new() { Typos = false, ConceptWeight = 0, GlossaryDocs = false, DomainPack = pack },
            "bm25f" => new() { Typos = false, Synonyms = false, ConceptWeight = 0, GlossaryDocs = false, DomainPack = pack },
            "bm25" => new()
            {
                Normalize = false,
                Fields = false,
                Typos = false,
                Synonyms = false,
                Exact = false,
                TitleWeight = 1.0,
                K1 = 1.2,
                TitleB = 0.75,
                ConceptWeight = 0,
                GlossaryDocs = false,
                DomainPack = pack,
            },
            "grep" => new() { Substring = true, GlossaryDocs = false, DomainPack = pack },
            _ => throw new ArgumentException($"Unknown search mode '{mode}'. Use full, typos, synonyms, bm25f, bm25 or grep.", nameof(mode)),
        };
    }
}

using OmlSearch.Domain;
using OmlSearch.Semantic;

namespace OmlSearch.Models;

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

using OmlSearch.Models;
using OmlSearch.Text;

namespace OmlSearch.Domain;

/// <summary>
/// A one-way concept expansion linking everyday phrases to domain-specific terms and target section.
/// </summary>
public sealed record ConceptRule(
    string Concept,
    string TargetId,
    string Adds,
    string EverydayPhrases);

/// <summary>
/// Pluggable domain pack providing synonym groups, one-way concept rules, kind ranking, and glossary docs.
/// </summary>
public interface ISearchDomainPack
{
    string Name { get; }
    IReadOnlyList<string[]> SynonymGroups { get; }
    IReadOnlyList<ConceptRule> Concepts { get; }
    int GetKindRank(string kind);
    IReadOnlyList<SearchDocument> BuildGlossaryDocuments(IReadOnlyDictionary<string, SearchDocument> targets);
}

/// <summary>
/// Domain-neutral default pack with zero synonyms, concepts, or special kind boosts.
/// </summary>
public sealed class EmptyDomainPack : ISearchDomainPack
{
    public static readonly EmptyDomainPack Instance = new();

    private EmptyDomainPack() { }

    public string Name => "empty";
    public IReadOnlyList<string[]> SynonymGroups => [];
    public IReadOnlyList<ConceptRule> Concepts => [];
    public int GetKindRank(string kind) => 1;
    public IReadOnlyList<SearchDocument> BuildGlossaryDocuments(IReadOnlyDictionary<string, SearchDocument> targets) =>
        [];
}

/// <summary>
/// Precompiled normalized lookup tables built from an <see cref="ISearchDomainPack"/>.
/// </summary>
public sealed class CompiledDomainPack
{
    private readonly Dictionary<string, string[]> _synonyms;

    public CompiledDomainPack(ISearchDomainPack source)
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
        _synonyms = BuildSynonyms(source.SynonymGroups);
        Concepts = BuildConcepts(source.Concepts);
        SynonymVocabulary = source.SynonymGroups
            .SelectMany(static g => g)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    public ISearchDomainPack Source { get; }
    public IReadOnlyList<(string[] When, string[] Add)> Concepts { get; }
    public IReadOnlyList<string> SynonymVocabulary { get; }

    public string[] SynonymsOf(string term) =>
        _synonyms.TryGetValue(term, out var list) ? list : [];

    public int GetKindRank(string kind) => Source.GetKindRank(kind);

    private static Dictionary<string, string[]> BuildSynonyms(IReadOnlyList<string[]> groups)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var terms = group
                .Select(static w => TextAnalyzer.Stem(w.ToLowerInvariant()))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            foreach (var t in terms)
            {
                if (!map.TryGetValue(t, out var set))
                {
                    map[t] = set = new HashSet<string>(StringComparer.Ordinal);
                }

                foreach (var other in terms)
                {
                    if (!string.Equals(other, t, StringComparison.Ordinal))
                    {
                        set.Add(other);
                    }
                }
            }
        }

        return map.ToDictionary(
            static p => p.Key,
            static p => p.Value.Order(StringComparer.Ordinal).ToArray(),
            StringComparer.Ordinal);
    }

    private static List<(string[] When, string[] Add)> BuildConcepts(IReadOnlyList<ConceptRule> rules)
    {
        var list = new List<(string[] When, string[] Add)>();
        foreach (var rule in rules)
        {
            var addTerms = TextAnalyzer.Terms(rule.Concept + " " + rule.Adds)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var phrases = rule.EverydayPhrases.Split(
                ';',
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

            foreach (var phrase in phrases)
            {
                var whenTerms = TextAnalyzer.Terms(phrase)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                if (whenTerms.Length > 0)
                {
                    list.Add((whenTerms, addTerms));
                }
            }
        }

        return list;
    }
}

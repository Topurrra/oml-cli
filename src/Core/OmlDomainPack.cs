using OmlSearch.Adapters.OutSystems;
using OmlSearch.Domain;
using OmlSearch.Models;

namespace OmlCli;

// The domain pack of oml's docs searches: the vendored OutSystems pack without the concepts oml has no target for. Since OmlSearch 0090959 the
// pack has a "LifeTime" concept that opens troubleshooting#lifetime, a heading oml's docs do not have; with no such heading the rule did nothing,
// and `oml doc --search-verify` rejects it. Adding the heading would make the rule live and move 5 queries of tests/search-bench.json (rank 1 to 2,
// 9 to none, a weak flag), which breaks "the ranking is as before". So oml leaves that one rule out; the vendored file stays byte for byte
// the author's. Add the heading and drop the name here together, when the docs should answer LifeTime questions.
public sealed class OmlDomainPack : ISearchDomainPack
{
    static readonly string[] NoTarget = ["LifeTime"]; // before Instance: static fields start in the order written

    public static readonly OmlDomainPack Instance = new();

    OmlDomainPack()
    {
        Concepts = OutSystemsDomainPack.Instance.Concepts.Where(c => !NoTarget.Contains(c.Concept, StringComparer.Ordinal)).ToArray();
    }

    public string Name => OutSystemsDomainPack.Instance.Name;
    public IReadOnlyList<string[]> SynonymGroups => OutSystemsDomainPack.Instance.SynonymGroups;
    public IReadOnlyList<ConceptRule> Concepts { get; }
    public int GetKindRank(string kind) => OutSystemsDomainPack.Instance.GetKindRank(kind);

    public IReadOnlyList<SearchDocument> BuildGlossaryDocuments(IReadOnlyDictionary<string, SearchDocument> targets) =>
        OutSystemsDomainPack.Instance.BuildGlossaryDocuments(targets).Where(d => !NoTarget.Contains(d.Title, StringComparer.Ordinal)).ToArray();
}

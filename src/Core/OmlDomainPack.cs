using OmlSearch.Adapters.OutSystems;

namespace OmlCli;

// The domain pack of oml's searches: the vendored OutSystems pack without the concepts oml has no target for. The pack has a "LifeTime"
// concept that opens troubleshooting#lifetime, a heading oml's docs do not have (oml does not support LifeTime); `oml doc --search-verify`
// rejects a concept without a target, and adding the heading would move 5 queries of tests/search-bench.json. The pack's own
// WithoutConcepts (OmlSearch 1c8e1d9) drops that rule from query-time concept expansion; glossary documents already skip rules without a
// target. Add the heading and drop the name here together, if the docs should ever answer LifeTime questions.
public static class OmlDomainPack
{
    public static readonly OutSystemsDomainPack Instance = OutSystemsDomainPack.Instance.WithoutConcepts("LifeTime");
}

using System.Text.RegularExpressions;
using OutSystems.Model;
using OutSystems.Model.Logic.Aggregates;
using OutSystems.Model.Logic.Nodes;

namespace OmlCli;

// `oml review`: "possible row exclusion". An aggregate joins B to A "with or without" (a left join): A rows without a
// match in B stay, with every B attribute empty. A filter that compares an attribute of B is false for those rows, so
// the rows go and the left join acts like an inner join. Static analysis of the filter text, not proof: it is reported
// as a risk, never as a defect. Only filters that are new or changed since the before module are looked at, in
// aggregates of actions and screens (a SQL node has no filters; its text is rule 6's business).
//
// The rule for "null-rejecting" is deliberately narrow, so a warning is almost always right. A filter condition is
// split at the top-level `and`; each part is judged alone. A part rejects empty values of the optional source S only when
// it is exactly `S.Attr`, or one comparison (`=`, `<`, `>`, `<=`, `>=`, `like`) with `S.Attr` as a whole side, and nothing
// in the part can keep empty values: no `or`, `not`, `<>` or `<`+`>`-style negation, no `If(`, `IsNull`, `Coalesce`,
// `Null...()` function (NullIdentifier, NullDate, ...), no `IsEmpty`, and no comparison with the empty text "". Any
// such part is skipped, even if it would reject empty values after all. A filter on a source that is not the optional
// side (the required side of the join, or no join at all) never warns.
static class ReviewRowExclusion
{
    public const int Rule = 0;
    public const string RuleName = "possible row exclusion (static analysis)";

    sealed record Query(object Body, string Key, string Where);

    internal static List<ProductionRules.Risk> Risks(IESpace before, IESpace after)
    {
        var old = Filters(before);
        var risks = new List<ProductionRules.Risk>();
        foreach (var q in Queries(after))
        {
            var optional = OptionalSources(q.Body);
            if (optional.Count == 0) continue;
            old.TryGetValue(q.Key, out var known);
            foreach (var filter in Describe.List(q.Body, "Filters"))
            {
                var condition = Squash(Describe.Expr(filter, "Condition"));
                if (condition.Length == 0 || known?.Contains(condition) == true) continue; // not added or changed
                foreach (var (source, from) in optional)
                    if (Rejects(condition, source) is { } part)
                        risks.Add(new(Rule, q.Where, $"possible row exclusion: filter '{condition}' uses {source}, the optional side of a 'with or without' join "
                            + $"from {from}. {from} rows with no matching {source} have no value for '{part}', so they may no longer pass the filter and the join acts as an inner join. "
                            + "Static analysis, not a confirmed defect: check that dropping those rows is wanted."));
            }
        }
        return risks;
    }

    // The aggregates of a module: the query part of each aggregate node and screen/data-action aggregate, once each.
    static List<Query> Queries(IESpace module)
    {
        var result = new List<Query>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var o in ProductionRules.Walk(module).Where(o => !o.WasDeleted && (o is IAggregate or IAggregateNode)))
        {
            var body = Describe.QueryBody(o);
            if (!seen.Add(body)) continue;
            var owner = (body as IObjectSignature) ?? o;
            result.Add(new(body, owner.GlobalKey.ToString()!, Model.OwnerName(o) ?? Describe.Name(o)));
        }
        return result;
    }

    static Dictionary<string, HashSet<string>> Filters(IESpace module)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var q in Queries(module))
            map[q.Key] = Describe.List(q.Body, "Filters").Select(f => Squash(Describe.Expr(f, "Condition"))).ToHashSet(StringComparer.Ordinal);
        return map;
    }

    // Sources that can be empty after the joins: the right side of a "with or without" join, both sides of a "with" (full) join.
    // Each comes with the name of the source it is joined from.
    static List<(string source, string from)> OptionalSources(object body)
    {
        var result = new List<(string, string)>();
        foreach (var j in Describe.List(body, "Joins"))
        {
            var (left, right) = (Describe.Name(Reflect.Get(j, "LeftSource")), Describe.Name(Reflect.Get(j, "RightSource")));
            switch (Reflect.Get(j, "JoinType")?.ToString())
            {
                case "Left": result.Add((right, left)); break;
                case "Full": result.Add((right, left)); result.Add((left, right)); break;
            }
        }
        return result;
    }

    static string Squash(string text) => Regex.Replace(text, @"\s+", " ").Trim();

    static readonly Regex KeepsEmpty = new(@"\b(or|not|IsNull|IsEmpty|Coalesce|If)\b|\bNull\w*\s*\(|<>|!=|=\s*""""|""""\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Comparison = new(@"^(?<l>.+?)\s*(?:>=|<=|=|>|<)\s*(?<r>.+)$|^(?<l>.+?)\s+like\s+(?<r>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // The part of `condition` that rejects empty values of `source`, or null. Public to the self-test of this file's rule.
    internal static string? Rejects(string condition, string source)
    {
        var attribute = new Regex(@"^" + Regex.Escape(source) + @"\.\w+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        foreach (var part in Conjuncts(condition))
        {
            if (KeepsEmpty.IsMatch(part)) continue;
            if (attribute.IsMatch(part)) return part;
            if (Comparison.Match(part) is { Success: true } m
                && (attribute.IsMatch(m.Groups["l"].Value.Trim()) || attribute.IsMatch(m.Groups["r"].Value.Trim()))) return part;
        }
        return null;
    }

    // The parts of a condition joined by a top-level `and`, outer parentheses removed; text in quotes is never split.
    static IEnumerable<string> Conjuncts(string condition)
    {
        var text = condition.Trim();
        while (text.Length > 1 && text[0] == '(' && Closing(text, 0) == text.Length - 1) text = text[1..^1].Trim();
        int depth = 0, start = 0;
        bool quoted = false;
        var parts = new List<string>();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"') quoted = !quoted;
            else if (quoted) continue;
            else if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (depth == 0 && i + 5 <= text.Length && char.IsWhiteSpace(text[i]) && string.Compare(text, i + 1, "and", 0, 3, StringComparison.OrdinalIgnoreCase) == 0
                     && i + 4 < text.Length && char.IsWhiteSpace(text[i + 4]))
            {
                parts.Add(text[start..i]);
                start = i + 5;
            }
        }
        parts.Add(text[start..]);
        if (parts.Count == 1) { yield return text; yield break; }
        foreach (var p in parts.SelectMany(p => Conjuncts(p))) yield return p;
    }

    // Index of the parenthesis that closes the one at `open`, or -1.
    static int Closing(string text, int open)
    {
        int depth = 0;
        bool quoted = false;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '"') quoted = !quoted;
            else if (quoted) continue;
            else if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return i;
        }
        return -1;
    }

    // oml selftest step: the rule on plain texts.
    internal static void SelfTest(List<string> failures)
    {
        void Check(string condition, string source, bool warns) { if ((Rejects(condition, source) is not null) != warns) failures.Add($"row exclusion: '{condition}' on {source} should {(warns ? "" : "not ")}warn"); }
        Check("CustomerCredit.ApplicationId = ApplicationId", "CustomerCredit", true);
        Check("Order.Total > 0 and CustomerCredit.Amount >= 5", "CustomerCredit", true);
        Check("(CustomerCredit.IsActive)", "CustomerCredit", true);
        Check("Order.Total > 0", "CustomerCredit", false);
        Check("CustomerCredit.Id = NullIdentifier() or CustomerCredit.Id = Order.CreditId", "CustomerCredit", false);
        Check("CustomerCredit.Id = NullIdentifier()", "CustomerCredit", false);
        Check("(CustomerCredit.Id = Order.CreditId or Order.CreditId = NullIdentifier()) and Order.Total > 0", "CustomerCredit", false);
        Check("CustomerCredit.Name <> \"x\"", "CustomerCredit", false);
        Check("CustomerCredit.Name = \"a and b\"", "CustomerCredit", true);
        Check("CustomerCredit.Name = \"\"", "CustomerCredit", false);
        Check("not CustomerCredit.IsActive", "CustomerCredit", false);
    }
}

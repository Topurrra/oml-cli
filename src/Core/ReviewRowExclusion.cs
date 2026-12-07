using System.Text.RegularExpressions;
using OutSystems.Model;
using OutSystems.Model.Logic.Aggregates;
using OutSystems.Model.Logic.Nodes;

namespace OmlCli;

// `oml review`: "possible row exclusion". An aggregate joins B to A "with or without" (a left join): A rows without a
// match in B stay, with every B attribute empty. A filter that compares an attribute of B is false for those rows, so
// the rows go and the left join acts like an inner join. Static analysis of the filter text, not proof: it is reported
// as a risk, never as a defect. Only filters that are new or changed since the before module are looked at, in
// aggregates of actions and screens, and (below) the text of SQL nodes.
//
// Chains: a source joined (by any join type) from an optional source is optional too. A with-or-without B, B only with C:
// the A rows without a B have no C either, so a filter on C drops them. The joins are followed to the end of the chain.
//
// SQL nodes: the statement of a node that is new or whose text changed since the before module (compared by the same node
// only) is read when it has one SELECT, one WHERE and no UNION. For each `LEFT [OUTER] JOIN {X}` (no alias), the WHERE is split
// at its top-level AND and a part warns when it is exactly `{X}.[Attr]` or one comparison (=, <, >, <=, >=, like) with
// `{X}.[Attr]` as a whole side, and holds no OR, NOT, IS (IS NULL), CASE, COALESCE, ISNULL, IFNULL, NVL, EXISTS, BETWEEN,
// <>, != or comparison with an empty text. A pair (X, part) that the before statement of the node already had never warns.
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
                foreach (var (source, from, root) in optional)
                    if (Rejects(condition, source) is { } part)
                        risks.Add(new(Rule, q.Where, root is null
                            ? $"possible row exclusion: filter '{condition}' uses {source}, the optional side of a 'with or without' join "
                              + $"from {from}. {from} rows with no matching {source} have no value for '{part}', so they may no longer pass the filter and the join acts as an inner join. "
                              + "Static analysis, not a confirmed defect: check that dropping those rows is wanted."
                            : $"possible row exclusion: filter '{condition}' uses {source}, which is optional through a chain of joins: it is joined from {from}, "
                              + $"which is itself optional (the optional side of a join from {root}). Rows with no matching {from} have no value for '{part}', so they may no longer pass the filter "
                              + "and the left join acts as an inner join. Static analysis, not a confirmed defect: check that dropping those rows is wanted."));
            }
        }
        risks.AddRange(SqlRisks(before, after));
        return risks;
    }

    // SQL nodes: the statement of each node by key, with its name.
    static Dictionary<string, (string name, string text)> SqlNodes(IESpace module)
    {
        var map = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        foreach (var o in ProductionRules.Walk(module).Where(o => !o.WasDeleted && o is ISQLNode))
            map[o.GlobalKey.ToString()!] = (Model.OwnerName(o) ?? Describe.Name(o), Squash(((ISQLNode)o).Statement ?? ""));
        return map;
    }

    static List<ProductionRules.Risk> SqlRisks(IESpace before, IESpace after)
    {
        var old = SqlNodes(before);
        var risks = new List<ProductionRules.Risk>();
        foreach (var (key, (name, text)) in SqlNodes(after))
        {
            if (text.Length == 0 || old.TryGetValue(key, out var was) && was.text == text) continue; // not added or changed
            var known = old.TryGetValue(key, out was) ? SqlExclusions(was.text).ToHashSet() : [];
            foreach (var (entity, predicate) in SqlExclusions(text))
                if (!known.Contains((entity, predicate)))
                    risks.Add(new(Rule, name, $"possible row exclusion: SQL node '{name}' joins {{{entity}}} with LEFT JOIN, and its WHERE filters {{{entity}}} with '{predicate}'. "
                        + $"Rows with no matching {{{entity}}} have no value for it, so they may no longer pass the WHERE and the LEFT JOIN acts as an inner join. "
                        + "Static analysis, not a confirmed defect: check that dropping those rows is wanted."));
        }
        return risks;
    }

    static readonly Regex LeftJoin = new(@"\bLEFT\s+(?:OUTER\s+)?JOIN\s+\{(?<e>[^{}]+)\}\s+ON\b",RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex SqlKeepsEmpty = new(@"\b(or|not|is|case|coalesce|isnull|ifnull|nvl|exists|between)\b|<>|!=|=\s*(''|"""")|(''|"""")\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // The (LEFT JOINed entity, WHERE part) pairs of a statement where a part rejects empty values of the entity: exactly
    // `{X}.[Attr]` or one comparison (=, <, >, <=, >=, like) with `{X}.[Attr]` as a whole side, in a statement with one SELECT,
    // one WHERE and no UNION. Parts with OR, NOT, IS, CASE, COALESCE, ISNULL, <>, an empty text or the like are skipped.
    internal static List<(string entity, string predicate)> SqlExclusions(string statement)
    {
        var result = new List<(string, string)>();
        var text = Squash(statement);
        if (Regex.Matches(text, @"\bSELECT\b", RegexOptions.IgnoreCase).Count != 1 || Regex.IsMatch(text, @"\bUNION\b", RegexOptions.IgnoreCase)) return result;
        var entities = LeftJoin.Matches(text).Select(m => m.Groups["e"].Value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (entities.Count == 0) return result;
        var where = Regex.Matches(text, @"\bWHERE\b", RegexOptions.IgnoreCase);
        if (where.Count != 1) return result;
        var clause = text[(where[0].Index + 5)..];
        if (Regex.Match(clause, @"\b(GROUP\s+BY|ORDER\s+BY|HAVING|LIMIT|OFFSET|FETCH|FOR)\b", RegexOptions.IgnoreCase) is { Success: true } end) clause = clause[..end.Index];
        foreach (var entity in entities)
        {
            var attribute = new Regex(@"^\{" + Regex.Escape(entity) + @"\}\.\[\w+\]$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            foreach (var part in Conjuncts(clause))
            {
                if (SqlKeepsEmpty.IsMatch(part)) continue;
                if (attribute.IsMatch(part)
                    || Comparison.Match(part) is { Success: true } m && (attribute.IsMatch(m.Groups["l"].Value.Trim()) || attribute.IsMatch(m.Groups["r"].Value.Trim())))
                    result.Add((entity, part));
            }
        }
        return result;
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
    // A source joined from an optional source (by any join type) is optional too: where the left side is empty, the right
    // side is empty as well (A with-or-without B, B only with C: C is empty for the A rows without a B). Followed to the end
    // of the chain; `root` is null for a direct optional side and names where the optional chain starts otherwise.
    static List<(string source, string from, string? root)> OptionalSources(object body)
    {
        var result = new List<(string source, string from, string? root)>();
        var joins = new List<(string left, string right, string? type)>();
        foreach (var j in Describe.List(body, "Joins"))
            joins.Add((Describe.Name(Reflect.Get(j, "LeftSource")), Describe.Name(Reflect.Get(j, "RightSource")), Reflect.Get(j, "JoinType")?.ToString()));
        foreach (var (left, right, type) in joins)
            switch (type)
            {
                case "Left": result.Add((right, left, null)); break;
                case "Full": result.Add((right, left, null)); result.Add((left, right, null)); break;
            }
        for (var grown = true; grown;)
        {
            grown = false;
            foreach (var (left, right, type) in joins)
                if (type is "Inner" or "Left" or "Full" && result.FirstOrDefault(r => r.source == left) is { source: not null } via
                    && result.All(r => r.source != right) && right != left)
                {
                    result.Add((right, left, via.root is null ? via.from : via.root));
                    grown = true;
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
        var quote = '\0'; // the open quote: " (expressions) or ' (SQL)
        var parts = new List<string>();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; }
            else if (c is '"' or '\'') quote = c;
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
        var quote = '\0';
        for (var i = open; i < text.Length; i++)
        {
            if (quote != '\0') { if (text[i] == quote) quote = '\0'; }
            else if (text[i] is '"' or '\'') quote = text[i];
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
        void Sql(string statement, int count) { if (SqlExclusions(statement).Count != count) failures.Add($"row exclusion sql: '{statement}' should give {count} warning(s)"); }
        Sql("SELECT {Order}.[Id] FROM {Order} LEFT JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] WHERE {Customer}.[Name] = 'Ann'", 1);
        Sql("SELECT {Order}.[Id] FROM {Order} LEFT OUTER JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] WHERE {Order}.[Total] > 0 AND {Customer}.[Age] >= 18 ORDER BY {Order}.[Id]", 1);
        Sql("SELECT {Order}.[Id] FROM {Order} LEFT JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] WHERE {Order}.[Total] > 0", 0);
        Sql("SELECT {Order}.[Id] FROM {Order} LEFT JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] WHERE {Customer}.[Id] IS NULL", 0);
        Sql("SELECT {Order}.[Id] FROM {Order} LEFT JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] WHERE ({Customer}.[Name] = 'a' OR {Order}.[Total] = 0)", 0);
        Sql("SELECT {Order}.[Id] FROM {Order} LEFT JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] WHERE COALESCE({Customer}.[Name], '') = 'x'", 0);
        Sql("SELECT {Order}.[Id] FROM {Order} INNER JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] WHERE {Customer}.[Name] = 'Ann'", 0);
        Sql("SELECT {Order}.[Id] FROM {Order} LEFT JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] AND {Customer}.[Name] = 'Ann'", 0);
        Sql("SELECT {Order}.[Id] FROM {Order} LEFT JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] WHERE {Customer}.[Name] = 'a and b'", 1);
    }
}

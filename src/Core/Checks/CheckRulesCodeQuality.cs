using System.Text.RegularExpressions;
using OmlCli.Core.Authoring;
using OmlCli.Core.Inspection;
using OutSystems.Model;
using OutSystems.Model.Logic.Aggregates;
using OutSystems.Model.Logic.Nodes;
using OutSystems.Model.Types;
using OutSystems.Model.UI;

namespace OmlCli.Core.Checks;

// The single-module patterns of OutSystems Code Quality (the former AI Mentor) that need no Studio warning: they read
// the model itself. A new rule: one entry in CheckCatalog.cs, one Try(...) below. A rule that walks expressions uses
// the shared, lazily built lists, so a run with the rules off pays nothing.
static partial class CheckRules
{
    static readonly Regex TrueOrFalse =
        new(@"^\s*(true|false)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex InlineScript =
        new(@"<\s*script\b|javascript\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Transaction = new("transaction", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    const string Compare = @"\.Count\s*(?:=\s*0|<>\s*0|!=\s*0|>\s*0|<=\s*0|<\s*1|>=\s*1)(?![\d.])";

    // The element that owns an expression: the nearest named element or flow node above it (an expression has no name).
    static IObjectSignature OwnerOf(IObjectSignature expression)
    {
        var p = expression.Parent;
        while (p is not null && p is not IESpace && Model.NameOf(p) is not { Length: > 0 }
            && p is not IFlowNodeSignature && p is not IWidgetSignature) p = p.Parent;
        return p ?? expression;
    }

    // A query of any kind: a screen aggregate, an aggregate node, a Traditional Web preparation query, or a SQL node.
    static bool IsQuery(IObjectSignature o) =>
        o is IAggregate or IAggregateNode or ISQLNode || HasProperty(o, "AsDatabaseAggregate");

    // Whether an object's type has a property: asked for every object of a module, so answered once per type and name.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Dictionary<string, bool>> propertyFlags =
        new();
    static bool HasProperty(object o, string name)
    {
        var flags = propertyFlags.GetOrAdd(o.GetType(), static _ => new());
        lock (flags)
        {
            if (!flags.TryGetValue(name, out var has)) flags[name] = has = Reflect.Property(o, name) is not null;
            return has;
        }
    }

    // The expressions that read a .Count, with their texts, built once for the two rules that look for it.
    sealed class CountExpressions(IEnumerable<IObjectSignature> all)
    {
        public readonly List<(IObjectSignature Expression, string Text)> Items =
            all.OfType<IExpression>().Cast<IObjectSignature>()
            .Select(e => (e, Text(e))).Where(x => x.Item2.Contains(".Count", StringComparison.Ordinal)).ToList();
    }

    static void CodeQualityRules(Scope s)
    {
        ScreenAccessQualityRules(s);
        LogicQualityRules(s);
        QueryQualityRules(s);
        InterfaceQualityRules(s);
        ViewStateRules(s);
        MobileQualityRules(s);
    }

    // The text of every expression in a flow's nodes.
    static string[] Texts(Flow f) =>
        f.Nodes.SelectMany(n => ModuleReferences.Descendants(n).OfType<IExpression>().Select(Text))
            .Where(t => t.Length > 0).ToArray();

    static bool IsMobile(Scope s) => s.M.Kind.ToString() == "Mobile";

    // Security: screens open to Anonymous, and system entities (User and the like) read by their aggregates.
    static void ScreenAccessQualityRules(Scope s)
    {
        var m = s.M;
        var screens = s.All.OfType<IScreenSignature>().Where(x => !Inspect.IsBlock(x)).ToList();
        bool HasRole(IScreenSignature screen, object? role) =>
            role is not null && List(screen, "Roles").Any(r => ReferenceEquals(r, role));
        var anonymous = Reflect.Get(m, "AnonymousRole");
        var registered = Reflect.Get(m, "RegisteredRole");

        s.Try("anonymous-screen", () =>
        {
            foreach (var screen in screens.Where(x => HasRole(x, anonymous)))
                s.Add("anonymous-screen", screen, $"{Name(screen)} allows the Anonymous role.");
        });
        // The entities of the (System) reference (User and the like), by key; an aggregate's sources are matched
        // against them.
        var system =
            new Lazy<HashSet<object>>(
                () =>
                    m.References.Where(r => r.Name is "(System)" or "System").SelectMany(r => r.Entities)
                        .Select(e => (object)e.GlobalKey).ToHashSet());
        IEnumerable<string> SystemEntities(IObjectSignature screen) => s.ScreenParts.TryGetValue(screen, out var parts)
            ? parts.OfType<IAggregate>()
                .SelectMany(
                    a =>
                        List(Reflect.Get(a, "AsDatabaseAggregate") ?? a, "Sources")
                            .Select(src => Reflect.Get(src, "Source")))
                .OfType<IObjectSignature>().Where(e => system.Value.Contains(e.GlobalKey)).Select(Name).Distinct()
                    .Order(StringComparer.Ordinal).ToList() : [];
        s.Try("anonymous-screen-system-entity", () =>
        {
            foreach (var screen in screens.Where(x => HasRole(x, anonymous)))
                if (SystemEntities(screen).ToList() is { Count: > 0 } names)
                    s.Add(
                        "anonymous-screen-system-entity",
                        screen,
                        $"{Name(screen)} is open to Anonymous and reads the system entity {string.Join(", ", names)}.");
        });
        s.Try("registered-screen-system-entity", () =>
        {
            foreach (var screen in screens.Where(x => !HasRole(x, anonymous) && HasRole(x, registered)))
                if (SystemEntities(screen).ToList() is { Count: > 0 } names)
                    s.Add(
                        "registered-screen-system-entity",
                        screen,
                        $"{Name(screen)} is open to every registered user and reads the system entity {string.Join(", ", names)}.");
        });
        s.Try("visible-disabled-button", () =>
        {
            foreach (var button in s.All.Where(o => ElementPaths.Kind(o) == "Button" || Implements(o, "IButtonWidget")))
            {
                var enabled = Text(Reflect.Get(button, "Enabled")).Trim();
                if (enabled.Length > 0 && !enabled.Equals("True", StringComparison.OrdinalIgnoreCase)
                    && Text(Reflect.Get(button, "Visible")).Trim() is "" or "True")
                    s.Add(
                        "visible-disabled-button", button, $"{Name(button)} is visible and its Enabled is {enabled}.");
            }
        });
    }

    static void LogicQualityRules(Scope s)
    {
        s.Try("reminder-comment", () =>
        {
            foreach (var c in s.All.Where(o => IsComment(o) || o is ICommentNode))
                if (Reflect.Get(c, "IsReminder") is true)
                    s.Add(
                        "reminder-comment",
                        c,
                        Reflect.Get(c, "Text") as string is { Length: > 0 } t ? "Reminder: " + t.Trim() : null);
        });
        s.Try("constant-condition", () =>
        {
            foreach (var n in s.All.OfType<IIfNode>().Cast<IObjectSignature>())
                if (Text(Reflect.Get(n, "Condition")) is var c && TrueOrFalse.IsMatch(c))
                    s.Add(
                        "constant-condition",
                        n,
                        $"{NodeLabel(n)} tests the literal {c.Trim()}: one branch never runs.");
            foreach (var n in s.All.OfType<ISwitchNode>().Cast<IObjectSignature>())
                if (List(n, "Conditions").Select(c => Text(Reflect.Get(c, "Value")))
                    .FirstOrDefault(TrueOrFalse.IsMatch) is { } c)
                    s.Add(
                        "constant-condition", n, $"{NodeLabel(n)} has a condition that is the literal {c.Trim()}.");
        });
        s.Try("public-action-transaction", () =>
        {
            foreach (var f in s.Flows.Where(
                f =>
                    Reflect.Get(f.Owner, "Public") is true
                    && (Implements(f.Owner, "ServerAction") || Implements(f.Owner, "ServiceAction"))))
            {
                var calls =
                    f.Nodes.Select(n => Reflect.Get(n, "Action")).OfType<IObjectSignature>().Select(Name)
                        .Where(x => x is "CommitTransaction" or "AbortTransaction").Distinct()
                        .Order(StringComparer.Ordinal).ToList();
                if (calls.Count > 0 && !Transaction.IsMatch(Reflect.Get(f.Owner, "Description") as string ?? ""))
                    s.Add(
                        "public-action-transaction",
                        f.Owner,
                        $"{Name(f.Owner)} is public and calls {string.Join(" and ", calls)}, and its description does not mention the transaction.");
            }
        });
        s.Try("too-much-disabled-code", () =>
        {
            var limit = s.Option("too-much-disabled-code", "maxDisabled");
            // Flow nodes only: every module also holds a few disabled platform types, which are not code.
            var disabled = s.All.Count(o => o is IFlowNode { IsDisabled: true });
            if (disabled > limit)
                s.Hits.Add(
                    new("too-much-disabled-code", s.Module, "", $"{disabled} elements are disabled (limit {limit})."));
        });
    }

    // Queries: .Count of a query and aggregates that feed each other.
    static void QueryQualityRules(Scope s)
    {
        var m = s.M;
        var expressions = new Lazy<CountExpressions>(() => new CountExpressions(s.All));
        var queries = new Lazy<(HashSet<string> Aggregates, HashSet<string> Sql)>(() => (
            s.All.Where(o => IsQuery(o) && o is not ISQLNode).Select(Name).Where(n => n.Length > 0)
                .ToHashSet(StringComparer.Ordinal),
            s.All.OfType<ISQLNode>().Select(n => Name((IObjectSignature)n)).Where(n => n.Length > 0)
                .ToHashSet(StringComparer.Ordinal)));
        s.Try("count-empty-test", () =>
        {
            var names = queries.Value.Aggregates.Except(queries.Value.Sql).ToList();
            if (names.Count == 0) return;
            var test =
                new Regex(
                    @"(?<![\w.])(" + string.Join("|", names.Select(Regex.Escape)) + ")" + Compare,
                    RegexOptions.CultureInvariant);
            foreach (var (expression, text) in expressions.Value.Items)
                if (test.Match(text) is { Success: true } hit && OwnerOf(expression) is var owner)
                    s.Add("count-empty-test", owner, $"{Name(owner)} tests {hit.Groups[1].Value}.Count against 0.");
        });
        s.Try("sql-count", () =>
        {
            if (queries.Value.Sql.Count == 0) return;
            var count =
                new Regex(
                    @"(?<![\w.])(" + string.Join("|", queries.Value.Sql.Select(Regex.Escape)) + @")\.Count\b",
                    RegexOptions.CultureInvariant);
            foreach (var (expression, text) in expressions.Value.Items)
                if (count.Match(text) is { Success: true } hit && OwnerOf(expression) is var owner)
                    s.Add("sql-count", owner, $"{Name(owner)} reads {hit.Groups[1].Value}.Count of a SQL query.");
        });
        s.Try("server-timeout-long", () =>
        {
            var limit = s.Option("server-timeout-long", "maxSeconds");
            if (!s.Reactive) return;
            if (Reflect.Get(m, "ServerRequestTimeout") is int module && module > limit)
                s.Hits.Add(
                    new(
                        "server-timeout-long",
                        s.Module,
                        "",
                        $"The module's server request timeout is {module} s (limit {limit} s)."));
            foreach (var o in s.All.Where(o => o is not IReference && HasProperty(o, "ServerRequestTimeout")))
                if (Reflect.Get(o, "ServerRequestTimeout") is int seconds && seconds > limit)
                    s.Add(
                        "server-timeout-long",
                        o,
                        $"{Name(o)} has a server request timeout of {seconds} s (limit {limit} s).");
        });
        s.Try("chained-aggregates", () =>
        {
            var owners = s.Flows.Select(f => f.Owner).ToHashSet();
            // A query in a loop that reads the loop's list is query-in-loop's finding, not a second one here.
            var looped = s.Flows.SelectMany(f => InLoops(f).Select(x => x.node)).ToHashSet();
            IObjectSignature? ScopeOf(IObjectSignature o)
            {
                for (var p = o.Parent; p is not null; p = p.Parent)
                    if (p is IESpace || IsScreenOrBlock(p) || owners.Contains(p)) return p;
                return null;
            }
            var holders =
                s.All.Where(o => IsQuery(o) && o is not ISQLNode && Name(o).Length > 0)
                    .Select(o => (o, scope: ScopeOf(o))).Where(x => x.scope is not null).ToList();
            foreach (var group in holders.GroupBy(x => x.scope).Where(g => g.Count() > 1))
                foreach (var (b, _) in group.Where(x => !looped.Contains(x.o)))
                {
                    // Only an expression that reads a list or a current row can feed from another query.
                    var texts =
                        ModuleReferences.Descendants(b).OfType<IExpression>().Select(Text)
                            .Where(
                                t =>
                                    t.Contains(".List", StringComparison.Ordinal)
                                    || t.Contains(".Current", StringComparison.Ordinal)).ToList();
                    if (texts.Count == 0) continue;
                    var others = group.Select(x => Name(x.o)).Where(n => n != Name(b)).Distinct().ToList();
                    var feed =
                        new Regex(
                            @"(?<![\w.])(" + string.Join("|", others.Select(Regex.Escape)) + @")\.(?:List|Current)\b",
                            RegexOptions.CultureInvariant);
                    if (texts.Select(t => feed.Match(t)).FirstOrDefault(x => x.Success) is { } hit)
                        s.Add("chained-aggregates", b, $"{Name(b)} filters on the result of {hit.Groups[1].Value}.");
                }
        });
        s.Try("aggregate-unused-attributes", () => AggregateSelection(s));
    }

    // The attributes of a source that an aggregate selects itself: the visible ones of AttributesInPreview (the data tab of
    // the aggregate), read by enumeration. Not by Count, Any() or ToList(): the collection's Count and CopyTo hold every
    // attribute of the entity, selected or not (which is what Service Studio's getDataExposure then reports). An aggregate
    // that oml builds selects none; that is the default.
    static void AggregateSelection(Scope s)
    {
        if (s.Traditional) return;
        foreach (var screen in s.All.Where(IsScreenOrBlock))
        {
            var parts = s.ScreenParts[screen];
            foreach (var aggregate in parts.OfType<IAggregate>())
            {
                if (aggregate.AsDatabaseAggregate is not { } db) continue;
                var selected =
                    db.Sources.Select(src => (
                        Source: Model.NameOf(src) ?? "",
                        Attributes: src.AttributesInPreview.Select(a => Model.NameOf(a) ?? "").Where(n => n.Length > 0)
                            .ToList()))
                    .Where(x => x.Attributes.Count > 0).ToList();
                if (selected.Count == 0) continue;
                var name = Name(aggregate);
                var read = new HashSet<string>(StringComparer.Ordinal);
                var wholeRecord = false;
                var sources = db.Sources.Select(src => Model.NameOf(src) ?? "").ToHashSet(StringComparer.Ordinal);
                var use = new Regex(@"(?<![\w.])" + Regex.Escape(name) + @"\b((?:\s*\.\s*\w+)*)", RegexOptions.CultureInvariant);
                foreach (var expression in parts.OfType<IExpression>())
                {
                    if (IsUnder(expression, aggregate)) continue;
                    foreach (Match hit in use.Matches(Text(expression)))
                    {
                        var path = hit.Groups[1].Value.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        if (path.Length == 0) continue;
                        var last = path[^1];
                        if (last is "Current" || sources.Contains(last)) wholeRecord = true;
                        else read.Add(last);
                    }
                }
                // A record passed on as a whole may read any attribute: nothing can be said about it.
                if (wholeRecord) continue;
                foreach (var (source, attributes) in selected)
                {
                    var unused = attributes.Where(a => !read.Contains(a)).ToList();
                    if (unused.Count > 0)
                        s.Add(
                            "aggregate-unused-attributes",
                            aggregate,
                            $"{name} selects {attributes.Count} attributes of {source} and {Name(screen)} reads {attributes.Count - unused.Count} of them. Not read: {string.Join(", ", unused)}.");
                }
            }
        }
    }

    static bool IsUnder(IObjectSignature o, IObjectSignature ancestor)
    {
        for (var p = o.Parent; p is not null; p = p.Parent)
            if (ReferenceEquals(p, ancestor)) return true;
        return false;
    }

    // UI and files.
    static void InterfaceQualityRules(Scope s)
    {
        var m = s.M;
        var mobile = IsMobile(s);
        s.Try("inline-css", () =>
        {
            foreach (var o in s.All.Where(o => HasProperty(o, "ExtendedProperties")))
                foreach (var a in List(o, "ExtendedProperties"))
                    if (Reflect.Get(a, "Property") is string p && p.Equals("style", StringComparison.OrdinalIgnoreCase)
                        && Text(Reflect.Get(a, "Value")).Trim() is { Length: > 2 } v && StringLiteral.IsMatch(v)
                        && StringLiteral.Match(v).Length == v.Length)
                    { s.Add("inline-css", o, $"{Name(o)} sets style = {v}."); break; }
        });
        s.Try("screen-css", () =>
        {
            if (!s.Reactive) return;
            foreach (var o in s.All.Where(IsScreenOrBlock))
                if (Reflect.Get(o, "StyleSheet") is string css && css.Trim().Length > 0)
                    s.Add("screen-css", o, $"{Name(o)} has {css.Length} characters of CSS in its own style sheet.");
        });
        long Limit(string rule) => 1024L * s.Option(rule, mobile ? "maxKbMobile" : "maxKbWeb");
        s.Try("large-image", () =>
        {
            var (bytes, pixels) = (Limit("large-image"), s.Option("large-image", "maxPixels"));
            foreach (var image in List(m, "Images").OfType<IObjectSignature>())
            {
                var size = (Reflect.Get(image, "ImageContent") as byte[])?.LongLength ?? 0;
                var (w, h) =
                    (Reflect.Get(image, "Width") is int a ? a : 0, Reflect.Get(image, "Height") is int b ? b : 0);
                if (size > bytes)
                    s.Add("large-image", image, $"{Name(image)} is {size / 1024} KB (limit {bytes / 1024} KB).");
                else if (w > pixels || h > pixels)
                    s.Add("large-image", image, $"{Name(image)} is {w} x {h} pixels (limit {pixels}).");
            }
        });
        s.Try("large-resource", () =>
        {
            var bytes = Limit("large-resource");
            foreach (var resource in List(m, "Resources").OfType<IObjectSignature>())
                if ((Reflect.Get(resource, "ResourceContent") as byte[])?.LongLength is { } size && size > bytes)
                    s.Add(
                        "large-resource", resource, $"{Name(resource)} is {size / 1024} KB (limit {bytes / 1024} KB).");
        });
    }

    // Traditional Web: what a screen action reads from the preparation is kept in the page's ViewState.
    static void ViewStateRules(Scope s)
    {
        IEnumerable<Flow> ScreenActions() =>
            s.Flows.Where(f => f.Screen is not null && Implements(f.Owner, "IScreenAction"));
        s.Try("viewstate-query-data", () =>
        {
            if (!s.Traditional) return;
            foreach (var f in ScreenActions())
            {
                var preparation =
                    s.Flows.Where(p => ReferenceEquals(p.Screen, f.Screen) && Implements(p.Owner, "Preparation"))
                        .SelectMany(p => p.Nodes)
                    .Where(IsQuery).Select(Name).Where(n => n.Length > 0).Distinct().ToList();
                if (preparation.Count == 0) continue;
                var read =
                    new Regex(
                        @"(?<![\w.])(" + string.Join("|", preparation.Select(Regex.Escape)) + @")\s*\.",
                        RegexOptions.CultureInvariant);
                if (Texts(f).Select(t => read.Match(t)).FirstOrDefault(x => x.Success) is { } hit)
                    s.Add(
                        "viewstate-query-data",
                        f.Owner,
                        $"{Name(f.Owner)} reads {hit.Groups[1].Value}, a query of the preparation of {Name(f.Screen!)}.");
            }
        });
        s.Try("viewstate-large-input", () =>
        {
            if (!s.Traditional) return;
            foreach (var f in ScreenActions())
            {
                var large =
                    List(f.Screen!, "InputParameters").Concat(List(f.Screen!, "LocalVariables"))
                        .OfType<IObjectSignature>()
                    .Where(p => Reflect.Get(p, "DataType") is IListType or IRecordTypeSignature).Select(Name)
                        .Where(n => n.Length > 0).Distinct().ToList();
                if (large.Count == 0) continue;
                var read =
                    new Regex(
                        @"(?<![\w.])(" + string.Join("|", large.Select(Regex.Escape)) + @")\b(?!\s*\()",
                        RegexOptions.CultureInvariant);
                if (Texts(f).Select(t => read.Match(t)).FirstOrDefault(x => x.Success) is { } hit)
                    s.Add(
                        "viewstate-large-input",
                        f.Owner,
                        $"{Name(f.Owner)} reads {hit.Groups[1].Value}, a record or list of {Name(f.Screen!)}, so the page keeps it in ViewState.");
            }
        });
        s.Try("inline-javascript", () =>
        {
            foreach (var o in s.All.Where(o => HasProperty(o, "EscapeContent")))
                if (Reflect.Get(o, "EscapeContent") is false && InlineScript.IsMatch(Text(Reflect.Get(o, "Value"))))
                    s.Add("inline-javascript", o, $"{Name(o)} writes script text into the page.");
        });
    }

    static void MobileQualityRules(Scope s)
    {
        var mobile = IsMobile(s);
        s.Try("local-fetch-lifecycle", () =>
        {
            if (!mobile) return;
            var events = new HashSet<object>();
            foreach (var o in s.All.Where(
                o => IsScreenOrBlock(o) || o is IAggregate || o is OutSystems.Model.UI.Mobile.IDataAction))
                foreach (var key in LifecycleEvents)
                    if (Reflect.Property(o, key) is not null && Reflect.Get(o, key) is { } e
                        && Reflect.Get(e, "Destination") is { } handler) events.Add(handler);
            foreach (var f in s.Flows.Where(f => f.Client && events.Contains(f.Owner)))
            {
                var local =
                    f.Nodes.Where(
                        n =>
                            n is IAggregateNode || n is IRefreshDataNode
                            && Reflect.Get(n, "DataSource") is IAggregate { IsClientSide: true }
                    || Reflect.Get(n, "Action") is IObjectSignature { Parent: { } entity }
                        && Reflect.Get(entity, "EntityKind")?.ToString() == "Client").Select(NodeLabel)
                            .Order(StringComparer.Ordinal).ToList();
                if (local.Count > 0)
                    s.Add(
                        "local-fetch-lifecycle",
                        f.Owner,
                        $"{Name(f.Owner)} handles a lifecycle event and uses local storage: {string.Join(", ", local)}.");
            }
        });
        s.Try("sync-direct-call", () =>
        {
            if (!mobile) return;
            foreach (var f in s.Flows.Where(f => f.Client))
                foreach (var n in f.Nodes.Where(
                    n => Reflect.Get(n, "Action") is IObjectSignature a && Name(a) == "OfflineDataSync"))
                    s.Add("sync-direct-call", n, $"{Name(f.Owner)} calls OfflineDataSync itself and waits for it.");
        });
        s.Try("complex-splash-screen", () =>
        {
            if (!mobile || Reflect.Get(s.M, "SplashScreen") is not IObjectSignature splash
                || !s.ScreenParts.TryGetValue(splash, out var parts)) return;
            var limit = s.Option("complex-splash-screen", "maxBlocks");
            var server =
                parts.OfType<IAggregate>().Where(a => !a.IsClientSide).Select(Name)
                    .Concat(parts.OfType<OutSystems.Model.UI.Mobile.IDataAction>().Select(Name))
                .Concat(
                    parts.Where(p => p is IFlowNodeSignature && p is not IRefreshDataNode && ServerCall(p))
                        .Select(p => Name(Reflect.Get(p, "Action")!))).Distinct().Order(StringComparer.Ordinal)
                        .ToList();
            var blocks = parts.Count(p => ElementPaths.Kind(p).Contains("BlockInstance", StringComparison.Ordinal));
            if (server.Count > 0)
                s.Add(
                    "complex-splash-screen",
                    splash,
                    $"{Name(splash)} is the splash screen and uses the server: {string.Join(", ", server)}.");
            else if (blocks > limit)
                s.Add(
                    "complex-splash-screen",
                    splash,
                    $"{Name(splash)} is the splash screen and holds {blocks} blocks (limit {limit}).");
        });
    }
}

using System.Collections;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using OmlCli.Core.Authoring;
using OmlCli.Core.Inspection;
using OmlCli.Core.Specs;
using OutSystems.Model;
using OutSystems.Model.Data;
using OutSystems.Model.Logic.Aggregates;
using OutSystems.Model.Logic.Nodes;
using OutSystems.Model.Types;
using OutSystems.Model.UI;
using ServiceStudio.Plugin.RESTService;
using ServiceStudio.Plugin.RESTService.Enumerations;

namespace OmlCli.Core.Checks;

// The walk over one module that finds the `oml check` patterns (the catalog is in CheckCatalog.cs).
// Where Service Studio has its own warning for a pattern, the rule reads that warning, so it matches what developers
// see.
static partial class CheckRules
{
    // A finding before the rule settings are applied: the rule, where, a sentence with the facts, and an AI Mentor
    // name when it depends on the module (null keeps the catalog's name).
    internal sealed record Hit(
        string Rule, string Module, string Element, string? Note = null, string? AiMentorName = null);

    // A flow fingerprint for duplicate detection across all input modules.
    internal sealed record Fingerprint(string Hash, string Module, string Element, int Nodes);

    // Failures: rules that threw on this module, with the reason. Their findings for the module are missing.
    internal sealed record ModuleResult(
        List<Hit> Hits, List<Fingerprint> Flows, List<(string Rule, string Reason)> Failures);

    static readonly Regex UserIdOnly =
        new(@"^\s*GetUserId\s*\(\s*\)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex RowLimit =
        new(@"\b(TOP|LIMIT|ROWNUM|FETCH\s+(FIRST|NEXT))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // A SELECT of aggregate functions only, without GROUP BY, returns one row.
    const string AggregateColumn = @"(?:COUNT|COUNT_BIG|SUM|MIN|MAX|AVG)\s*\([^()]*\)(?:\s+AS)?(?:\s+\[?\w+\]?)?";
    static readonly Regex SingleRow =
        new(
            @"^\s*SELECT\s+" + AggregateColumn + @"(?:\s*,\s*" + AggregateColumn + @")*\s+FROM\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex GroupBy = new(@"\bGROUP\s+BY\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex SecretName =
        new(@"password|passwd|secret|token|api_?key|private_?key|access_?key|client_?key|connection_?string|credential",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex SignInScreen =
        new(
            @"log_?in|log_?on|log_?out|sign_?in|sign_?up|sign_?out|register|password",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex StringLiteral = new("\"(?:[^\"]|\"\")*\"", RegexOptions.CultureInvariant);
    static readonly Regex Sanitizer =
        new(@"\b(?:EncodeSql|BuildSafe_\w+)\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Identifier = new(@"(?<![\w.""])[A-Za-z_]\w*", RegexOptions.CultureInvariant);
    // Names that need no description (AI Mentor exceptions for common names).
    static readonly HashSet<string> CommonNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Id",
        "Name",
        "Label",
        "Description",
        "CreatedBy",
        "UpdatedBy",
        "CreatedOn",
        "UpdatedOn"
    };
    static readonly string[] SqlInjectionWarnings =
        ["SQLInjection", "SQLInjectionInvalidEncodeSQL", "SQLInjectionInvalidReplace"];
    // Elements a node points at, for duplicate detection: two flows that read different entities are not copies.
    static readonly string[] ReferenceKeys =
        ["Action", "Source", "DataSource", "Destination", "Entity", "Exception", "SourceBlock", "RightSource"];

    static string Name(object o) => Model.NameOf(o) ?? "";
    // A Refresh Data node has no name: label it by its source, as describe does.
    static string NodeLabel(object n) =>
        n is IRefreshDataNode && Reflect.Get(n, "DataSource") is { } source ? "Refresh " + Name(source) : Name(n);
    static string Text(object? expression) => expression is IExpression e ? e.Text ?? "" : "";
    // Interface tests by name, once per concrete type: the walk asks them for every object and node.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<(Type, string), bool> implemented = new();
    static bool Implements(object o, string token) => implemented.GetOrAdd((o.GetType(), token),
        static k => k.Item1.GetInterfaces().Any(i => i.Name.Contains(k.Item2, StringComparison.Ordinal)));
    static IEnumerable<object> List(object o, string key) =>
        Reflect.Get(o, key) is IEnumerable xs ? xs.Cast<object>() : [];
    static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> screenOrBlock = new(), comment =
        new();
    static bool IsScreenOrBlock(object o)
    {
        if (!screenOrBlock.TryGetValue(o.GetType(), out var value))
            screenOrBlock[o.GetType()] = value = o is IScreenSignature || Inspect.IsBlock(o);
        return value;
    }
    static bool IsComment(object o) =>
        comment.GetOrAdd(o.GetType(), static t => t.GetInterfaces().Any(i => i.Name == "IComment"));
    static bool IsHandler(object o) => Implements(o, "ExceptionHandler");

    // Names from the module down, Kind[index] only for unnamed parts (the form `oml tree` prints). Names keep the
    // path stable when other elements are added, which baselines and ignore entries need; Kind[index] can shift.
    internal static string PathOf(IObjectSignature o)
    {
        var parts = new List<string>();
        for (; o.Parent is { } parent && o is not IESpace; o = parent)
            parts.Insert(0, Model.NameOf(o) is { Length: > 0 } name ? name : ElementPaths.Segment(o, parent));
        return string.Join("/", parts);
    }

    // A flow is any object with a Start node among its children: actions, screen actions, data actions, preparations.
    sealed class Flow
    {
        public required IObjectSignature Owner;
        public required List<IObjectSignature> Nodes;
        public required Dictionary<IObjectSignature, List<(IObjectSignature target, bool cycle)>> Next;
        public IObjectSignature? Screen;            // the screen or block that owns this flow
        public bool Client;                          // runs in the browser or device
        public bool Comment;
        public IEnumerable<IObjectSignature> Successors(IObjectSignature n) =>
            Next.TryGetValue(n, out var t) ? t.Select(x => x.target) : [];
    }

    static Flow? ReadFlow(IObjectSignature owner, bool reactive)
    {
        // ElementPaths.Children is the model's children in a stable order plus field mappings (never a Start node): an
        // object without a Start among its model children is no flow, and needs no ordered list.
        if (!FieldMappings.Is(owner) && !owner.Children.Any(c => c is IStartNode)) return null;
        var children = ElementPaths.Children(owner).ToList();
        if (!children.Any(c => c is IStartNode)) return null;
        var nodes = children.Where(c => c is IFlowNodeSignature).ToList();
        var set = nodes.ToHashSet();
        var next = new Dictionary<IObjectSignature, List<(IObjectSignature, bool)>>();
        foreach (var node in nodes)
        {
            var targets = new List<(IObjectSignature target, bool cycle, string kind)>();
            foreach (var c in ElementPaths.Children(node))
            {
                // Sequence, True, False, Cycle and Otherwise connectors point at TargetNode; switch conditions through
                // Link.
                var connector = Reflect.Get(c, "Link") as IObjectSignature ?? c;
                if (Reflect.Get(connector, "TargetNode") is IObjectSignature target && set.Contains(target))
                    targets.Add((target, ElementPaths.Kind(c) == "Cycle", ElementPaths.Kind(c)));
            }
            // In a fixed order (connector kind, then the target's kind and name): the model does not keep the order of
            // a node's connectors from one run to the next, and the duplicate fingerprint walks them in this order.
            next[node] =
                targets.OrderBy(t => t.kind, StringComparer.Ordinal)
                    .ThenBy(t => t.target.GetType().Name, StringComparer.Ordinal)
                .ThenBy(t => Name(t.target), StringComparer.Ordinal).Select(t => (t.target, t.cycle)).ToList();
        }
        IObjectSignature? screen = null;
        for (var p = owner.Parent; p is not null && p is not IESpace; p = p.Parent)
            if (IsScreenOrBlock(p)) { screen = p; break; }
        var client = owner is OutSystems.Model.Logic.IClientAction
            || reactive && owner is OutSystems.Model.UI.Mobile.IScreenAction;
        return new Flow
        {
            Owner = owner,
            Nodes = nodes,
            Next = next,
            Screen = screen,
            Client = client,
            Comment = children.Any(IsComment)
        };
    }

    // Every object of the module itself; referenced modules' signatures are not walked. parts: in the same walk, the
    // objects below each screen or block (what ModuleReferences.Descendants of it gives), for the rules on screen
    // queries.
    static List<IObjectSignature> Own(IESpace m, out Dictionary<IObjectSignature, List<IObjectSignature>> parts)
    {
        var result = new List<IObjectSignature>();
        var seen = new HashSet<IObjectSignature>();
        parts = new();
        // Each object with the screens and blocks above it on the way down (null for none, the usual case).
        var pending =
            new Stack<(IObjectSignature o, IObjectSignature[]? screens)>(
                ((IObjectSignature)m).Children.Select(c => (c, (IObjectSignature[]?)null)));
        while (pending.TryPop(out var item))
        {
            var (o, screens) = item;
            if (o is IReference || !seen.Add(o)) continue;
            result.Add(o);
            if (screens is not null)
                foreach (var screen in screens) parts[screen].Add(o);
            if (IsScreenOrBlock(o)) { screens = [.. screens ?? [], o]; parts[o] = []; }
            foreach (var c in o.Children) pending.Push((c, screens));
        }
        return result;
    }

    // The loop body: nodes after the Cycle connector that only the loop leads to and that lead back to the loop.
    // A path that leaves the loop (an exit to an End or to other logic) is not part of it.
    static HashSet<IObjectSignature> LoopBody(Flow f, IObjectSignature loop)
    {
        HashSet<IObjectSignature> Reach(
            IEnumerable<IObjectSignature> from, Func<IObjectSignature, IEnumerable<IObjectSignature>> step)
        {
            var seen = new HashSet<IObjectSignature>();
            var pending = new Stack<IObjectSignature>(from);
            while (pending.TryPop(out var n))
                if (!ReferenceEquals(n, loop) && seen.Add(n)) foreach (var s in step(n)) pending.Push(s);
            return seen;
        }
        var predecessors = f.Nodes.ToDictionary(n => n, _ => new List<IObjectSignature>());
        foreach (var (node, targets) in f.Next) foreach (var t in targets) predecessors[t.target].Add(node);
        var entries = f.Nodes.Where(n => n is IStartNode || IsHandler(n));
        var outside = Reach(entries, f.Successors);                        // reachable without passing the loop
        var after = Reach(f.Next[loop].Where(t => t.cycle).Select(t => t.target), f.Successors);
        var back = Reach(predecessors[loop], n => predecessors[n]);        // can reach the loop again
        return after.Where(n => !outside.Contains(n) && back.Contains(n)).ToHashSet();
    }

    // Each node in a loop body once, with the innermost loop that contains it.
    static IEnumerable<(IObjectSignature node, IObjectSignature loop)> InLoops(Flow f)
    {
        var bodies =
            f.Nodes.OfType<IForEachNode>().Cast<IObjectSignature>().Select(l => (loop: l, body: LoopBody(f, l)))
                .ToList();
        foreach (var node in bodies.SelectMany(b => b.body).Distinct())
            yield return (
                node,
                bodies.Where(b => b.body.Contains(node)).OrderBy(b => b.body.Count)
                    .ThenBy(b => Name(b.loop), StringComparer.Ordinal).First().loop);
    }

    static bool ServerCall(IObjectSignature node)
    {
        // Refreshing a local storage aggregate stays on the device.
        if (node is IRefreshDataNode) return Reflect.Get(node, "DataSource") is not IAggregate { IsClientSide: true };
        if (Reflect.Get(node, "Action") is not { } action) return false;
        if (Implements(action, "ServerAction") || Implements(action, "ServiceAction")) return true;
        // Entity actions run on the server, except those of local (client) entities, which run on the device.
        // The concrete entity class implements both entity interfaces, so EntityKind (Server, Client, Static) decides.
        return (Implements(action, "EntityAction")
            || action.GetType().Name.Contains("Entity", StringComparison.Ordinal))
            && action is IObjectSignature { Parent: { } entity }
                && Reflect.Get(entity, "EntityKind")?.ToString() != "Client";
    }

    // Argument values only: the Parameter of an argument to a broken reference throws on some builds, and only SQL
    // needs it.
    static IEnumerable<string> Values(object node) =>
        List(node, "Arguments").Select(a => Text(Reflect.Get(a, "Value")));

    public static ModuleResult Run(IESpace m, Func<string, bool> enabled, Func<string, string, int> option)
    {
        var module = Name(m);
        var hits = new List<Hit>();
        var prints = new List<Fingerprint>();
        var failures = new List<(string, string)>();
        void Add(string rule, IObjectSignature where, string? note = null, string? aiMentor = null) =>
            hits.Add(new(rule, module, PathOf(where), note, aiMentor));
        // A rule that throws is reported as a failure of that rule; the other rules still run.
        void Try(string rule, Action body)
        {
            if (!enabled(rule)) return;
            try { body(); }
            catch (Exception e) when (e is not OutOfMemoryException)
            { if (!failures.Any(f => f.Item1 == rule)) failures.Add((rule, (e.InnerException ?? e).Message)); }
        }
        var kind = m.Kind.ToString();
        var reactive =
            kind is "CrossDevice" or "Mobile" || kind.Contains("Library", StringComparison.OrdinalIgnoreCase);
        var traditional = kind is "WebResponsive" or "Web";
        var all = Own(m, out var screenParts);
        var flows = all.Select(o => ReadFlow(o, reactive)).OfType<Flow>().ToList();
        var studio = WarnedRuleIds.Concat(StudioRuleIds).Any(enabled)
            ? Model.Warnings(m) : [];

        var scope =
            new Scope(
                m,
                module,
                hits,
                all,
                flows,
                studio,
                Try,
                Add,
                screenParts,
                option,
                enabled,
                reactive,
                traditional,
                prints);
        // The groups in CheckRules.Module.cs, then those of CheckRulesStudio.cs: Service Studio's other warnings, and
        // the flow rules built on the same walk.
        PerformanceRules(scope);
        SecurityRules(scope);
        MaintainabilityRules(scope);
        ScreenQueryRules(scope);
        ScreenAccessRules(scope);
        ModuleElementRules(scope);
        DescriptionRules(scope);
        UnusedRules(scope);
        StudioRules(scope);
        CodeQualityRules(scope);
        PracticeRules(scope);
        MobileRules(scope);
        return new(hits, prints, failures);
    }

    static T? Ancestor<T>(IObjectSignature o) where T : class
    {
        for (IObjectSignature? p = o; p is not null; p = p.Parent) if (p is T found) return found;
        return null;
    }

    static int Size(Flow f) => f.Nodes.Count(n => n is not IStartNode && n is not IEndNode && !IsComment(n));

    // The value without the arguments of EncodeSql(...) and BuildSafe_...(...): those parts are sanitized.
    static string Unsanitized(string value)
    {
        for (var match = Sanitizer.Match(value); match.Success; match = Sanitizer.Match(value))
        {
            var depth = 1;
            var end = match.Index + match.Length;
            while (end < value.Length && depth > 0) depth += value[end++] switch { '(' => 1, ')' => -1, _ => 0 };
            value = value[..match.Index] + "\"\"" + value[end..];
        }
        return value;
    }

    // Names whose values a caller controls: inputs and variables of the owning screen (for data actions and
    // preparations), and inputs of public actions, service actions and exposed REST methods.
    static HashSet<string> ExternalInputs(Flow f)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (f.Screen is not null)
            foreach (var p in List(f.Screen, "InputParameters").Concat(List(f.Screen, "LocalVariables")))
                names.Add(Name(p));
        if (Reflect.Get(f.Owner, "Public") is true || Implements(f.Owner, "ServiceAction")
            || Reflect.Property(f.Owner, "HTTPMethod") is not null)
            foreach (var p in List(f.Owner, "InputParameters")) names.Add(Name(p));
        return names;
    }

    // Nesting depth: a For Each covers its loop body; an If or Switch covers the nodes before its branches join
    // again (its nearest post-dominator). Branches that meet only at an End (guards, early exits) do not nest.
    internal static int Nesting(
        IReadOnlyList<object> nodes, Func<object, IEnumerable<(object target, bool cycle)>> next)
    {
        var index = nodes.Select((n, i) => (n, i)).ToDictionary(x => x.n, x => x.i);
        var count = nodes.Count;
        var exit = count; // virtual exit after every End, Raise or Destination
        var succ =
            Enumerable.Range(0, count)
                .Select(
                    i => next(nodes[i]).Where(t => index.ContainsKey(t.target)).Select(t => index[t.target]).ToList())
                        .ToList();
        for (var i = 0; i < count; i++) if (succ[i].Count == 0) succ[i].Add(exit);
        // Post-dominator sets by iteration; small flows, so plain bit arrays are enough.
        var pdom =
            Enumerable.Range(0, count + 1)
                .Select(i => { var b = new BitArray(count + 1, i != exit); if (i == exit) b[exit] = true; return b; })
                .ToList();
        for (var changed = true; changed;)
        {
            changed = false;
            for (var i = 0; i < count; i++)
            {
                var b = new BitArray(count + 1, true);
                foreach (var s in succ[i]) b.And(pdom[s]);
                b[i] = true;
                if (!Same(b, pdom[i])) { pdom[i] = b; changed = true; }
            }
        }
        int? Join(int i)
        {
            // The nearest strict post-dominator: the one that all other strict post-dominators also post-dominate.
            var strict = Enumerable.Range(0, count).Where(j => j != i && pdom[i][j]).ToList();
            foreach (var j in strict) if (strict.All(k => k == j || pdom[j][k])) return j;
            return null;
        }
        var depth = new int[count];
        for (var i = 0; i < count; i++)
        {
            var scope = new HashSet<int>();
            var cycle =
                next(nodes[i]).Where(t => t.cycle && index.ContainsKey(t.target)).Select(t => index[t.target]).ToList();
            int? stop = i;
            if (cycle.Count == 0)
            {
                // A join that only ends the flow is a shared End: treat the branch as a guard, not as nesting.
                if (succ[i].Count(s => s != exit) < 2 || Join(i) is not { } join || succ[join].All(s => s == exit))
                    continue;
                stop = join;
                cycle = succ[i];
            }
            var pending = new Stack<int>(cycle);
            while (pending.TryPop(out var n))
                if (n != exit && n != stop && n != i && scope.Add(n)) foreach (var s in succ[n]) pending.Push(s);
            foreach (var n in scope) depth[n]++;
        }
        return count == 0 ? 0 : depth.Max();
    }

    static bool Same(BitArray a, BitArray b)
    {
        for (var i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    static int Nesting(Flow f) =>
        Nesting(
            f.Nodes.Cast<object>().ToList(), n => f.Next[(IObjectSignature)n].Select(t => ((object)t.target, t.cycle)));

    static List<(IObjectSignature target, bool cycle)> Next(Flow f, IObjectSignature n) =>
        f.Next.TryGetValue(n, out var t) ? t : [];

    // A model read that may throw inside the model (a missing part of an odd flow): null then, like a missing
    // reference.
    static object? Read(object o, string key)
    {
        try { return Reflect.Get(o, key); }
        catch (Exception e) when (e is System.Reflection.TargetInvocationException or NullReferenceException
            or InvalidCastException or NotSupportedException or InvalidOperationException)
        { return null; }
    }

    // Structure hash: node kinds, the elements each node points at (called actions, aggregate sources, refreshed data,
    // destinations), expressions and connections, in a fixed walk order from Start.
    static string Hash(Flow f)
    {
        var order = new Dictionary<IObjectSignature, int>();
        var text = new StringBuilder();
        var pending = new Stack<IObjectSignature>();
        foreach (var root in f.Nodes.Where(n => n is IStartNode || IsHandler(n))
            .OrderBy(n => n is IStartNode ? 0 : 1).ThenBy(n => n.GetType().Name, StringComparer.Ordinal)
                .ThenBy(Name, StringComparer.Ordinal).Reverse()) pending.Push(root);
        while (pending.TryPop(out var n))
        {
            if (order.ContainsKey(n)) continue;
            order[n] = order.Count;
            foreach (var t in Next(f, n).AsEnumerable().Reverse()) pending.Push(t.target);
        }
        foreach (var (n, i) in order.OrderBy(p => p.Value))
        {
            text.Append(i).Append(':').Append(n.GetType().Name);
            var parts = new List<IObjectSignature> { n };
            try { parts.AddRange(ModuleReferences.Descendants(n)); }
            catch (Exception e) when (e is System.Reflection.TargetInvocationException or NullReferenceException
                or InvalidCastException
                or NotSupportedException)
            { } // model cannot read node parts: fingerprint uses node alone
            var references =
                parts.Where(p => p is not IExpression).SelectMany(p => ReferenceKeys.Select(k => Read(p, k)))
                .OfType<IObjectSignature>().Where(r => !parts.Contains(r))
                    .Select(r => r.GetType().Name + ":" + StableLabel(r)).Order(StringComparer.Ordinal);
            text.Append(" {").Append(string.Join("|", references)).Append('}');
            var expressions =
                parts.OfType<IExpression>().Select(e => Read(e, "Text") as string ?? "").Order(StringComparer.Ordinal);
            text.Append(" [").Append(string.Join("|", expressions)).Append(']');
            if (n is ISQLNode) text.Append(" sql ").Append(Read(n, "Statement") as string);
            foreach (var t in Next(f, n))
                text.Append(t.cycle ? " c" : " >").Append(order.GetValueOrDefault(t.target, -1));
            text.Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    // An element a flow points at, by names from the module down and the kind for an unnamed part, without the
    // Kind[index] of PathOf: that index follows the model's order of siblings, which changes from one run to the next
    // for a referenced module's elements (System's exceptions), and the fingerprint must be the same on every run.
    static string StableLabel(IObjectSignature o)
    {
        var parts = new List<string>();
        for (; o.Parent is { } parent && o is not IESpace; o = parent)
            parts.Insert(0, Model.NameOf(o) is { Length: > 0 } name ? name : ElementPaths.Kind(o));
        return string.Join("/", parts);
    }

    // Groups of equal fingerprints across all modules: each copy after the first (by module, then path) is one finding.
    internal static IEnumerable<Hit> Duplicates(IEnumerable<Fingerprint> prints) =>
        prints.GroupBy(p => p.Hash).Where(g => g.Count() > 1).SelectMany(g =>
        {
            var copies =
                g.OrderBy(p => p.Module, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(p => p.Element, StringComparer.Ordinal).ToList();
            var first = copies[0];
            return copies.Skip(1).Select(c => new Hit("duplicated-flow", c.Module, c.Element,
                $"{c.Element} has the same {c.Nodes} nodes as {(c.Module == first.Module ? "" : first.Module + ".")}{first.Element}."));
        });
}

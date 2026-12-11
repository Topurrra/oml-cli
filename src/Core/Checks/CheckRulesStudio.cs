using OutSystems.Model;
using OutSystems.Model.Logic.Nodes;

namespace OmlCli.Core.Checks;

// Rules that read Service Studio's warnings other than the ones in CheckRules.cs, and flow rules on the same walk.
// A new rule: one entry in CheckCatalog.cs, one Try(...) or Read(...) below (and its id in StudioRuleIds when Studio
// has a warning for it).
static partial class CheckRules
{
    delegate void AddHit(string rule, IObjectSignature where, string? note = null, string? aiMentor = null);

    // What a rule below needs from Run: the module, its objects and flows, Studio's warnings, and the way to report.
    sealed record Scope(IESpace M, string Module, List<Hit> Hits, List<IObjectSignature> All, List<Flow> Flows,
        IValidationMessage[] Studio, Action<string, Action> Try, AddHit Add,
        Dictionary<IObjectSignature, List<IObjectSignature>> ScreenParts, Func<string, string, int> Option,
        Func<string, bool> Enabled, bool Reactive, bool Traditional, List<Fingerprint> Prints);

    // The rules that read Studio's warnings (so Run asks for them when one of these is on).
    static readonly string[] StudioRuleIds =
        ["js-node-too-large", "javascript-injection", "ldap-filter-injection", "deprecated-feature",
        "lifecycle-screen-data",
            "unused-variable",
            "unused-parameter",
            "unused-structure",
            "unused-resource",
            "orphan-argument"];

    // A public element or a part of one may have users in other modules.
    static bool IsPublic(object o) =>
        Reflect.Get(o, "Public") is true || o is IObjectSignature { Parent: { } p } && Reflect.Get(p, "Public") is true;

    static void StudioRules(Scope s)
    {
        // In a fixed order (id, then text): a rule that keeps one warning per element keeps the same one on every run.
        // Warnings without an owner (a module setting) are kept: the finding is then on the module.
        IEnumerable<IValidationMessage> Warnings(params string[] ids) => s.Studio.Where(w => ids.Contains(w.Id))
            .OrderBy(w => w.Id, StringComparer.Ordinal).ThenBy(w => w.Detail ?? "", StringComparer.Ordinal);
        void Report(string rule, IValidationMessage w)
        {
            if (w.Owner is { } owner) s.Add(rule, owner, w.Detail);
            else s.Hits.Add(new(rule, s.Module, "", w.Detail));
        }
        void Read(string rule, params string[] ids) =>
            s.Try(rule, () => { foreach (var w in Warnings(ids)) Report(rule, w); });

        // Performance.
        s.Try("entity-action-in-loop", () =>
        {
            foreach (var f in s.Flows)
                foreach (var (n, loop) in InLoops(f))
                    if (EntityActionCall(n) is { } action)
                        s.Add("entity-action-in-loop", n, $"{Name(action)} runs inside the loop {Name(loop)}.");
        });
        Read("js-node-too-large", "JSNodeTooLarge");

        // Security.
        Read("javascript-injection", "JavascriptInjection");
        Read("ldap-filter-injection", "LdapFilterInjection");

        // Maintainability.
        s.Try("empty-exception-handler", () =>
        {
            foreach (var handler in s.All.Where(o => o is IFlowNodeSignature && IsHandler(o)))
            {
                var targets =
                    ElementPaths.Children(handler)
                        .Select(c => Reflect.Get(Reflect.Get(c, "Link") as IObjectSignature ?? c, "TargetNode"))
                        .OfType<IObjectSignature>().ToList();
                if (targets.All(t => t is IEndNode))
                    s.Add(
                        "empty-exception-handler", handler, $"{Name(handler)} catches the exception and does nothing.");
            }
        });
        Read(
            "deprecated-feature",
            "DeprecatedVerifySqlLiteral",
            "DeprecatedVerifyJavascriptLiteral",
            "JQueryVersion_DeprecatedVersion",
            "DeprecatedThemeErrorHandler", "DeprecatedSessionExceptionMessage");
        Read(
            "lifecycle-screen-data",
            "ClientActionWithScreenDataAccessesOnLifecycleEvent",
            "ClientActionWithVariablesUsedInScreenDataOnLifecycleEvent");
        Read("orphan-argument", "UnusedArgument", "UnusedEventHandler");

        // One Studio warning (UnusedElement) for every kind of part; the owner's kind says which rule. Parameters and
        // structures that are public may be used by other modules, so only private ones are reported.
        void Unused(string rule, Func<string, bool> kind, bool publicToo) => s.Try(rule, () =>
        {
            foreach (var w in Warnings("UnusedElement")
                .Where(w => w.Owner is not null && kind(ElementPaths.Kind(w.Owner))))
                if (publicToo || !IsPublic(w.Owner!)) Report(rule, w);
        });
        Unused("unused-variable", k => k.Contains("LocalVariable", StringComparison.Ordinal), true);
        Unused(
            "unused-parameter",
            k =>
                k.Contains("InputParameter", StringComparison.Ordinal)
                || k.Contains("OutputParameter", StringComparison.Ordinal),
            false);
        s.Try("unused-structure", () =>
        {
            foreach (var w in Warnings("UnusedElement", "UnusedCustomStructure")
                .Where(
                    w =>
                        w.Owner is { } o && (w.Id == "UnusedCustomStructure" || ElementPaths.Kind(o) == "Structure")
                        && !IsPublic(o)))
                Report("unused-structure", w);
        });
        s.Try("unused-resource", () =>
        {
            foreach (var w in Warnings("UnusedResource").Where(w => w.Owner is { } o && !IsPublic(o)))
                Report("unused-resource", w);
        });
    }

    // The entity action a node calls (Create, Update, Delete, Get ...) on a database entity; null for anything else.
    // Actions of local storage (Client) entities run on the device, and static entities are cached: neither counts.
    static IObjectSignature? EntityActionCall(IObjectSignature node)
    {
        if (node is IRefreshDataNode || Reflect.Get(node, "Action") is not IObjectSignature action) return null;
        return (Implements(action, "EntityAction")
            || action.GetType().Name.Contains("Entity", StringComparison.Ordinal))
            && action.Parent is { } entity && Reflect.Get(entity, "EntityKind")?.ToString() is "Server" ? action : null;
    }
}

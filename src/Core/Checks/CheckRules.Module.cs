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

// The rule groups Run starts, each one a set of Try(...) entries on the walk of one module.
static partial class CheckRules
{
    // The events whose handler runs when a screen, block or query starts; the second list adds the one after a fetch.
    static readonly string[] LifecycleEvents = ["OnInitialize", "OnReady", "OnRender"];
    static readonly string[] LifecycleEventsWithFetch = [.. LifecycleEvents, "OnAfterFetch"];

    // The rules that read Service Studio's warnings in this file (the others are in StudioRuleIds).
    static readonly string[] WarnedRuleIds =
        ["unused-action", "unused-query", "server-call-in-client-loop", "multiple-server-calls", "sql-expand-inline",
        "sql-expand-inline-input", "render-assign", "self-refreshing-aggregate", "escape-content-off"];

    // In a fixed order (id, then text): a rule that keeps one warning per element keeps the same one on every run.
    static IEnumerable<IValidationMessage> Warned(Scope s, params string[] ids) =>
        s.Studio.Where(w => ids.Contains(w.Id) && w.Owner is not null)
        .OrderBy(w => w.Id, StringComparer.Ordinal).ThenBy(w => w.Detail ?? "", StringComparer.Ordinal);

    static void PerformanceRules(Scope s)
    {
        s.Try("query-in-loop", () =>
        {
            foreach (var f in s.Flows)
                foreach (var (n, loop) in InLoops(f))
                    if (n is IAggregateNode || n is ISQLNode)
                        s.Add("query-in-loop", n, $"{Name(n)} runs inside the loop {Name(loop)}.");
        });
        s.Try("server-call-in-client-loop", () =>
        {
            foreach (var w in Warned(s, "IteratedServerInteraction").DistinctBy(w => w.Owner))
                s.Add("server-call-in-client-loop", w.Owner!, w.Detail);
        });
        s.Try("multiple-server-calls", () =>
        {
            foreach (var (flow, w) in Warned(s, "ConsecutiveServerInteractions")
                .Select(w => (flow: w.Owner is IFlowNodeSignature && w.Owner.Parent is { } p ? p : w.Owner!, w))
                .DistinctBy(x => x.flow))
                s.Add("multiple-server-calls", flow, w.Detail);
        });
        s.Try("server-call-in-client-event", () =>
        {
            var events = new HashSet<object>();
            foreach (var o in s.All.Where(
                o => IsScreenOrBlock(o) || o is IAggregate || o is OutSystems.Model.UI.Mobile.IDataAction))
                foreach (var key in LifecycleEventsWithFetch)
                    if (Reflect.Property(o, key) is not null && Reflect.Get(o, key) is { } e
                        && Reflect.Get(e, "Destination") is { } handler) events.Add(handler);
            foreach (var f in s.Flows.Where(f => f.Client && events.Contains(f.Owner)))
                if (f.Nodes.Where(ServerCall).ToList() is { Count: > 0 } calls)
                    s.Add(
                        "server-call-in-client-event",
                        f.Owner,
                        $"{Name(f.Owner)} handles a lifecycle event and calls {string.Join(", ", calls.Select(NodeLabel).Order(StringComparer.Ordinal))}.");
        });
        s.Try("render-assign", () =>
        {
            // The warning's owner is the OnRender event; report the handler it runs.
            foreach (var w in Warned(s, "ClientActionWithModelAssignmentOnLifecycleEvent"))
                s.Add("render-assign", Reflect.Get(w.Owner!, "Destination") as IObjectSignature ?? w.Owner!, w.Detail);
        });
        s.Try("self-refreshing-aggregate", () =>
        {
            // Report the aggregate that owns the On After Fetch event.
            foreach (var w in Warned(s, "SelfRefreshingAggregate"))
                s.Add(
                    "self-refreshing-aggregate",
                    Ancestor<IAggregate>(w.Owner!) as IObjectSignature ?? w.Owner!,
                    w.Detail);
        });
        s.Try("site-property-update", () =>
        {
            foreach (var assign in s.Flows.SelectMany(f => f.Nodes.OfType<IAssignNode>()))
                if (List(assign, "Assignments")
                    .Any(
                        a =>
                            Text(Reflect.Get(a, "Variable")).TrimStart()
                                .StartsWith("Site.", StringComparison.OrdinalIgnoreCase)))
                    s.Add("site-property-update", assign);
        });
    }

    static void SecurityRules(Scope s)
    {
        // GetUserId() itself sent from the client. Comparisons such as GetUserId() <> NullIdentifier() are Booleans,
        // not identity.
        s.Try("getuserid-client", () =>
        {
            foreach (var f in s.Flows.Where(f => f.Client))
            {
                var holders = f.Nodes.OfType<IAssignNode>().SelectMany(a => List(a, "Assignments"))
                    .Where(a => UserIdOnly.IsMatch(Text(Reflect.Get(a, "Value"))))
                        .Select(a => Text(Reflect.Get(a, "Variable")).Trim())
                    .Where(v => v.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var call in f.Nodes.Where(n => n is not IRefreshDataNode && ServerCall(n)))
                    if (Values(call).Any(v => UserIdOnly.IsMatch(v) || holders.Contains(v.Trim())))
                        s.Add("getuserid-client", call, $"{Name(call)} gets the user identifier from the client.");
            }
        });
        s.Try("getuserid-block-argument", () =>
        {
            if (!s.Reactive) return;
            foreach (var instance in s.All.Where(
                o => ElementPaths.Kind(o).Contains("BlockInstance", StringComparison.Ordinal)))
                if (Values(instance).Any(v => UserIdOnly.IsMatch(v)))
                    s.Add(
                        "getuserid-block-argument",
                        instance,
                        $"An input of {Name(Reflect.Get(instance, "SourceBlock") ?? instance)} gets GetUserId().");
        });

        // Service Studio's HTML injection warning on an Expression with Escape Content = No (Traditional Web).
        // Service Studio does not warn for fixed text or a value inside an Encode function.
        s.Try("escape-content-off", () =>
        {
            foreach (var w in Warned(s, "HTMLInjection").DistinctBy(w => w.Owner))
                if (Reflect.Get(w.Owner!, "EscapeContent") is false)
                    s.Add(
                        "escape-content-off",
                        w.Owner!,
                        $"{Name(w.Owner!)} shows {Text(Reflect.Get(w.Owner!, "Value"))} with Escape Content = No.");
        });

        // Service Studio's SQL injection warnings; the input check only decides which of the two rules.
        if (s.Enabled("sql-expand-inline") || s.Enabled("sql-expand-inline-input"))
            s.Try(
                s.Enabled("sql-expand-inline") ? "sql-expand-inline" : "sql-expand-inline-input",
                () => SqlExpandInline(s));
    }

    static void SqlExpandInline(Scope s)
    {
        foreach (var sql in Warned(s, SqlInjectionWarnings).Select(w => Ancestor<ISQLNode>(w.Owner!)).OfType<ISQLNode>()
            .Distinct())
        {
            var flow = s.Flows.FirstOrDefault(f => f.Nodes.Contains((IObjectSignature)sql));
            var inputs = flow is null ? new HashSet<string>() : ExternalInputs(flow);
            var expanded =
                sql.Arguments.Where(
                    a => a.Parameter is OutSystems.Model.Logic.ISQLInputParameter { ExpandInline: true })
                .OrderBy(a => Name(a.Parameter), StringComparer.Ordinal).ToList();
            var fed =
                expanded.Select(
                    a =>
                        (parameter: Name(a.Parameter), input: Identifier.Matches(
                            StringLiteral.Replace(Unsanitized(Text(a.Value)), ""))
                .Select(x => x.Value).FirstOrDefault(inputs.Contains))).FirstOrDefault(x => x.input is not null);
            var names = string.Join(", ", expanded.Select(a => Name(a.Parameter)));
            // AI Mentor names the pattern "SQL injection" in Traditional Web and "Vulnerable SQL injection" (input-fed)
            // in Reactive and Mobile.
            var aiMentor = s.Traditional ? "SQL injection" : null;
            if (fed.input is not null)
            {
                if (s.Enabled("sql-expand-inline-input"))
                    s.Add(
                        "sql-expand-inline-input",
                        (IObjectSignature)sql,
                        $"Parameter {fed.parameter} of {Name(sql)} is expanded inline and gets its value from {fed.input}.",
                        aiMentor);
            }
            else if (s.Enabled("sql-expand-inline"))
                s.Add("sql-expand-inline", (IObjectSignature)sql, $"{Name(sql)} expands {names} inline.", aiMentor);
        }
    }

    // Size, nesting and duplicates.
    static void MaintainabilityRules(Scope s)
    {
        s.Try("long-flow", () =>
        {
            foreach (var f in s.Flows.Where(f => !f.Comment))
            {
                var size = Size(f);
                var limit =
                    f.Screen is null ? s.Option("long-flow", "maxNodes") : s.Option("long-flow", "maxScreenNodes");
                if (size > limit) s.Add("long-flow", f.Owner, $"{Name(f.Owner)} has {size} nodes (limit {limit}).");
            }
        });
        s.Try("deep-nesting", () =>
        {
            foreach (var f in s.Flows)
                if (Nesting(f) is var depth && depth > s.Option("deep-nesting", "maxDepth"))
                    s.Add(
                        "deep-nesting",
                        f.Owner,
                        $"{Name(f.Owner)} nests {depth} levels deep (limit {s.Option("deep-nesting", "maxDepth")}).");
        });
        s.Try("duplicated-flow", () =>
        {
            foreach (var f in s.Flows)
            {
                // A flow the model cannot read in full is left out of the comparison; it must not fail the rule for the
                // module.
                try
                {
                    if (Size(f) is var size && size >= s.Option("duplicated-flow", "minNodes"))
                        s.Prints.Add(new(Hash(f), s.Module, PathOf(f.Owner), size));
                }
                catch (Exception e) when (e is System.Reflection.TargetInvocationException or NullReferenceException
                    or InvalidCastException or NotSupportedException or InvalidOperationException
                    or KeyNotFoundException)
                { } // flow is left out of the comparison
            }
        });
    }

    // Queries that run for a screen or block.
    static void ScreenQueryRules(Scope s)
    {
        s.Try("aggregate-unlimited", () =>
        {
            foreach (var screen in s.All.Where(IsScreenOrBlock))
                foreach (var o in s.ScreenParts[screen].OfType<IAggregate>())
                    if (Text(o.MaxRecords).Trim().Length == 0)
                        s.Add("aggregate-unlimited", (IObjectSignature)o, $"{Name(o)} runs for {Name(screen)}.");
        });
        s.Try("sql-unlimited", () =>
        {
            foreach (var screen in s.All.Where(IsScreenOrBlock))
                foreach (var sql in s.ScreenParts[screen].OfType<ISQLNode>())
                {
                    var statement = sql.Statement ?? "";
                    if (Text(sql.MaxRecords).Trim().Length > 0 || RowLimit.IsMatch(statement)
                        || !statement.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                        || SingleRow.IsMatch(statement) && !GroupBy.IsMatch(statement)) continue;
                    s.Add("sql-unlimited", (IObjectSignature)sql, $"{Name(sql)} runs for {Name(screen)}.");
                }
        });

        // SELECT columns fill the outputs' attributes by position, whatever their aliases; Service Studio does not
        // compare them. A wrong count fails at run time ("Error executing query"); two swapped columns of one type give
        // wrong data.
        s.Try("sql-column-order", () =>
        {
            foreach (var sql in s.All.OfType<ISQLNode>())
            {
                var outputs = sql.Outputs.Select(o => o.EntityOrStructure).ToList();
                if (outputs.Count == 0 || outputs.Any(o => o is null)) continue;
                var expected = outputs.SelectMany(o => List(o!, "Attributes").Select(Name)).ToList();
                var columns =
                    SqlSelect.Columns(
                        sql.Statement ?? "",
                        name =>
                            outputs.FirstOrDefault(
                                o => Name(o!).Equals(name, StringComparison.OrdinalIgnoreCase)) is { } o
                                    ? List(o, "Attributes").Select(Name).ToList() : null);
                if (columns is null) continue;
                var shape =
                    string.Join(
                        ", ",
                        outputs.Select(o => $"{Name(o!)} ({string.Join(", ", List(o!, "Attributes").Select(Name))})"));
                if (columns.Count != expected.Count)
                {
                    s.Add(
                        "sql-column-order",
                        sql,
                        $"{Name(sql)} selects {columns.Count} columns for {expected.Count} output attributes: {shape}.");
                    continue;
                }
                for (var i = 0; i < columns.Count; i++)
                    if (columns[i] is { } c && !c.Equals(expected[i], StringComparison.OrdinalIgnoreCase)
                        && expected.Contains(c, StringComparer.OrdinalIgnoreCase))
                    {
                        s.Add(
                            "sql-column-order",
                            sql,
                            $"{Name(sql)} selects {c} as column {i + 1}, where the output attribute is {expected[i]}: {shape}.");
                        break;
                    }
            }
        });
    }

    static void ScreenAccessRules(Scope s)
    {
        var anonymous = Reflect.Get(s.M, "AnonymousRole");
        var registered = Reflect.Get(s.M, "RegisteredRole");
        var screens = s.All.OfType<IScreenSignature>().Where(x => !Inspect.IsBlock(x)).ToList();
        bool HasRole(IScreenSignature screen, object? role) =>
            role is not null && List(screen, "Roles").Any(r => ReferenceEquals(r, role));
        s.Try("registered-screen", () =>
        {
            foreach (var screen in screens.Where(x => !HasRole(x, anonymous) && HasRole(x, registered)))
                s.Add("registered-screen", screen);
        });
        s.Try("anonymous-screen-server", () =>
        {
            if (!s.Reactive) return;
            foreach (var screen in screens.Where(x => HasRole(x, anonymous)))
            {
                var parts = s.ScreenParts[screen];
                // Sorted: the model's order of a screen's parts is not the same from one run to the next.
                var data = parts.OfType<IAggregate>().Where(a => !a.IsClientSide).Select(Name)
                    .Concat(parts.OfType<OutSystems.Model.UI.Mobile.IDataAction>().Select(Name)).Distinct()
                        .Order(StringComparer.Ordinal).ToList();
                var calls =
                    parts.Where(p => p is IFlowNodeSignature && p is not IRefreshDataNode && ServerCall(p))
                        .Select(p => Name(Reflect.Get(p, "Action")!))
                    .Distinct().Order(StringComparer.Ordinal).ToList();
                // A sign-in screen must be public and must call the server to sign in: not a finding unless it also
                // fetches data.
                if (data.Count == 0 && (calls.Count == 0 || SignInScreen.IsMatch(Name(screen)))) continue;
                s.Add(
                    "anonymous-screen-server",
                    screen,
                    $"{Name(screen)} allows Anonymous and calls the server: {string.Join(", ", data.Concat(calls).Distinct())}.");
            }
        });
    }

    // Session variables, site properties, client variables, timers and exposed APIs and entities.
    static void ModuleElementRules(Scope s)
    {
        var m = s.M;
        s.Try("large-session-variable", () =>
        {
            foreach (var variable in List(m, "SessionVariables").OfType<ISessionVariable>())
                if (variable.DataType is IListType or IRecordTypeSignature)
                    s.Add(
                        "large-session-variable",
                        variable,
                        $"{variable.Name} is {Model.Describe(m, variable.DataType)}.");
        });
        s.Try("site-property-secret", () =>
        {
            // Only Text can hold a secret: an Integer or Boolean named PasswordMinLength or UseApiKey is a setting.
            foreach (var property in m.SiteProperties.OfType<ISiteProperty>())
                if (!property.IsSecret && ReferenceEquals(property.DataType, m.TextType)
                    && SecretName.IsMatch(property.Name)) s.Add("site-property-secret", property);
        });
        s.Try("client-variable-secret", () =>
        {
            // Same names and Text-only test as site-property-secret.
            foreach (var variable in s.All.OfType<IClientVariable>())
                if (ReferenceEquals(variable.DataType, m.TextType) && SecretName.IsMatch(variable.Name))
                    s.Add("client-variable-secret", variable);
        });
        s.Try("timer-long-timeout", () =>
        {
            foreach (var timer in m.Timers)
            {
                if (Reflect.Get(timer, "TimeoutInMinutes") is not int minutes
                    || minutes <= s.Option("timer-long-timeout", "maxMinutes")) continue;
                // The wake-timer pattern: the timer's action calls Wake<Timer> to continue in a new run.
                var action = s.Flows.FirstOrDefault(f => ReferenceEquals(f.Owner, Reflect.Get(timer, "Action")));
                if (action is not null && action.Nodes.Any(n => Reflect.Get(n, "Action") is IObjectSignature called
                        && (ReferenceEquals(called.Parent, timer) || Name(called) == "Wake" + Name(timer)))) continue;
                s.Add(
                    "timer-long-timeout",
                    (IObjectSignature)timer,
                    $"{Name(timer)} has a timeout of {minutes} minutes (limit {s.Option("timer-long-timeout", "maxMinutes")}).");
            }
        });
        s.Try("rest-no-auth", () =>
        {
            foreach (var api in m.Integrations.OfType<IRestService>().Where(a => ReferenceEquals(a.GetESpace(), m)))
                if (api.Authentication == Authentication.None) s.Add("rest-no-auth", (IObjectSignature)api);
        });
        s.Try("public-entity-writable", () =>
        {
            foreach (var entity in m.Entities.OfType<IEntity>())
                if (entity.Public && !entity.ExposeReadOnly
                    && Reflect.Get(entity, "EntityKind")?.ToString() is not ("Static" or "Client"))
                    s.Add("public-entity-writable", entity);
        });
    }

    // The module, its public contracts and their parameters, and the elements that have no public flag.
    // Well-known names (CommonNames) are skipped unless allNames = 1; attributes are read only with attributes = 1.
    static void DescriptionRules(Scope s)
    {
        s.Try("missing-description", () =>
        {
            var m = s.M;
            var allNames = s.Option("missing-description", "allNames") > 0;
            var attributes = s.Option("missing-description", "attributes") > 0;
            bool Empty(object o) => string.IsNullOrWhiteSpace(Reflect.Get(o, "Description") as string);
            bool Skipped(object p) => !allNames && CommonNames.Contains(Name(p));
            IEnumerable<IObjectSignature> Inputs(object o) => List(o, "InputParameters").OfType<IObjectSignature>();
            IEnumerable<IObjectSignature> Outputs(object o) => List(o, "OutputParameters").OfType<IObjectSignature>();
            void Parameters(IObjectSignature owner, IEnumerable<IObjectSignature> parameters)
            {
                foreach (var p in parameters)
                    if (!Skipped(p) && Empty(p))
                        s.Add("missing-description", p, $"Parameter {Name(p)} of {Name(owner)} has no description.");
            }
            if (string.IsNullOrWhiteSpace(Reflect.Get(m, "Description") as string))
                s.Hits.Add(new("missing-description", s.Module, "", $"Module {s.Module} has no description."));
            foreach (var e in ModuleReferences.Elements(m).Where(e => Reflect.Get(e, "Public") is true).Distinct())
            {
                var elementKind = Architecture.ElementKind(e);
                if (elementKind is not ("Entity" or "StaticEntity" or "Structure" or "ServerAction" or "ServiceAction"
                    or "ClientAction" or "Block" or "Screen" or "Image" or "Role" or "Theme")) continue;
                if (Empty(e)) s.Add("missing-description", e, $"{elementKind} {Name(e)} has no description.");
                if (elementKind.EndsWith("Action", StringComparison.Ordinal))
                    Parameters(e, Inputs(e).Concat(Outputs(e)));
                else if (elementKind is "Block" or "Screen") Parameters(e, Inputs(e));
                else if (attributes && elementKind is "Entity" or "StaticEntity" or "Structure")
                    foreach (var a in List(e, "Attributes").OfType<IObjectSignature>())
                        if (!Skipped(a) && Empty(a))
                            s.Add("missing-description", a, $"Attribute {Name(a)} of {Name(e)} has no description.");
            }
            foreach (var process in m.Processes.OfType<IObjectSignature>().Where(x => Reflect.Get(x, "Public") is true))
            {
                if (Empty(process))
                    s.Add("missing-description", process, $"Process {Name(process)} has no description.");
                Parameters(process, Inputs(process).Concat(Outputs(process)));
            }
            // Timers, site properties and session variables have no Public flag in the model: all of them are checked.
            foreach (var timer in m.Timers.OfType<IObjectSignature>().Where(Empty))
                s.Add(
                    "missing-description",
                    timer,
                    $"Timer {Name(timer)} has no description (timers have no public flag).");
            foreach (var property in m.SiteProperties.OfType<IObjectSignature>().Where(Empty))
                s.Add(
                    "missing-description",
                    property,
                    $"SiteProperty {Name(property)} has no description (site properties have no public flag).");
            foreach (var variable in List(m, "SessionVariables").OfType<IObjectSignature>().Where(Empty))
                s.Add(
                    "missing-description",
                    variable,
                    $"SessionVariable {Name(variable)} has no description (session variables have no public flag).");
        });
    }

    // Unused elements: Service Studio's own warnings.
    static void UnusedRules(Scope s)
    {
        s.Try(
            "unused-action",
            () =>
            {
                foreach (var w in Warned(s, "UnusedUserAction", "UnusedAction"))
                    s.Add("unused-action", w.Owner!, w.Detail);
            });
        s.Try(
            "unused-query",
            () => { foreach (var w in Warned(s, "UnusedScreenData")) s.Add("unused-query", w.Owner!, w.Detail); });
    }
}

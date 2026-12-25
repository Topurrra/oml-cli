using System.Globalization;
using System.Text.Json;
using OmlCli.Core.Inspection;
using OmlCli.Core.Reviews;
using OmlCli.Core.Visuals;
using OmlCli.Shared;
using OutSystems.Model;
using OutSystems.Model.Enumerations;
using OutSystems.Model.UI.Mobile;

namespace OmlCli.Core.Authoring;

partial class Builder
{
    public void Screen(ScreenSpec s, bool block) =>
        Try($"{(block ? "block" : "screen")} {s.Name}", () => CreateScreen(s, block));

    void CreateScreen(ScreenSpec s, bool block)
    {
        // A screen or block with a referenced one's name would shadow it, not change it: refuse with the same message.
        foreach (var reference in m.References)
            if (ModuleReferences.Elements(reference)
                .FirstOrDefault(e => (e is OutSystems.Model.UI.IScreenSignature || Inspect.IsBlock(e))
                    && string.Equals(Model.NameOf(e), s.Name, StringComparison.OrdinalIgnoreCase)) is { } held)
                throw ProductionRules.Consumed(held);
        if (WebUi.IsTraditional(m))
        {
            if (s.Html is not null || s.Css is not null || s.Js is not null)
                throw new ModelError("html/css/js requires a Reactive/Mobile screen or block");
            CreateWebScreen(s, block);
            return;
        }
        if (s.Preparation is not null)
            throw new ModelError(
                "preparation requires a Traditional Web module; use aggregates or lifecycle actions for Reactive/Mobile");
        var label = $"{(block ? "block" : "screen")} {s.Name}";
        s = CompileHtmlSpec(s, label);
        s = s with
        {
            Flow = FlowFor(Flows(m, web: false), s.Name, n => IsScreenOrBlock(n, block), s.Flow, "MainFlow", label)
        };
        var flow = m.MobileFlows.FirstOrDefault(f => f.Name == s.Flow) ?? NewMobileFlow(s.Flow);
        if (flow.Nodes.FirstOrDefault(n => Model.NameOf(n) == s.Name) is { } found)
        {
            ReuseScreen(found, s, block, label);
            existing.Add(label);
            return;
        }
        object screen =
            block ? flow.CreateBlock(s.Name, services.NewKey()) : flow.CreateScreen(s.Name, services.NewKey());
        if (!Fresh(screen, s.Name, label)) return;
        created.Add(label);
        if (s.Public is { } isPublic) Set(screen, "Public", isPublic);
        // A themed screen factory may seed a layout; explicit content replaces that starter tree.
        if (s.Layout is not null || s.Widgets is not null)
            foreach (var seeded in Elements(Reflect.Get(screen, "Widgets")).OfType<IObjectSignature>().ToList())
                seeded.Delete();

        ScreenParts(screen, s, label);
    }

    ScreenSpec CompileHtmlSpec(ScreenSpec s, string label)
    {
        if (s.Html is null && s.Css is null && s.Js is null) return s;
        var compiled = HtmlUiCompiler.Compile(s.Html, s.Css, s.Js);
        var styleSheet = s.StyleSheet;
        if (compiled.Css.Length > 0)
            styleSheet = string.IsNullOrWhiteSpace(styleSheet)
                ? compiled.Css
                : styleSheet.TrimEnd() + "\n\n" + compiled.Css;

        var widgetsList = s.Widgets;
        if (compiled.Widgets.Count > 0)
        {
            widgetsList = widgetsList is null ? compiled.Widgets : [.. compiled.Widgets, .. widgetsList];
        }

        var actions = s.Actions;
        var onReady = s.OnReady;
        if (compiled.Js.Length > 0)
        {
            var jsNode = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["kind"] = "javaScript",
                ["name"] = "InitHtmlScript",
                ["javaScript"] = compiled.Js
            });
            var existingActions = actions is null ? new List<ActionSpec>() : [.. actions];
            var actionName = onReady ?? (existingActions.Any(a => a.Name == "OnReady") ? "OnReadyHtmlJs" : "OnReady");
            if (onReady is not null)
            {
                problems.Add($"{label}: both onReady ('{onReady}') and html/js script were provided; put script in that action's javaScript node");
            }
            else
            {
                existingActions.Add(new ActionSpec(
                    actionName,
                    Flow: [jsNode]));
                actions = existingActions;
                onReady = actionName;
            }
        }

        return s with
        {
            Widgets = widgetsList,
            StyleSheet = styleSheet,
            Actions = actions,
            OnReady = onReady,
            Html = null,
            Css = null,
            Js = null
        };
    }

    // The UI flow to use for a screen, block or email the spec names. Listed again without "flow" (the default flow),
    // an element that lives in another UI flow is changed there: creating it in the default flow made a second element
    // with the same name (and a new flow when there was none). With another flow named, a copy is refused.
    static string FlowFor(
        IEnumerable<(string Name, IEnumerable<object> Nodes)> flows,
        string name,
        Func<object, bool> isKind,
        string wanted, string defaultFlow, string label)
    {
        var all = flows.ToList();
        if (all.Any(f => f.Name == wanted && f.Nodes.Any(n => Model.NameOf(n) == name))) return wanted;
        var other =
            all.Where(f => f.Name != wanted && f.Nodes.Any(n => Model.NameOf(n) == name && isKind(n)))
                .Select(f => f.Name).ToList();
        if (other.Count == 0) return wanted;
        if (other.Count == 1 && wanted == defaultFlow) return other[0];
        throw new ModelError(
            $"{label} already exists in UI flow {string.Join(", ", other)}. Set \"flow\": \"{other[0]}\" to change it; "
            + $"another {label.Split(' ')[0]} named {name} in {wanted} would be a copy.");
    }

    // Every element of each UI flow: its nodes (screens, blocks) and its other children (emails are not nodes).
    static IEnumerable<(string, IEnumerable<object>)> Flows(IESpace m, bool web) => web
        ? m.WebFlows.Select(
            f =>
                (
                    f.Name,
                    f.Nodes.Cast<object>().Concat(ElementPaths.Children(f))
                        .Distinct(ReferenceEqualityComparer.Instance)))
        : m.MobileFlows.Select(
            f =>
                (
                    f.Name,
                    f.Nodes.Cast<object>().Concat(ElementPaths.Children(f))
                        .Distinct(ReferenceEqualityComparer.Instance)));

    static bool IsScreenOrBlock(object n, bool block) =>
        block ? Inspect.IsBlock(n) : n is OutSystems.Model.UI.IScreenSignature;

    // The model silently renames a flow whose name is taken, for example by a referenced module's MainFlow.
    IMobileFlow NewMobileFlow(string name)
    {
        var flow = m.CreateMobileFlow(name, services.NewKey());
        if (flow.Name != name)
        {
            var given = flow.Name;
            var holder =
                NameClash.Holder(flow, name) ?? "an element oml cannot see, for example a flow of a referenced module";
            flow.Delete();
            throw new ModelError(
                $"UI flow name '{name}' is taken by {holder}; the model would name it {given}. Set \"flow\" to a free name.");
        }
        created.Add($"flow {name}");
        return flow;
    }

    // Adds the scripts the owner does not require yet; returns how many it added.
    static int RequireScripts(IESpace m, object owner, List<string>? names)
    {
        if (names is null) return 0;
        var collection =
            Reflect.Get(owner, "RequiredScripts")
            ?? throw new ModelError("RequiredScripts is unavailable on this build");
        var added = 0;
        foreach (var name in names)
        {
            var script = Refs.Find(m, name, typeof(OutSystems.Model.UI.IScriptSignature));
            if (!((System.Collections.IEnumerable)collection).Cast<object>().Contains(script))
            {
                Reflect.Call(collection, "Add", script);
                added++;
            }
        }
        return added;
    }

    void ScreenParts(object screen, ScreenSpec s, string label)
    {
        RequireScripts(m, screen, s.RequiredScripts);
        if (s.StyleSheet is not null)
            Queue(label, m, screen, "StyleSheet", JsonSerializer.SerializeToElement(s.StyleSheet));
        if (s.Description is not null && Reflect.Property(screen, "Description", writable: true) is { } description)
            description.SetValue(screen, s.Description);
        // Reactive and Mobile start at the module's DefaultScreen; Traditional Web starts at the default Entry of a UI
        // flow, and its compiler stops ("Invalid compiler output. Condition is false") when DefaultScreen is set.
        if (s.IsDefault)
            references.Add(
                (
                    $"{label}.isDefault",
                    () =>
                    {
                        if (WebUi.IsTraditional(m)) DefaultEntry(screen, label); else Set(m, "DefaultScreen", screen);
                    }
            ));
        if (s.Access is { } access) references.Add(($"{label}.access", () => SetAccess(screen, access)));
        if (WebUi.IsTraditional(m)) { WebScreenParts(screen, s, label); return; }
        if (s.Title is { ValueKind: JsonValueKind.String } title)
            Defer(screen, ($"{label}.title", () => Reflect.Call(screen, "SetTitle", title.GetString())));
        Variables(screen, "CreateInputParameter", s.Inputs, label);
        Variables(screen, "CreateLocalVariable", s.Locals, label);
        BlockEvents(screen, s.Events, label);
        ScreenAggregates(screen, s, label);
        ScreenDataActions(screen, s, label);
        var screenActions = ScreenActions(screen, s, label);
        ScreenLifecycle(screen, s, label, screenActions);
        QueueScreenWidgets(screen, s, label, screenActions);
    }

    void ScreenAggregates(object screen, ScreenSpec s, string label)
    {
        foreach (var a in s.Aggregates ?? new())
        {
            var name = a.GetProperty("name").GetString()!;
            try
            {
                var aggregate = Reflect.Call(screen, "CreateScreenAggregate", false, name, services.NewKey())!;
                if (!Fresh(aggregate, name, label)) continue;
                Aggregate(aggregate, a, $"{label}/{name}");
                foreach (var p in a.EnumerateObject().Where(p => !QueryKeys.Contains(p.Name)))
                    Queue($"{label}/{name}", m, aggregate, p.Name, p.Value);
            }
            catch (ModelError e) { problems.Add($"{label}/{name}: {e.Message}"); }
        }
    }

    void ScreenDataActions(object screen, ScreenSpec s, string label)
    {
        foreach (var d in s.DataActions ?? new())
        {
            var action = Reflect.Call(screen, "CreateDataAction", d.Name, services.NewKey())!;
            if (!Fresh(action, d.Name, label)) continue;
            // The factory seeds an Out1 output (skill §8.1); the spec's outputs replace it.
            foreach (var seeded in ((System.Collections.IEnumerable)Reflect.Get(action, "OutputParameters")!)
                .Cast<IObjectSignature>().ToList())
                seeded.Delete();
            Body(action, d, $"{label}/{d.Name}");
            if (d.Fetch is not null) Fetch(action, d.Fetch, $"{label}/{d.Name}");
            if (d.Timeout is { } timeout) Set(action, "ServerRequestTimeout", timeout);
            if (d.OnAfterFetch is not null) AfterFetch(action, d.OnAfterFetch, $"{label}/{d.Name}");
        }
    }

    // The screen's action table by name, with the spec's own actions built and added.
    Dictionary<string, object> ScreenActions(object screen, ScreenSpec s, string label)
    {
        var screenActions = Elements(Reflect.Get(screen, "ScreenActions")).ToDictionary(a => Model.NameOf(a)!, a => a);
        foreach (var a in s.Actions ?? new())
        {
            var action = Reflect.Call(screen, "CreateScreenAction", a.Name, services.NewKey())!;
            if (!Fresh(action, a.Name, label)) continue;
            screenActions[a.Name] = action;
            Body(action, a, $"{label}/{a.Name}");
        }
        return screenActions;
    }

    void ScreenLifecycle(object screen, ScreenSpec s, string label, Dictionary<string, object> screenActions)
    {
        foreach (var (evt, handler) in new[]
        {
            ("OnInitialize", s.OnInitialize),
            ("OnReady", s.OnReady),
            ("OnRender", s.OnRender),
            ("OnDestroy", s.OnDestroy),
            ("OnParametersChanged", s.OnParametersChanged)
        })
            if (handler is not null)
                references.Add(($"{label}.{evt}", () =>
                {
                    if (evt == "OnParametersChanged" && !Inspect.IsBlock(screen))
                        throw new ModelError("onParametersChanged is only for blocks");
                    var lifecycle = Reflect.Get(screen, evt) ?? throw new ModelError($"no {evt} on this build");
                    var target =
                        screenActions.GetValueOrDefault(handler)
                        ?? throw new ModelError($"no screen action '{handler}'");
                    Reflect.Property(lifecycle, "Destination", writable: true)!.SetValue(lifecycle, target);
                }
                ));
    }

    void QueueScreenWidgets(object screen, ScreenSpec s, string label, Dictionary<string, object> screenActions)
    {
        widgets.Add(($"{label}.widgets", () =>
        {
            if (s.Layout is null)
            {
                if (s.Placeholders is { Count: > 0 } || s.Title is { ValueKind: JsonValueKind.Array })
                    throw new ModelError("placeholder content requires a layout block");
                foreach (var w in s.Widgets ?? new()) Widget(screen, w, label, screenActions);
                return;
            }
            var content =
                new Dictionary<string, List<JsonElement>>(s.Placeholders ?? new(), StringComparer.OrdinalIgnoreCase);
            if (s.Widgets is not null) content.TryAdd("MainContent", s.Widgets);
            if (s.Title is { ValueKind: JsonValueKind.Array } items)
                content.TryAdd("Title", items.EnumerateArray().ToList());
            // layoutArgs: the layout block's inputs (expressions), as args on any block instance.
            var instance = new Dictionary<string, object?>
            {
                ["type"] = "BlockInstance",
                ["sourceBlock"] = s.Layout,
                ["placeholders"] = content
            };
            if (s.LayoutArgs is { Count: > 0 }) instance["args"] = s.LayoutArgs;
            Widget(screen, JsonSerializer.SerializeToElement(instance), label, screenActions);
        }
        ));
    }

    static ServiceStudio.PluginAPI.Descriptors.CustomObjectDescriptor? Descriptor(string type) =>
        ServiceStudio.PluginAPI.PluginProvider.Implementations.FirstOrDefault(d =>
        d.GetType().Name.Equals(type + "Descriptor", StringComparison.OrdinalIgnoreCase)
        && d.GetType().Assembly == typeof(ServiceStudio.Plugin.NRWidgets.IExpression).Assembly);

    // A new widget's Margin Left is "Adaptive": the app then adds ThemeGrid_MarginGutter (a 20 px left margin) to each
    // inline widget after another, which breaks gap-based layouts. No margin unless the spec sets marginLeft.
    static void NoMarginLeft(object widget, JsonElement? w)
    {
        if (w is { } spec && spec.TryGetProperty("marginLeft", out _)) return;
        if (Reflect.Property(widget, "MarginLeft", writable: true) is { PropertyType: var marginType } margin
            && marginType == typeof(string) && margin.GetValue(widget) as string == "Adaptive")
            try { margin.SetValue(widget, null); }
            catch (System.Reflection.TargetInvocationException) { }   // the widget kind refuses a null margin: it keeps Adaptive
    }

    static Type? BuiltinWidget(string type) =>
        Reflect.Types(typeof(OutSystems.Model.UI.Mobile.Widgets.IIfWidget).Assembly).FirstOrDefault(t =>
            t.IsInterface && t.Namespace == "OutSystems.Model.UI.Mobile.Widgets"
            && (t.Name.Equals($"I{type}Widget", StringComparison.OrdinalIgnoreCase)
                || t.Name.Equals($"IMobile{type}Widget", StringComparison.OrdinalIgnoreCase)));

    // Null, with the problem recorded, when the model refuses the widget.
    object? CreateReactiveWidget(object parent, JsonElement w, string type, string? name, string where)
    {
        try
        {
            // Built-in widgets (If, Text, BlockInstance) come from the typed factory; Reactive plugin widgets from
            // their descriptor (skill §11.2), whose factory takes no name or key.
            if (BuiltinWidget(type) is { } builtin)
                return Reflect.CallGeneric(parent, "CreateWidget", builtin, name, services.NewKey())!;
            var descriptor =
                Descriptor(type) ?? throw new ModelError($"unknown widget type '{type}' (see 'oml spec widget-types')");
            var widget = Reflect.Call(parent, "CreateWidget", descriptor)!;
            if (name is not null) Reflect.Property(widget, "Name", writable: true)!.SetValue(widget, name);
            // Like Service Studio's toolbox, a descriptor seeds default content (a Link gets a Text "link").
            // When the spec gives children, they replace that content instead of rendering after it.
            if (w.TryGetProperty("children", out var given) && given.ValueKind == JsonValueKind.Array)
                foreach (var seeded in Elements(Reflect.Get(Content(widget), "Widgets")).OfType<IObjectSignature>()
                    .ToList())
                    seeded.Delete();
            return widget;
        }
        catch (ModelError e) { problems.Add($"{where}: {e.Message}"); return null; }
    }

}

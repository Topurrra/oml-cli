using System.Globalization;
using System.Text.Json;
using OmlCli.Core.Checks;
using OmlCli.Core.Inspection;
using OmlCli.Core.Reviews;
using OmlCli.Core.Specs;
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
        if (WebUi.IsTraditional(m)) { CreateWebScreen(s, block); return; }
        if (s.Preparation is not null)
            throw new ModelError(
                "preparation requires a Traditional Web module; use aggregates or lifecycle actions for Reactive/Mobile");
        var label = $"{(block ? "block" : "screen")} {s.Name}";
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

    void ScreenParts(object screen, ScreenSpec s, string label)
    {
        OmlCli.Core.Specs.Content.RequireScripts(m, screen, s.RequiredScripts);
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
                    }));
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

    object? Widget(object parent, JsonElement w, string label, Dictionary<string, object> screenActions)
    {
        if (WebUi.IsTraditional(m)) return WebWidget(parent, w, label, screenActions);
        var type = w.GetProperty("type").GetString()!;
        var name = w.TryGetProperty("name", out var nm) ? nm.GetString() : null;
        var where = $"{label}/{name ?? type}";
        if (CreateReactiveWidget(parent, w, type, name, where) is not { } widget) return null;

        if (name is not null && !Fresh(widget, name, where)) return null;
        ReactiveChecks(type, w, where);
        NoMarginLeft(widget, w);
        if (w.TryGetProperty("args", out var args))
            Defer(widget, ($"{where}.args", () => Arguments(
                w.TryGetProperty("onClick", out var click) && click.ValueKind == JsonValueKind.String
                    ? Reflect.Get(widget, "OnClick") ?? throw new ModelError("widget has no OnClick event")
                        : widget, args)));
        // Setting SourceBlock materializes PlaceholdersContent; do it before filling any content.
        if (w.TryGetProperty("sourceBlock", out var sourceBlock))
            Queue(where, m, widget, "sourceBlock", sourceBlock, referencesDone: true);
        if (w.TryGetProperty("placeholders", out var content))
            foreach (var area in content.EnumerateObject())
            {
                var slots = Reflect.Get(widget, "PlaceholdersContent") as System.Collections.IEnumerable;
                var slot = slots?.Cast<object>().FirstOrDefault(x => Reflect.Get(x, "Placeholder") is { } p
                    && string.Equals(Model.NameOf(p), area.Name, StringComparison.OrdinalIgnoreCase));
                if (slot is null)
                {
                    problems.Add($"{where}: unknown placeholder '{area.Name}' in block '{sourceBlock}'");
                    continue;
                }
                foreach (var child in area.Value.EnumerateArray()) Widget(slot, child, label, screenActions);
            }
        if (widget is OutSystems.Model.UI.Mobile.Widgets.IMobileBlockInstanceWidget)
            Try($"{where}.events", () => BlockInstanceEvents(widget, w, where, screenActions));
        else if (w.TryGetProperty("events", out var jsEvents))
            Try($"{where}.events", () => WidgetEvents(widget, jsEvents, where, screenActions));
        foreach (var p in w.EnumerateObject()
            .Where(p => p.Name is not ("type" or "name" or "args" or "sourceBlock" or "placeholders" or "events")))
            WidgetProperty(widget, p, label, where, screenActions);
        // Binding the variable renames a TextArea after it (TextArea_<variable>): the name the spec gives comes back
        // after every expression queued so far, as Max Length does.
        if (name is not null)
            Defer(widget, ($"{where}.name", () => Defer(widget, ($"{where}.name", () =>
            {
                if (Model.NameOf(widget) != name)
                    Reflect.Property(widget, "Name", writable: true)?.SetValue(widget, name);
            }
            ))));
        return widget;
    }

    void WidgetProperty(
        object widget, JsonProperty p, string label, string where, Dictionary<string, object> screenActions)
    {
        if (p.Value.ValueKind == JsonValueKind.Array)
        {
            // "children" go into the widget, or its first placeholder for plugin widgets (skill §11.1);
            // any other array names a content area (trueBranch, row, headerRow, ...).
            var container = p.Name == "children" ? Content(widget) : Reflect.Get(widget, p.Name);
            if (container is null) { problems.Add($"{where}: no content area '{p.Name}' on this build"); return; }
            foreach (var child in p.Value.EnumerateArray()) Widget(container, child, label, screenActions);
        }
        // An event names a screen action, or a screen to navigate to (with "args" on the widget).
        else if (p.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase)
            && p.Value.ValueKind == JsonValueKind.String)
            Try($"{where}.{p.Name}", () =>
            {
                var handler = screenActions.GetValueOrDefault(p.Value.GetString()!)
                    ?? Refs.Destination(m, p.Value.GetString()!);
                Event(widget, p.Name, handler);
                // A built-in event that gives its handler a value: the handler's input of that name gets it (OnSort:
                // ClickedColumn).
                if (EventValues.TryGetValue(p.Name, out var given) && Reflect.Get(widget, p.Name) is { } builtin
                    && Elements(Reflect.Get(handler, "InputParameters")).Select(x => Model.NameOf(x))
                        .Intersect(given, StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } bound)
                    Defer(
                        widget,
                        (
                            $"{where}.{p.Name}.args",
                            () =>
                                Arguments(
                                    builtin, JsonSerializer.SerializeToElement(bound.ToDictionary(b => b!, b => b!)))));
            });
        // Object form: { "destination": "<Screen or screen action>", "args": { ... } } ("action" is the same key).
        else if (p.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase)
            && p.Value.ValueKind == JsonValueKind.Object)
            Try($"{where}.{p.Name}", () =>
            {
                var evt = Reflect.Get(widget, p.Name) ?? throw new ModelError($"no event '{p.Name}'");
                var target =
                    (p.Value.TryGetProperty("destination", out var d) ? d : p.Value.TryGetProperty("action", out var a)
                    ? a : default).GetString()
                    ?? throw new ModelError(
                        $"{p.Name} needs \"destination\" (a screen or screen action) or \"action\"");
                var destination =
                    screenActions.GetValueOrDefault(target) ?? Refs.Find(m, target, typeof(IObjectSignature));
                Reflect.Property(evt, "Destination", writable: true)!.SetValue(evt, destination);
                if (p.Value.TryGetProperty("args", out var eventArgs))
                    Defer(widget, ($"{where}.{p.Name}.args", () => Arguments(evt, eventArgs)));
            });
        // HTML attributes (Service Studio's Attributes list): { "aria-label": "\"Close\"", "style": "\"width:\" + Value
        // + \"%\"" }. Reactive drops CSS custom properties (--x) from style; ReactiveChecks warns.
        else if (p.Name.Equals("attributes", StringComparison.OrdinalIgnoreCase)
            && p.Value.ValueKind == JsonValueKind.Object)
            Try($"{where}.attributes", () => Attributes(widget, p.Value, where));
        else if (p.Name.Equals("targetWidget", StringComparison.OrdinalIgnoreCase)
            && p.Value.ValueKind == JsonValueKind.String)
            Defer(widget, ($"{where}.targetWidget", () => TargetWidget(widget, p.Value.GetString()!)));
        // Binding the variable (an expression, set late) gives an input the attribute's length: Max Length is set after
        // every expression queued so far, the binding included, whatever the order of the keys.
        else if (p.Name.Equals("maxLength", StringComparison.OrdinalIgnoreCase))
        {
            var (key, value) = (p.Name, p.Value.Clone());
            Defer(
                widget,
                (
                    $"{where}.{key}",
                    () =>
                        Defer(
                            widget,
                            ($"{where}.{key}", () => Queue(where, m, widget, key, value, referencesDone: true)))));
        }
        else
            Queue(where, m, widget, p.Name, p.Value, referencesDone: true);
    }

    // Reactive settings the model stores but the app ignores or renders differently: refused, or warned, with the fix.
    void ReactiveChecks(string type, JsonElement w, string where)
    {
        bool Has(string key) => w.EnumerateObject().Any(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (type.Equals("Expression", StringComparison.OrdinalIgnoreCase) && Has("visible"))
            Warnings.Add(
                $"{where}: Reactive ignores Visible on an Expression (the app shows the text anyway). Put the Expression in a Container with \"visible\", or hide it with a style class");
        if (type.Equals("BlockInstance", StringComparison.OrdinalIgnoreCase) && Has("visible"))
            throw new ModelError("a BlockInstance has no Visible. Put it in a Container with \"visible\"");
        // HTML Element tags the platform refuses at validation ("not a valid HTML tag"): say what to use instead.
        if (type.Equals("AdvancedHtml", StringComparison.OrdinalIgnoreCase) && w.TryGetProperty("tag", out var tagValue)
            && tagValue.ValueKind == JsonValueKind.String
            && tagValue.GetString()!.Trim('"', ' ').ToLowerInvariant() is var tag)
        {
            if (tag is "svg" or "path" or "circle" or "rect" or "line" or "polyline" or "polygon" or "g" or "use"
                or "symbol")
                throw new ModelError(
                    $"an HTML Element cannot be '{tag}' (the platform refuses SVG tags). Draw icons with CSS: a span with mask-image: url(\"data:image/svg+xml,...\") and background: currentColor, or use an Icon widget");
            if (tag is "dialog")
                throw new ModelError(
                    "an HTML Element cannot be 'dialog'. Use a div with the popover attribute (\"attributes\": { \"popover\": \"\\\"auto\\\"\" }) and a Button with popovertarget = <Panel>.Id, or a Popup widget");
        }
        // A Button or Link without children keeps the platform's default text ("Button", "link") in the app.
        if (type is "Button" or "Link"
            && !(w.TryGetProperty("children", out var kids) && kids.ValueKind == JsonValueKind.Array))
            Warnings.Add(
                $"{where}: a {type} without \"children\" shows the default text \"{(type == "Button" ? "Button" : "link")}\" in the app. Give it children: a Text, or an empty Expression for an icon-only or dot button ([{{ \"type\": \"Expression\", \"value\": \"\\\"\\\"\" }}])");
        // Reactive drops CSS custom properties (--name: value) from a style attribute; plain properties (width:) stay.
        if (w.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
            foreach (var a in attrs.EnumerateObject())
                if (a.Name.Equals("style", StringComparison.OrdinalIgnoreCase)
                    && a.Value.ValueKind == JsonValueKind.String
                    && System.Text.RegularExpressions.Regex.IsMatch(a.Value.GetString()!, @"(^|[;""\s])--[A-Za-z]"))
                    Warnings.Add(
                        $"{where}: Reactive drops CSS custom properties (--name) from the style attribute, so the app never gets them. Put the declarations in a data- attribute and set them from a Script with element.style.setProperty, or use plain properties (width, height) in style");
    }

    // Ajax Refresh (Traditional Web screen actions): the widget or block instance it refreshes, by name, in the screen
    // or block that owns the action, found after every widget exists.
    static void AjaxTarget(object node, string name)
    {
        var owner =
            Ancestors((IObjectSignature)node)
                .FirstOrDefault(o => o is OutSystems.Model.UI.IScreenSignature or OutSystems.Model.UI.IBlockSignature)
            ?? throw new ModelError("ajaxRefresh runs in a Traditional Web screen or block action");
        var property =
            Reflect.Property(node, "WidgetOrWebBlock", writable: true)
            ?? throw new ModelError("Ajax Refresh has no settable widget on this build");
        var hits =
            ProductionRules.Walk(owner).Where(o => o is OutSystems.Model.UI.IWidgetSignature && Model.NameOf(o) == name)
                .ToList();
        if (hits.Count == 0)
        {
            // The widgets it can refresh: the named ones of the screen or block that Ajax Refresh takes (its property's
            // type).
            var valid =
                ProductionRules.Walk(owner)
                    .Where(o => o is OutSystems.Model.UI.IWidgetSignature && property.PropertyType.IsInstanceOfType(o))
                .Select(Model.NameOf).Where(n => !string.IsNullOrEmpty(n)).Distinct().Order(StringComparer.Ordinal)
                    .ToList();
            throw new ModelError($"widget: no widget named '{name}' in {Model.NameOf(owner)}; "
                + (valid.Count == 0 ? "give the widget (a Container, a Table Records, a block instance, ...) a name"
                    : $"the named widgets it can refresh are {string.Join(", ", valid)}"));
        }
        if (hits.Count > 1) throw new ModelError($"widget: several widgets named '{name}'");
        try { property.SetValue(node, hits[0]); }
        catch (Exception e) when (e is ArgumentException or InvalidCastException
            or System.Reflection.TargetInvocationException)
        {
            throw new ModelError(
                $"widget: '{name}' is {ElementPaths.Kind(hits[0])}, which Ajax Refresh cannot refresh");
        }
    }

    // A Label's target widget, by name: a widget of the same screen, block or email, found after every widget exists.
    // An empty name clears the target.
    static void TargetWidget(object widget, string name)
    {
        var property =
            Reflect.Property(widget, "TargetWidget", writable: true)
            ?? throw new ModelError("this widget has no target widget (only a Label has one)");
        if (name.Length == 0) { property.SetValue(widget, null); return; }
        var owner =
            Ancestors((IObjectSignature)widget)
                .FirstOrDefault(
                    o =>
                        o is OutSystems.Model.UI.IScreenSignature or OutSystems.Model.UI.IBlockSignature
                        or OutSystems.Model.UI.IEmail)
            ?? throw new ModelError("the widget is not inside a screen, block or email");
        var hits =
            ProductionRules.Walk(owner)
                .Where(
                    o =>
                        o is OutSystems.Model.UI.IWidgetSignature && !ReferenceEquals(o, widget)
                        && Model.NameOf(o) == name).ToList();
        if (hits.Count != 1)
            throw new ModelError(
                hits.Count == 0 ? $"targetWidget: no widget named '{name}' in {Model.NameOf(owner)}"
                    : $"targetWidget: several widgets named '{name}'");
        if (!property.PropertyType.IsInstanceOfType(hits[0]))
            throw new ModelError(
                $"targetWidget: '{name}' is {ElementPaths.Kind(hits[0])}, which a Label cannot target; name an input widget");
        property.SetValue(widget, hits[0]);
    }

    // Widget HTML attributes. The name is set now; the value is an expression, set with the other expressions.
    void Attributes(object widget, JsonElement attributes, string where)
    {
        var existing = Describe.List(widget, "ExtendedProperties").ToList();
        foreach (var a in attributes.EnumerateObject())
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(a.Name, @"^[a-zA-Z_:][-a-zA-Z0-9_:.]*$"))
                throw new ModelError($"attribute name '{a.Name}' is not a valid HTML attribute name");
            if (a.Value.ValueKind != JsonValueKind.String)
                throw new ModelError(
                    $"attribute '{a.Name}': the value is an expression in a string, for example \"\\\"Close\\\"\"");
            var property =
                existing.FirstOrDefault(
                    x =>
                        string.Equals(
                            Reflect.Get(x, "Property") as string, a.Name, StringComparison.OrdinalIgnoreCase));
            // "" (no expression) takes the attribute out.
            if (a.Value.GetString() == "")
            {
                if (property is not null) { Reflect.Call(property, "Delete"); existing.Remove(property); }
                continue;
            }
            if (property is null)
            {
                if (!Reflect.Has(widget, "CreateExtendedProperty"))
                    throw new ModelError(ElementPaths.Kind(widget).Contains("BlockInstance", StringComparison.Ordinal)
                        ? $"a block instance takes no HTML attributes ('{a.Name}'): only the inputs its block declares. Wrap it in a Container that has the attribute, or add an input to the block"
                        : $"this {ElementPaths.Kind(widget)} has no HTML attributes on this build ('{a.Name}')");
                property =
                    Reflect.Call(widget, "CreateExtendedProperty")
                    ?? throw new ModelError("this widget has no attributes on this build");
                if (Reflect.Property(property, "Property", writable: true) is { } name) name.SetValue(property, a.Name);
                else Reflect.Call(property, "SetProperty", a.Name);
                existing.Add(property);
            }
            var value = a.Value.GetString()!;
            var target = property;
            Defer(widget, ($"{where}.attributes.{a.Name}", () => Reflect.Call(target, "SetValue", value)));
        }
    }

    static object Content(object widget) =>
        Reflect.Get(widget, "Placeholders") is System.Collections.IEnumerable placeholders
        && placeholders.Cast<object>().FirstOrDefault() is { } first ? first : widget;

    // Prefer the typed event; retain the descriptor fallback for builds that expose only a handler setter.
    // The widget's Events list (Service Studio: Events, in the widget's properties): JavaScript events such as onblur,
    // onkeyup or onmouseover, each with a screen action as its handler. { "events": { "onblur": "Check", "onkeyup": {
    // "action": "Count", "args": { ... } } } }. An event already on the widget gets the new handler, so the same spec
    // applied again changes nothing.
    void WidgetEvents(object widget, JsonElement events, string where, Dictionary<string, object> screenActions)
    {
        if (events.ValueKind != JsonValueKind.Object)
            throw new ModelError("events must be an object: { \"onblur\": \"<screen action>\" }");
        if (!Reflect.Has(widget, "CreateEvent"))
            throw new ModelError("this widget has no Events list on this build (block events go on a BlockInstance)");
        foreach (var e in events.EnumerateObject()) Try($"{where}.events.{e.Name}", () =>
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(e.Name, "^on[a-z]+$"))
                throw new ModelError(
                    $"'{e.Name}' is not a JavaScript event name (onclick, onblur, onkeyup, onmouseover, ...); a block event such as OnSelect goes in events of a BlockInstance");
            var (actionName, args) = e.Value.ValueKind switch
            {
                JsonValueKind.String => (e.Value.GetString()!, (JsonElement?)null),
                JsonValueKind.Object when e.Value.TryGetProperty("action", out var a)
                    && a.ValueKind == JsonValueKind.String
                    => (a.GetString()!, e.Value.TryGetProperty("args", out var given) ? given : (JsonElement?)null),
                _ => throw new ModelError(
                    "a handler is a screen action name, or { \"action\": \"<screen action>\", \"args\": { ... } }"),
            };
            var action = screenActions.GetValueOrDefault(actionName)
                ?? throw new ModelError(
                    $"no screen action '{actionName}' in this screen or block; the handler must be one of its client actions");
            var evt =
                Elements(Reflect.Get(widget, "Events"))
                    .FirstOrDefault(
                        x =>
                            string.Equals(
                                Reflect.Get(x, "Event") as string, e.Name, StringComparison.OrdinalIgnoreCase))
                ?? Reflect.Call(widget, "CreateEvent") ?? throw new ModelError("the widget did not create an event");
            Reflect.Property(evt, "Event", writable: true)!.SetValue(evt, e.Name);
            Reflect.Property(evt, "Handler", writable: true)!.SetValue(evt, action);
            if (args is { ValueKind: JsonValueKind.Object } given2)
                Defer(widget, ($"{where}.events.{e.Name}.args", () => Arguments(evt, given2)));
        });
    }

    static readonly Dictionary<string, string[]> EventValues = new(StringComparer.OrdinalIgnoreCase)
    {
        ["onSort"] = ["ClickedColumn"]
    };

    static void Event(object widget, string evt, object handler)
    {
        if (Reflect.Get(widget, evt) is { } builtin
            && Reflect.Property(builtin, "Destination", writable: true) is { } destination)
        {
            destination.SetValue(builtin, handler);
            return;
        }
        var descriptor = Reflect.Get(widget, "CustomWidgetDescriptor");
        var setter = descriptor?.GetType().GetMethods().FirstOrDefault(x =>
            x.Name.Equals($"Set{evt}Handler", StringComparison.OrdinalIgnoreCase) && x.GetParameters().Length == 2);
        if (setter is null) throw new ModelError($"no {evt} handler setter on this build");
        try { setter.Invoke(descriptor, new[] { widget, handler }); }
        catch (Exception e) when (e is ArgumentException or System.Reflection.TargetInvocationException)
        {
            throw new ModelError($"{evt}: {(e.InnerException ?? e).Message}");
        }
    }
}

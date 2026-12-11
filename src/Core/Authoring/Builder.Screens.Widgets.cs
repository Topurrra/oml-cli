using System.Text.Json;
using OmlCli.Core.Checks;
using OmlCli.Core.Inspection;
using OmlCli.Core.Models;
using OmlCli.Core.Specs;
using OmlCli.Shared;
using OutSystems.Model;

namespace OmlCli.Core.Authoring;

partial class Builder
{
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

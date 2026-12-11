using System.Text.Json.Nodes;
using OmlCli.Core.Authoring;
using OmlCli.Core.Inspection;
using OmlCli.Core.Reviews;
using OutSystems.Model;
using OutSystems.Model.UI;

namespace OmlCli.Core.Specs;

static partial class Export
{
    sealed partial class Reader
    {
        JsonArray Widgets(IObjectSignature root, string rootPath)
        {
            var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var list = new JsonArray();
            foreach (var w in Describe.List(root, "Widgets").OfType<IObjectSignature>())
            {
                // The element's widget list also holds each widget's inner content holder ("content"): not a widget of
                // its own.
                if (ElementPaths.Kind(w) == "CustomPlaceholderWidget" && w.Parent is not null
                    && !ReferenceEquals(w.Parent, root)) continue;
                if (!visited.Add(w)) continue;
                var path = rootPath + "/" + Seg(w, root);
                if (w is IWidgetSignature) list.Add(Widget(w, path, visited));
                else Collect(w, path, list, visited, [], new JsonObject(), new Dictionary<string, JsonArray>());
            }
            return list;
        }

        // The widgets under `parent` (not itself) go into `into`, through the parts that only hold widgets; an area of
        // the widget being read (an If branch, a table row, a placeholder) puts what it holds under that area's key.
        void Collect(IObjectSignature parent, string parentPath, JsonArray into, HashSet<object> visited,
            List<(object area, string key, string? placeholder)> areas,
                JsonObject placeholders,
                Dictionary<string, JsonArray> buckets)
        {
            foreach (var c in Unreadable.Try(
                () => "children of " + Unreadable.Where(parent),
                () => ElementPaths.Children(parent).Where(x => x is not IExpression).ToArray(),
                []))
            {
                if (!visited.Add(c)) continue;
                var path = parentPath + "/" + Seg(c, parent);
                var area = areas.FirstOrDefault(a => ReferenceEquals(a.area, c));
                if (area.area is not null)
                {
                    JsonArray target;
                    if (area.key == "placeholders") placeholders[area.placeholder ?? "?"] = target = new JsonArray();
                    else target = buckets[area.key];
                    Collect(c, path, target, visited, areas, placeholders, buckets);
                }
                else if (c is IWidgetSignature) into.Add(Widget(c, path, visited));
                else Collect(c, path, into, visited, areas, placeholders, buckets);
            }
        }

        JsonObject Widget(IObjectSignature w, string path, HashSet<object> visited)
        {
            var kind = ElementPaths.Kind(w);
            var o = new JsonObject { ["kind"] = kind, ["type"] = WidgetType(w) };
            if (Model.NameOf(w) is { Length: > 0 } name) o["name"] = name;
            o["path"] = path;
            void Note(string why) => Notes.Add($"{path}: {why}");

            var props = new JsonObject();
            var attrs = new JsonObject();
            var events = new JsonObject();
            object? click = null;
            foreach (var f in Unreadable.Try(
                () => "widget " + Unreadable.Where(w), () => Describe.WidgetFacts(w), new List<Describe.WidgetFact>()))
            {
                if (f.Group == "attr") attrs[f.Key] = f.Value;
                else if (f.Group == "event")
                    events[f.Key] = f.Source is { } handler && ArgsOf(handler, Note) is { Count: > 0 } handlerArgs
                        ? (JsonNode?)new JsonObject
                        {
                            ["action"] = f.Value,
                            ["args"] = handlerArgs
                        } : JsonValue.Create(f.Value);
                else if (f.Group == "prop" && Lower(f.Key) is { Length: > 0 } key && !props.ContainsKey(key))
                {
                    props[key] = f.Value;
                    if (f.Key == "onClick") click = f.Source;
                }
            }
            // The arguments of a block instance, or of the screen its On Click goes to.
            var args = ArgsOf(w, Note);
            if (click is not null)
                foreach (var (key, value) in ArgsOf(click, Note))
                    if (!args.ContainsKey(key)) args[key] = value?.DeepClone();
            if (click is not null && Reflect.Get(click, "Destination") is IScreenSignature screen)
                props["destination"] = RefName(screen);
            // Every other readable property, read generically (method, label, line count, ...).
            foreach (var (key, value) in GenericProps(w))
                if (System.Text.RegularExpressions.Regex.IsMatch(key, "^[A-Za-z]+$") && !FactSources.Contains(key)
                    && !props.ContainsKey(Lower(key))) props[Lower(key)] = value;
            if (click is not null && !props.ContainsKey("method"))
                foreach (var (key, value) in GenericProps(click))
                    if (key.Contains("Method", StringComparison.Ordinal)) { props["method"] = value; break; }
            if (click is not null && WebUi.IsTraditional(m) && !props.ContainsKey("method"))
                Note("the method of its On Click (Submit, Ajax Submit or Navigate) could not be read");
            // A Traditional block instance's On Notify: the action that runs when the block calls Notify (Reactive: a
            // block event).
            if (!events.ContainsKey("Notify") && Reflect.Property(w, "OnNotify") is not null
                && Reflect.Get(w, "OnNotify") is { } onNotify
                && Reflect.Get(onNotify, "Destination") is IObjectSignature notifyTarget)
                events["Notify"] = ArgsOf(onNotify, Note) is { Count: > 0 } notifyArgs
                    ? new JsonObject
                    {
                        ["action"] = Describe.Name(notifyTarget),
                        ["args"] = notifyArgs
                    } : JsonValue.Create(Describe.Name(notifyTarget));
            if (props.Count > 0) o["props"] = props;
            if (attrs.Count > 0) o["attrs"] = attrs;
            if (args.Count > 0) o["args"] = args;
            if (events.Count > 0) o["events"] = events;
            if (Reflect.Get(w, "SourceBlock") is { } block) o["sourceBlock"] = RefName(block);

            // Content: an If's branches, a table's header and row, a block instance's placeholders, else children.
            var areas = new List<(object area, string key, string? placeholder)>();
            void Area(object? area, string key, string? placeholder = null)
            {
                if (area is not null) areas.Add((area, key, placeholder));
            }
            Area(Reflect.Get(w, "TrueBranch"), "true");
            Area(Reflect.Get(w, "FalseBranch"), "false");
            if (kind.Contains("Table", StringComparison.Ordinal))
            {
                Area(Reflect.Get(w, "HeaderRow"), "header");
                Area(Reflect.Get(w, "DataRow") ?? Reflect.Get(w, "Row"), "row");
            }
            foreach (var slot in Describe.List(w, "PlaceholdersContent"))
                Area(slot, "placeholders", Describe.Name(Reflect.Get(slot, "Placeholder")));
            var children = new JsonArray();
            var placeholders = new JsonObject();
            var buckets = new Dictionary<string, JsonArray>
            {
                ["true"] = new(),
                ["false"] = new(),
                ["header"] = new(),
                ["row"] = new()
            };
            Collect(w, path, children, visited, areas, placeholders, buckets);
            if (children.Count > 0) o["children"] = children;
            foreach (var (key, bucket) in buckets) if (bucket.Count > 0) o[key] = bucket;
            if (placeholders.Count > 0) o["placeholders"] = placeholders;
            if (kind.Contains("If", StringComparison.Ordinal) && !areas.Any(a => a.key is "true" or "false")
                && children.Count > 0)
                Note("its True and False branches could not be told apart: the widgets of both are under children");
            if (kind.EndsWith("TableRecords", StringComparison.Ordinal) && !areas.Any(a => a.key is "header" or "row")
                && children.Count > 0)
                Note("its header and row could not be told apart: the widgets of both are under children");
            return o;
        }

        // The spec's widget type for this widget: a Reactive descriptor's name, else its model interface without the
        // Web or Mobile prefix and the Widget suffix (WebBlockInstanceWidget -> BlockInstance).
        static string WidgetType(IObjectSignature w)
        {
            var kind = ElementPaths.Kind(w);
            if (kind != w.GetType().Name) return kind;
            var type = ReviewModel.Kind(w);
            if (type.EndsWith("Widget", StringComparison.Ordinal) && type.Length > 6) type = type[..^6];
            foreach (var prefix in new[] { "Web", "Mobile" })
                if (type.StartsWith(prefix, StringComparison.Ordinal) && type.Length > prefix.Length)
                    return type[prefix.Length..];
            return type is "Web" or "Mobile" ? kind : type;   // an interface named only by its prefix: the kind names the widget (Image)
        }
    }
}

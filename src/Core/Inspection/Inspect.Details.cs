using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Core.Authoring;
using OmlCli.Core.Models;
using OmlCli.Core.Specs;
using OutSystems.Model;
using OutSystems.Model.UI;

namespace OmlCli.Core.Inspection;

static partial class Inspect
{
    // inputs stays a list of names; inputDescriptions maps a name to its description and is there only when one exists.
    static Dictionary<string, object?> ScreenRow(string flow, IObjectSignature s, History.View h)
    {
        var inputs = Describe.List(s, "InputParameters").ToArray();
        var row = new Dictionary<string, object?>
        {
            ["flow"] = flow,
            ["name"] = Model.NameOf(s),
            ["public"] = Reflect.Get(s, "Public") as bool?,
            ["inputs"] = inputs.Select(Model.NameOf).ToArray(),
            ["roles"] = Roles(s),
            ["anonymousAccess"] = Reflect.Get(s, "AnonymousAccess") as bool?,
        };
        var texts = new JsonObject();
        foreach (var i in inputs)
            if (ShortDescription(Reflect.Get(i, "Description") as string) is { } d && Model.NameOf(i) is { } n)
                texts[n] = d;
        if (texts.Count > 0) row["inputDescriptions"] = texts;
        // A block's events (a Reactive block's OnX, the Notify event oml migrate makes): an instance in another module
        // handles them.
        if (IsBlock(s)
            && Describe.List(s, "Events").Select(Model.NameOf).OfType<string>().Order(StringComparer.Ordinal)
                .ToArray() is { Length: > 0 } events) row["events"] = events;
        row["lastModifiedBy"] = h.By(s); row["lastModifiedDate"] = h.On(s);
        return row;
    }

    // A script's JavaScript or a theme's style sheet longer than this many characters (about 2,000 tokens) is not
    // printed by inspect: a library script is megabytes and would fill an agent's context with text it did not ask for.
    // Shorter ones stay inline, so an ordinary module's output does not change. The body moves, it is not cut: the
    // entry keeps its size, a SHA-256 of its UTF-8 bytes and the command (describe --js / --css) that returns all of
    // it, byte for byte.
    internal const int BodyLimit = 8192;

    static void MoveLargeBodies(JsonObject result, string? file)
    {
        if (result["content"] is not JsonObject content) return;
        var module = file is null ? "<module.oml>" : Q(file);
        void Move(string section, string key, string flag, string unit)
        {
            if (content[section] is not JsonArray items) return;
            foreach (var item in items.OfType<JsonObject>())
            {
                if (item[key] is not JsonValue v || !v.TryGetValue<string>(out var body) || body.Length <= BodyLimit
                    || item["name"]?.GetValue<string>() is not { } name) continue;
                var rebuilt = new JsonObject();
                foreach (var (k, value) in item)
                {
                    if (k != key) { rebuilt[k] = value?.DeepClone(); continue; }
                    rebuilt[key + "Chars"] = body.Length;
                    rebuilt[key + "Sha256"] =
                        Convert.ToHexString(
                            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body)))
                                .ToLowerInvariant();
                    rebuilt[key + "Command"] = $"oml describe {module} {Q(name)} {flag}";
                }
                item.Clear();
                foreach (var (k, value) in rebuilt.ToArray()) { rebuilt.Remove(k); item[k] = value; }
            }
        }
        Move("scripts", "javaScript", "--js", "JavaScript");
        Move("themes", "styleSheet", "--css", "style sheet");
    }

    static string Q(string s) => s.Contains(' ') ? "\"" + s + "\"" : s;

    public static object Filter(
        IESpace m, bool own, string? only, bool history = false, string? changedSince = null, string? file = null)
    {
        var since = changedSince is null ? null : History.ParseSince(changedSince);
        using var unreadable = new Unreadable();
        // The sections asked for are worked out first, so that Module builds only those (a name that is not a section
        // fails before the module is read).
        HashSet<string>? keep = null;
        var contentParts = new HashSet<string>(StringComparer.Ordinal);
        var wholeContent = false;
        if (only is not null)
        {
            var groups = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["actions"] = ["serverActions", "serviceActions", "clientActions"],
                ["rest"] = ["restClients", "restServices"],
                ["static"] = ["staticEntities"],
                // The output keys also work as filters, so the key a person reads is the key they can ask for.
                ["serverActions"] = ["serverActions"],
                ["serviceActions"] = ["serviceActions"],
                ["clientActions"] = ["clientActions"],
                ["restClients"] = ["restClients"],
                ["restServices"] = ["restServices"],
                ["staticEntities"] = ["staticEntities"],
            };
            keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in only.Split(',', StringSplitOptions.TrimEntries))
            {
                if (groups.TryGetValue(key, out var sections)) keep.UnionWith(sections);
                else if (Plain.Contains(key, StringComparer.OrdinalIgnoreCase)) keep.Add(key);
                else if (key.Equals("content", StringComparison.OrdinalIgnoreCase))
                {
                    keep.Add("content");
                    wholeContent = true;
                }
                else if (ContentKeys.FirstOrDefault(c => c.Equals(key, StringComparison.OrdinalIgnoreCase)) is { } part)
                {
                    keep.Add("content");
                    contentParts.Add(part);
                }
                else
                    throw new CliError(
                        $"Unknown inspect section '{key}'. Valid --only names: {string.Join(", ", SectionNames)}. Flow details are not in inspect: use oml flow <module.oml> <element>.",
                        2);
            }
            if (since is not null && keep.All(k => k.Equals("references", StringComparison.OrdinalIgnoreCase)))
                throw new CliError(
                    "--changed-since cannot list references: they have no change date. Name other sections with --only.",
                    2);
        }
        // Sections the output drops anyway are not built: a date filter has no settings, content, landing screen,
        // references or other content; --own has no references.
        var build = new HashSet<string>(keep is null ? ModuleKeys : keep, StringComparer.OrdinalIgnoreCase);
        if (since is not null) build.ExceptWith(["module", "content", "defaultScreen", "references", "otherContent"]);
        if (own) build.Remove("references");
        var result = JsonSerializer.SerializeToNode(Module(m, new History.View(history, since), build))!.AsObject();
        // A section that was not built is null in the object; it is not in the output (one that was built and is null
        // stays).
        foreach (var key in ModuleKeys) if (!build.Contains(key)) result.Remove(key);
        // Only Traditional Web modules have session variables. An empty list is left out, so --pretty output of the
        // other modules stays as it was.
        if (result["sessionVariables"] is JsonArray { Count: 0 }) result.Remove("sessionVariables");
        // A date filter lists changed elements only: module settings, content and references have no change date.
        if (since is not null)
            foreach (var key in new[] { "module", "content", "defaultScreen", "references", "otherContent" })
                result.Remove(key);
        // The change fields are null when not asked for, and --pretty would print them.
        if (!history)
            foreach (var row in result.Select(p => p.Value).OfType<JsonArray>().SelectMany(a => a.OfType<JsonObject>()))
            { row.Remove("lastModifiedBy"); row.Remove("lastModifiedDate"); }
        if (keep is not null)
            foreach (var key in result.Select(p => p.Key).ToArray())
                if (!keep.Contains(key)) result.Remove(key);
        // Only parts of content were named (not content itself): content holds just those.
        if (keep is not null && !wholeContent && contentParts.Count > 0 && result["content"] is JsonObject whole)
            foreach (var key in whole.Select(p => p.Key).ToArray())
                if (!contentParts.Contains(key)) whole.Remove(key);
        if (since is not null) result["changedSince"] = since;
        if (own) result.Remove("references");
        MoveLargeBodies(result, file);
        // Only the entries of the sections still in the output.
        if (unreadable.Items(result.ContainsKey) is { } items)
            result["unreadable"] = JsonSerializer.SerializeToNode(items);
        return result;
    }

    // How much of a tree is printed: all of it, or the levels below the element that --depth asks for. A part whose
    // children are not printed because of --depth says how many it has (`more`).
    sealed class TreeLimit(int depth) { public readonly int Depth = depth; }

    // The object tree under the shallowest element with this name: concrete type, name, and expression text.
    public static object Tree(IESpace m, string name, int depth = int.MaxValue)
    {
        try
        {
            var root = ElementPaths.Resolve(m, name);
            using var unreadable = new Unreadable();
            var limit = new TreeLimit(depth);
            var tree =
                JsonSerializer.SerializeToNode(
                    Unreadable.Try(
                        name,
                        () => Node(root, 0, name, limit),
                        new { kind = Describe.Shown(root), name = Model.NameOf(root), path = name }))!.AsObject();
            if (unreadable.Items() is { } items) tree["unreadable"] = JsonSerializer.SerializeToNode(items);
            return tree;
        }
        catch (ModelError e) { throw new CliError(e.Message, 2); }
    }

    // The parts to print under o, or null (and a count) when --depth stops here.
    static (object[]? children, int? more) TreeChildren(IObjectSignature o, int depth, string path, TreeLimit limit)
    {
        var all =
            Unreadable.Try(
                "children of " + path,
                () => ElementPaths.Children(o).Where(c => c is not IExpression { Text.Length: 0 }).ToArray(),
                []);
        if (all.Length == 0) return ([], null);
        if (depth >= limit.Depth) return (null, all.Length);
        return (all.Select(c => Unreadable.Try(path + "/" + (Model.NameOf(c) ?? ElementPaths.Kind(c)),
                () => Node(c, depth + 1, path + "/" + ElementPaths.Segment(c, o), limit), null)).OfType<object>()
                    .ToArray(), null);
    }

    static string? TreeName(object o) => Model.NameOf(o) ?? Reflect.Get(o, "DisplayName") as string;

    // A switch condition's connector is its Link child.
    static string? ConnectorName(object o, string property)
    {
        if (o is OutSystems.Model.Processes.IProcessConnector)
            property = property == "SourceNode" ? "Source" : "Target";
        var connector =
            o is OutSystems.Model.Logic.Nodes.ISwitchCondition && Reflect.Get(o, "Link") is { } link ? link : o;
        return Reflect.Get(connector, property) is IObjectSignature node
            ? TreeName(node) ?? (node.Parent is { } parent ? ElementPaths.Segment(node, parent) : null) : null;
    }

    // A grouped aggregate with a group filter holds a source whose Source getter throws (it casts its GroupBy parent
    // to a source). Tree only reads references for display, so such a getter shows no ref instead of ending the
    // command.
    static object? Ref(object o, string property)
    {
        try { return Reflect.Property(o, property)?.GetValue(o); }
        catch (System.Reflection.TargetInvocationException e) when (e.InnerException is InvalidCastException
            || Reflect.ProxyLacks(o, e))
        { return null; }
        catch (System.Reflection.TargetInvocationException e)
        {
            Unreadable.Add(() => Unreadable.Where(o) + " property " + property, e);
            return null;
        }
    }

    static object Node(IObjectSignature o, int depth, string path, TreeLimit limit)
    {
        var (children, more) = TreeChildren(o, depth, path, limit);
        return new
        {
            // The model type of a UI flow, screen or block is its interface (MobileScreen), not the runtime class
            // (WebScreen).
            type = Describe.Shown(o) != ElementPaths.Kind(o) ? o.GetInterface().Name[1..].Replace("Signature", "")
                : o.GetType().Name,
            kind = Describe.Shown(o),
            name = Model.NameOf(o),
            folder = Reflect.Get(o, "Folder") is { } folder ? Model.NameOf(folder) : null,
            requiredScripts = Content.Items(o, "RequiredScripts").Select(Model.NameOf).ToArray(),
            path,
            horizontalPosition = o is IFlowNode positioned ? (int?)positioned.HorizontalPosition : null,
            verticalPosition = o is IFlowNode positionedY ? (int?)positionedY.VerticalPosition : null,
            widgetOrder = Reflect.Get(o, "Widgets") is System.Collections.IEnumerable widgets
                ? widgets.Cast<object>().Select(w => Model.NameOf(w) ?? ElementPaths.Kind(w)).ToArray() : null,
            roles = Reflect.Get(o, "Roles") is System.Collections.IEnumerable roles
                ? roles.Cast<object>().Select(Model.NameOf).Order(StringComparer.Ordinal).ToArray() : null,
            text = o is IExpression e ? e.Text : Reflect.Get(o, "Text") as string,
            targetWidget = Ref(o, "TargetWidget") is { } labelled ? Model.NameOf(labelled) : null, // a Label's input
            // What an execute node, event handler, lifecycle event, refresh or argument points at.
            @ref = RefProperties
                .Select(p => Ref(o, p))
                .Where(v => v is not null).Select(v => Model.NameOf(v!)).FirstOrDefault()
                    ?? (FieldMappings.Is(o) ? FieldMappings.Field(o)
                    : null), // a field mapping points at its target field
            source = ConnectorName(o, "SourceNode"),
            target = ConnectorName(o, "TargetNode"),
            left = Reflect.Get(o, "LeftSource") is { } left ? Model.NameOf(left) : null,
            right = Reflect.Get(o, "RightSource") is { } right ? Model.NameOf(right) : null,
            joinType = Reflect.Get(o, "JoinType")?.ToString(),
            function = Reflect.Get(o, "AggregationType")?.ToString(),
            // Built child by child (TreeChildren), so that a child that cannot be read is left out (and listed) instead
            // of ending the command.
            children,
            more,
        };
    }

    // Who may open a screen: Anonymous, Registered and/or custom roles.
    static string?[] Roles(object screen) => Reflect.Get(screen, "Roles") is System.Collections.IEnumerable roles
        ? roles.Cast<object>().Select(Model.NameOf).Order(StringComparer.Ordinal).ToArray() : Array.Empty<string?>(); // the model gives them in no fixed order

    // Object counts by concrete type: tells you whether a job is 20 objects or 1,000 before you start it.
    // own: leave out the references (the producers' elements a module brings in), so the counts are the module's own.
    public static object Census(IESpace m, bool own = false)
    {
        var counts = new Dictionary<string, int>();
        using var unreadable = new Unreadable();
        var stack = new Stack<IObjectSignature>(((IObjectSignature)m).Children);
        while (stack.Count > 0)
        {
            var o = stack.Pop();
            if (own && o is IReference) continue;
            var t = o.GetType().Name;
            counts[t] = counts.GetValueOrDefault(t) + 1;
            foreach (var c in Unreadable.Try(
                () => "children of " + Unreadable.Where(o), () => o.Children.ToArray(), [])) stack.Push(c);
        }
        var census =
            JsonSerializer.SerializeToNode(
                new
                {
                    total = counts.Values.Sum(),
                    byType = counts.OrderByDescending(kv => kv.Value)
                    .ThenBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary()
                })!.AsObject();
        if (unreadable.Items() is { } items) census["unreadable"] = JsonSerializer.SerializeToNode(items); // absent, not null, also with --pretty
        return census;
    }
}

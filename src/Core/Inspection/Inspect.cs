using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Core.Authoring;
using OmlCli.Core.Reviews;
using OmlCli.Core.Specs;
using OutSystems.Model;
using OutSystems.Model.Applications;
using OutSystems.Model.Logic;
using OutSystems.Model.Types;
using OutSystems.Model.UI;

namespace OmlCli.Core.Inspection;

static class Inspect
{
    // The sections --only reads: the plain ones, then the groups and the output keys that also work as filters.
    static readonly string[] Plain =
        [
            "entities",
            "structures",
            "screens",
            "blocks",
            "references",
            "timers",
            "roles",
            "processes",
            "siteProperties",
            "sessionVariables",
            "exceptions",
            "uiFlows",
            "otherContent"];
    // The parts of the content section; each also works as an --only filter and then returns just that part under
    // content.
    internal static readonly string[] ContentKeys =
        ["images", "scripts", "resources", "themes", "locales", "translations", "folders"];
    internal static readonly string[] SectionNames =
        [
            .. Plain,
            "actions",
            "rest",
            "static",
            "serverActions",
            "serviceActions",
            "clientActions",
            "restClients",
            "restServices",
            "staticEntities",
            "content",
            .. ContentKeys];

    // only: the output keys to build (null: all). A section that is not asked for is neither walked nor serialized.
    // Every section key of the module's output (name and kind are always there).
    static readonly string[] ModuleKeys =
        [
            "module",
            "content",
            "defaultScreen",
            "entities",
            "staticEntities",
            "structures",
            "serverActions",
            "serviceActions",
            "clientActions",
            "restClients",
            "restServices",
            "screens",
            "blocks",
            "timers",
            "processes",
            "sessionVariables",
            "roles",
            "siteProperties",
            "exceptions",
            "uiFlows",
            "references",
            "otherContent"];

    static readonly string[] SystemRoles = ["AnonymousRole", "RegisteredRole"];
    static readonly string[] RefProperties =
        [
            "SourceBlock",
            "Action",
            "Handler",
            "Destination",
            "Exception",
            "DataSource",
            "Source",
            "Parameter",
            "Email",
            "OnExceptionHandler",
            "GlobalExceptionHandler",
            "Image"];

    public static object Module(IESpace m, History.View h, HashSet<string>? only = null)
    {
        bool want(string key) => only is null || only.Contains(key);
        object Attr(IAttributeSignature a) => new
        {
            name = a.Name,
            type = Model.Describe(m, a.DataType),
            length = a.Length,
            decimals = a.Decimals,
            mandatory = a.IsMandatory,
        };
        object Params(IActionSignature a) => new
        {
            name = Model.NameOf(a),
            @public = Reflect.Get(a, "Public") as bool?,
            function = Reflect.Get(a, "IsFunction") is true || Reflect.Get(a, "Function") is true ? true : (bool?)null,   // only when it is one
            inputs = a.InputParameters.Select(Param),
            outputs = a.OutputParameters.Select(Param),
            lastModifiedBy = h.By(a),
            lastModifiedDate = h.On(a),
        };
        // A parameter entry; the description is there only when it is not empty.
        JsonObject Param(IParameterSignature p)
        {
            var o = new JsonObject { ["name"] = p.Name, ["type"] = Model.Describe(m, p.DataType) };
            if (ShortDescription(Reflect.Get(p, "Description") as string) is { } d) o["description"] = d;
            return o;
        }

        return new
        {
            name = ((IModule)m).Name,
            module = !want("module") ? null : One("module", () => ModuleSettings.Inspect(m)),
            kind = m.Kind.ToString(),
            ui = WebUi.UiType(m),
            content = !want("content") ? null : One("content", () => Content.Inspect(m)),
            defaultScreen = !want("defaultScreen") ? null
                : One("defaultScreen", () => m.DefaultScreen is { } landing ? Model.NameOf(landing) : null),
            // The spec's entity keys for its special attributes, when set (identifier only when it is not Id): a
            // dropdown's options read them.
            entities = !want("entities") ? null : Rows("entities", h.Keep(m.Entities), e => new
            {
                name = e.Name,
                @public = e.Public,
                attributes = e.Attributes.Select(Attr),
                identifier = e.IdentifierAttribute?.Name is { } id && id != "Id" ? id : null,
                labelAttribute = e.LabelAttribute?.Name,
                orderByAttribute = e.OrderByAttribute?.Name,
                isActiveAttribute = e.IsActiveAttribute?.Name,
                lastModifiedBy = h.By(e),
                lastModifiedDate = h.On(e)
            }),
            staticEntities = !want("staticEntities") ? null
                : Rows(
                    "staticEntities",
                    h.Keep(m.Entities).Where(e => Reflect.Get(e, "EntityKind")?.ToString() == "Static")
                .Cast<OutSystems.Model.Data.IStaticEntity>(), e => new
                {
                    name = e.Name,
                    @public = e.Public,
                    // The model gives the records (and a record's values) in no fixed order, another on each load:
                    // records by identifier, values in the entity's attribute order, so the same module always prints
                    // the same JSON.
                    records = e.Records.OrderBy(r => r.Identifier, StringComparer.Ordinal).Select(r => new
                    {
                        identifier = r.Identifier,
                        values = r.AttributeValues.OrderBy(
                            v => e.Attributes.TakeWhile(a => a.Name != v.Attribute.Name).Count())
                            .ToDictionary(v => v.Attribute.Name, v => v.Value?.Text)
                    }),
                    lastModifiedBy = h.By(e),
                    lastModifiedDate = h.On(e)
                }),
            structures = !want("structures") ? null
                : Rows(
                    "structures",
                    h.Keep(m.Structures),
                    s =>
                        new { name = s.Name, @public = s.Public, attributes = s.Attributes.Select(
                            Attr), lastModifiedBy = h.By(s), lastModifiedDate = h.On(s) }),
            serverActions = !want("serverActions") ? null : Rows("serverActions", h.Keep(m.ServerActions), Params),
            serviceActions = !want("serviceActions") ? null : Rows("serviceActions", h.Keep(m.ServiceActions), Params),
            clientActions = !want("clientActions") ? null : Rows("clientActions", h.Keep(m.ClientActions), Params),
            restClients = !want("restClients") ? null
                : One("restClients", () => RestModel.Inspect(m, service: false, h)),
            restServices = !want("restServices") ? null
                : One("restServices", () => RestModel.Inspect(m, service: true, h)),
            screens = !want("screens") ? null
                : Rows(
                    "screens",
                    Screens(m).Where(s => !IsBlock(s.screen) && h.Pass(s.screen)),
                    s => ScreenRow(s.flow, s.screen, h),
                    s => s.screen),
            blocks = !want("blocks") ? null
                : Rows(
                    "blocks",
                    Screens(m).Where(s => IsBlock(s.screen) && h.Pass(s.screen)),
                    s => ScreenRow(s.flow, s.screen, h),
                    s => s.screen),
            timers = !want("timers") ? null : Rows("timers", h.Keep(m.Timers), t => new
            {
                name = Model.NameOf(t),
                action = t.Action is { } a ? Model.NameOf(a) : null,
                schedule = t.Schedule,
                timeout = t.TimeoutInMinutes,
                priority = t.Priority.ToString(),
                description = t.Description,
                lastModifiedBy = h.By(t),
                lastModifiedDate = h.On(t)
            }),
            processes = !want("processes") ? null : Rows("processes", h.Keep(m.Processes), p => new
            {
                name = Model.NameOf(p),
                launchOn = Reflect.Get(p.LaunchOn, "Entity") is { } e ? Model.NameOf(e) : null,
                inputs = p.InputParameters.Select(Param),
                nodes = ElementPaths.Ordered(p.Nodes.OfType<IObjectSignature>())
                    .Select(n => new { name = Model.NameOf(n), kind = ElementPaths.Kind(n) }),
                lastModifiedBy = h.By(p),
                lastModifiedDate = h.On(p)
            }),
            sessionVariables = !want("sessionVariables") ? null
                : Rows("sessionVariables", h.Keep(Describe.List(m, "SessionVariables")), v => new
            {
                name = Model.NameOf(v),
                type = Model.Describe(m, Reflect.Get(v, "DataType") as ITypeSignature),
                @default = (Reflect.Get(v, "DefaultValue") as IExpression)?.Text,
                lastModifiedBy = h.By(v),
                lastModifiedDate = h.On(v)
            }, v => v),
            roles = !want("roles") ? null : Rows("roles", h.Keep(m.Roles), r => new
            {
                name = Model.NameOf(r),
                @public = Reflect.Get(r, "Public") as bool?,
                description = r.Description,
                persistent = r.IsPersistent,
                actions = new[]
                {
                    r.CheckRoleAction,
                    r.GrantRoleAction,
                    r.RevokeRoleAction
                }.Where(a => a is not null).Select(a => Model.NameOf(a!)),
                lastModifiedBy = h.By(r),
                lastModifiedDate = h.On(r)
            }),
            siteProperties = !want("siteProperties") ? null : Rows("siteProperties", h.Keep(m.SiteProperties), p => new
            {
                name = p.Name,
                type = Model.Describe(m, p.DataType),
                @default = p.DefaultValue?.Text,
                multiTenant = p.IsMultiTenant.ToString(),
                description = p.Description,
                lastModifiedBy = h.By(p),
                lastModifiedDate = h.On(p)
            }),
            exceptions = !want("exceptions") ? null
                : Rows(
                    "exceptions",
                    h.Keep(m.UserExceptions),
                    e =>
                        new { name = e.Name, @public = Reflect.Get(e, "Public") as bool?, lastModifiedBy = h.By(
                            e), lastModifiedDate = h.On(e) }),
            // Each UI flow and its OnException action (a property of the flow, not a node), so a migration knows which
            // flows handle exceptions.
            uiFlows = !want("uiFlows") ? null
                : Rows(
                    "uiFlows",
                    m.WebFlows.Cast<object>().Concat(m.MobileFlows),
                    f =>
                        new { name = Model.NameOf(f), onException = Reflect.Get(f, "OnExceptionHandler") is { } x
                        ? Model.NameOf(x) : null }),
            references = !want("references") ? null : Rows("references", m.References, r => new
            {
                module = r.Name,
                entities = ByName(r.Entities).Select(e => e.Name),
                structures = ByName(r.Structures).Select(s => s.Name),
                serverActions = ByName(r.ServerActions).Select(a => Model.NameOf(a)),
                clientActions = ByName(r.ClientActions).Select(a => Model.NameOf(a)),
                serviceActions = ByName(r.ServiceActions).Select(a => Model.NameOf(a)),
                elements = ByName(ModuleReferences.Elements(r))
                    .Select(e => new { name = Model.NameOf(e), kind = e.GetInterface().Name }),
            }),
            otherContent = !want("otherContent") ? null : One("otherContent", () => OtherContent(m)),
        };
    }

    // Every element of the module, and every element directly in a UI flow, that no other section lists (consumed SOAP,
    // Traditional emails, a UI flow's exception action, ...). Found by walking the module's own children, its
    // integrations and its flows' nodes, never from a list of kinds. Unnamed parts (platform objects) are left out.
    static object[] OtherContent(IESpace m)
    {
        var listed = new HashSet<object>(ReferenceEqualityComparer.Instance);
        // Each collection is read on its own: one that throws is skipped and listed in unreadable, the others are still
        // marked.
        void Mark(string what, Func<IEnumerable<object>> items)
        {
            foreach (var item in Unreadable.Try("otherContent " + what, () => items().ToArray(), Array.Empty<object>()))
                listed.Add(item);
        }
        Mark("entities", () => m.Entities);
        Mark("structures", () => m.Structures);
        Mark("serverActions", () => m.ServerActions);
        Mark("serviceActions", () => m.ServiceActions); Mark("clientActions", () => m.ClientActions);
        Mark("restClients", () => RestModel.Integrations(m, false));
        Mark("restServices", () => RestModel.Integrations(m, true));
        Mark("screens", () => Screens(m).Select(s => (object)s.screen));
        Mark("timers", () => m.Timers);
        Mark("processes", () => m.Processes);
        Mark("sessionVariables", () => Describe.List(m, "SessionVariables"));
        Mark("roles", () => m.Roles); Mark("siteProperties", () => m.SiteProperties);
        Mark("exceptions", () => m.UserExceptions);
        Mark("references", () => m.References);
        Mark("textResources", () => m.TextResources);
        Mark("folders", () => m.Folders);
        foreach (var key in new[]
        {
            "Images",
            "Scripts",
            "Resources",
            "MobileThemes",
            "WebThemes",
            "Locales",
            "MobileFlows",
            "WebFlows"
        })
            Mark(key, () => Content.Items(m, key));
        // The built-in exceptions and roles are part of every module.
        foreach (var key in Refs.SystemExceptions.Concat(SystemRoles))
            if (Reflect.Get(m, key) is { } builtIn) listed.Add(builtIn);
        var candidates = new List<IObjectSignature>();
        void Gather(string what, Func<IEnumerable<IObjectSignature>> read) =>
            candidates.AddRange(
                Unreadable.Try("otherContent " + what, () => read().ToArray(), Array.Empty<IObjectSignature>()));
        Gather("children", () => ElementPaths.Children(m));
        Gather("integrations", () => m.Integrations.OfType<IObjectSignature>());
        Gather("mobile flow nodes", () => m.MobileFlows.SelectMany(f => f.Nodes).OfType<IObjectSignature>());
        Gather("web flow nodes", () => m.WebFlows.SelectMany(f => f.Nodes).OfType<IObjectSignature>());
        // A UI flow's exception action is a property of the flow, not one of its nodes.
        Gather("flow exception actions", () => m.MobileFlows.Cast<object>().Concat(m.WebFlows)
            .Select(f => Reflect.Get(f, "OnExceptionHandler")).OfType<IObjectSignature>());
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        return candidates
            .Where(o => o is not IReference && o is not IExpression && !listed.Contains(o) && seen.Add(o))
            .Select(o => Unreadable.Try<(string kind, string name)?>(() => "otherContent " + Unreadable.Where(o),
                () => Model.NameOf(o) is { } name ? (ReviewModel.Kind(o), name) : null, null))
            .Where(x => x.HasValue).Select(x => x.GetValueOrDefault())
            .OrderBy(x => x.kind, StringComparer.Ordinal).ThenBy(x => x.name, StringComparer.Ordinal)
            .Select(x => (object)new { kind = x.kind, name = x.name }).ToArray();
    }

    // Each row is read on its own (serialized here, not later): a row that cannot be read is left out and listed in
    // unreadable. Rows are sorted by name: the model's lists come in another order on each load of the same module.
    static JsonNode?[] Rows<T>(
        string section, IEnumerable<T> items, Func<T, object> row, Func<T, object>? element = null)
    {
        using var _ = Unreadable.In(section);
        return Unreadable.Try(section, () => ByName(items, element).ToArray(), [])
            .Select(
                (x, i) =>
                    Unreadable.Try(
                        () => $"{section}[{i}] {Model.NameOf((element ?? (y => y!))(x)) ?? "?"}",
                        () => Labelled(section, JsonSerializer.SerializeToNode(row(x)), (element ?? (y => y!))(x)),
                        null))
            .Where(n => n is not null).ToArray();
    }

    // A kind is printed only where the section name does not already say it (a static entity listed under entities).
    static bool Implied(string section, string kind)
    {
        var one = section.EndsWith("ies", StringComparison.Ordinal) ? section[..^3] + "y" : section.TrimEnd('s');
        return section == "entities" ? kind == "ServerEntity" : kind.EndsWith(one, StringComparison.OrdinalIgnoreCase);
    }

    // The kind and the description (when there is one) of each row, so two elements that share a name can be told
    // apart before a spec names one. A description is returned whole (on one line).
    static JsonNode? Labelled(string section, JsonNode? row, object element)
    {
        if (row is not JsonObject o || element is not IObjectSignature) return row;
        var result = new JsonObject();
        foreach (var (key, value) in o)
        {
            if (key == "name")
            {
                result["name"] = value?.DeepClone();
                if (Describe.Kind(element) is var kind && !Implied(section, kind)) result["kind"] = kind;
            }
            else if (key != "description" && key != "kind") result[key] = value?.DeepClone();
        }
        if (ShortDescription(
            o["description"]?.GetValue<string>() ?? Reflect.Get(element, "Description") as string) is { } description)
                result["description"] = description;
        return result;
    }

    // One line, whole; null when empty.
    internal static string? ShortDescription(string? text)
    {
        var description = System.Text.RegularExpressions.Regex.Replace(text ?? "", @"\s*[\r\n]+\s*", " ").Trim();
        return description.Length == 0 ? null : description;
    }

    static JsonNode? One(string section, Func<object?> read)
    {
        using var _ = Unreadable.In(section);
        return Unreadable.Try(section, () => JsonSerializer.SerializeToNode(read()), null);
    }

    // By name (ignoring case, then exact), then by GlobalKey, so a list is the same on every load of the module.
    internal static IEnumerable<T> ByName<T>(IEnumerable<T> items, Func<T, object>? element = null)
    {
        element ??= x => x!;
        return items.Select(x => (x, e: element(x)))
            .Select(
                p => (p.x, name: Model.NameOf(p.e) ?? "", key: (p.e as IObjectSignature)?.GlobalKey.ToString() ?? ""))
            .OrderBy(p => p.name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.name, StringComparer.Ordinal)
                .ThenBy(p => p.key, StringComparer.Ordinal)
            .Select(p => p.x);
    }

    internal static bool IsBlock(object o) =>
        o.GetType().GetInterfaces()
            .Any(i => i.Name is "IBlockSignature" or "IMobileBlockSignature" or "IWebBlockSignature");

    internal static IEnumerable<(string flow, IObjectSignature screen)> Screens(IESpace m) =>
        m.MobileFlows.SelectMany(
            f => f.Nodes.Where(s => s is IScreenSignature || IsBlock(s)).Select(s => (f.Name, (IObjectSignature)s)))
        .Concat(
            m.WebFlows.SelectMany(
                f =>
                    f.Nodes.Where(s => s is IScreenSignature || IsBlock(s))
                        .Select(s => (f.Name, (IObjectSignature)s))));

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
            || Reflect.ProxyLacks(o, e)) { return null; }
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
                new { total = counts.Values.Sum(), byType = counts.OrderByDescending(kv => kv.Value)
                    .ThenBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary() })!.AsObject();
        if (unreadable.Items() is { } items) census["unreadable"] = JsonSerializer.SerializeToNode(items); // absent, not null, also with --pretty
        return census;
    }
}

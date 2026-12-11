using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Core.Authoring;
using OmlCli.Core.Commands;
using OmlCli.Core.Inspection;
using OmlCli.Core.Packaging;
using OmlCli.Core.Specs;
using OmlCli.Shared;
using OmlCli.Shared.Terminal;
using OutSystems.Model;
using OutSystems.Model.Applications;
using OutSystems.Model.Types;
using OutSystems.Model.UI;

namespace OmlCli.Core.Checks;

// Reading one module or extension into the snapshot and the edges the architecture rules work on.
static partial class Architecture
{
    static readonly string[] SizeCounts =
        ["entities", "staticEntities", "serverActions", "serviceActions", "clientActions", "screens"];

    static Snapshot ReadExtension(
        OutSystems.Model.Extensions.IExtension extension,
        string application,
        IReadOnlyDictionary<string, string> overrides)
    {
        var module = (IModule)extension;
        var layer = Layer(module.Name, "Extension", 0, 0, 0, overrides);
        var exports = extension.Entities.Select(e => new Element("Entity", e.Name))
            .Concat(extension.Actions.Select(a => new Element("ServerAction", a.Name)))
            .Concat(extension.Structures.Select(s => new Element("Structure", s.Name))).ToArray();
        var descriptions =
            extension.Actions.Select(a => a.Description)
                .Concat(extension.Entities.Select(e => Reflect.Get(e, "Description") as string))
            .Concat(extension.Structures.Select(s => Reflect.Get(s, "Description") as string));
        return new(Obj(new
        {
            name = module.Name,
            application,
            external = false,
            kind = "Extension",
            layer = layer.layer,
            layerReason = layer.reason,
            description = module.Description ?? "",
            counts = new
            {
                entities = extension.Entities.Count(),
                staticEntities = 0,
                structures = extension.Structures.Count(),
                serverActions = extension.Actions.Count(),
                serviceActions = 0,
                clientActions = 0,
                screens = 0,
                blocks = 0,
                restExposed = 0,
                restConsumed = 0,
                timers = 0,
                processes = 0,
                siteProperties = 0,
                roles = 0
            },
            @public = new
            {
                entities = extension.Entities.Select(e => e.Name).ToArray(),
                actions = extension.Actions.Select(a => a.Name).ToArray(),
                blocks = Array.Empty<string>(),
                structures = extension.Structures.Select(s => s.Name).ToArray(),
                staticEntities = Array.Empty<string>()
            },
            entities = extension.Entities.Select(
                e =>
                    new
                    {
                        name = e.Name,
                        @public = true,
                        attributes = e.Attributes.Count(
                        ),
                        references = Array.Empty<string>()
                    }).ToArray(),
            screens = Array.Empty<string>(),
            restExposed = Array.Empty<object>(),
            restConsumed = Array.Empty<object>(),
            timers = Array.Empty<string>(),
            processes = Array.Empty<string>()
        }), exports, descriptions.Count(string.IsNullOrWhiteSpace));
    }

    internal static Snapshot ReadModule(IESpace m, string application, IReadOnlyDictionary<string, string> overrides)
    {
        var name = Name(m);
        var rawKind = m.Kind.ToString();
        var kind = rawKind.Contains("Library", StringComparison.OrdinalIgnoreCase) ? "Library" : rawKind switch
        {
            "CrossDevice" => "Reactive",
            "Mobile" => "Mobile",
            "WebResponsive" or "Web" => "Traditional Web",
            "Service" => "Service",
            _ => "Unknown"
        };
        var nodes =
            m.MobileFlows.SelectMany(f => f.Nodes).Cast<IObjectSignature>().Concat(m.WebFlows.SelectMany(f => f.Nodes))
                .Distinct().ToArray();
        var screens = nodes.Where(s => s is IScreenSignature && !Inspect.IsBlock(s)).ToArray();
        var blocks = nodes.Where(Inspect.IsBlock).ToArray();
        bool Static(object e) => Reflect.Get(e, "EntityKind")?.ToString() == "Static";
        var entities = m.Entities.Where(e => !Static(e)).ToArray();
        var statics = m.Entities.Where(e => Static(e)).ToArray();
        var exports = ModuleReferences.Elements(m).Where(e => Reflect.Get(e, "Public") is true).Distinct().ToArray();
        var publicElements = exports.Select(e => new Element(ElementKind(e), Name(e))).ToArray();
        string[] Public(params string[] kinds) =>
            publicElements.Where(e => kinds.Contains(e.kind)).Select(e => e.name)
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var restExposed =
            RestModel.Integrations(m, true).Where(i => ReferenceEquals(((IObjectSignature)i).GetESpace(), m)).ToArray();
        var restConsumed =
            RestModel.Integrations(m, false).Where(i => ReferenceEquals(((IObjectSignature)i).GetESpace(), m))
                .ToArray();
        var businessLogic =
            m.ServiceActions.Count() + m.Timers.Count() + m.Processes.Count() + restExposed.Length + restConsumed.Length
            + m.ServerActions.Count(a => ModuleReferences.Descendants(a).Any(n => n.GetType().GetInterfaces().Any(i =>
                i.Name is "IAggregateNode" or "IExecuteServerActionNode"
                    || i.Name.Equals("ISqlNode", StringComparison.OrdinalIgnoreCase))));
        var layer = Layer(name, kind, screens.Length, entities.Length, businessLogic, overrides);
        var data = Obj(new
        {
            name,
            application,
            external = false,
            kind,
            layer = layer.layer,
            layerReason = layer.reason,
            description = Reflect.Get(m, "Description") as string ?? "",
            counts = new
            {
                entities = entities.Length,
                staticEntities = statics.Length,
                structures = m.Structures.Count(),
                serverActions = m.ServerActions.Count(),
                serviceActions = m.ServiceActions.Count(),
                clientActions = m.ClientActions.Count(),
                screens = screens.Length,
                blocks = blocks.Length,
                restExposed = restExposed.Length,
                restConsumed = restConsumed.Length,
                timers = m.Timers.Count(),
                processes = m.Processes.Count(),
                siteProperties = m.SiteProperties.Count(),
                roles = m.Roles.Count()
            },
            @public = new
            {
                entities = Public("Entity"),
                actions = Public(
                "ServerAction",
                "ServiceAction",
                "ClientAction"),
                blocks = Public("Block"),
                structures = Public("Structure"),
                staticEntities = Public(
                    "StaticEntity")
            },
            // Lists by name: the model's collections (entities, integrations, timers, processes) are not in the same
            // order from one run to the next, and the same module must give the same output.
            entities = m.Entities.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.Name, StringComparer.Ordinal).Select(e => new
                {
                    name = e.Name,
                    @public = e.Public,
                    attributes = e.Attributes.Count(),
                    references = e.Attributes.Where(
                    a =>
                        !ReferenceEquals(a, e.IdentifierAttribute) && a.DataType is IIdentifierType id
                        && id.Entity is not null)
                    .Select(a => ((IIdentifierType)a.DataType).Entity!.Name).Distinct()
                        .Order(StringComparer.OrdinalIgnoreCase).ToArray()
                }).ToArray(),
            screens = screens.Select(Name).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            restExposed = restExposed.OrderBy(i => Name(i), StringComparer.Ordinal)
                .Select(i => new { name = Name(i), methods = RestModel.Actions(i).Count() }).ToArray(),
            restConsumed = restConsumed.OrderBy(i => Name(i), StringComparer.Ordinal)
                .Select(
                    i =>
                        new
                        {
                            name = Name(i),
                            methods = RestModel.Actions(i)
                            .Count(),
                            baseUrl = Reflect.Get(i, "BaseURL") as string ?? ""
                        }).ToArray(),
            timers = m.Timers.Select(Name).Order(StringComparer.Ordinal).ToArray(),
            processes = m.Processes.Select(Name).Order(StringComparer.Ordinal).ToArray()
        });
        if (IsOrchestration(name, overrides)) data["orchestration"] = true;
        return new(
            data,
            publicElements,
            exports.Count(e => string.IsNullOrWhiteSpace(Reflect.Get(e, "Description") as string)));
    }

    internal static string ElementKind(IObjectSignature e)
    {
        if (Inspect.IsBlock(e)) return "Block";
        if (e is OutSystems.Model.UI.IScreenSignature) return "Screen";
        var interfaces = e.GetType().GetInterfaces().Select(i => i.Name).ToHashSet();
        bool Has(string n) => interfaces.Contains("I" + n) || interfaces.Contains("I" + n + "Signature");
        if (Has("Entity")) return Reflect.Get(e, "EntityKind")?.ToString() == "Static" ? "StaticEntity" : "Entity";
        foreach (var kind in new[]
        {
            "ServiceAction",
            "ServerAction",
            "ClientAction",
            "Structure",
            "Theme",
            "Script",
            "Image",
            "Resource",
            "Role",
            "Process"
        })
            if (Has(kind)
                || interfaces.Any(i => i == "IMobile" + kind + "Signature" || i == "IWeb" + kind + "Signature"))
                return kind;
        return "Other";
    }

    internal static Edge[] ReadEdges(IESpace m)
    {
        // Use the shared name lookup plus the wider module inventory (themes/resources).
        // Generated entity/role helpers from Refs are not separate imported contracts.
        var refs =
            Refs.All(m).Where(r => r.owner != Name(m))
                .ToLookup(r => r.owner, r => r.element, StringComparer.OrdinalIgnoreCase);
        return m.References.Select(r =>
        {
            // Processes are read here only; apply's reference lookup does not list them.
            var topLevel = ModuleReferences.Elements(r).Concat(r.Processes).ToArray();
            var keys = topLevel.Select(e => e.GlobalKey).ToHashSet();
            var elements =
                topLevel.Concat(refs[r.Name].OfType<IObjectSignature>().Where(e => keys.Contains(e.GlobalKey)))
                    .Distinct()
                .Select(e => new Element(ElementKind(e), Name(e))).Distinct()
                    .OrderBy(e => e.kind, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(e => e.name, StringComparer.OrdinalIgnoreCase).ToArray();
            return new Edge(Name(m), r.Name, Strong(elements), elements);
        }).ToArray();
    }
}

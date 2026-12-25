#if !OML_READONLY
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using OmlCli.Core.Authoring;
using OmlCli.Core.Commands;
using OmlCli.Core.Inspection;
using OmlCli.Shared;
using OmlCli.Shared.Terminal;
using OutSystems.Model;
using OutSystems.Model.Data;
using OutSystems.Model.Logic.Aggregates;
using OutSystems.Model.Types;
using OutSystems.Model.UI;
using ServiceStudio.Plugin.RESTService;

namespace OmlCli.Core.Checks;

// `oml docs-site`: Always-Fresh Living Documentation Portal.
// Single offline dark/light HTML file containing: Overview, embedded Architecture graph & publish order,
// SVG Entity-Relationship Diagram, Screens & Role Permission Matrix, APIs & Logic catalog,
// and Operations + embedded DbAudit findings. Zero LLM tokens required.
static class DocsSite
{
    public static int Run(List<string> args)
    {
        var watch = Stopwatch.StartNew();
        var sources = new List<string>();
        var apps = new List<string>();
        string? layersPath = null, jsonPath = null;
        var html = Path.GetFullPath("docs-site.html");
        var force = false;

        for (var i = 1; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "--force") { force = true; continue; }
            if (a == "--in" && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) { sources.Add(args[++i]); continue; }
            if (a == "--app" && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) { apps.Add(args[++i]); continue; }
            if (a == "--layers" && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) { layersPath = args[++i]; continue; }
            if (a == "--out" && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) { html = Path.GetFullPath(args[++i]); continue; }
            if (a == "--json" && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) { jsonPath = Path.GetFullPath(args[++i]); continue; }
            if (!a.StartsWith("--", StringComparison.Ordinal)) { sources.Add(a); continue; }
            throw new CliError("docs-site accepts --in <folder|file.oml|file.oap>, --app <Name>, --layers <file.json>, --out <file.html>, --json <file.json>, --force.", 2);
        }
        if (sources.Count == 0)
            throw new CliError("docs-site requires --in <folder|file.oml|file.oap> (or a path argument).", 2);
        if (!force && (File.Exists(html) || Directory.Exists(html)))
            throw new CliError($"Output already exists: {html}. Use a new path or add --force.", 2);
        if (jsonPath is not null && !force && (File.Exists(jsonPath) || Directory.Exists(jsonPath)))
            throw new CliError($"Output already exists: {jsonPath}. Use a new path or add --force.", 2);

        var entities = new JsonArray();
        var relations = new JsonArray();
        var screens = new JsonArray();
        var rolesSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var restExposed = new JsonArray();
        var restConsumed = new JsonArray();
        var publicActions = new JsonArray();
        var timers = new JsonArray();
        var siteProps = new JsonArray();
        var dbCollector = new DbAudit.Collector();

        void Visit(IESpace m, string app)
        {
            var mod = Model.NameOf(m) ?? "";
            dbCollector.Visit(m, app);
            var anonRole = Reflect.Get(m, "AnonymousRole");
            var regRole = Reflect.Get(m, "RegisteredRole");

            // Entities & FK relations
            foreach (var e in m.Entities.OfType<IEntity>())
            {
                var ekind = Reflect.Get(e, "EntityKind")?.ToString() ?? "Database";
                var attrs = new JsonArray();
                foreach (var attr in e.Attributes)
                {
                    string? refEntity = null;
                    string? deleteRule = null;
                    if (attr.DataType is IIdentifierType idType)
                    {
                        var refEntObj = Reflect.Get(idType, "Entity");
                        refEntity = refEntObj is not null ? Model.NameOf(refEntObj) : null;
                        var refModule = refEntObj is IEntity re ? Model.NameOf(re.GetESpace()) : null;
                        deleteRule = Reflect.Get(attr, "DeleteRule")?.ToString();
                        if (!string.IsNullOrEmpty(refEntity) && ekind is not ("Static" or "Client"))
                        {
                            relations.Add(new JsonObject
                            {
                                ["fromModule"] = mod,
                                ["fromEntity"] = e.Name,
                                ["fromAttr"] = attr.Name,
                                ["toModule"] = refModule ?? "",
                                ["toEntity"] = refEntity,
                                ["deleteRule"] = deleteRule ?? "",
                            });
                        }
                    }
                    attrs.Add(new JsonObject
                    {
                        ["name"] = attr.Name,
                        ["type"] = Model.Describe(m, attr.DataType),
                        ["mandatory"] = Reflect.Get(attr, "IsMandatory") is true,
                        ["refEntity"] = refEntity,
                        ["deleteRule"] = deleteRule,
                    });
                }
                var indexes = new JsonArray();
                foreach (var ix in EntityIndexes.Indexes(e))
                {
                    indexes.Add(new JsonObject
                    {
                        ["name"] = EntityIndexes.IndexName(ix),
                        ["columns"] = new JsonArray(EntityIndexes.Columns(ix).Select(c => (JsonNode?)c).ToArray()),
                        ["unique"] = Reflect.Get(ix, "Unique") is true,
                    });
                }
                entities.Add(new JsonObject
                {
                    ["module"] = mod,
                    ["name"] = e.Name,
                    ["kind"] = ekind,
                    ["isPublic"] = e.Public,
                    ["readOnly"] = e.ExposeReadOnly,
                    ["description"] = Reflect.Get(e, "Description") as string ?? "",
                    ["attributes"] = attrs,
                    ["indexes"] = indexes,
                });
            }

            // Screens & Role matrix
            var all = DbAudit.OwnObjects(m);
            foreach (var s in all.OfType<IScreenSignature>().Where(x => !Inspect.IsBlock(x)))
            {
                var roleList = new List<string>();
                var isAnon = false;
                var isReg = false;
                if (Reflect.Get(s, "Roles") is System.Collections.IEnumerable rs)
                {
                    foreach (var r in rs)
                    {
                        if (ReferenceEquals(r, anonRole)) { isAnon = true; continue; }
                        if (ReferenceEquals(r, regRole)) { isReg = true; continue; }
                        var rn = Model.NameOf(r) ?? "";
                        if (rn.Length > 0) { roleList.Add(rn); rolesSet.Add(rn); }
                    }
                }
                var screenAggs = all.OfType<IAggregate>().Where(a => ReferenceEquals(a.Parent, s)).Select(a => a.Name).Distinct().Order(StringComparer.OrdinalIgnoreCase).ToArray();
                screens.Add(new JsonObject
                {
                    ["module"] = mod,
                    ["name"] = Model.NameOf(s) ?? "",
                    ["anonymous"] = isAnon,
                    ["registered"] = isReg,
                    ["roles"] = new JsonArray(roleList.Order(StringComparer.OrdinalIgnoreCase).Select(r => (JsonNode?)r).ToArray()),
                    ["aggregates"] = new JsonArray(screenAggs.Select(x => (JsonNode?)x).ToArray()),
                    ["description"] = Reflect.Get(s, "Description") as string ?? "",
                });
            }

            // REST APIs (exposed & consumed)
            foreach (var api in m.Integrations.OfType<IRestService>())
            {
                var isExposed = ReferenceEquals(api.GetESpace(), m);
                var methods = new JsonArray();
                foreach (var method in api.Actions)
                {
                    methods.Add(new JsonObject
                    {
                        ["name"] = method.Name,
                        ["verb"] = method.HTTPMethod.ToString(),
                        ["path"] = method.URLPath ?? "",
                    });
                }
                var entry = new JsonObject
                {
                    ["module"] = mod,
                    ["name"] = Model.NameOf(api) ?? "",
                    ["auth"] = api.Authentication.ToString(),
                    ["baseUrl"] = Reflect.Get(api, "BaseURL")?.ToString() ?? "",
                    ["methods"] = methods,
                };
                if (isExposed) restExposed.Add(entry);
                else restConsumed.Add(entry);
            }

            // Public Server Actions
            foreach (var act in m.ServerActions.Where(a => a.Public))
            {
                var ins = new JsonArray();
                if (Reflect.Get(act, "InputParameters") is System.Collections.IEnumerable ip)
                    foreach (var p in ip)
                        ins.Add(new JsonObject { ["name"] = Model.NameOf(p) ?? "", ["type"] = Reflect.Get(p, "DataType") is ITypeSignature dt ? Model.Describe(m, dt) : "" });
                var outs = new JsonArray();
                if (Reflect.Get(act, "OutputParameters") is System.Collections.IEnumerable op)
                    foreach (var p in op)
                        outs.Add(new JsonObject { ["name"] = Model.NameOf(p) ?? "", ["type"] = Reflect.Get(p, "DataType") is ITypeSignature dt ? Model.Describe(m, dt) : "" });
                publicActions.Add(new JsonObject
                {
                    ["module"] = mod,
                    ["name"] = act.Name,
                    ["description"] = Reflect.Get(act, "Description") as string ?? "",
                    ["inputs"] = ins,
                    ["outputs"] = outs,
                });
            }

            // Timers & Site Properties
            foreach (var t in m.Timers)
            {
                timers.Add(new JsonObject
                {
                    ["module"] = mod,
                    ["name"] = Model.NameOf(t) ?? "",
                    ["schedule"] = Reflect.Get(t, "Schedule")?.ToString() ?? "",
                    ["timeoutMinutes"] = Reflect.Get(t, "TimeoutInMinutes") is int tm ? tm : 0,
                    ["action"] = Reflect.Get(t, "Action") is { } ta ? Model.NameOf(ta) ?? "" : "",
                    ["description"] = Reflect.Get(t, "Description") as string ?? "",
                });
            }
            foreach (var sp in m.SiteProperties.OfType<ISiteProperty>())
            {
                siteProps.Add(new JsonObject
                {
                    ["module"] = mod,
                    ["name"] = sp.Name,
                    ["type"] = Model.Describe(m, sp.DataType),
                    ["isSecret"] = sp.IsSecret,
                    ["description"] = Reflect.Get(sp, "Description") as string ?? "",
                });
            }
        }

        var overrides = Architecture.ReadOverrides(layersPath);
        var arch = Architecture.Read(sources, apps, null, overrides, visit: Visit);
        var dbAudit = dbCollector.BuildReport(sources, watch.Elapsed.TotalSeconds);

        var portal = new JsonObject
        {
            ["schema"] = 1,
            ["generatedAt"] = DateTimeOffset.UtcNow.ToString("O"),
            ["omlVersion"] = typeof(Cli).Assembly.GetName().Version?.ToString(3),
            ["elapsedSeconds"] = Math.Round(watch.Elapsed.TotalSeconds, 3),
            ["overview"] = new JsonObject
            {
                ["modules"] = arch.document["modules"]!.AsArray().Count(m => m?["external"]?.GetValue<bool>() != true),
                ["applications"] = arch.document["applications"]!.AsArray().Count,
                ["entities"] = entities.Count,
                ["screens"] = screens.Count,
                ["roles"] = rolesSet.Count,
                ["restExposed"] = restExposed.Count,
                ["restConsumed"] = restConsumed.Count,
                ["publicActions"] = publicActions.Count,
                ["timers"] = timers.Count,
                ["siteProperties"] = siteProps.Count,
                ["dbFindings"] = dbAudit["summary"]!["findings"]!.GetValue<int>(),
            },
            ["architecture"] = arch.document.DeepClone(),
            ["entities"] = entities,
            ["relations"] = relations,
            ["screens"] = screens,
            ["roles"] = new JsonArray(rolesSet.Order(StringComparer.OrdinalIgnoreCase).Select(r => (JsonNode?)r).ToArray()),
            ["restExposed"] = restExposed,
            ["restConsumed"] = restConsumed,
            ["publicActions"] = publicActions,
            ["timers"] = timers,
            ["siteProperties"] = siteProps,
            ["dbAudit"] = dbAudit,
        };

        var page = CheckPage.Embed(portal.ToJsonString(), "OmlCli.DocsSite.template.html", "/*__DOCS_SITE_JSON__*/");
        if (Path.GetDirectoryName(html) is { Length: > 0 } hdir) Directory.CreateDirectory(hdir);
        File.WriteAllText(html, page, new UTF8Encoding(false));
        if (jsonPath is not null)
        {
            if (Path.GetDirectoryName(jsonPath) is { Length: > 0 } jdir) Directory.CreateDirectory(jdir);
            File.WriteAllText(jsonPath, portal.ToJsonString(JsonOutput.EscapedIndented), new UTF8Encoding(false));
        }

        return Cli.Emit(new
        {
            html,
            json = jsonPath,
            overview = portal["overview"],
            elapsedSeconds = portal["elapsedSeconds"],
        });
    }
}
#endif

using System.Text.Json.Nodes;
using OmlCli.Core.Authoring;
using OmlCli.Core.Models;
using OutSystems.Model;
using OutSystems.Model.Applications;
using OutSystems.Model.Data;
using OutSystems.Model.Types;

namespace OmlCli.Core.Commands;

public static partial class Cli
{
    // find <Element> <module.oml> --uses: every site inside the module that uses an entity, an attribute (Entity.Attribute
    // or Entity/Attribute) or a structure: assignments, entity action calls, Save arguments, variables of its type,
    // aggregate and SQL sources, expressions, widget bindings. The walk is the delete check's (Builder.DataSites).
    // `oml map uses` and `oml map impact` ask for it.
    static int? FindUses(List<string> args)
    {
        const string usage = "Usage: oml find <Entity|Entity.Attribute|Structure> <module.oml> --uses";
        var words = args.Skip(1).Where(a => a != "--uses").ToList();
        if (words.Count != 2 || words[0].StartsWith("--", StringComparison.Ordinal)
            || !words[1].EndsWith(".oml", StringComparison.OrdinalIgnoreCase))
            throw new CliError(usage, 2);
        var path = words[0].Contains('/') ? words[0] : words[0].Replace('.', '/');
        using var open = Open(words[1]);
        IObjectSignature target;
        try { target = ElementPaths.Resolve(open.Module, path); }
        catch (ModelError e) { throw new CliError(e.Message, 2); }
        if (target is not (IEntitySignature or IAttributeSignature or IStructureSignature))
            throw new CliError(
                $"'{words[0]}' is a {Inspection.Describe.Shown(target)}, not an entity, an attribute or a structure. {usage}",
                2);
        var module = ((IModule)open.Module).Name;
        var sites = Builder.DataSites(target, forUses: true);
        return Emit(
            new JsonObject
            {
                ["element"] = words[0],
                ["module"] = module,
                ["kind"] = Inspection.Describe.Shown(target),
                ["count"] = sites.Count,
                ["usedIn"] =
                    new JsonArray(
                        sites.Select(s => (JsonNode)new JsonObject
                        {
                            ["path"] = s.Key,
                            ["kind"] = s.Value,
                            ["module"] = module
                        }).ToArray())
            });
    }
}

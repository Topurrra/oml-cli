using System.Text.Json;
using System.Text.Json.Nodes;
#if !OML_READONLY
using OmlCli.Mcp;
#endif
using OmlCli.Shared.Terminal;
using OmlCli.Studio;
#if !OML_READONLY
using OmlCli.Warm;
#endif

namespace OmlCli.Map;

static partial class MapCommand
{
    // The sites inside a module that use an entity, an attribute or a structure, which the map does not record: Core
    // opens the defining module's .oml file and walks the references of the element (oml find <Element> <file> --uses;
    // in a warm worker when one is free). One Core call per defining module. Returns the rows (path, kind, module) or
    // why it could not run.
    static (List<JsonNode>? Rows, string? Reason) SitesInModules(Map map, string? module, string name, string kind)
    {
        // The modules that define it: an attribute names its entity (module), else the name itself.
        var holder = kind == "attribute" ? module! : name;
        var defining =
            Definitions(map, kind == "attribute" ? null : module, holder)
                .Where(d => S(d["kind"]) is "Entity" or "Structure").Select(d => S(d["module"]))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (defining.Count == 0) return (null, $"the map does not say which module defines {holder}");
        var ss = Locations.ServiceStudio;
        if (Program.CoreProblem(ss) is { } problem) return (null, problem);
        var rows = new List<JsonNode>();
        foreach (var owner in defining)
        {
            if (!map.Files.TryGetValue(owner, out var file))
                return (null, $"the map holds {owner} from a package, not an .oml file; extract it next to the map's inputs and build the map again");
            if (!File.Exists(file)) return (null, $"the file of {owner} is missing: {file}");
            var element = kind == "attribute" ? holder + "/" + name : name;
            string[] args = ["find", element, Path.GetFullPath(file), "--uses"];
            string stdout, stderr;
            int code;
            try
            {
                var run = ConsoleCapture.Run(() =>
#if !OML_READONLY
                    WarmPool.Run(args, args, McpServer.Active) ??
#endif
                    Program.RunCore(args));
                (code, stdout, stderr) = (run.Value, run.Stdout, run.Stderr);
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                return (null, e.Message);
            }
            JsonNode? answer = null;
            try { answer = JsonNode.Parse(stdout); }
            catch (JsonException) { /* not JSON: the failure text below */ }
            if (code != 0 || answer?["usedIn"] is not JsonArray used)
                return (null, (answer?["error"]?.GetValue<string>() ?? (stderr + stdout)).Trim() is { Length: > 0 } why
                    ? why : $"oml find --uses failed for {owner} (exit {code})");
            rows.AddRange(used.OfType<JsonObject>().Select(u => (JsonNode)u.DeepClone()));
        }
        return (rows, null);
    }
}

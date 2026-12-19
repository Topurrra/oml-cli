using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Map;
using OmlCli.Shared.Terminal;

namespace OmlCli.Context;

// What `oml context` reads of the stored application map, without Service Studio: the modules (layer, kind) and, per
// module, who it references (the map's edges). The rest of the computed facts come from `oml map brief --module`, which
// this class runs and reads (Brief). The map is found as oml map finds it: the project named in <folder>/.oml/map.json,
// else the only map under %LOCALAPPDATA%\oml-cli\maps. Read only.
static class ContextMap
{
    internal sealed record Facts(string Project, string BuiltAt, List<(string Name, string Layer, string Kind)> Modules,
        Dictionary<string, List<string>> References, HashSet<string> External);

    static string Root => Locations.Maps;

    // The map of this folder's project, or null (no map, or one that cannot be read).
    static MapCommand.Snapshot? Open(string folder, string? named)
    {
        var project = named?.ToLowerInvariant();
        var here = Path.Combine(folder, ".oml", "map.json");
        if (project is not null) { }
        else if (File.Exists(here))
            project = JsonNode.Parse(File.ReadAllText(here))?["project"]?.GetValue<string>();
        else if (Directory.Exists(Root)
            && Directory.GetDirectories(Root).Where(d => File.Exists(Path.Combine(d, "project.json")))
            .ToList() is { Count: 1 } only)
            project = Path.GetFileName(only[0]);
        if (project is null) return null;
        var map = Path.Combine(Root, project);
        if (!File.Exists(Path.Combine(map, "project.json"))) return null;
        var info = JsonNode.Parse(File.ReadAllText(Path.Combine(map, "project.json")));
        var sources = Path.Combine(map, "sources");
        if (!Directory.Exists(sources)) return null;
        var docs = Directory.EnumerateFiles(sources, "*.json").Order(StringComparer.Ordinal)
            .Select(file => JsonNode.Parse(File.ReadAllText(file))).OfType<JsonObject>();
        return new MapCommand.Snapshot(project, info?.AsObject() ?? [], docs);
    }

    internal static Facts? Read(string folder, string? named = null, MapCommand.Snapshot? snapshot = null)
    {
        try
        {
            snapshot ??= Open(folder, named);
            if (snapshot is null) return null;
            var modules = new Dictionary<string, (string Layer, string Kind)>(StringComparer.OrdinalIgnoreCase);
            var references = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var external = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var doc in snapshot.Sources)
            {
                var own = (doc["facts"] as JsonArray)?.OfType<JsonObject>().Select(f => f["name"]?.GetValue<string>())
                    .Where(n => !string.IsNullOrEmpty(n)).ToList() ?? [];
                // A module is the project's own when some input holds its facts; another input only names it as
                // external.
                foreach (var m in (doc["modules"] as JsonArray)?.OfType<JsonObject>() ?? [])
                {
                    var name = m["name"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(name)) continue;
                    if (own.Contains(name, StringComparer.OrdinalIgnoreCase))
                        modules[name!] = (m["layer"]?.GetValue<string>() ?? "", m["kind"]?.GetValue<string>() ?? "");
                    else if (m["external"]?.GetValue<bool>() == true) external.Add(name!);
                }
                foreach (var e in (doc["edges"] as JsonArray)?.OfType<JsonObject>() ?? [])
                {
                    var (from, to) = (e["from"]?.GetValue<string>(), e["to"]?.GetValue<string>());
                    if (from is null || to is null) continue;
                    if (!references.TryGetValue(from, out var list)) references[from] = list = [];
                    if (!list.Contains(to, StringComparer.OrdinalIgnoreCase)) list.Add(to);
                }
            }
            external.ExceptWith(modules.Keys);
            var inProject = modules.OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase)
                .Select(m => (m.Key, m.Value.Layer, m.Value.Kind)).ToList();
            return new Facts(snapshot.Project, snapshot.Info["builtAt"]?.GetValue<string>() ?? "", inProject,
                references, external);
        }
        catch (Exception e)
            when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
                or FormatException)
        {
            return null;
        }
    }

    // "A, B; external: C, D": what a module references, the project's own modules first, then the platform and
    // libraries. compact: the outside ones as a count only.
    internal static string ReferencesOf(Facts map, string module, bool compact = false)
    {
        if (!map.References.TryGetValue(module, out var all) || all.Count == 0) return "none";
        var own = all.Where(r => !map.External.Contains(r)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var outside = all.Where(r => map.External.Contains(r)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var outsideText = outside.Count == 0 ? null : compact ? $"+{outside.Count} external" : "external "
            + string.Join(", ", outside);
        return string.Join("; ",
            new[] { own.Count > 0 ? string.Join(", ", own) : null, outsideText }.Where(s => s is not null));
    }

    // oml map brief --module <name> read as data: the object, or the problem (no map, no such module) in words.
    internal static (JsonObject? Brief, string? Problem, Facts? Map) Brief(string folder, string module, string? project)
    {
        var args = new List<string> { "brief", "--module", module };
        if (project is not null) { args.Add("--project"); args.Add(project); }
        MapCommand.Snapshot? snapshot = null;
        var (code, stdout, _) = ConsoleCapture.Run(() => MapCommand.Run(args.ToArray(), s => snapshot = s),
            error: false, folder: folder);
        var map = Read(folder, project, snapshot);
        try
        {
            if (JsonNode.Parse(stdout) is not JsonObject json)
                return (null, "oml map brief gave no answer", map);
            if (code != 0 || json["error"] is not null)
                return (null, (json["error"]?.GetValue<string>() ?? "oml map brief failed").Trim(), map);
            return (json, null, map);
        }
        catch (JsonException)
        {
            return (null, "oml map brief gave no JSON", map);
        }
    }
}

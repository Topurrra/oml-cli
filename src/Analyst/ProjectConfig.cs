using System.Text.Json;
using System.Text.Json.Nodes;
namespace OmlCli.Project;

sealed class ProjectConfig(JsonObject settings)
{
    internal static string? RootOf(string? start)
    {
        for (var dir = new DirectoryInfo(start ?? Environment.CurrentDirectory); dir != null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, ".oml"))) return dir.FullName;
        return null;
    }

    internal static ProjectConfig Load(string? start)
    {
        if (RootOf(start) is { } root && File.Exists(Path.Combine(root, ".oml", "oml-config.json")))
            return new(JsonNode.Parse(File.ReadAllText(Path.Combine(root, ".oml", "oml-config.json")),
                documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject());
        return new(new());
    }

    internal string Get(string key)
    {
        var parts = key.Split('.');
        var node = settings[key] ?? settings[parts[0]]?[parts[1]];
        return node is JsonArray list ? string.Join(key == "docs.folders" ? "|" : ",", list.Select(n => n?.ToString()))
            : node?.ToString() ?? "";
    }
    internal string[] Paths(string key) => Get(key).Split('|', StringSplitOptions.RemoveEmptyEntries);
    internal static ProjectConfig ConcernOf(string[] args) => Load(null);
    internal string SaidChoice(string key) => Get(key);
    internal static int? Refuse(string[] args)
    {
        var key = args switch
        {
            ["memory", "recall" or "show" or "list", ..] => "memory.recall",
            ["memory", "add" or "revise" or "retract" or "init", ..] => "memory.write",
            ["doc", ..] => "docs.library",
            _ => null
        };
        if (key == null || Load(null).Get(key) is not ("false" or "off")) return null;
        Console.Error.WriteLine($"{key} is disabled.");
        return 2;
    }
}

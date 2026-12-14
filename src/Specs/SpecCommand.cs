using System.Text.Json;
using OmlCli.Docs;
using OmlCli.Shared.Terminal;

namespace OmlCli.Specs;

// `oml spec`: reference lookup, shape check and JSON Schema for spec files. Runs in the launcher,
// so it works without Service Studio.
static class SpecCommand
{
    const string Usage = """
        oml spec                                  list every spec key, one line each
        oml spec <key>                            print the reference for one key or topic (entities, aggregate, screens, tidyFlows, ...)
        oml spec --search "<words>" [--top N]     find the spec keys and sections that answer a question (ranked, compact JSON)
        oml spec check <spec.json> [--module <source.oml>]   check a spec's shape without Service Studio: {"ok":bool,"problems":[{"path","message"}]}; exit 0 ok, 1 problems. The shape check needs no Service Studio; --module does. With --module, also resolve every name against that module (nothing is saved)
        oml spec schema [--out <file.json>] [--force]   JSON Schema (draft 2020-12) for spec files; stdout without --out
        """;

    public static int Run(string[] args)
    {
        if (args.Contains("--help") || args.Contains("-h")) { Console.WriteLine(Usage); return 0; }
        try
        {
            return args switch
            {
                [] => SpecDocs.List(),
                ["--verify"] => SpecDocs.Verify(),
                ["--search", .. var rest] => DocSearch.Run(rest, specOnly: true),
                ["check", var file] => Check(file, null),
                ["check", var file, "--module", var module] => Check(file, module),
                ["schema", .. var rest] => Schema(rest),
                ["check", ..] => Fail("Usage: oml spec check <spec.json> [--module <source.oml>]"),
                [var key] => SpecDocs.Show(key),
                _ => SpecDocs.Show(string.Join(" ", args)),
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
            or FileNotFoundException or TypeLoadException)
        {
            return Fail(e.Message);
        }
    }

    static int Fail(string message) { Console.Error.WriteLine(message); return 2; }

    // Names that only the module can judge: the apply build runs on it in memory (Cli.SpecCheckNames in Core).
    static List<(string path, string message)> ModuleNames(string file, string module)
    {
        if (!File.Exists(module)) throw new FileNotFoundException($"Module not found: {module}");
        var ss = Locations.ServiceStudio;
        if (Program.CoreProblem(ss) is { } problem) throw new InvalidOperationException(problem);
        var core = Program.LoadCore(ss);
        string json;
        try { json = core.SpecCheckNames(ss, Path.GetFullPath(module), [Path.GetFullPath(file)]); }
        catch (Exception e) { throw new InvalidOperationException(e.Message, e); } // Core is loaded by reflection and can throw anything: exit 2, not a crash
        return JsonSerializer.Deserialize<List<Dictionary<string, string>>>(json)!
            .Select(p => (p["path"], p["message"])).ToList();
    }

    // Edits `add`, or `set` with "type": their Model API types and keys are checked against the installed build.
    static bool UsesModelTypes(string text)
    {
        try
        {
            using var doc =
                JsonDocument.Parse(
                    text,
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("edits", out var edits) && edits.ValueKind == JsonValueKind.Array
                && edits.EnumerateArray()
                    .Any(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("op", out var op)
                    && (op.GetString() == "add" || (op.GetString() == "set" && e.TryGetProperty("type", out _))));
        }
        catch (JsonException) { return false; }
    }

    // The type check needs the installed Service Studio (Core); without one, the shape check alone stands and apply
    // checks the rest.
    static List<(string path, string message)> ModelOps(string text)
    {
        var ss = Locations.ServiceStudio;
        if (Program.CoreProblem(ss) is not null) return [];
        var core = Program.LoadCore(ss);
        string json;
        try { json = core.SpecCheckModelOps(ss, text); }
        catch (Exception e) { throw new InvalidOperationException(e.Message, e); } // as in ModuleNames
        return JsonSerializer.Deserialize<List<Dictionary<string, string>>>(json)!
            .Select(p => (p["path"], p["message"])).ToList();
    }

    static int Check(string file, string? module)
    {
        if (!File.Exists(file)) return Fail($"Spec file not found: {file}");
        var text = File.ReadAllText(file);
        // {"file": ...} values: the file must exist inside the spec's folder; the shape check then sees its text.
        var files = new List<(string path, string message)>();
        try
        {
            var node =
                System.Text.Json.Nodes.JsonNode.Parse(
                    text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
            // A lone surrogate cannot be read as text here; SpecChecker reports it with its path, as apply does.
            if (JsonOutput.UnpairedSurrogatePath(node) is null)
            {
                files = SpecFiles.Resolve(node, file);
                text = node?.ToJsonString() ?? text;
            }
        }
        catch (JsonException) { } // SpecChecker reports the invalid JSON
        var problems = files.Concat(SpecChecker.Check(text)).ToList();
        var clean = problems.All(p => p.message.StartsWith("warning ", StringComparison.Ordinal));
        if (module is not null && clean) problems.AddRange(ModuleNames(file, module));
        else if (clean && UsesModelTypes(text)) problems.AddRange(ModelOps(text));
        // New warnings the build would add (a Long Integer into an Integer, an action nothing calls yet): shown with
        // their lines, as apply reports them, but they do not fail the check; apply saves with them.
        var warnings = problems.Where(p => p.message.StartsWith("warning ", StringComparison.Ordinal)).ToList();
        problems.RemoveAll(p => p.message.StartsWith("warning ", StringComparison.Ordinal));
        var report =
            JsonSerializer.SerializeToNode(
                new
                {
                    ok = problems.Count == 0,
                    problems = problems.Select(p => new { p.path, p.message })
                    .ToArray()
                })!;
        if (warnings.Count > 0)
            report["warnings"] = new System.Text.Json.Nodes.JsonArray(warnings.Select(w =>
            {
                var item = new System.Text.Json.Nodes.JsonObject { ["path"] = w.path, ["message"] = w.message };
                return (System.Text.Json.Nodes.JsonNode?)item;
            }).ToArray());
        // Without the module only the spec's own names were judged: say so, so a green result is not read as "apply
        // will pass".
        if (module is null && problems.Count == 0)
            report["checked"] =
                $"the shape and the names this spec defines. Names from the module (its entities, actions, variables) are checked by: oml spec check {(file.Contains(' ') ? "\"" + file + "\"" : file)} --module <module.oml>";
        TerminalOutput.PrintNode(report);
        return problems.Count == 0 ? 0 : 1;
    }

    static int Schema(string[] args)
    {
        string? output = null;
        var force = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--out" && i + 1 < args.Length) output = args[++i];
            else if (args[i] == "--force") force = true;
            else return Fail(CliUsage.UnknownOption("spec schema", args[i]));
        }
        var stream = new MemoryStream();
        using (var writer =
            new Utf8JsonWriter(
                stream,
                new JsonWriterOptions
                {
                    Indented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }))
            SpecSchema.Build().WriteTo(writer);
        var json = System.Text.Encoding.UTF8.GetString(stream.ToArray());
        if (output is null) { Console.WriteLine(JsonOutput.Safe(json, indented: true)); return 0; }
        var path = Path.GetFullPath(output);
        if (File.Exists(path) && !force) return Fail($"Output already exists: {path}. Use --force to replace it.");
        File.WriteAllText(path, json + "\n");
        TerminalOutput.PrintText(JsonSerializer.Serialize(new { written = path }));
        return 0;
    }
}

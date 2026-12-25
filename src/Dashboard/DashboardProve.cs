using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Project;

namespace OmlCli;

// Dashboard handlers for OMLean formal proofs (`oml prove` and `oml prove diff`).
// Read-only with respect to OutSystems modules: builds validated arguments and delegates
// to InProcessCommand / ProveCommand.
static partial class Dashboard
{
    static readonly string[] ProveModes = ["v1", "guard", "math", "nested"];
    static readonly string[] ScaleRoundingPolicies = ["auto", "warn", "fail", "off"];
    static readonly string[] RoundingModes = ["half-away", "floor"];

    static readonly Dictionary<string, string> ContractFormatToMode = new(StringComparer.Ordinal)
    {
        ["omlean-contract-1"] = "v1",
        ["omlean-guard-contract-1"] = "guard",
        ["omlean-math-contract-1"] = "math",
        ["omlean-nested-contract-1"] = "nested",
    };

    static Reply ProveScan(string? dir)
    {
        var root = ProjectDir(dir) ?? StartProject() ?? Environment.CurrentDirectory;
        var list = new JsonArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new[]
        {
            Path.Combine(root, ".oml", "proofs"),
            Path.Combine(root, "proofs"),
            Path.Combine(root, "examples"),
        };

        var omlIndex = IndexProjectOmls(root);
        var scanned = 0;

        foreach (var folder in folders)
        {
            if (!Directory.Exists(folder) || scanned >= 64) continue;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(folder, "*.json", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    MaxRecursionDepth = 2,
                    IgnoreInaccessible = true,
                });
            }
            catch { continue; }

            foreach (var file in files)
            {
                if (scanned >= 64) break;
                scanned++;
                if (!seen.Add(Path.GetFullPath(file))) continue;
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Length == 0 || fi.Length > 256 * 1024) continue;
                    var obj = JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
                    if (obj is null) continue;
                    var format = obj["format"]?.ToString() ?? "";
                    if (!ContractFormatToMode.TryGetValue(format, out var mode)) continue;

                    var id = obj["id"]?.ToString() ?? Path.GetFileNameWithoutExtension(file);
                    var selector = obj["selector"] as JsonObject;
                    var action = selector?["action"]?.ToString() ?? id;
                    var moduleName = selector?["module"]?.ToString() ?? "";

                    string? bindingsPath = null;
                    if (mode == "v1")
                    {
                        var dirName = Path.GetDirectoryName(file) ?? root;
                        var stem = Path.GetFileNameWithoutExtension(file).Replace(".contract", "", StringComparison.OrdinalIgnoreCase);
                        var candidates = new[]
                        {
                            Path.Combine(dirName, stem + ".bindings.json"),
                            Path.Combine(dirName, "bindings.json"),
                            Path.Combine(dirName, "synthetic", "bindings.json"),
                        };
                        bindingsPath = candidates.FirstOrDefault(File.Exists);
                    }

                    string? modulePath = null;
                    if (moduleName.Length > 0 && omlIndex.TryGetValue(moduleName, out var foundOml))
                        modulePath = foundOml;

                    list.Add(new JsonObject
                    {
                        ["id"] = id,
                        ["format"] = format,
                        ["mode"] = mode,
                        ["action"] = action,
                        ["moduleName"] = moduleName,
                        ["contractPath"] = Path.GetFullPath(file),
                        ["bindingsPath"] = bindingsPath is null ? null : Path.GetFullPath(bindingsPath),
                        ["modulePath"] = modulePath,
                        ["relative"] = Path.GetRelativePath(root, file).Replace('\\', '/'),
                    });
                }
                catch { /* skip unreadable or non-contract JSON */ }
            }
        }

        var sorted = list
            .OfType<JsonObject>()
            .OrderBy(o => o["action"]?.ToString() ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(o => o["id"]?.ToString() ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(o => o["relative"]?.ToString() ?? "", StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var ordered = new JsonArray();
        foreach (var o in sorted) ordered.Add(o.DeepClone());

        return new Reply(200, new JsonObject
        {
            ["root"] = root,
            ["proofs"] = ordered,
        });
    }

    static Dictionary<string, string> IndexProjectOmls(string root)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var files = Directory.EnumerateFiles(root, "*.oml", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = 3,
                IgnoreInaccessible = true,
            });
            var count = 0;
            foreach (var f in files)
            {
                if (++count > 200) break;
                var name = Path.GetFileNameWithoutExtension(f);
                map.TryAdd(name, Path.GetFullPath(f));
            }
        }
        catch { /* best effort only */ }
        return map;
    }

    static async Task<Reply> ProveActions(JsonObject body)
    {
        var module = ModuleFile(body, "module");
        var r = await Oml("inspect", module, "--only", "actions", "--own");
        var actions = new JsonArray();
        if (r.Code == 0 && r.Output is JsonObject rootObj)
        {
            void Collect(string key)
            {
                if (rootObj[key] is not JsonArray arr) return;
                foreach (var item in arr)
                {
                    var name = item is JsonObject o ? o["name"]?.ToString() : item?.ToString();
                    if (!string.IsNullOrWhiteSpace(name)) actions.Add(name);
                }
            }
            Collect("serverActions");
            if (actions.Count == 0) Collect("actions");
        }
        return new Reply(200, new JsonObject
        {
            ["code"] = r.Code,
            ["module"] = module,
            ["actions"] = actions,
            ["stderr"] = r.Stderr,
        });
    }

    static async Task<Reply> ProveAction(JsonObject body)
    {
        var module = ModuleFile(body, "module");
        var action = Words(Str(body, "action"), "the Server Action name");
        var mode = (Str(body, "mode") ?? "v1").ToLowerInvariant();
        if (!ProveModes.Contains(mode, StringComparer.Ordinal))
            throw new BadInput("Profile must be v1, guard, math, or nested.");

        var contract = JsonFile(body, "contract", "The contract file")
            ?? throw new BadInput("Choose a contract .json file.");
        var bindings = JsonFile(body, "bindings", "The bindings file");
        if (mode == "v1" && bindings is null)
            throw new BadInput("Profile 'v1' requires a bindings .json file.");

        var args = new List<string> { "prove", module, action };
        switch (mode)
        {
            case "guard": args.AddRange(["--guard-contract", contract]); break;
            case "math": args.AddRange(["--math-contract", contract]); break;
            case "nested": args.AddRange(["--nested-contract", contract]); break;
            default: args.AddRange(["--contract", contract, "--bindings", bindings!]); break;
        }

        var scaleRounding = Str(body, "scaleRounding")?.ToLowerInvariant();
        if (scaleRounding is not null)
        {
            if (!ScaleRoundingPolicies.Contains(scaleRounding, StringComparer.Ordinal))
                throw new BadInput("Scale-rounding policy must be auto, warn, fail, or off.");
            args.AddRange(["--scale-rounding", scaleRounding]);
        }

        if (body["timeout"] is not null)
            args.AddRange(["--timeout", Number(body, "timeout", 1, 600, 60).ToString(CultureInfo.InvariantCulture)]);

        args.Add("--json");
        return await RunProveDirect([.. args]);
    }

    static async Task<Reply> ProveDiff(JsonObject body)
    {
        var before = ModuleFile(body, "before");
        var after = ModuleFile(body, "after");
        var action = Words(Str(body, "action"), "the Server Action name");
        var scale = Number(body, "scale", 0, 12, 2);

        var args = new List<string>
        {
            "prove", "diff", before, after, action,
            "--scale", scale.ToString(CultureInfo.InvariantCulture),
        };

        var rounding = Str(body, "rounding")?.ToLowerInvariant();
        if (rounding is not null)
        {
            if (!RoundingModes.Contains(rounding, StringComparer.Ordinal))
                throw new BadInput("Rounding mode must be half-away or floor.");
            args.AddRange(["--rounding", rounding]);
        }

        if (JsonFile(body, "domains", "The domains file") is { } domains)
            args.AddRange(["--domains", domains]);

        if (body["timeout"] is not null)
            args.AddRange(["--timeout", Number(body, "timeout", 1, 600, 60).ToString(CultureInfo.InvariantCulture)]);

        args.Add("--json");
        return await RunProveDirect([.. args]);
    }

    static async Task<Reply> RunProveDirect(string[] args)
    {
        var cliText = CliText(args);
        var (code, stdout, stderr) = await Task.Run(() => OmlCli.Cli.ProveCommand.RunDirect(args[1..]));
        JsonNode? output = null;
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            try { output = JsonNode.Parse(stdout); }
            catch (JsonException) { output = null; }
        }
        return new Reply(200, new JsonObject
        {
            ["code"] = code,
            ["output"] = output,
            ["stdout"] = output is null ? stdout : null,
            ["stderr"] = stderr,
            ["cli"] = cliText,
        });
    }
}

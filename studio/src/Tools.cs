using System.Text.Json.Nodes;

namespace ServiceStudioBridge;

internal static partial class Tools
{
    private sealed record Parameter(string Name, string Type, string Description, bool Required = false);

    /// <summary>
    /// ReadOnly false: the tool writes a file or changes what's open in Service Studio. ChangesServer:
    /// it changes the environment, so what oml studio keeps of it is stale afterwards.
    /// Guard: refuses the call first when it would change an OutSystems application (Studio.RefuseOutSystems).
    /// </summary>
    private sealed record Tool(
        string Name,
        string Description,
        Parameter[] Parameters,
        Func<JsonObject, object?> Run,
        bool ReadOnly = true,
        bool ChangesServer = false,
        Action<JsonObject>? Guard = null);

    private static readonly Parameter Host =
        new(
            "host",
            "string",
            "Environment host name. Only needed when Service Studio is signed in to several environments; by default oml studio uses the one it's signed in to.");

    private static readonly Parameter Module = new("module", "string", "The module's name.", Required: true);

    /// <summary>What a tool acting on an open module says of the module, as Service Studio's own server says of
    /// eSpaceName.</summary>
    private const string OpenModuleForms =
        "its tabId, key or name, as Service Studio's listOpenModules gives them; when several open tabs match a name or key, pass the tabId. A name or key the environment has no module by is refused as \"No module named\", not as not open.";

    private static readonly Parameter Limit =
        new(
            "limit",
            "integer",
            "How many items to return at most (1 to 2000). Without it a list returns every item; with it, the result says the total and how many were left out.");

    private static readonly Parameter Details =
        new("details", "boolean", "Also return descriptions and keys (longer results).");

    private static readonly Parameter Refresh = new("refresh", "boolean",
        "Fetch the environment's lists again now, instead of using what oml studio keeps from an earlier call (up to 5 minutes old; a result says its age in CacheAgeSeconds, and status lists what is kept).");

    private static readonly Tool[] All = [.. ReadTools(), .. ActionTools()];

    public static JsonArray Definitions() => new(All.Select(t => (JsonNode?)new JsonObject
    {
        ["name"] = t.Name,
        ["description"] = t.Description,
        ["inputSchema"] = Schema(t.Parameters),
        ["annotations"] = new JsonObject
        {
            ["readOnlyHint"] = t.ReadOnly,
            ["destructiveHint"] = false,
            ["idempotentHint"] = true,
            ["openWorldHint"] = true,
        },
    }).ToArray());

    public static JsonObject Call(JsonObject? parameters)
    {
        var name = parameters?["name"]?.GetValue<string>() ?? throw new ArgumentException("The tool name is missing.");
        var tool = All.FirstOrDefault(t => t.Name == name) ?? throw new ArgumentException($"Unknown tool: {name}");
        var args = parameters?["arguments"] as JsonObject ?? new JsonObject();
        try
        {
            // Status includes performance polling. Observing the bridge must not postpone idle work.
            using var activity = name == "status" ? null : Studio.ToolActivity();
            var result = Timing.Measure("tool:" + name, () =>
            {
                tool.Guard?.Invoke(args);
                return tool.Run(args);
            });
            if (tool.ChangesServer)
            {
                Studio.ServerChanged();
            }

            return Result(Json.Write(Json.ToNode(result)), isError: false);
        }
        catch (Exception ex)
        {
            var error = Reflect.Unwrap(ex);
            var expected = error is BridgeException or ArgumentException;
            if (!expected)
            {
                Log.Error($"{name} failed", error);
            }

            return Result(expected ? error.Message : $"{error.GetType().Name}: {error.Message}", isError: true);
        }
    }

    private static JsonObject Result(string text, bool isError) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError,
    };

    private static JsonObject Schema(Parameter[] parameters)
    {
        var properties = new JsonObject();
        foreach (var p in parameters)
        {
            properties[p.Name] = new JsonObject { ["type"] = p.Type, ["description"] = p.Description };
        }

        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["additionalProperties"] = false
        };
        var required = parameters.Where(p => p.Required).Select(p => (JsonNode?)JsonValue.Create(p.Name)).ToArray();
        if (required.Length > 0)
        {
            schema["required"] = new JsonArray(required);
        }

        return schema;
    }

    /// <summary>A string argument (numbers accepted as text); null when absent or blank.</summary>
    private static string? Text(JsonObject args, string name) => args[name] switch
    {
        null => null,
        JsonValue value when value.TryGetValue<string>(out var s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim(),
        JsonNode node => Json.Write(node),
    };

    private static string Required(JsonObject args, string name) =>
        Text(args, name) ?? throw new ArgumentException($"{name} is required.");

    /// <summary>Refuses a call naming one and several: the two forms answer in different shapes.</summary>
    private static void Exclusive(JsonObject args, string one, string many)
    {
        if (Text(args, one) != null && Text(args, many) != null)
        {
            throw new ArgumentException($"Pass {one} (one) or {many} (several), not both.");
        }
    }

    private static int? Number(JsonObject args, string name) => Text(args, name) switch
    {
        null => null,
        var text when int.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var number) => number,
        _ => throw new ArgumentException($"{name} must be a whole number."),
    };

    private static bool RequiredFlag(JsonObject args, string name) =>
        args[name] == null ? throw new ArgumentException($"{name} is required.") : Flag(args, name);

    /// <summary>A flag that may be left out: null then, so a tool can tell an explicit false from nothing.</summary>
    private static bool? OptionalFlag(JsonObject args, string name) => args[name] == null ? null : Flag(args, name);

    private static bool Flag(JsonObject args, string name) => args[name] switch
    {
        null => false,
        JsonValue value when value.TryGetValue<bool>(out var flag) => flag,
        JsonValue value when value.TryGetValue<string>(out var text) && bool.TryParse(text, out var parsed) => parsed,
        _ => throw new ArgumentException($"{name} must be true or false."),
    };
}

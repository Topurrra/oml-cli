using System.Text;
using System.Text.Json;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;

namespace OmlCodeMode.Connectors;

/// <summary>
/// Built-in deterministic offline connector providing safe read/compute tools alongside gated write/deny tools.
/// </summary>
public sealed class DemoConnector : IConnector
{
    private static readonly ToolDescriptor[] Tools =
    [
        new(
            "demo",
            "echo",
            "Echo back a text payload.",
            "demo.echo(text: string)",
            "allow",
            new() { ["text"] = "string" }),
        new(
            "demo",
            "add",
            "Add two integers a and b.",
            "demo.add(a: int, b: int)",
            "allow",
            new() { ["a"] = "int", ["b"] = "int" }),
        new(
            "demo",
            "list_items",
            "Return synthetic inventory items (supports count).",
            "demo.list_items(count?: int)",
            "allow",
            new() { ["count"] = "int" }),
        new(
            "demo",
            "get_item",
            "Fetch details for a single item by id.",
            "demo.get_item(id: string)",
            "allow",
            new() { ["id"] = "string" }),
        new(
            "demo",
            "delete_item",
            "Delete an item (requires human approval by default).",
            "demo.delete_item(id: string)",
            "ask",
            new() { ["id"] = "string" }),
        new(
            "demo",
            "drop_database",
            "Drop backing database (always denied by policy).",
            "demo.drop_database()",
            "deny"),
    ];

    public string Namespace => "demo";

    public IReadOnlyList<ToolDescriptor> ListTools() => Tools;

    private int _liveCallCount;
    public int LiveCallCount => Volatile.Read(ref _liveCallCount);

    public Task<string> CallAsync(string toolName, string argsJson, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _liveCallCount);
        using var doc = string.IsNullOrWhiteSpace(argsJson) ? JsonDocument.Parse("{}") : JsonDocument.Parse(argsJson);
        var root = doc.RootElement;

        var result = toolName switch
        {
            "echo" => HandleEcho(root),
            "add" => HandleAdd(root),
            "list_items" => HandleListItems(root),
            "get_item" => HandleGetItem(root),
            "delete_item" => HandleDeleteItem(root),
            "drop_database" => throw new ToolFailureException(
                "PolicyDenied", "demo.drop_database is permanently blocked."),
            _ => throw new ToolFailureException(
                "UnknownTool", $"No tool named 'demo.{toolName}'.", "Use search() to inspect demo.* tools."),
        };

        return Task.FromResult(result);
    }

    private static string HandleEcho(JsonElement root)
    {
        var text = root.TryGetProperty("text", out var t) ? t.ToString() : "";
        return SerializeOneField("echo", text);
    }

    private static string HandleAdd(JsonElement root)
    {
        var a = root.TryGetProperty("a", out var pa) && pa.TryGetInt64(out var va) ? va : 0;
        var b = root.TryGetProperty("b", out var pb) && pb.TryGetInt64(out var vb) ? vb : 0;
        return $"{{\"sum\":{a + b}}}";
    }

    private static string HandleListItems(JsonElement root)
    {
        var count =
            root.TryGetProperty("count", out var pc) && pc.TryGetInt32(out var vc) ? Math.Clamp(vc, 1, 5000) : 3;
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("count", count);
            w.WriteStartArray("items");
            for (var i = 0; i < count; i++)
            {
                w.WriteStartObject();
                w.WriteString("id", $"item_{i}");
                w.WriteString("name", $"Widget #{i} with deterministic payload");
                w.WriteNumber("price", 10 + (i % 90));
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string HandleGetItem(JsonElement root)
    {
        var id = root.TryGetProperty("id", out var pi) ? pi.ToString() : "item_0";
        return SerializeOneField("id", id);
    }

    private static string HandleDeleteItem(JsonElement root)
    {
        var id = root.TryGetProperty("id", out var pi) ? pi.ToString() : "item_0";
        return SerializeOneField("deleted", id);
    }

    private static string SerializeOneField(string key, string val)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString(key, val);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }
}

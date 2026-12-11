using System.Text.Json.Nodes;

namespace OmlCli.Shared.Studio;

// Service Studio's own TrueChange verdict as oml prints it: the answer of oml studio's getTrueChange tool (Studio's
// Verify messages of a module open in Service Studio) in oml's JSON style, every message whole. `oml studio check`
// (the launcher) prints it; Core holds ForApply for a later apply option (no command calls it in this version). So this
// file has no model types and the launcher compiles it too.
static class TrueChange
{
    // The tool's fields, in the order a reader wants them; any field the tool adds later follows, renamed the same way.
    static readonly string[] Order =
        [
            "Id",
            "Type",
            "IsError",
            "Hidden",
            "Message",
            "Detail",
            "ExtraInfo",
            "HelpRef",
            "HelpUrl",
            "Element",
            "ElementKind",
            "ElementKey",
            "Path",
            "Properties",
            "Parameters",
            "Start",
            "Length"];

    // result: the tool's answer ({"Environment": {...}, "Result": {...}}).
    internal static JsonObject Shape(JsonNode? result)
    {
        var r = Get(result, "Result") as JsonObject ?? result as JsonObject ?? new JsonObject();
        var o = new JsonObject
        {
            ["module"] = Get(r, "Module")?.DeepClone(),
            ["source"] = Get(r, "Source")?.DeepClone(),
            ["errors"] = Get(r, "Errors")?.DeepClone(),
            ["warnings"] = Get(r, "Warnings")?.DeepClone(),
            ["hidden"] = Get(r, "Hidden")?.DeepClone(),
            ["total"] = Get(r, "Total")?.DeepClone(),
            ["returned"] = Get(r, "Returned")?.DeepClone(),
        };
        foreach (var (from, to) in new[]
        {
            ("KeysAsked", "keysAsked"),
            ("KeysFound", "keysFound"),
            ("KeysMissing", "keysMissing"),
            ("Note", "note")
        })
            if (Get(r, from) is { } value) o[to] = value.DeepClone();
        var messages = new JsonArray();
        foreach (var m in (Get(r, "Messages") as JsonArray ?? []).OfType<JsonObject>())
        {
            var row = new JsonObject();
            foreach (var name in Order.Concat(m.Select(p => p.Key)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (Get(m, name) is not { } value || value is JsonValue v
                    && (v.TryGetValue<string>(out var s) && s.Length == 0 || v.TryGetValue<bool>(out var b) && !b
                    && name == "Hidden")) continue;
                row[char.ToLowerInvariant(name[0]) + name[1..]] = value.DeepClone();
            }
            messages.Add(row);
        }
        o["messages"] = messages;
        foreach (var key in o.Where(p => p.Value is null).Select(p => p.Key).ToList()) o.Remove(key);
        return o;
    }

    // Studio's fallback to its caches when Verify threw: nothing was verified now (Studio.Verify.cs words the source).
    internal static bool CouldNotVerify(JsonObject shaped) =>
        Get(shaped, "source") is JsonValue v && v.TryGetValue<string>(out var s)
            && s.StartsWith("cached: Service Studio could not verify now", StringComparison.Ordinal);

    static JsonNode? Get(JsonNode? node, string name) =>
        node is JsonObject o
            ? o.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value : null;

    // Service Studio's messages on the elements an apply created or changed, when the module is open there; otherwise
    // why not, plainly (oml's own check runs either way). No command calls it in this version: oml apply has no
    // --studio.
    internal static JsonObject ForApply(string module, IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0)
            return new JsonObject
            {
                ["checked"] = false,
                ["reason"] = "this apply created or changed no element to ask Service Studio about"
            };
        var answer =
            StudioAddin.Call(
                "getTrueChange",
                new JsonObject { ["module"] = module, ["keys"] = string.Join(",", keys) },
                TimeSpan.FromSeconds(90),
                out var error);
        if (answer is null)
            return new JsonObject
            {
                ["checked"] = false,
                ["reason"] = error,
                ["next"] =
                    "oml's own check above is complete. For Service Studio's verdict too: start Service Studio with oml studio start, open " + module + " there, then oml studio check " + module + ".",
            };
        var shaped = Shape(answer);
        var o = new JsonObject { ["checked"] = true };
        foreach (var (key, value) in shaped.ToList()) { shaped.Remove(key); o[key] = value; }
        if (Get(o, "keysMissing") is JsonArray { Count: > 0 })
            o["next"] =
                $"Service Studio has {module} open as it was before this apply, so its verdict on these elements is not in it. Once the change is in the module file (install, or apply in place), open that file in Service Studio again, then run oml studio check {module}.";
        else if (CouldNotVerify(o))
            o["next"] =
                $"Service Studio could not verify {module} just now, so these messages come from its caches and may not be current: run oml studio check {module} again shortly.";
        else
            o["next"] =
                $"These are Service Studio's messages on {module} as the copy open there holds it, which is the version before this apply until the changed file is opened there again (Studio does not reload a file changed on disk). Open it, then run oml studio check {module} for the verdict on this change.";
        return o;
    }
}

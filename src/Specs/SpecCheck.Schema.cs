using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Specs;

// JSON Schema (draft 2020-12) from the same record types.
static class SpecSchema
{
    public static JsonObject Build()
    {
        var defs = new JsonObject();
        var descriptions = SpecDocs.KeyDescriptions();
        var root = Object(SpecModel.Root, defs, descriptions, root: true);
        root["$schema"] = "https://json-schema.org/draft/2020-12/schema";
        root["title"] = "oml apply spec";
        root["description"] =
            "Spec file for 'oml apply'. Every key is optional. Run 'oml spec <key>' for the reference of one key.";
        var props = (JsonObject)root["properties"]!;
        props["$schema"] = new JsonObject { ["type"] = "string" };
        root["$defs"] = defs;
        AddRawDefs(defs);
        return root;
    }

    static JsonObject Object(Type record, JsonObject defs, Dictionary<string, string> descriptions, bool root = false)
    {
        var props = new JsonObject();
        var required = new JsonArray();
        foreach (var p in SpecModel.Props(record))
        {
            var schema = For(p.Type, p.Name, defs);
            if (root && descriptions.TryGetValue(p.Json, out var d)) schema["description"] = $"{d} (oml spec {p.Json})";
            props[p.Json] = schema;
            if (p.Required) required.Add(p.Json);
        }
        var obj = new JsonObject { ["type"] = "object", ["properties"] = props, ["additionalProperties"] = false };
        if (required.Count > 0) obj["required"] = required;
        return obj;
    }

    static JsonObject For(Type type, string member, JsonObject defs)
    {
        type = SpecModel.Unwrap(type);
        // Code keys also take { "file": "relative/path" } (spec.md, "Code from files").
        if (type == typeof(string) && SpecFiles.Keys.Contains(member, StringComparer.OrdinalIgnoreCase))
            return new JsonObject
            {
                ["oneOf"] = new JsonArray(new JsonObject { ["type"] = "string" }, new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("file"),
                    ["properties"] = new JsonObject { ["file"] = new JsonObject { ["type"] = "string" } },
                    ["additionalProperties"] = false
                })
            };
        if (type == typeof(string)) return new JsonObject { ["type"] = "string" };
        if (type == typeof(bool)) return new JsonObject { ["type"] = "boolean" };
        if (type == typeof(int)) return new JsonObject { ["type"] = "integer" };
        if (type == typeof(JsonElement))
            return SpecShapes.Kind(member) switch
            {
                RawKind.Object => new JsonObject { ["type"] = "object" },
                RawKind.Elements => new JsonObject
                {
                    ["oneOf"] =
                        new JsonArray(
                            new JsonObject { ["const"] = "*" },
                            new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } })
                },
                RawKind.OnException => new JsonObject
                {
                    ["oneOf"] =
                        new JsonArray(
                            For(SpecShapes.OnExceptionType, member, defs),
                            new JsonObject
                            {
                                ["type"] = "array",
                                ["items"] = For(SpecShapes.OnExceptionType, member, defs)
                            })
                },
                _ => new JsonObject(),
            };
        if (SpecModel.IsList(type))
        {
            var item = type.GetGenericArguments()[0];
            return new JsonObject
            {
                ["type"] = "array",
                ["items"] = item == typeof(JsonElement) ? RawItem(member) : For(item, member, defs)
            };
        }
        if (SpecModel.IsMap(type))
            return new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = For(type.GetGenericArguments()[1], member, defs)
            };
        if (!SpecModel.IsRecord(type)) return new JsonObject();
        if (!defs.ContainsKey(type.Name))
        {
            defs[type.Name] = new JsonObject(); // placeholder first: guards against a record that contains itself
            defs[type.Name] = Object(type, defs, new());
        }
        return new JsonObject { ["$ref"] = $"#/$defs/{type.Name}" };
    }

    static JsonObject RawItem(string member) => SpecShapes.Kind(member) switch
    {
        RawKind.Flow => Ref("FlowNode"),
        RawKind.ProcessList => Ref("Process"),
        RawKind.Named => Ref("Named"),
        RawKind.Widgets => Ref("Widget"),
        RawKind.Edits => Ref("Edit"),
        _ => new JsonObject(),
    };

    static JsonObject Ref(string name) => new() { ["$ref"] = $"#/$defs/{name}" };

    static JsonObject Str(params string[] examples) =>
        new() { ["type"] = "string", ["examples"] = new JsonArray(examples.Select(e => (JsonNode)e).ToArray()) };

    static void AddRawDefs(JsonObject defs)
    {
        defs["FlowNode"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("kind"),
            ["properties"] = new JsonObject
            {
                ["kind"] = Str(SpecShapes.NodeKinds),
                ["name"] = Str(),
                ["next"] = Str()
            },
        };
        defs["Named"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("name"),
            ["properties"] = new JsonObject { ["name"] = Str() },
        };
        defs["Process"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("name"),
            ["properties"] = new JsonObject
            {
                ["name"] = Str(),
                ["flow"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["required"] = new JsonArray("kind"),
                        ["properties"] = new JsonObject
                        {
                            ["kind"] = Str(SpecShapes.ProcessKinds.Concat(SpecShapes.NodeKinds).ToArray()),
                            ["name"] = Str(),
                            ["next"] = Str()
                        },
                    },
                },
            },
        };
        defs["Widget"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("type"),
            ["properties"] = new JsonObject
            {
                ["type"] =
                    Str(
                        "Container",
                        "Expression",
                        "Input",
                        "Button",
                        "Link",
                        "Text",
                        "If",
                        "Form",
                        "TableRecords",
                        "BlockInstance"),
                ["children"] = new JsonObject { ["type"] = "array", ["items"] = Ref("Widget") },
            },
        };
        var ops = new JsonArray();
        foreach (var (op, def) in SpecShapes.EditOps)
        {
            var properties = new JsonObject { ["op"] = new JsonObject { ["const"] = op } };
            foreach (var key in def.Required.Concat(def.Optional))
                properties[key] = SpecShapes.EditValueKinds.TryGetValue(key, out var kind)
                    ? new JsonObject
                    {
                        ["type"] = kind switch
                        {
                            JsonValueKind.Array => "array",
                            JsonValueKind.Object => "object",
                            JsonValueKind.Number => "integer",
                            _ => "boolean"
                        }
                    }
                    : new JsonObject { ["type"] = "string" };
            ops.Add(new JsonObject
            {
                ["properties"] = properties,
                ["required"] = new JsonArray(def.Required.Prepend("op").Select(r => (JsonNode)r).ToArray()),
            });
        }
        defs["Edit"] = new JsonObject { ["type"] = "object", ["required"] = new JsonArray("op"), ["oneOf"] = ops };
    }
}

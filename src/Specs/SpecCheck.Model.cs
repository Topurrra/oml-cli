using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Specs;

// The key and type knowledge comes from the Spec record types in OmlCli.Core (src/Core/Specs/Apply.cs,
// Authoring/Builder.cs, ...), whose constructors are read by reflection. Loading Core and reading those types needs no
// Service Studio assembly: the records only use System types. Only the parts that apply keeps as raw JsonElement (flow
// nodes, widgets, edits, platform elements) get a small hand-written shape check below; they hold no key lists except
// the edit operations.
sealed record SpecProp(string Name, string Json, Type Type, bool Required);

static class SpecModel
{
    static ICoreEntry? core;
    public static ICoreEntry Core => core ??=
        Program.EntryOf(Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "OmlCli.Core.dll")));

    public static Type Root => Type("Spec");
    public static Type Type(string name) => Core.SpecRecord(name);

    public static Type Unwrap(Type t) => Nullable.GetUnderlyingType(t) ?? t;
    public static bool IsList(Type t) => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>);
    public static bool IsMap(Type t) => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dictionary<,>);
    public static bool IsRecord(Type t) => t.GetMethod("<Clone>$") is not null;

    // A constructor parameter without a default value is a required key.
    public static List<SpecProp> Props(Type record) =>
        record.GetConstructors().Single().GetParameters()
            .Select(
                p =>
                    new SpecProp(
                        p.Name!,
                        char.ToLowerInvariant(p.Name![0]) + p.Name[1..],
                        Unwrap(p.ParameterType),
                        !p.HasDefaultValue))
            .ToList();
}

enum RawKind { Any, Flow, ProcessList, Named, Widgets, Edits, Object, Elements, OnException }

static class SpecShapes
{
    // How a JsonElement-typed spec member is read. Keyed by the member name, so a new typed record that
    // reuses a member name (Flow, Widgets, ...) is checked the same way with no change here.
    public static RawKind Kind(string member) => member switch
    {
        "Flow" or "Nodes" or "Preparation" => RawKind.Flow,
        "Processes" => RawKind.ProcessList,
        "Timers" or "Roles" or "SiteProperties" or "Aggregates" => RawKind.Named,
        "Widgets" or "Placeholders" => RawKind.Widgets,
        "Edits" => RawKind.Edits,
        "Module" => RawKind.Object,
        "Elements" => RawKind.Elements,
        "OnException" => RawKind.OnException,   // one OnExceptionSpec, or an array of them (one per UI flow)
        _ => RawKind.Any,
    };

    // The record of one onException entry (it lives in the Core assembly, reached like every spec record: from the
    // root's assembly).
    public static Type OnExceptionType => SpecModel.Type("OnExceptionSpec");

    public static readonly string[] NodeKinds =
    {
        "assign",
            "if",
            "forEach",
            "switch",
            "aggregate",
            "sql",
            "execute",
            "refreshData",
            "destination",
            "raiseException",
        "end", "jsonDeserialize", "jsonSerialize", "javaScript", "exceptionHandler", "comment", "message", "download",
        "excelToRecordList", "recordListToExcel", "sendEmail", "triggerEvent", "ajaxRefresh", "attachFile", "assert",
    };

    public static readonly string[] ProcessKinds =
        [
            "humanActivity",
            "automaticActivity",
            "decision",
            "end",
            "start",
            "wait",
            "conditionalStart",
            "executeProcess",
            "sendEmail",
            "comment"];

    // Keys a node of this kind cannot be built without (spec.md, "Logic and flows").
    public static readonly Dictionary<string, string[]> NodeRequired = new(StringComparer.OrdinalIgnoreCase)
    {
        ["execute"] = ["action"],
        ["if"] = ["condition", "true", "false"],
        ["destination"] = ["screen"],
        ["raiseException"] = ["exception"],
        ["triggerEvent"] = ["event"],
        ["sendEmail"] = ["email", "from", "to"],
    };

    // Edit operations (spec.md, "Edits"; the switch in src/Core/Authoring/Edits.cs). Typed: the rest of the keys follow
    // that record.
    public sealed record EditOp(string[] Required, string[] Optional, string? Typed = null);

    public static readonly Dictionary<string, EditOp> EditOps = new()
    {
        ["addExceptionHandler"] = new(["action", "flow"], []),
        ["setAccess"] = new(["screen"], [], "AccessSpec"),
        ["insertNodes"] = new(["action", "after", "flow"], ["connector", "ifMissing", "branch"]),
        ["replaceNode"] = new(["element", "node"], []),
        ["addWidgets"] = new(["screen", "widgets"], ["parent", "area", "index"]),
        ["replaceWidgets"] = new(["at", "widgets"], ["area"]),
        ["addVariables"] = new(["action"], [], "ActionSpec"),
        ["addParts"] = new(["screen"], [], "ScreenSpec"),
        ["set"] = new(["element", "properties"], ["type"]),
        ["add"] =
            new([], ["parent", "type", "factory", "name", "args", "properties", "before", "after", "first", "last"]),
        ["remove"] = new(["element"], []),
        ["move"] = new(["element"], ["before", "after", "first", "last", "index"]),
        ["rename"] = new(["element", "to"], []),
        ["delete"] = new(["element"], ["allowDataLoss"]),
        ["addToAggregate"] =
            new(
                ["aggregate"],
                [
                    "sources",
                    "joins",
                    "filters",
                    "sorts",
                    "groupBy",
                    "aggregates",
                    "calculated",
                    "groupFilters",
                    "groupSorts",
                    "groupCalculated"]),
        ["setArgs"] = new(["element", "args"], []),
        ["repoint"] = new(["element", "action"], []),
        ["rewrite"] = new(["element", "from", "to"], []),
        ["connect"] = new(["element"], ["to", "connector"]),
    };

    // Value type of the non-string keys of an edit.
    public static readonly Dictionary<string, JsonValueKind> EditValueKinds = new()
    {
        ["flow"] = JsonValueKind.Array,
        ["widgets"] = JsonValueKind.Array,
        ["properties"] = JsonValueKind.Object,
        ["index"] = JsonValueKind.Number,
        ["first"] = JsonValueKind.True,
        ["last"] = JsonValueKind.True,
        ["allowDataLoss"] = JsonValueKind.True,
        ["ifMissing"] = JsonValueKind.True,
        ["node"] = JsonValueKind.Object,
        ["args"] = JsonValueKind.Object,
        ["sources"] = JsonValueKind.Array,
        ["joins"] = JsonValueKind.Array,
        ["filters"] = JsonValueKind.Array,
        ["sorts"] = JsonValueKind.Array,
        ["groupBy"] = JsonValueKind.Array,
        ["aggregates"] = JsonValueKind.Array,
        ["calculated"] = JsonValueKind.Array,
        ["groupFilters"] = JsonValueKind.Array,
        ["groupSorts"] = JsonValueKind.Array,
        ["groupCalculated"] = JsonValueKind.Array,
    };
}

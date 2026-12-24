using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Core.Models;
using OmlCli.Core.Specs;
using OutSystems.Model;
using OutSystems.Model.Enumerations;

namespace OmlCli.Tests.WithStudio;

// `oml export` on the installed model: a Traditional screen built here, and the Reactive Orders screen of the built module.
[Collection(StudioCollection.Name)]
public sealed class ExportTests(StudioFixture studio) : StudioTest(studio)
{
    [Fact]
    public void Export_of_the_Reactive_Orders_screen()
    {
        var (_, _, failures) = Start();
        CheckBuilt(BuiltModule(), failures);
        Done(failures);
    }

    [Fact]
    public void Export_of_a_Traditional_screen()
    {
        var (_, dir, failures) = Start();
        Run(dir, failures);
        Done(failures);
    }

    [Fact]
    public void Export_verify_mode_preserves_keys_write_order_and_bindings()
    {
        var (_, dir, failures) = Start();
        Guard("Verify", failures, () => CheckVerify(dir, failures));
        Done(failures);
    }

    static string? S(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static IEnumerable<JsonObject> Objects(JsonNode? node) => node is JsonArray a ? a.OfType<JsonObject>() : Enumerable.Empty<JsonObject>();

    // Every widget of the tree, with the widgets in its children, branches, rows and placeholders.
    static IEnumerable<JsonObject> AllWidgets(JsonNode? list)
    {
        foreach (var w in Objects(list))
        {
            yield return w;
            foreach (var key in new[] { "children", "true", "false", "header", "row" })
                foreach (var inner in AllWidgets(w[key])) yield return inner;
            if (w["placeholders"] is JsonObject slots)
                foreach (var (_, content) in slots)
                    foreach (var inner in AllWidgets(content)) yield return inner;
        }
    }

    // True when the widget has this expression in one of its properties (the property's name differs between builds and kinds).
    static bool Shows(JsonObject? widget, string expression) =>
        widget?["props"] is JsonObject props && props.Any(p => S(p.Value) == expression);

    static JsonObject? Named(IEnumerable<JsonObject> items, string name) => items.FirstOrDefault(x => S(x["name"]) == name);

    // Reactive: the Orders screen of the built module (aggregate, lifecycle handler, widgets, block instance).
    // An exception here is one failure of the test, reported with the others.
    static void Guard(string what, List<string> failures, Action check)
    {
        try { check(); }
        catch (Exception e) when (e is not CliError and not OutOfMemoryException) { failures.Add($"export ({what}): {e.GetType().Name}: {(e.InnerException ?? e).Message}"); }
    }

    // A test method names no model type itself, so that without Service Studio it skips instead of failing to compile.
    static void CheckBuilt(string path, List<string> failures)
    {
        using var built = Model.Load(path);
        Check(built, failures);
    }

    static void Check(IESpace module, List<string> failures) => Guard("Reactive", failures, () => CheckReactive(module, failures));
    static void Run(string dir, List<string> failures) => Guard("Traditional", failures, () => CheckTraditional(dir, failures));

    static void CheckReactive(IESpace module, List<string> failures)
    {
        var e = Export.One(module, "MainFlow/Orders");
        void Require(bool ok, string what) { if (!ok) failures.Add("export (Reactive): " + what + ": " + e.ToJsonString()[..Math.Min(600, e.ToJsonString().Length)]); }
        Require(S(e["kind"]) == "Screen" && S(e["moduleKind"]) == "Reactive" && S(e["path"]) == "MainFlow/Orders" && S(e["title"]) == "\"Orders\"", "element facts");
        Require(e["preparation"] is null, "a Reactive screen has no preparation");
        Require(Named(Objects(e["locals"]), "Total") is { } total && S(total["type"]) == "Decimal", "local Total");
        var aggregate = Named(Objects(e["aggregates"]), "GetOrders");
        Require(aggregate is not null && aggregate["sources"] is JsonArray sources && sources.Select(S).Contains("Order") && S(aggregate["maxRecords"]) == "10", "screen aggregate GetOrders");
        Require(S(e["onInitialize"]) == "Init", "onInitialize");
        var init = Named(Objects(e["actions"]), "Init");
        var reset = Objects(init?["flow"]?["nodes"]).FirstOrDefault();
        Require(reset is not null && S(reset["kind"]) == "assign" && S(reset["name"]) == "Reset" && S(reset["assign"]?["Total"]) == "0" && S(reset["next"]) == "End"
            && init!["flow"]!["complete"]?.GetValue<bool>() == true, "action Init as a spec flow");
        var widgets = AllWidgets(e["widgets"]).ToList();
        Require(widgets.Any(w => S(w["sourceBlock"]) == "Card" && S(w["args"]?["Title"]) == "\"Hi\""), "block instance Card with its argument");
        Require(widgets.Any(w => S(w["props"]?["onClick"]) == "Detail" && S(w["props"]?["destination"]) == "Detail" && S(w["args"]?["CustomerId"]) == "NullIdentifier()"), "link to Detail with its argument");
        Require(Named(widgets, "CaptionText") is { } caption && Shows(caption, "\"Edited\"") && (S(caption["path"]) ?? "").EndsWith("/CaptionText", StringComparison.Ordinal), "expression CaptionText");
        Require(widgets.Any(w => Objects(w["false"]).Any() && AllWidgets(w["false"]).Any(t => Shows(t, "GetOrders.List"))), "If with the table in its False branch");
    }

    // Traditional: a screen with an input, a local, a Preparation (aggregate and assign), a screen action (if, execute,
    // destination) and container, expression, input, button, table records and block instance widgets.
    static void CheckTraditional(string dir, List<string> failures)
    {
        var source = Path.Combine(dir, "export-web-source.oml");
        var spec = Path.Combine(dir, "export-web.json");
        var output = Path.Combine(dir, "export-web.oml");
        var services = Model.Services();
        using (var module = services.CreateESpace(SegmentationKind.WebResponsive, "ExportSelfTest", "", false, services.NewKey()))
            Model.Save(module, source);
        File.WriteAllText(spec, """
            {
              "entities": [{ "name": "Item", "attributes": [{ "name": "Name" }] }],
              "blocks": [{ "name": "Card", "inputs": [{ "name": "Caption" }], "widgets": [{ "type": "Expression", "value": "Caption" }] }],
              "screens": [
                { "name": "Items", "inputs": [{ "name": "Filter", "mandatory": false }], "locals": [{ "name": "ItemName" }, { "name": "Rec", "type": "Item" }],
                  "preparation": [
                    { "kind": "aggregate", "name": "FetchItems", "sources": ["Item"], "filters": ["Filter = \"\" or Item.Name = Filter"],
                      "sorts": [{ "attribute": "Item.Name" }], "maxRecords": 10 },
                    { "kind": "assign", "name": "Prefill", "assign": { "ItemName": "Filter" } } ],
                  "actions": [{ "name": "Save", "flow": [
                    { "kind": "if", "name": "HasName", "condition": "ItemName <> \"\"", "true": "SetName", "false": "End" },
                    { "kind": "assign", "name": "SetName", "assign": { "Rec.Name": "ItemName" } },
                    { "kind": "execute", "action": "CreateOrUpdateItem", "args": { "Source": "Rec" } },
                    { "kind": "destination", "screen": "Detail", "args": { "ItemId": "Rec.Id" } } ] },
                    { "name": "Route", "flow": [
                    { "kind": "if", "name": "ToDetail", "condition": "ItemName <> \"\"", "true": "GoDetail", "false": "GoItems" },
                    { "kind": "destination", "name": "GoDetail", "screen": "Detail", "args": { "ItemId": "Rec.Id" } },
                    { "kind": "destination", "name": "GoItems", "screen": "Items" } ] }],
                  "widgets": [
                    { "type": "Container", "name": "Editor", "style": "\"editor\"", "children": [
                      { "type": "Expression", "name": "Hint", "value": "\"Name: \" + ItemName" },
                      { "type": "Input", "name": "NameInput", "variable": "ItemName" },
                      { "type": "Button", "name": "SaveButton", "onClick": "Save", "children": [{ "type": "Text", "text": "Save" }] } ] },
                    { "type": "BlockInstance", "name": "Summary", "sourceBlock": "Card", "args": { "Caption": "\"Summary\"" } },
                    { "type": "TableRecords", "name": "ItemTable", "source": "FetchItems.List",
                      "headerRow": [{ "type": "HeaderCell", "children": [{ "type": "Text", "text": "Name" }] }],
                      "row": [{ "type": "RowCell", "children": [{ "type": "Expression", "name": "RowName", "value": "FetchItems.List.Current.Item.Name" }] }] } ] },
                { "name": "Detail", "inputs": [{ "name": "ItemId", "type": "Item Identifier" }] }
              ]
            }
            """);
        var (code, report) = Apply.Execute(source, spec, output);
        if (code != 0) { failures.Add("export (Traditional) apply: " + JsonSerializer.Serialize(report)); return; }
        using var built = Model.Load(output);
        var e = Export.One(built, "Items");
        void Require(bool ok, string what) { if (!ok) failures.Add("export (Traditional): " + what + ": " + e.ToJsonString()[..Math.Min(600, e.ToJsonString().Length)]); }
        Require(S(e["kind"]) == "Screen" && S(e["moduleKind"]) == "Traditional" && S(e["flow"]) == "MainFlow" && S(e["path"]) == "MainFlow/Items", "element facts");
        Require(Named(Objects(e["inputs"]), "Filter") is { } filter && filter["mandatory"]?.GetValue<bool>() == false, "input Filter");
        Require(Named(Objects(e["locals"]), "Rec") is { } rec && S(rec["type"]) == "Item", "local Rec");

        var preparation = e["preparation"];
        var prep = Objects(preparation?["nodes"]).ToList();
        Require(prep.Count == 2 && S(prep[0]["kind"]) == "aggregate" && S(prep[0]["name"]) == "FetchItems" && S(prep[0]["next"]) == "Prefill"
            && prep[0]["sources"] is JsonArray sources && sources.Select(S).SequenceEqual(new[] { "Item" })
            && prep[0]["filters"] is JsonArray { Count: 1 } && S(prep[0]["sorts"]?[0]?["attribute"]) == "Item.Name" && S(prep[0]["maxRecords"]) == "10", "preparation aggregate");
        Require(prep.Count == 2 && S(prep[1]["kind"]) == "assign" && S(prep[1]["assign"]?["ItemName"]) == "Filter" && S(prep[1]["next"]) == "End", "preparation assign");
        Require(preparation?["complete"]?.GetValue<bool>() == true && (S(prep.FirstOrDefault()?["_path"]) ?? "").StartsWith("MainFlow/Items/", StringComparison.Ordinal), "preparation complete, with node paths");

        var save = Named(Objects(e["actions"]), "Save");
        var nodes = Objects(save?["flow"]?["nodes"]).ToList();
        Require(nodes.Count == 4 && S(nodes[0]["kind"]) == "if" && S(nodes[0]["name"]) == "HasName" && S(nodes[0]["condition"]) == "ItemName <> \"\""
            && S(nodes[0]["true"]) == "SetName" && S(nodes[0]["false"]) == "End", "if node");
        Require(nodes.FirstOrDefault(n => S(n["kind"]) == "execute") is { } execute && S(execute["action"]) == "CreateOrUpdateItem" && S(execute["_ref"]) == "CreateOrUpdateItem"
            && S(execute["args"]?["Source"]) == "Rec", "execute node");
        Require(nodes.FirstOrDefault(n => S(n["kind"]) == "destination") is { } go && S(go["screen"]) == "Detail" && S(go["_ref"]) == "Detail"
            && S(go["args"]?["ItemId"]) == "Rec.Id" && go["next"] is null, "destination node");
        Require(save?["flow"]?["complete"]?.GetValue<bool>() == true, "screen action flow complete");
        // The nodes go into a spec as they are: every connector names a listed node or End.
        var listed = nodes.Select(n => S(n["name"])).ToHashSet();
        Require(nodes.SelectMany(n => new[] { "next", "true", "false" }.Select(k => S(n[k]))).OfType<string>().All(t => t == "End" || listed.Contains(t)), "connectors name listed nodes");
        // Destinations have no name in the model: they are numbered in flow order (the If's true branch first), not in
        // the model's hash order, which changes between runs.
        var route = Objects(Named(Objects(e["actions"]), "Route")?["flow"]?["nodes"]).ToList();
        Require(route.Select(n => S(n["name"]) + ":" + (S(n["true"]) is { } t ? t + "/" + S(n["false"]) : S(n["screen"]))).SequenceEqual(new[] { "ToDetail:Destination1/Destination2", "Destination1:Detail", "Destination2:Items" }),
            "unnamed nodes numbered in flow order");

        var widgets = AllWidgets(e["widgets"]).ToList();
        var editor = Named(widgets, "Editor");
        Require(editor is not null && Objects(editor["children"]).Select(w => S(w["name"])).SequenceEqual(new[] { "Hint", "NameInput", "SaveButton" }), "container children");
        Require(Shows(Named(widgets, "Hint"), "\"Name: \" + ItemName") && Shows(Named(widgets, "NameInput"), "ItemName"), "expression and input");
        Require(S(Named(widgets, "SaveButton")?["props"]?["onClick"]) == "Save", "button onClick");
        Require(Named(widgets, "Summary") is { } summary && S(summary["sourceBlock"]) == "Card" && S(summary["args"]?["Caption"]) == "\"Summary\"", "block instance");
        var table = Named(widgets, "ItemTable");
        Require(table is not null && Shows(table, "FetchItems.List") && Objects(table["header"]).Any() && AllWidgets(table["row"]).Any(w => S(w["name"]) == "RowName"), "table header and row");
        Require(Shows(Named(widgets, "RowName"), "FetchItems.List.Current.Item.Name"), "row expression");
    }

    // Verify mode on a ServerAction: keeps default export unchanged, and with verify: true emits
    // GlobalKeys, ordered _writes (including repeated writes to the same variable), _connectors,
    // _types, call/raise _refKey, and resolved expression bindings.
    static void CheckVerify(string dir, List<string> failures)
    {
        var source = Path.Combine(dir, "export-verify-source.oml");
        var spec = Path.Combine(dir, "export-verify.json");
        var output = Path.Combine(dir, "export-verify.oml");
        var services = Model.Services();
        using (var module = services.CreateESpace(SegmentationKind.WebResponsive, "ExportVerifyTest", "", false, services.NewKey()))
            Model.Save(module, source);
        File.WriteAllText(spec, """
            {
              "entities": [{ "name": "Order", "attributes": [
                { "name": "Total", "type": "Decimal" },
                { "name": "Amount", "type": "Decimal", "length": 15, "decimals": 2 }
              ] }],
              "exceptions": ["InvalidOrder"],
              "serverActions": [{
                "name": "CheckOrder",
                "inputs": [{ "name": "Amount", "type": "Decimal" }],
                "locals": [{ "name": "Rec", "type": "Order" }],
                "outputs": [{ "name": "OrderId", "type": "Order Identifier" }],
                "flow": [
                  { "kind": "if", "name": "ValidAmount", "condition": "Amount >= 0", "true": "Prepare", "false": "Reject" },
                  { "kind": "assign", "name": "Prepare", "assign": { "Rec.Total": "0" } },
                  { "kind": "assign", "name": "Overwrite", "assign": { "Rec.Total": "Amount" } },
                  { "kind": "execute", "name": "Save", "action": "CreateOrder", "args": { "Source": "Rec" } },
                  { "kind": "assign", "name": "SetOut", "assign": { "OrderId": "Save.Id" } },
                  { "kind": "raiseException", "name": "Reject", "exception": "InvalidOrder", "message": "\"Invalid\"" }
                ]
              }]
            }
            """);
        var (code, report) = Apply.Execute(source, spec, output);
        if (code != 0) { failures.Add("export (Verify) apply: " + JsonSerializer.Serialize(report)); return; }
        using var built = Model.Load(output);

        var plain = Export.One(built, "CheckOrder");
        void Require(bool ok, string what) { if (!ok) failures.Add("export (Verify): " + what); }
        Require(plain["_format"] is null, "default export must not emit _format");
        Require(plain["_types"] is null, "default export must not emit _types");
        Require(Objects(plain["flow"]?["nodes"]).All(n => n["_writes"] is null), "default export must not emit _writes");

        var v = Export.One(built, "CheckOrder", verify: true);
        Require(S(v["_format"]) == "oml-export-verify-1", "_format");
        Require(!string.IsNullOrEmpty(S(v["_moduleKey"])), "_moduleKey");
        Require(!string.IsNullOrEmpty(S(v["_key"])), "_key");
        var types = v["_types"] as JsonObject;
        Require(types is { Count: >= 2 }, "_types contains entity and identifier");
        var orderType = types?.Select(p => p.Value as JsonObject).FirstOrDefault(t => S(t?["name"]) == "Order");
        var amountField = Named(Objects(orderType?["fields"]), "Amount");
        Require(amountField?["decimals"]?.GetValue<int>() == 2 && amountField?["length"]?.GetValue<int>() == 15, "Order.Amount emits decimals=2 and length=15");
        var totalField = Named(Objects(orderType?["fields"]), "Total");
        Require(totalField?["decimals"]?.GetValue<int>() is >= 0, "Order.Total emits decimals");
        Require(Named(Objects(v["inputs"]), "Amount") is { } amount && !string.IsNullOrEmpty(S(amount["_key"])) && S(amount["_typeKey"]) == "Decimal", "input _key and _typeKey");
        Require(Named(Objects(v["outputs"]), "OrderId") is { } orderId && !string.IsNullOrEmpty(S(orderId["_key"])) && !string.IsNullOrEmpty(S(orderId["_typeKey"])), "output _key and _typeKey");

        var flow = v["flow"] as JsonObject;
        Require(!string.IsNullOrEmpty(S(flow?["_entryKey"])), "_entryKey");
        Require(!string.IsNullOrEmpty(S(flow?["_entryTargetKey"])), "_entryTargetKey");
        Require(flow?["_connectors"] is JsonArray connectors && connectors.Count >= 6, "_connectors");

        var nodes = Objects(flow?["nodes"]).ToList();
        var guard = Named(nodes, "ValidAmount");
        Require(!string.IsNullOrEmpty(S(guard?["_key"])), "if _key");
        Require(guard?["_conditionExpr"]?["resolved"]?.GetValue<bool>() == true, "if _conditionExpr resolved");
        Require(Objects(guard?["_conditionExpr"]?["bindings"]).Any(b => S(b["name"]) == "Amount" && !string.IsNullOrEmpty(S(b["key"]))), "if binding Amount with key");

        var prepare = Named(nodes, "Prepare");
        Require(prepare?["_writes"] is JsonArray { Count: 1 } writes && S(writes[0]?["variable"]) == "Rec.Total" && S(writes[0]?["value"]) == "0" && writes[0]?["variableExpr"]?["resolved"]?.GetValue<bool>() == true, "assign _writes");

        var save = Named(nodes, "Save");
        Require(!string.IsNullOrEmpty(S(save?["_refKey"])), "execute _refKey");
        Require(save?["_args"] is JsonArray { Count: 1 } args && !string.IsNullOrEmpty(S(args[0]?["_paramKey"])) && args[0]?["_expr"]?["resolved"]?.GetValue<bool>() == true, "execute _args");

        var reject = nodes.FirstOrDefault(n => S(n["kind"]) == "raiseException");
        Require(!string.IsNullOrEmpty(S(reject?["_refKey"])), "raise _refKey");
        Require(reject?["_messageExpr"]?["resolved"]?.GetValue<bool>() == true, "raise _messageExpr");
    }
}

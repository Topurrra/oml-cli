using System.Text.Json.Nodes;
using static OmlCli.Migrate.ScreenTranslator;

namespace OmlCli.Tests.Migrate;

// Inside the namespace, so it wins over the namespace OmlCli.Context.
using Context = OmlCli.Migrate.ScreenTranslator.Context;

// The rules of the screen translator (src/Migrate/MigrateScreens.cs), one case per rule group, over hand-built samples in the form Export.cs writes
// (the table at the top of that file): `kind` and `type` on every widget, no `_reads`, empty values left out, expressions as text, node names
// made up where the original had none. Its own collection with MigrateTests: one case turns facts of the translator's static table on and off.
[Collection("migrate")]
public class ScreenTranslatorTests
{
    static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

    // A value of a spec entry by path (keys and array indexes); null when it is not there.
    static JsonNode? At(JsonNode? n, params object[] path)
    {
        foreach (var p in path)
            n = p is int i ? (n as JsonArray is { } a && i < a.Count ? a[i] : null) : (n as JsonObject)?[(string)p];
        return n;
    }

    static string? Text(JsonNode? n, params object[] path) => Run.S(At(n, path));
    static bool Has(List<string> lines, params string[] parts) => lines.Any(l => parts.All(p => l.Contains(p, StringComparison.OrdinalIgnoreCase)));

    // Each case gets its own instance, so the contexts below are never shared.
    readonly Context layout = new("Shop", new Dictionary<string, string> { ["CreateOrUpdateOrder"] = "Order_CreateOrUpdate" },
        new HashSet<string> { "Lang" }, new HashSet<string> { "OrderCard", "Badge" }, "LayoutTopMenu", ["Title", "Actions", "MainContent"]);
    readonly Context plain;

    // Two server calls the merged server action knows the outputs of (used by the merge case and by the site-property case).
    readonly Context mergeCx = new("Shop", new Dictionary<string, string>(), new HashSet<string>(), new HashSet<string>(), null, [],
        ServerOutputs: new Dictionary<string, IReadOnlyDictionary<string, string>> { ["CreateDraft"] = new Dictionary<string, string> { ["Id"] = "Order Identifier" }, ["WriteAudit"] = new Dictionary<string, string>() });

    public ScreenTranslatorTests() => plain = layout with { Layout = null, LayoutPlaceholders = [] };

    [Fact]
    public void Orders_list_screen_with_layout_table_link_and_ajax_refresh()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 1. A list screen: aggregate-only Preparation, layout with placeholders, a table, a link that navigates with an argument,
        //    a button that submits through Ajax, and two actions with an Ajax Refresh node (the export cannot say what it refreshes).
        var orders = Parse("""
        { "kind": "Screen", "name": "Orders", "flow": "MainFlow", "path": "MainFlow/Orders", "moduleKind": "Traditional", "title": "\"Orders\"",
          "inputs": [ { "name": "CustomerId", "type": "Customer Identifier", "mandatory": false, "default": "" } ],
          "locals": [ { "name": "Search", "type": "Text", "default": "\"\"" } ],
          "access": { "anonymous": false, "registered": true, "roles": ["OrderManager"] },
          "styleSheet": ".orders { margin: 0; }", "javaScript": "",
          "preparation": { "complete": true, "nodes": [
            { "kind": "aggregate", "name": "GetOrders", "sources": ["Order"], "filters": ["Order.Name like \"%\" + Search + \"%\""],
              "sorts": [ { "attribute": "Order.Id", "descending": true } ], "maxRecords": "50", "next": "End", "_path": "MainFlow/Orders/Preparation/GetOrders" } ] },
          "actions": [
            { "name": "DoSearch", "_path": "MainFlow/Orders/DoSearch", "flow": { "complete": false,
              "unsupported": [ { "path": "MainFlow/Orders/DoSearch/AjaxRefresh1", "kind": "AjaxRefreshNode", "why": "a spec flow has no Ajax Refresh node (Traditional Web only); the properties that could be read are in _props, but the widgets it refreshes are a list that the reader does not read" } ],
              "nodes": [
                { "kind": "assign", "name": "Reset", "assign": { "Search": "Trim(Search)" }, "next": "AjaxRefresh1", "_path": "MainFlow/Orders/DoSearch/Reset" },
                { "kind": "AjaxRefreshNode", "name": "AjaxRefresh1", "_props": { "Visible": "True" }, "next": "End", "_path": "MainFlow/Orders/DoSearch/AjaxRefresh1" } ] } },
            { "name": "Tidy", "flow": { "complete": false,
              "unsupported": [ { "path": "p", "kind": "AjaxRefreshNode", "why": "a spec flow has no Ajax Refresh node (Traditional Web only); the properties that could be read are in _props, but the widgets it refreshes are a list that the reader does not read" } ],
              "nodes": [
                { "kind": "assign", "name": "A", "assign": { "Search": "\"\"" }, "next": "R" },
                { "kind": "AjaxRefreshNode", "name": "R", "next": "B" },
                { "kind": "assign", "name": "B", "assign": { "Search": "\"x\"" }, "next": "End" } ] } } ],
          "widgets": [ { "kind": "WebBlockInstance", "type": "BlockInstance", "name": "Layout", "props": { "sourceBlock": "Layouts.Main" }, "sourceBlock": "Layouts.Main", "placeholders": {
            "Title": [ { "kind": "WebText", "type": "Text", "props": { "text": "Orders" } } ],
            "MainContent": [
              { "kind": "WebContainer", "type": "Container", "name": "Header", "props": { "style": "\"header\"" }, "children": [
                { "kind": "WebInput", "type": "Input", "name": "SearchInput", "props": { "variable": "Search", "onChange": "DoSearch" } },
                { "kind": "WebButton", "type": "Button", "name": "SearchButton", "props": { "method": "AjaxSubmit", "onClick": "DoSearch" }, "children": [ { "kind": "WebText", "type": "Text", "props": { "text": "Search" } } ] },
                { "kind": "WebExpression", "type": "Expression", "name": "Count", "props": { "value": "OrdersTable.LineCount" } } ] },
              { "kind": "WebTableRecords", "type": "TableRecords", "name": "OrdersTable", "props": { "source": "GetOrders.List", "style": "\"table\"" },
                "header": [ { "kind": "WebCell", "type": "Cell", "children": [ { "kind": "WebText", "type": "Text", "props": { "text": "Name" } } ] } ],
                "row": [ { "kind": "WebCell", "type": "Cell", "children": [
                  { "kind": "WebLink", "type": "Link", "name": "Open", "props": { "method": "Navigate", "onClick": "OrderDetail", "destination": "OrderDetail" }, "args": { "OrderId": "GetOrders.List.Current.Order.Id" },
                    "children": [ { "kind": "WebExpression", "type": "Expression", "props": { "value": "GetOrders.List.Current.Order.Name" } } ] } ] } ] } ] } } ] }
        """);
        var r = Translate(orders, layout);
        Check(r.Status == "partial" && r.Todo.Count == 2 && Has(r.Todo, "DoSearch", "Ajax Refresh", "cannot read which widgets") && Has(r.Todo, "Tidy", "node R"), $"Orders: status {r.Status}, todo [{string.Join(" | ", r.Todo)}] (partial: only the two removed Ajax Refresh nodes are left)");
        var s = r.Spec;
        Check(Text(s, "name") == "Orders" && Text(s, "flow") == "MainFlow" && Text(s, "title") == "\"Orders\"" && Text(s, "styleSheet") == ".orders { margin: 0; }", "Orders: name, flow, title and styleSheet are carried");
        Check(Text(s, "access", "registered") == "true" && Text(s, "access", "roles", 0) == "OrderManager", "Orders: access comes from roles and registered");
        Check(Text(s, "inputs", 0, "name") == "CustomerId" && Text(s, "locals", 0, "default") == "\"\"", "Orders: inputs and locals are carried");
        Check(Text(s, "aggregates", 0, "name") == "GetOrders" && At(s, "aggregates", 0, "kind") is null && At(s, "aggregates", 0, "next") is null && At(s, "aggregates", 0, "_path") is null, "Orders: the aggregate keeps its name and loses connectors and _ keys");
        Check(Text(s, "layout") == "LayoutTopMenu" && Text(s, "placeholders", "Title", 0, "text") == "Orders" && At(s, "placeholders", "MainContent", 1, "type") is { } t && Run.S(t) == "TableRecords", "Orders: widgets go into the placeholders they came from");
        Check(Text(s, "placeholders", "MainContent", 0, "children", 2, "value") == "GetOrders.List.Length", "Orders: Table.LineCount is rewritten to the aggregate count");
        var table = At(s, "placeholders", "MainContent", 1);
        Check(Text(table, "source") == "GetOrders.List" && Text(table, "headerRow", 0, "type") == "HeaderCell" && Text(table, "row", 0, "children", 0, "onClick", "destination") == "OrderDetail"
            && Text(table, "row", 0, "children", 0, "onClick", "args", "OrderId") == "GetOrders.List.Current.Order.Id", "Orders: table keeps source, header cells, row cells and the navigating link with its argument");
        Check(At(s, "actions", 0, "flow")!.AsArray().Count == 1 && Text(s, "actions", 0, "flow", 0, "next") == "End" && At(s, "actions", 0, "flow", 0, "_path") is null, "Orders: an Ajax Refresh node is removed (the export cannot read its widgets) and the connector before it goes to End");
        Check(Text(s, "actions", 1, "flow", 0, "next") == "B" && At(s, "actions", 1, "flow")!.AsArray().Count == 2, "Orders: the connectors around a removed Ajax Refresh are joined");
        Check(Text(s, "placeholders", "MainContent", 0, "children", 1, "onClick") == "DoSearch" && Text(s, "placeholders", "MainContent", 0, "children", 0, "onChange") == "DoSearch", "Orders: submit buttons and inputs call the client action");

        // Layout placeholder with no match, and no layout at all (rule 1).
        var layoutless = Translate(orders, plain);
        Check(At(layoutless.Spec, "layout") is null && At(layoutless.Spec, "placeholders") is null && Text(layoutless.Spec, "widgets", 0, "type") == "Text" && At(layoutless.Spec, "widgets")!.AsArray().Count == 3, "Orders without a layout: one flat widgets list");
        var odd = (JsonObject)orders.DeepClone(); ((JsonObject)At(odd, "widgets", 0, "placeholders")!)["Sidebar"] = JsonNode.Parse("""[ { "kind": "WebText", "type": "Text", "props": { "text": "Side" } } ]""");
        var oddResult = Translate(odd, layout);
        Check(Has(oddResult.Todo, "Sidebar", "MainContent") && Text(oddResult.Spec, "placeholders", "MainContent", 2, "text") == "Side", "Orders with an unmatched placeholder: its content goes to the main placeholder and a Todo says so");

        f.Done();
    }

    [Fact]
    public void Detail_screen_with_edit_record_form_wrapper_message_and_validation()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 2. A detail screen: Edit Record form, save action with a wrapper, feedback message and redirect, validation.
        var detail = Parse("""
        { "kind": "Screen", "name": "OrderDetail", "flow": "MainFlow", "moduleKind": "Traditional", "title": "\"Order\"",
          "inputs": [ { "name": "OrderId", "type": "Order Identifier", "mandatory": true, "default": "" } ], "preparation": { "complete": true, "nodes": [ { "kind": "aggregate", "name": "GetOrder", "sources": ["Order"], "filters": ["Order.Id = OrderId"] } ] },
          "actions": [ { "name": "Save", "flow": { "complete": true, "nodes": [
            { "kind": "execute", "name": "Store", "action": "CreateOrUpdateOrder", "args": { "Source": "OrderForm.Record" }, "next": "Msg", "_ref": "CreateOrUpdateOrder" },
            { "kind": "execute", "name": "Msg", "action": "RichWidgets.Feedback_Message", "_ref": "RichWidgets.Feedback_Message", "args": { "Message": "\"Saved\"", "Type": "Entities.MessageType.Success" }, "next": "Go" },
            { "kind": "destination", "name": "Go", "screen": "Orders", "args": { "CustomerId": "OrderForm.Record.CustomerId" } } ] } } ],
          "widgets": [ { "kind": "WebEditRecord", "type": "EditRecord", "name": "OrderForm", "props": { "sourceRecord": "GetOrder.List.Current.Order" }, "children": [
            { "kind": "WebRow", "type": "Row", "children": [ { "kind": "WebCell", "type": "Cell", "children": [
              { "kind": "WebInput", "type": "Input", "name": "NameInput", "props": { "variable": "OrderForm.Record.Name", "mandatory": "True", "inputType": "Text" } },
              { "kind": "WebInput", "type": "Input", "name": "EmailInput", "props": { "variable": "OrderForm.Record.Email", "validationType": "Email" } },
              { "kind": "WebInput", "type": "Input", "name": "PhoneInput", "props": { "variable": "OrderForm.Record.Phone", "validationType": "Phone Number" } },
              { "kind": "WebExpression", "type": "Expression", "name": "Valid", "props": { "value": "NameInput.Valid and not OrderForm.Valid" } },
              { "kind": "WebButton", "type": "Button", "name": "SaveButton", "props": { "method": "Submit", "onClick": "Save", "confirm": "\"Sure?\"" }, "children": [ { "kind": "WebText", "type": "Text", "props": { "text": "Save" } } ] } ] } ] } ] } ] }
        """);
        var d = Translate(detail, plain);
        Check(d.Status == "translated", "OrderDetail: translated (the record is filled, the confirm text and the phone type are carried)");
        Check(Text(d.Spec, "locals", 0, "name") == "OrderFormRecord" && Text(d.Spec, "locals", 0, "type") == "Order", "OrderDetail: the form gets the local OrderFormRecord of the record's type");
        Check(Text(d.Spec, "actions", 0, "flow", 0, "action") == "Shop.Order_CreateOrUpdate" && Text(d.Spec, "actions", 0, "flow", 0, "args", "Source") == "OrderFormRecord" && Text(d.Spec, "actions", 0, "flow", 0, "name") == "Store", "OrderDetail: the entity action calls the wrapper and <Form>.Record is rewritten in actions");
        Check(d.EntityActions.SequenceEqual(["CreateOrUpdateOrder"]), "OrderDetail: the entity action is recorded");
        Check(Text(d.Spec, "actions", 0, "flow", 1, "kind") == "message" && Text(d.Spec, "actions", 0, "flow", 1, "type") == "success" && Text(d.Spec, "actions", 0, "flow", 1, "message") == "\"Saved\"", "OrderDetail: Feedback_Message becomes a message node with the same text and type");
        Check(Text(d.Spec, "actions", 0, "flow", 2, "kind") == "destination" && Text(d.Spec, "actions", 0, "flow", 2, "args", "CustomerId") == "OrderFormRecord.CustomerId", "OrderDetail: the redirect is kept with rewritten arguments");
        var inputs = At(d.Spec, "widgets", 0, "children")!.AsArray();
        Check(Text(d.Spec, "widgets", 0, "type") == "Form" && Text(inputs[0], "variable") == "OrderFormRecord.Name" && Text(inputs[0], "mandatory") == "True" && At(inputs[0], "inputType") is null, "OrderDetail: the form and the first input are carried (mandatory, no input type for text)");
        Check(Text(inputs[1], "inputType") == "Email" && Text(inputs[2], "inputType") == "Phone Number", "OrderDetail: the Email validation type becomes an input type, Phone Number is passed through as typed");
        Check(Text(inputs[3], "value") == "NameInput.Valid and not OrderForm.Valid" || Text(inputs[3], "value") == "NameInput.Valid and not OrderFormRecord.Valid", "OrderDetail: <Input>.Valid stays");
        Check(d.Todo.Count == 0 && Text(inputs[4], "confirmationMessage") == "\"Sure?\"", $"OrderDetail: the confirm text is carried and the record is filled by code, so nothing is left: [{string.Join(" | ", d.Todo)}]");
        // Rule 2: the form's source is a record of a screen aggregate whose entity is a source: an assign opens its onAfterFetch action.
        Check(Text(d.Spec, "aggregates", 0, "onAfterFetch") == "GetOrderOnAfterFetch" && Text(d.Spec, "actions", 1, "name") == "GetOrderOnAfterFetch" && Text(d.Spec, "actions", 1, "flow", 0, "kind") == "assign"
            && Text(d.Spec, "actions", 1, "flow", 0, "assign", "OrderFormRecord") == "GetOrder.List.Current.Order" && At(d.Spec, "actions", 1, "flow")!.AsArray().Count == 1 && At(d.Spec, "actions", 1, "flow", 0, "next") is null, "OrderDetail: the form record is assigned from the aggregate in its onAfterFetch action");
        var noWrapper = Translate(detail, plain with { Wrappers = new Dictionary<string, string>() });
        Check(noWrapper.EntityActions.SequenceEqual(["CreateOrUpdateOrder"]) && Text(noWrapper.Spec, "actions", 0, "flow", 0, "action") == "CreateOrUpdateOrder" && Has(noWrapper.Todo, "Order_CreateOrUpdate", "wrapper"), "OrderDetail without a wrapper: the node stays, the entity action is recorded and a Todo names the wrapper");

        f.Done();
    }

    [Fact]
    public void Preparation_with_an_if_and_a_server_call_is_the_data_action()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 3. A Preparation with an if and a server call is the data action Preparation (rule 1b).
        var prep = Parse("""
        { "kind": "Screen", "name": "Dash", "flow": "MainFlow", "moduleKind": "Traditional", "preparation": { "complete": true, "nodes": [
            { "kind": "if", "name": "IsAdmin", "condition": "Role", "true": "Load", "false": "End" },
            { "kind": "execute", "name": "Load", "action": "LoadDashboard", "_ref": "LoadDashboard" },
            { "kind": "aggregate", "name": "GetStats", "sources": ["Stat"] } ] },
          "actions": [], "widgets": [ { "kind": "WebText", "type": "Text", "props": { "text": "Hi" } } ] }
        """);
        var pr = Translate(prep, plain);
        Check(pr.Status == "translated" && Text(pr.Spec, "aggregates", 0, "name") == "GetStats" && At(pr.Spec, "onInitialize") is null && At(pr.Spec, "actions") is null && Text(pr.Spec, "widgets", 0, "text") == "Hi"
            && Text(pr.Spec, "dataActions", 0, "name") == "Preparation" && Text(pr.Spec, "dataActions", 0, "flow", 0, "true") == "Load" && Text(pr.Spec, "dataActions", 0, "flow", 1, "action") == "LoadDashboard" && Text(pr.Spec, "dataActions", 0, "flow", 1, "next") == "End",
            $"Dash: an if and a server call are the data action Preparation; the aggregate the logic does not read stays a screen aggregate: {pr.Spec?.ToJsonString()} [{string.Join(" | ", pr.Todo)}]");

        f.Done();
    }

    [Fact]
    public void A_query_in_a_screen_action_goes_into_a_server_action()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 4. A query in a screen action goes into a server action, with the server calls next to it (one request); later nodes read its
        //    outputs <Query>_List (records of the entity itself) and <Query>_Count. A query that reads a widget, or whose records hold several
        //    entities that a later node reads, makes the action a stub; so does an unsupported node.
        var stub = Parse("""
        { "kind": "Screen", "name": "Report", "flow": "MainFlow", "moduleKind": "Traditional", "locals": [ { "name": "Total", "type": "Integer", "default": "" } ],
          "preparation": null,
          "actions": [ { "name": "Calc", "inputs": [ { "name": "Year", "type": "Integer", "mandatory": true } ], "locals": [ { "name": "Tmp", "type": "Integer", "default": "0" } ], "flow": { "complete": true, "nodes": [
            { "kind": "aggregate", "name": "CountOrders", "sources": ["Order"], "filters": ["Order.Year = Year"] }, { "kind": "assign", "name": "Set", "assign": { "Total": "CountOrders.Count" } } ] } },
            { "name": "Odd", "flow": { "complete": false, "unsupported": [ { "path": "x", "kind": "CommitTransactionNode", "why": "a spec flow has no CommitTransactionNode node; the properties that could be read are in _props" } ],
              "nodes": [ { "kind": "CommitTransactionNode", "name": "CommitTransaction1", "next": "End", "_path": "x" } ] } },
            { "name": "Ship", "flow": { "complete": true, "nodes": [
              { "kind": "execute", "name": "Load", "action": "LoadLimit", "next": "Open" },
              { "kind": "aggregate", "name": "Open", "sources": ["Order"], "filters": ["Order.Total < Load.Limit"], "maxRecords": "Session.Max", "next": "Each" },
              { "kind": "forEach", "name": "Each", "recordList": "Open.List", "cycle": "Mark", "next": "End" },
              { "kind": "assign", "name": "Mark", "assign": { "Total": "Total + Open.List.Current.Order.Total" }, "next": "Each" } ] } },
            { "name": "Near", "flow": { "complete": true, "nodes": [
              { "kind": "aggregate", "name": "Find", "sources": ["Order"], "filters": ["Order.Total = TotalInput.Value"], "next": "Use" }, { "kind": "assign", "name": "Use", "assign": { "Total": "Find.Count" }, "next": "End" } ] } },
            { "name": "Lines", "flow": { "complete": true, "nodes": [
              { "kind": "aggregate", "name": "Both", "sources": ["Order", "Line"], "joins": [ { "type": "Only With", "left": "Order", "right": "Line", "condition": "Line.OrderId = Order.Id" } ], "next": "Use" },
              { "kind": "assign", "name": "Use", "assign": { "Total": "Both.List.Current.Line.Amount" }, "next": "End" } ] } } ],
          "widgets": [ { "kind": "WebButton", "type": "Button", "name": "Go", "props": { "method": "Submit", "onClick": "Calc" }, "children": [ { "kind": "WebText", "type": "Text", "props": { "text": "Go" } } ] },
                       { "kind": "Input", "name": "TotalInput", "props": { "variable": "Total" } } ] }
        """);
        var queryCx = plain with
        {
            ClientVariables = new HashSet<string> { "Max" },
            ClientTypes = new Dictionary<string, string> { ["Max"] = "Integer" },
            ServerOutputs = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["LoadLimit"] = new Dictionary<string, string> { ["Limit"] = "Integer" } }
        };
        var st = Translate(stub, queryCx);
        JsonObject? Act(string nm) => (At(st.Spec, "actions") as JsonArray)?.OfType<JsonObject>().FirstOrDefault(x => Text(x, "name") == nm);
        JsonObject? Srv(string nm) => (At(st.Spec, "_serverActions") as JsonArray)?.OfType<JsonObject>().FirstOrDefault(x => Text(x, "name") == nm);
        var calc = Act("Calc"); var calcSrv = Srv("Report_Calc");
        Check(Text(calc, "inputs", 0, "name") == "Year" && Text(calc, "locals", 0, "name") == "Tmp" && At(calc, "flow")!.AsArray().Count == 2
            && Text(calc, "flow", 0, "action") == "Report_Calc" && Text(calc, "flow", 0, "args", "Year") == "Year" && Text(calc, "flow", 0, "next") == "Set"
            && Text(calc, "flow", 1, "assign", "Total") == "CalcOnServer.CountOrders_Count"
            && Text(calcSrv, "inputs", 0, "name") == "Year" && Text(calcSrv, "inputs", 0, "type") == "Integer" && At(calcSrv, "inputs", 1) is null
            && Text(calcSrv, "outputs", 0, "name") == "CountOrders_Count" && Text(calcSrv, "outputs", 0, "type") == "Long Integer"
            && Text(calcSrv, "flow", 0, "kind") == "aggregate" && Text(calcSrv, "flow", 0, "filters", 0) == "Order.Year = Year" && Text(calcSrv, "flow", 0, "next") == "SetOutputs"
            && Text(calcSrv, "flow", 1, "assign", "CountOrders_Count") == "CountOrders.Count",
            $"Report: a query in a screen action is a server action of its own; the action calls it and reads its Count output: {calc?.ToJsonString()} {calcSrv?.ToJsonString()}");
        var ship = Act("Ship"); var shipSrv = Srv("Report_Ship");
        Check(Text(ship, "flow", 0, "action") == "Report_Ship" && Text(ship, "flow", 0, "args", "Max") == "Client.Max" && Text(ship, "flow", 0, "next") == "Each"
            && Text(ship, "flow", 1, "recordList") == "ShipOnServer.Open_List" && Text(ship, "flow", 2, "assign", "Total") == "Total + ShipOnServer.Open_List.Current.Total"
            && Text(shipSrv, "flow", 0, "action") == "LoadLimit" && Text(shipSrv, "flow", 0, "next") == "Open" && Text(shipSrv, "flow", 1, "maxRecords") == "Max"
            && Text(shipSrv, "flow", 1, "filters", 0) == "Order.Total < Load.Limit" && Text(shipSrv, "outputs", 0, "name") == "Open_List" && Text(shipSrv, "outputs", 0, "type") == "List of Order"
            && Text(shipSrv, "flow", 2, "assign", "Open_List") == "Open.List" && At(shipSrv, "outputs", 1) is null,
            $"Report: a server call and the query after it are one server action; the loop reads the list output, whose records are the entity: {ship?.ToJsonString()} {shipSrv?.ToJsonString()}");
        Check(st.Status == "partial" && Text(Act("Near"), "flow", 0, "kind") == "comment" && At(Act("Near"), "flow")!.AsArray().Count == 1 && Srv("Report_Near") is null
            && Has(st.Todo, "Near", "aggregate Find", "could not be moved", "Find reads the widget TotalInput", "returns what the later nodes read (Find.Count)", "replace those reads")
            && Text(Act("Lines"), "flow", 0, "kind") == "comment" && Has(st.Todo, "Lines", "Both.List", "several entities"),
            $"Report: a query that reads a widget, or whose records of several entities are read later, makes a stub and the Todo says why: [{string.Join(" | ", st.Todo)}]");
        Check(Text(st.Spec, "widgets", 0, "onClick") == "Calc" && (Text(Act("Odd"), "flow", 0, "text") ?? "").StartsWith("TODO migrate:") && Has(st.Todo, "Odd", "CommitTransaction"),
            "Report: the button still calls the action; an unsupported node makes a stub with one TODO comment");

        f.Done();
    }

    [Fact]
    public void Assigns_and_ifs_between_server_calls_go_into_the_merged_server_action()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 4a. The Assigns and Ifs between server calls go into the merged server action (one way in, one way out); a variable they write is
        //     an input taken into the output <Var>Value, which the client action copies back. An If that reads a widget stops the run.
        var book = Parse("""
        { "kind": "Screen", "name": "Book", "flow": "MainFlow", "moduleKind": "Traditional", "locals": [ { "name": "Total", "type": "Integer", "default": "" } ],
          "preparation": null,
          "actions": [
            { "name": "Save", "inputs": [ { "name": "Qty", "type": "Integer", "mandatory": true } ], "locals": [ { "name": "Left", "type": "Integer", "default": "0" } ], "flow": { "complete": true, "nodes": [
              { "kind": "execute", "name": "Check", "action": "CheckStock", "args": { "Qty": "Qty" }, "next": "Count" },
              { "kind": "assign", "name": "Count", "assign": { "Left": "Check.Left - Qty" }, "next": "Enough" },
              { "kind": "if", "name": "Enough", "condition": "Left >= 0", "true": "Reserve", "false": "Skip" },
              { "kind": "execute", "name": "Reserve", "action": "ReserveStock", "args": { "Qty": "Qty", "Left": "Left", "Note": "\"Left: \" + Left" }, "next": "Show" },
              { "kind": "assign", "name": "Skip", "assign": { "Total": "0" }, "next": "Show" },
              { "kind": "execute", "name": "Show", "action": "Feedback_Message", "args": { "Message": "\"Left: \" + Left" }, "next": "End" } ] } },
            { "name": "Peek", "flow": { "complete": true, "nodes": [
              { "kind": "execute", "name": "Check", "action": "CheckStock", "args": { "Qty": "1" }, "next": "Ask" },
              { "kind": "if", "name": "Ask", "condition": "QtyInput.Value > Check.Left", "true": "Reserve", "false": "End" },
              { "kind": "execute", "name": "Reserve", "action": "ReserveStock", "args": { "Qty": "1" }, "next": "End" } ] } } ],
          "widgets": [ { "kind": "Input", "name": "QtyInput", "props": { "variable": "Total" } } ] }
        """);
        var bookCx = plain with { ServerOutputs = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["CheckStock"] = new Dictionary<string, string> { ["Left"] = "Integer" }, ["ReserveStock"] = new Dictionary<string, string>() } };
        var bk = Translate(book, bookCx);
        JsonObject? BAct(string nm) => (At(bk.Spec, "actions") as JsonArray)?.OfType<JsonObject>().FirstOrDefault(x => Text(x, "name") == nm);
        var save = BAct("Save"); var saveSrv = (At(bk.Spec, "_serverActions") as JsonArray)?.OfType<JsonObject>().FirstOrDefault(x => Text(x, "name") == "Book_Save");
        Check(Text(save, "flow", 0, "action") == "Book_Save" && Text(save, "flow", 0, "args", "Left") == "Left" && Text(save, "flow", 0, "args", "Qty") == "Qty" && Text(save, "flow", 0, "args", "Total") == "Total"
            && Text(save, "flow", 0, "next") == "SaveOnServerValues" && Text(save, "flow", 1, "assign", "Left") == "SaveOnServer.LeftValue" && Text(save, "flow", 1, "assign", "Total") == "SaveOnServer.TotalValue"
            && Text(save, "flow", 1, "next") == "Show" && Text(save, "flow", 2, "kind") == "message" && At(save, "flow", 3) is null
            && Text(saveSrv, "flow", 0, "assign", "LeftValue") == "Left" && Text(saveSrv, "flow", 0, "assign", "TotalValue") == "Total" && Text(saveSrv, "flow", 0, "next") == "Check"
            && Text(saveSrv, "flow", 2, "assign", "LeftValue") == "Check.Left - Qty" && Text(saveSrv, "flow", 3, "condition") == "LeftValue >= 0"
            && Text(saveSrv, "flow", 3, "true") == "Reserve" && Text(saveSrv, "flow", 3, "false") == "Skip"
            && Text(saveSrv, "flow", 4, "args", "Left") == "LeftValue" && Text(saveSrv, "flow", 4, "args", "Qty") == "Qty" && Text(saveSrv, "flow", 4, "args", "Note") == "\"Left: \" + LeftValue" && Text(saveSrv, "flow", 4, "next") == "End"
            && Text(saveSrv, "flow", 5, "assign", "TotalValue") == "0" && Text(saveSrv, "flow", 5, "next") == "End"
            && Text(saveSrv, "outputs", 0, "name") == "LeftValue" && Text(saveSrv, "outputs", 1, "name") == "TotalValue" && At(saveSrv, "outputs", 2) is null
            && (Text(saveSrv, "description") ?? "").Contains("and the logic between them"),
            $"Book: the Assign and the If between the calls are in one server action; written variables come back as outputs: {save?.ToJsonString()} {saveSrv?.ToJsonString()}");
        Check(Text(BAct("Peek"), "flow", 0, "action") == "CheckStock" && Text(BAct("Peek"), "flow", 1, "condition") == "QtyInput.Value > Check.Left" && At(bk.Spec, "_serverActions", 1) is null,
            $"Book: an If that reads a widget stops the run, so two calls on either side are not merged: {BAct("Peek")?.ToJsonString()}");

        f.Done();
    }

    [Fact]
    public void A_server_function_called_in_the_browser_is_listed_for_the_plan()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 4b. A server function called in the browser is listed for the plan (which copies it as a client function) and the call stays as it is;
        //     one called in an aggregate filter runs on the server and is not listed.
        var fnIn = Parse("""
        { "kind": "Screen", "name": "Prices", "flow": "MainFlow", "moduleKind": "Traditional", "locals": [ { "name": "P", "type": "Integer", "default": "" } ],
          "preparation": { "complete": true, "nodes": [ { "kind": "aggregate", "name": "GetItems", "sources": ["Item"], "filters": ["Item.Price > Cap(P)"] } ] },
          "widgets": [ { "kind": "WebExpression", "type": "Expression", "props": { "value": "Fmt(P) + Other(1)" } } ] }
        """);
        var fnR = Translate(fnIn, plain with { ServerFunctions = new HashSet<string>(["Fmt", "Cap", "Unused"], StringComparer.OrdinalIgnoreCase) });
        Check(Text(fnR.Spec, "_serverFunctions", 0) == "Fmt" && At(fnR.Spec, "_serverFunctions", 1) is null && Text(fnR.Spec, "widgets", 0, "value") == "Fmt(P) + Other(1)"
            && Text(fnR.Spec, "aggregates", 0, "filters", 0) == "Item.Price > Cap(P)",
            $"Prices: a server function called in the browser is listed, one in an aggregate filter is not: {fnR.Spec?.ToJsonString()}");

        f.Done();
    }

    [Fact]
    public void A_web_block_with_a_Notify()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 5. A web block with a Notify; the block has a placeholder and an input.
        var blockInput = Parse("""
        { "kind": "Block", "name": "OrderCard", "flow": "Common", "moduleKind": "Traditional", "inputs": [ { "name": "OrderId", "type": "Order Identifier", "mandatory": true, "default": "" } ], "access": { "anonymous": true, "registered": true }, "preparation": null,
          "actions": [ { "name": "Pick", "flow": { "complete": true, "nodes": [ { "kind": "execute", "name": "Tell", "action": "Notify", "args": { "Message": "\"picked\"" } } ] } } ],
          "widgets": [ { "kind": "WebLink", "type": "Link", "name": "PickLink", "props": { "onClick": "Pick" }, "children": [ { "kind": "WebText", "type": "Text", "props": { "text": "Pick" } } ] }, { "kind": "WebPlaceholder", "type": "Placeholder", "name": "Extra" } ] }
        """);
        var b = Translate(blockInput, layout);
        Check(b.Kind == "Block" && At(b.Spec, "access") is null && At(b.Spec, "layout") is null && At(b.Spec, "title") is null, "OrderCard: a block has no layout, title or access");
        Check(Text(b.Spec, "actions", 0, "flow", 0, "kind") == "triggerEvent" && Text(b.Spec, "actions", 0, "flow", 0, "event") == "Notify" && Text(b.Spec, "actions", 0, "flow", 0, "args", "Message") == "\"picked\""
            && Text(b.Spec, "events", 0, "name") == "Notify" && Text(b.Spec, "events", 0, "inputs", 0, "name") == "Message" && !b.Todo.Any(t => t.Contains("Notify")),
            $"OrderCard: Notify is a triggerEvent of the block's Notify event (input Message): {b.Spec?.ToJsonString()}");
        Check(Text(b.Spec, "widgets", 1, "type") == "Placeholder" && Text(b.Spec, "widgets", 0, "onClick") == "Pick", "OrderCard: widgets and the placeholder are carried");

        f.Done();
    }

    [Fact]
    public void Block_instances_of_a_local_block_another_module_and_an_OnNotify_handler()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 6. Block instances: a local block, one of another module, and an OnNotify handler.
        var inst = Parse("""
        { "kind": "Screen", "name": "Cards", "flow": "MainFlow", "moduleKind": "Traditional", "preparation": null,
          "actions": [ { "name": "Got", "flow": { "complete": true, "nodes": [] } } ],
          "widgets": [
            { "kind": "WebBlockInstance", "type": "BlockInstance", "name": "Card1", "sourceBlock": "OrderCard", "events": { "Notify": "Got" }, "args": { "OrderId": "OrderId" }, "placeholders": { "Extra": [ { "kind": "WebText", "type": "Text", "props": { "text": "x" } } ] } },
            { "kind": "WebBlockInstance", "type": "BlockInstance", "name": "Tip", "sourceBlock": "RichWidgets.Tooltip", "args": { "Text": "\"hi\"" }, "placeholders": { "Content": [ { "kind": "WebText", "type": "Text", "props": { "text": "inner" } } ] } } ] }
        """);
        var i6 = Translate(inst, plain);
        Check(Text(i6.Spec, "widgets", 0, "type") == "BlockInstance" && Text(i6.Spec, "widgets", 0, "sourceBlock") == "OrderCard" && Text(i6.Spec, "widgets", 0, "args", "OrderId") == "OrderId" && Text(i6.Spec, "widgets", 0, "placeholders", "Extra", 0, "text") == "x", "Cards: an instance of a local block keeps its name, args and placeholder content");
        Check(Has(i6.Todo, "Card1", "OnNotify", "events"), "Cards: OnNotify on an instance of a block that is not known to notify is a Todo that names the event");
        // With the block known to call Notify (the plan reads that from the exports), the handler is the instance's Notify event and reads the message as its input.
        var inst2 = Parse(inst.ToJsonString().Replace("\"nodes\":[]", "\"nodes\": [ { \"kind\": \"message\", \"name\": \"Show\", \"message\": \"NotifyGetMessage()\", \"type\": \"info\" } ]"));
        var i6b = Translate(inst2, plain with { NotifyingBlocks = new HashSet<string> { "OrderCard" } });
        Check(Text(i6b.Spec, "widgets", 0, "events", "Notify") == "Got" && !i6b.Todo.Any(t => t.Contains("Card1"))
            && Text(i6b.Spec, "actions", 0, "inputs", 0, "name") == "Message" && Text(i6b.Spec, "actions", 0, "flow", 0, "message") == "Message",
            $"Cards: a Notify handler is the instance's Notify event and NotifyGetMessage() is its input Message: {i6b.Spec?.ToJsonString()} [{string.Join(" | ", i6b.Todo)}]");
        Check(Text(i6.Spec, "widgets", 1, "type") == "Container" && (Text(i6.Spec, "widgets", 1, "children", 0, "text") ?? "").StartsWith("TODO migrate") && Text(i6.Spec, "widgets", 1, "children", 1, "text") == "inner" && Has(i6.Todo, "Tip", "RichWidgets.Tooltip"), "Cards: an instance of a block of another module is a Todo container that keeps its content");
        // A block of a producer migrated earlier: the same block of its Reactive module, with the inputs it has; its Notify event takes the handler.
        var shared = Parse("""
        { "kind": "Screen", "name": "Board", "flow": "MainFlow", "moduleKind": "Traditional", "preparation": null,
          "actions": [ { "name": "Picked", "flow": { "complete": true, "nodes": [ { "kind": "message", "name": "Say", "message": "NotifyGetMessage()", "type": "info" } ] } } ],
          "widgets": [ { "kind": "WebBlockInstance", "type": "BlockInstance", "name": "Card2", "sourceBlock": "SharedWeb.InfoCard", "events": { "Notify": "Picked" },
            "args": { "Title": "\"Hi\"", "Width": "3" }, "placeholders": { "Body": [ { "kind": "WebText", "type": "Text", "props": { "text": "b" } } ] } },
            { "kind": "WebText", "type": "Text", "props": { "text": "after" } } ] }
        """);
        var sh = Translate(shared, plain with
        {
            ProducerBlocks = new Dictionary<string, ProducerBlock>(StringComparer.OrdinalIgnoreCase)
            { ["SharedWeb.InfoCard"] = new("Shared.InfoCard", new HashSet<string>(["Title"], StringComparer.OrdinalIgnoreCase), new HashSet<string>(["Notify"], StringComparer.OrdinalIgnoreCase)) }
        });
        Check(Text(sh.Spec, "widgets", 0, "type") == "BlockInstance" && Text(sh.Spec, "widgets", 0, "sourceBlock") == "Shared.InfoCard" && Text(sh.Spec, "widgets", 0, "args", "Title") == "\"Hi\""
            && At(sh.Spec, "widgets", 0, "args", "Width") is null && Has(sh.Todo, "Card2", "Width", "Shared.InfoCard", "no input")
            && Text(sh.Spec, "widgets", 0, "placeholders", "Body", 0, "text") == "b" && Text(sh.Spec, "widgets", 0, "events", "Notify") == "Picked"
            && Text(sh.Spec, "actions", 0, "inputs", 0, "name") == "Message" && !Has(sh.Todo, "OnNotify"),
            $"Board: a migrated producer's block is used from its Reactive module; an input it lacks is a Todo; Notify is its event: {sh.Spec?.ToJsonString()} [{string.Join(" | ", sh.Todo)}]");

        f.Done();
    }

    [Fact]
    public void Session_variables_with_and_without_a_client_variable()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 7. Session variables, with and without a client variable; a string literal is not touched.
        var sess = Parse("""
        { "kind": "Screen", "name": "Hello", "flow": "MainFlow", "moduleKind": "Traditional", "preparation": null,
          "actions": [ { "name": "Remember", "flow": { "complete": true, "nodes": [ { "kind": "assign", "name": "Keep", "assign": { "Session.Lang": "\"en\"", "Session.Last": "Session.Last + 1" } } ] } } ],
          "widgets": [ { "kind": "WebExpression", "type": "Expression", "name": "Who", "props": { "value": "\"Session.Lang: \" + Session.Lang + Session.UserName + MyEntity.Session" } } ] }
        """);
        var se = Translate(sess, plain);
        Check(Text(se.Spec, "widgets", 0, "value") == "\"Session.Lang: \" + Client.Lang + Session.UserName + MyEntity.Session", "Hello: Session.<client variable> becomes Client.<it>, other session reads and string literals stay");
        Check(Text(se.Spec, "actions", 0, "flow", 0, "assign", "Client.Lang") == "\"en\"" && Text(se.Spec, "actions", 0, "flow", 0, "assign", "Session.Last") == "Session.Last + 1", "Hello: assignment targets are rewritten too");
        Check(se.SessionVariables.Order().SequenceEqual(["Lang", "Last", "UserName"]) && Has(se.Todo, "Session.UserName") && Has(se.Todo, "Session.Last") && !Has(se.Todo, "Session.Lang,"), "Hello: every session variable is recorded and the non-client ones are Todo lines");

        f.Done();
    }

    [Fact]
    public void Widgets_editable_table_unknown_kind_combo_radio_checkbox_image_upload_popup()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 8. Widgets: Editable Table, an unknown kind, a combo box, a radio button, a checkbox, an image, an upload, a popup, an unescaped expression.
        var misc = Parse("""
        { "kind": "Screen", "name": "Misc", "flow": "MainFlow", "moduleKind": "Traditional", "locals": [ { "name": "Pick", "type": "Integer", "default": "" } ], "preparation": { "complete": true, "nodes": [ { "kind": "aggregate", "name": "GetKinds", "sources": ["Kind"] } ] },
          "actions": [], "widgets": [
            { "kind": "WebEditableTable", "type": "EditableTable", "name": "Grid", "children": [ { "kind": "WebText", "type": "Text", "props": { "text": "cell" } } ] },
            { "kind": "WebTabs", "type": "Tabs", "name": "TabSet", "children": [ { "kind": "WebText", "type": "Text", "props": { "text": "kept" } } ] },
            { "kind": "WebCombo", "type": "Combo", "name": "KindBox", "props": { "variable": "Pick", "source": "GetKinds.List", "valueAttribute": "GetKinds.List.Current.Kind.Id", "labelAttribute": "GetKinds.List.Current.Kind.Name", "emptyValue": "\"none\"" } },
            { "kind": "WebRadioButton", "type": "RadioButton", "name": "Opt", "props": { "variable": "Pick", "value": "1" } },
            { "kind": "WebCheckbox", "type": "Checkbox", "name": "Agree", "props": { "variable": "Flag", "visible": "Pick > 0" } },
            { "kind": "WebImage", "type": "Image", "name": "Logo", "props": { "image": "Logo" } },
            { "kind": "WebUpload", "type": "Upload", "name": "File", "props": { "variable": "Data", "fileName": "FileName" } },
            { "kind": "WebPopup", "type": "Popup", "name": "Dlg", "children": [ { "kind": "WebText", "type": "Text", "props": { "text": "inside" } } ] },
            { "kind": "WebExpression", "type": "Expression", "name": "Raw", "props": { "value": "Html", "escapeContent": "No", "visible": "Pick = 1" } },
            { "kind": "WebIf", "type": "If", "name": "Branch", "props": { "condition": "Pick = 1" }, "true": [ { "kind": "WebText", "type": "Text", "props": { "text": "yes" } } ], "false": [ { "kind": "WebText", "type": "Text", "props": { "text": "no" } } ] },
            { "kind": "WebListRecords", "type": "ListRecords", "name": "KindList", "props": { "source": "GetKinds.List" }, "row": [ { "kind": "WebExpression", "type": "Expression", "props": { "value": "GetKinds.List.Current.Kind.Name" } } ] } ] }
        """);
        var m = Translate(misc, plain);
        var w = At(m.Spec, "widgets")!.AsArray();
        Check(m.Status == "partial" && Text(w[0], "type") == "Container" && Text(w[0], "children", 1, "text") == "cell" && Has(m.Todo, "Grid", "Editable Table"), "Misc: an Editable Table is a Todo container that keeps its content");
        Check(Text(w[1], "type") == "Container" && Text(w[1], "children", 1, "text") == "kept" && Has(m.Todo, "TabSet", "Tabs"), "Misc: an unknown kind is a Todo container with its children inside");
        Check(Text(w[2], "type") == "Dropdown" && Text(w[2], "list") == "GetKinds.List" && Text(w[2], "values") == "Kind.Id" && Text(w[2], "labels") == "Kind.Name" && Text(w[2], "emptyValue") == "\"none\"" && !Has(m.Todo, "KindBox"), "Misc: a combo box becomes a Dropdown with option-record labels and values and its empty entry");
        Check(Text(w[3], "type") == "RadioGroup" && Text(w[3], "children", 0, "type") == "RadioButton" && !Has(m.Todo, "Opt"), "Misc: a Radio Button is in a Radio Group of its variable");
        Check(Text(w[4], "type") == "Checkbox" && Text(w[4], "visible") == "Pick > 0" && Text(w[4], "variable") == "Flag", "Misc: Check Box becomes Checkbox with its visibility");
        Check(Text(w[5], "type") == "Image" && Text(w[5], "image") == "Logo", "Misc: an Image keeps its resource name");
        Check(Text(w[6], "type") == "Upload" && Text(w[6], "fileContent") == "Data" && Text(w[6], "fileName") == "FileName", "Misc: an Upload keeps its variables");
        Check(Text(w[7], "type") == "Popup" && Text(w[7], "showPopup") == "DlgShow" && Text(m.Spec, "locals", 1, "name") == "DlgShow", "Misc: a Popup is a Popup with a Boolean local that shows it");
        Check(Text(w[8], "type") == "Container" && Text(w[8], "visible") == "Pick = 1" && Text(w[8], "children", 0, "type") == "Expression" && Has(m.Todo, "Raw", "unescaped"), "Misc: an unescaped Expression is carried in a Container that holds Visible, with a Todo");
        Check(Text(w[9], "type") == "If" && Text(w[9], "trueBranch", 0, "text") == "yes" && Text(w[9], "falseBranch", 0, "text") == "no", "Misc: an If keeps both branches");
        Check(Text(w[10], "type") == "List" && Text(w[10], "source") == "GetKinds.List" && Text(w[10], "children", 0, "value") == "GetKinds.List.Current.Kind.Name", "Misc: List Records becomes a List with the row content");

        f.Done();
    }

    [Fact]
    public void A_query_source_of_another_modules_entity_is_its_plain_name()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 8a. A query source of another module's entity (Prod.Article, as the export qualifies it) is its plain name, as the expressions read it.
        var qualified = Translate(Parse("""
        { "kind": "Screen", "name": "News", "flow": "MainFlow", "moduleKind": "Traditional", "preparation": { "complete": true, "nodes": [ { "kind": "aggregate", "name": "GetArticles", "sources": ["Prod.Article"], "filters": ["Article.Visible"] } ] },
          "widgets": [ { "kind": "WebExpression", "type": "Expression", "props": { "value": "GetArticles.Count" } } ] }
        """), plain);
        Check(Text(qualified.Spec, "aggregates", 0, "sources", 0) == "Article" && Text(qualified.Spec, "aggregates", 0, "filters", 0) == "Article.Visible",
            $"News: a qualified query source is its plain name: {qualified.Spec?.ToJsonString()}");

        f.Done();
    }

    [Fact]
    public void Combo_boxes_with_a_source_entity()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 8b. Combo Boxes with a Source Entity (as oml export writes them): a static entity lists its active records in order, a regular one sorts by
        //     its label; two boxes on one entity share the aggregate; a Source Attribute is the text; a record list gets its entity's identifier as
        //     the value; a special list stays a Todo; an unknown entity is a Todo.
        var comboIn = Parse("""
        { "kind": "Screen", "name": "Pick", "flow": "MainFlow", "moduleKind": "Traditional", "locals": [ { "name": "ColorId", "type": "Color Identifier" }, { "name": "KindId", "type": "Kind Identifier" } ],
          "preparation": { "complete": true, "nodes": [ { "kind": "aggregate", "name": "GetKinds", "sources": ["Kind"] } ] },
          "widgets": [
            { "kind": "ComboBox", "type": "ComboBox", "name": "ColorBox", "props": { "variable": "ColorId", "sourceEntity": "Color", "isMandatory": "False", "width": "300px" } },
            { "kind": "ComboBox", "type": "ComboBox", "name": "KindBox", "props": { "variable": "KindId", "sourceEntity": "Kind", "specialList": "-1, \"(none)\"" } },
            { "kind": "ComboBox", "type": "ComboBox", "name": "CodeBox", "props": { "variable": "KindId", "sourceEntity": "Kind", "sourceAttribute": "Kind.Code" } },
            { "kind": "ComboBox", "type": "ComboBox", "name": "ListBox", "props": { "variable": "KindId", "source": "GetKinds.List", "sourceAttribute": "Kind.Name" } },
            { "kind": "ComboBox", "type": "ComboBox", "name": "OddBox", "props": { "variable": "KindId", "sourceEntity": "Odd" } } ] }
        """);
        var comboCx = plain with
        {
            Entities = new Dictionary<string, EntityInfo> { ["Color"] = new(true, "Id", "Label", "Order", "Is_Active"), ["Kind"] = new(false, "Id", "Name", null, null) },
            StaticRecords = new Dictionary<string, IReadOnlyList<(string Id, IReadOnlyDictionary<string, string> Values)>> { ["Color"] = [("Red", new Dictionary<string, string>()), ("Blue", new Dictionary<string, string>())] }
        };
        var cb = Translate(comboIn, comboCx);
        var cw = At(cb.Spec, "widgets") as JsonArray;
        var cAggs = (At(cb.Spec, "aggregates") as JsonArray ?? []).OfType<JsonObject>().ToDictionary(a => Text(a, "name")!);
        Check(Text(cw, 0, "type") == "Dropdown" && Text(cw, 0, "list") == "GetColorOptions.List" && Text(cw, 0, "values") == "Color.Id" && Text(cw, 0, "labels") == "Color.Label"
            && cAggs.TryGetValue("GetColorOptions", out var colorAgg) && Text(colorAgg, "sources", 0) == "Color" && Text(colorAgg, "filters", 0) == "Color.Is_Active = True" && Text(colorAgg, "sorts", 0, "attribute") == "Color.Order"
            && Text(colorAgg, "maxRecords") == "2" && !Has(cb.Todo, "ColorBox") && !Has(cb.Todo, "GetColorOptions") && Has(cb.Todo, "GetKindOptions", "at most 50"),
            $"Combo: a static Source Entity is an aggregate of its active records in order, Id as value, label as text: {cb.Spec?.ToJsonString()} [{string.Join(" | ", cb.Todo)}]");
        Check(Text(cw, 1, "list") == "GetKindOptions.List" && Text(cw, 1, "labels") == "Kind.Name" && cAggs.TryGetValue("GetKindOptions", out var kindAgg) && kindAgg["filters"] is null
            && Text(kindAgg, "sorts", 0, "attribute") == "Kind.Name" && Has(cb.Todo, "KindBox", "special list") && Text(cw, 2, "list") == "GetKindOptions.List" && Text(cw, 2, "labels") == "Kind.Code" && cAggs.Count == 4,
            $"Combo: a regular Source Entity sorts by its label, boxes share it, a Source Attribute is the text, a special list is a Todo: {cb.Spec?.ToJsonString()} [{string.Join(" | ", cb.Todo)}]");
        Check(Text(cw, 3, "list") == "GetKinds.List" && Text(cw, 3, "values") == "Kind.Id" && Text(cw, 3, "labels") == "Kind.Name" && !Has(cb.Todo, "ListBox")
            && Text(cw, 4, "list") == "GetOddOptions.List" && Has(cb.Todo, "OddBox", "does not know"),
            $"Combo: a record list of an entity gets its identifier as the value; an unknown Source Entity is a Todo: {cb.Spec?.ToJsonString()} [{string.Join(" | ", cb.Todo)}]");

        f.Done();
    }

    [Fact]
    public void Every_node_kind_of_a_client_flow()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 10. Every node kind of a client flow: a server action call that stays as it is, an async JavaScript node, a comment with a made-up name, and the
        //     screen's own JavaScript, carried as a script but with a Todo because it uses jQuery. End nodes are not listed: a connector says "End".
        var flows = Parse("""
        { "kind": "Screen", "name": "Flows", "flow": "MainFlow", "moduleKind": "Traditional", "javaScript": "$('.note').hide();",
          "actions": [ { "name": "Run", "inputs": [ { "name": "Id", "type": "Integer", "mandatory": true, "default": "" } ], "flow": { "complete": true, "nodes": [
            { "kind": "if", "name": "Ok", "condition": "Id > 0", "true": "Each", "false": "Bad", "_path": "p" },
            { "kind": "forEach", "name": "Each", "recordList": "Items.List", "cycle": "Place", "next": "Pick" },
            { "kind": "execute", "name": "Place", "action": "PlaceOrder", "args": { "Id": "Items.List.Current.Item.Id", "Qty": "2" }, "next": "Each", "_ref": "PlaceOrder" },
            { "kind": "switch", "name": "Pick", "cases": [ { "condition": "Id = 1", "next": "Js" } ], "otherwise": "Bad" },
            { "kind": "javaScript", "name": "Js", "javaScript": "alert(1);", "_async": true, "next": "Say" },
            { "kind": "message", "name": "Say", "message": "\"Done\"", "type": "success", "next": "End" },
            { "kind": "raiseException", "name": "Bad", "exception": "InvalidOrder", "message": "\"Bad id\"" },
            { "kind": "comment", "name": "Comment1", "text": "note" } ] } } ] }
        """);
        var fl = Translate(flows, plain);
        var fn = At(fl.Spec, "actions", 0, "flow")!.AsArray();
        Check(fl.Status == "partial" && fl.Todo.Count == 2 && Has(fl.Todo, "FlowsScript", "jQuery") && Text(fl.Spec, "_javaScript") == "$('.note').hide();" && Has(fl.Todo, "Js", "asynchronous"),
            $"Flows: the screen's jQuery JavaScript (carried as a script) and the async JavaScript node are left (a flow of supported nodes is translated whole): [{string.Join(" | ", fl.Todo)}]");
        Check(fn.Count == 8 && Text(fn[0], "kind") == "if" && Text(fn[1], "kind") == "forEach" && Text(fn[1], "recordList") == "Items.List" && Text(fn[2], "action") == "PlaceOrder" && Text(fn[2], "args", "Qty") == "2"
            && Text(fn[3], "cases", 0, "next") == "Js" && Text(fn[3], "otherwise") == "Bad" && Text(fn[4], "kind") == "javaScript" && Text(fn[4], "javaScript") == "alert(1);" && At(fn[4], "_async") is null && Text(fn[4], "next") == "Say"
            && Text(fn[5], "type") == "success" && Text(fn[5], "next") == "End" && Text(fn[6], "kind") == "raiseException" && Text(fn[7], "kind") == "comment" && At(fn[7], "name") is null && At(fn[0], "_path") is null && fl.EntityActions.Count == 0,
            "Flows: if, forEach, a server action call, switch, javaScript, message, raiseException and comment are carried without _ keys");

        f.Done();
    }

    [Fact]
    public void A_preparation_with_logic_runs_in_onInitialize_and_onAfterFetch()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 12. Rule 1: a Preparation with logic. An assign that reads an input comes before the aggregate (onInitialize); an if on the aggregate, a server call and an
        //     assign come after it (the onAfterFetch of that one aggregate). The aggregate keeps its name, so the widgets' expressions work.
        var customers = Parse("""
        { "kind": "Screen", "name": "Customers", "flow": "MainFlow", "moduleKind": "Traditional",
          "inputs": [ { "name": "Prefix", "type": "Text", "mandatory": false, "default": "" }, { "name": "CustomerId", "type": "Customer Identifier", "mandatory": false, "default": "" } ],
          "locals": [ { "name": "Title", "type": "Text", "default": "" }, { "name": "Note", "type": "Text", "default": "" } ],
          "preparation": { "complete": true, "nodes": [
            { "kind": "assign", "name": "SetTitle", "assign": { "Title": "Prefix + \" orders\"" }, "next": "GetOrders" },
            { "kind": "aggregate", "name": "GetOrders", "sources": ["Order"], "filters": ["Order.CustomerId = CustomerId"], "next": "Any" },
            { "kind": "if", "name": "Any", "condition": "GetOrders.List.Empty", "true": "NoOrders", "false": "Stats" },
            { "kind": "execute", "name": "Stats", "action": "LoadStats", "_ref": "LoadStats", "args": { "Count": "GetOrders.List.Length" }, "next": "End" },
            { "kind": "assign", "name": "NoOrders", "assign": { "Note": "\"No orders for \" + Session.Lang" }, "next": "End" } ] },
          "widgets": [ { "kind": "WebExpression", "type": "Expression", "name": "Heading", "props": { "value": "Title" } },
            { "kind": "WebTableRecords", "type": "TableRecords", "name": "OrdersTable", "props": { "source": "GetOrders.List" }, "header": [], "row": [ { "kind": "WebCell", "type": "Cell", "children": [ { "kind": "WebExpression", "type": "Expression", "props": { "value": "GetOrders.List.Current.Order.Id" } } ] } ] } ] }
        """);
        var cu = Translate(customers, plain);
        var cs = cu.Spec;
        Check(cu.Status == "partial" && cu.Todo.Count == 1 && Has(cu.Todo, "Stats", "OnInitialize", "GetOrdersOnAfterFetch", "request", "data action"), $"Customers: the only Todo is the server call in the handlers: [{string.Join(" | ", cu.Todo)}]");
        Check(Text(cs, "onInitialize") == "OnInitialize" && Text(cs, "aggregates", 0, "name") == "GetOrders" && Text(cs, "aggregates", 0, "onAfterFetch") == "GetOrdersOnAfterFetch" && At(cs, "actions")!.AsArray().Count == 2, "Customers: onInitialize and the aggregate's onAfterFetch name two actions of the screen");
        var init = At(cs, "actions")!.AsArray().First(a => Text(a, "name") == "OnInitialize"); var after = At(cs, "actions")!.AsArray().First(a => Text(a, "name") == "GetOrdersOnAfterFetch");
        Check(At(init, "flow")!.AsArray().Count == 1 && Text(init, "flow", 0, "name") == "SetTitle" && Text(init, "flow", 0, "assign", "Title") == "Prefix + \" orders\"" && Text(init, "flow", 0, "next") == "End", "Customers: onInitialize holds the assign, which leaves the flow (End) where the aggregate and the later nodes were");
        Check(At(after, "flow")!.AsArray().Count == 3 && Text(after, "flow", 0, "name") == "Any" && Text(after, "flow", 0, "kind") == "if" && Text(after, "flow", 0, "true") == "NoOrders" && Text(after, "flow", 0, "false") == "Stats"
            && Text(after, "flow", 1, "kind") == "execute" && Text(after, "flow", 1, "action") == "LoadStats" && Text(after, "flow", 1, "next") == "End" && Text(after, "flow", 2, "assign", "Note") == "\"No orders for \" + Client.Lang" && Text(after, "flow", 2, "next") == "End", "Customers: the onAfterFetch action starts at the if and keeps its branches, the server call and the assign, with explicit connectors");

        //    The cases Lift cannot prove become the data action Preparation (the Traditional order, on the server); one that navigates stays a Todo.
        JsonObject Prep(string nodes, string locals = "", string widgets = "") => Parse("{ \"kind\": \"Screen\", \"name\": \"P\", \"flow\": \"MainFlow\", \"moduleKind\": \"Traditional\", " + locals + "\"preparation\": { \"complete\": true, \"nodes\": [" + nodes + "] }, \"widgets\": [" + widgets + "] }");
        var dataCx = plain with { ServerOutputs = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["LoadLimit"] = new Dictionary<string, string> { ["Limit"] = "Integer" } } };
        string Kinds(JsonNode? flow) => string.Join(",", (flow as JsonArray ?? []).OfType<JsonObject>().Select(n => Text(n, "name") ?? Text(n, "kind")));
        var two = Translate(Prep("""
            { "kind": "aggregate", "name": "GetA", "sources": ["A"], "next": "GetB" }, { "kind": "aggregate", "name": "GetB", "sources": ["B"], "next": "Sum" },
            { "kind": "assign", "name": "Sum", "assign": { "Total": "GetA.List.Length + GetB.List.Length" }, "next": "End" }
            """, "\"locals\": [ { \"name\": \"Total\", \"type\": \"Integer\" } ], "), dataCx);
        Check(two.Status == "translated" && At(two.Spec, "aggregates") is null && Text(two.Spec, "dataActions", 0, "name") == "Preparation" && Kinds(At(two.Spec, "dataActions", 0, "flow")) == "StartValues,GetA,GetB,Sum"
            && Text(two.Spec, "dataActions", 0, "flow", 0, "assign", "TotalValue") == "Total" && Text(two.Spec, "dataActions", 0, "flow", 3, "assign", "TotalValue") == "GetA.List.Length + GetB.List.Length"
            && Text(two.Spec, "dataActions", 0, "outputs", 0, "name") == "TotalValue" && Text(two.Spec, "dataActions", 0, "onAfterFetch") == "PreparationOnAfterFetch"
            && Text(two.Spec, "actions", 0, "flow", 0, "assign", "Total") == "Preparation.TotalValue",
            $"Data action: two aggregates read by the logic go in, the local is an output copied back after the fetch: {two.Spec?.ToJsonString()} [{string.Join(" | ", two.Todo)}]");
        var sqlPrep = Translate(Prep("""
            { "kind": "sql", "name": "Raw", "sql": "SELECT {Order}.* FROM {Order} WHERE {Order}.[Total] > @Min", "params": [ { "name": "Min", "type": "Integer", "value": "Load.Limit" } ], "outputs": ["Order"], "next": "Load" },
            { "kind": "execute", "name": "Load", "action": "LoadLimit", "next": "GetX" }, { "kind": "aggregate", "name": "GetX", "sources": ["X"], "next": "End" }
            """, "", """
                    { "kind": "WebTableRecords", "type": "TableRecords", "name": "Rows", "props": { "source": "Raw.List" }, "header": [], "row": [ { "kind": "WebCell", "type": "Cell", "children": [ { "kind": "WebExpression", "type": "Expression", "props": { "value": "Raw.List.Current.Order.Total + Load.Limit" } } ] } ] },
                    { "kind": "WebExpression", "type": "Expression", "props": { "value": "Rows.List.Length" } }
                    """), dataCx);
        Check(sqlPrep.Status == "translated" && Text(sqlPrep.Spec, "aggregates", 0, "name") == "GetX" && Kinds(At(sqlPrep.Spec, "dataActions", 0, "flow")) == "Raw,Load,SetOutputs"
            && Text(sqlPrep.Spec, "dataActions", 0, "flow", 1, "next") == "SetOutputs" && Text(sqlPrep.Spec, "dataActions", 0, "flow", 0, "params", 0, "value") == "Load.Limit"
            && Text(sqlPrep.Spec, "dataActions", 0, "outputs", 0, "name") == "RawList" && Text(sqlPrep.Spec, "dataActions", 0, "outputs", 0, "type") == "List of Order"
            && Text(sqlPrep.Spec, "dataActions", 0, "outputs", 1, "name") == "Load_Limit" && Text(sqlPrep.Spec, "dataActions", 0, "flow", 2, "assign", "RawList") == "Raw.List"
            && Text(sqlPrep.Spec, "widgets", 0, "source") == "Preparation.RawList" && Text(sqlPrep.Spec, "widgets", 0, "row", 0, "children", 0, "value") == "Preparation.RawList.Current.Total + Preparation.Load_Limit"
            && Text(sqlPrep.Spec, "widgets", 1, "value") == "Preparation.RawList.Length" && At(sqlPrep.Spec, "actions") is null,
            $"Data action: SQL and a server call; what the screen reads of them are outputs (List.Current.Order.X is List.Current.X): {sqlPrep.Spec?.ToJsonString()} [{string.Join(" | ", sqlPrep.Todo)}]");
        var refetch = Translate(Prep("""
            { "kind": "assign", "name": "Clean", "assign": { "Search": "Trim(Search)" }, "next": "Load" }, { "kind": "execute", "name": "Load", "action": "LoadLimit", "next": "GetX" },
            { "kind": "aggregate", "name": "GetX", "sources": ["X"], "filters": ["X.Name like Search"], "next": "GetY" }, { "kind": "aggregate", "name": "GetY", "sources": ["Y"], "maxRecords": "Load.Limit", "next": "End" }
            """, "\"locals\": [ { \"name\": \"Search\", \"type\": \"Text\" } ], "), dataCx);
        Check(refetch.Status == "translated" && Text(refetch.Spec, "aggregates", 0, "name") == "GetX" && Text(refetch.Spec, "aggregates", 0, "fetch") == "onDemand" && At(refetch.Spec, "aggregates", 1) is null
            && Kinds(At(refetch.Spec, "dataActions", 0, "flow")) == "StartValues,Clean,Load,GetY" && Text(refetch.Spec, "dataActions", 0, "flow", 1, "assign", "SearchValue") == "Trim(SearchValue)"
            && Text(refetch.Spec, "dataActions", 0, "flow", 2, "next") == "GetY" && Text(refetch.Spec, "actions", 0, "flow", 1, "dataSource") == "GetX",
            $"Data action: an aggregate that reads an assigned local fetches after it, one that reads a node's output goes in: {refetch.Spec?.ToJsonString()} [{string.Join(" | ", refetch.Todo)}]");
        var away = Translate(Prep("""
            { "kind": "if", "name": "Gone", "condition": "Flag", "true": "Away", "false": "GetX" }, { "kind": "destination", "name": "Away", "screen": "Home" },
            { "kind": "aggregate", "name": "GetX", "sources": ["X"], "next": "Use" }, { "kind": "assign", "name": "Use", "assign": { "N": "GetX.List.Length" }, "next": "End" }
            """), plain);
        Check(away.Status == "partial" && At(away.Spec, "dataActions") is null && At(away.Spec, "actions") is null && At(away.Spec, "aggregates")!.AsArray().Count == 1
            && Has(away.Todo, "Preparation logic was not translated", "aggregates were kept", "ends in a Destination", "destination Away", "cannot run in a data action"),
            $"A Preparation that navigates: kept the aggregates, left the logic, said why for both ways: [{string.Join(" | ", away.Todo)}]");

        f.Done();
    }

    [Fact]
    public void Forms_are_filled_from_a_record_an_input_a_local_or_nothing()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 13. Rule 2: forms. A record of a screen aggregate (done above, in OrderDetail); an input is the local's default; a local is copied at initialize unless the
        //     Preparation assigns it; an aggregate's own record binds the form directly (Reactive scaffolding); a function result or an unknown source stay Todo lines.
        var forms = Parse("""
        { "kind": "Screen", "name": "Forms", "flow": "MainFlow", "moduleKind": "Traditional",
          "inputs": [ { "name": "Seed", "type": "Order", "mandatory": false, "default": "" } ], "locals": [ { "name": "Draft", "type": "Order", "default": "" }, { "name": "Built", "type": "Order", "default": "" } ],
          "preparation": { "complete": true, "nodes": [ { "kind": "aggregate", "name": "GetOrder", "sources": ["Order"], "next": "Make" }, { "kind": "assign", "name": "Make", "assign": { "Built.Name": "\"x\"" }, "next": "End" } ] },
          "widgets": [
            { "kind": "WebEditRecord", "type": "EditRecord", "name": "FromInput", "props": { "sourceRecord": "Seed" } },
            { "kind": "WebEditRecord", "type": "EditRecord", "name": "FromLocal", "props": { "sourceRecord": "Draft" } },
            { "kind": "WebEditRecord", "type": "EditRecord", "name": "FromBuilt", "props": { "sourceRecord": "Built" } },
            { "kind": "WebEditRecord", "type": "EditRecord", "name": "FromCurrent", "props": { "sourceRecord": "GetOrder.List.Current" } },
            { "kind": "WebEditRecord", "type": "EditRecord", "name": "FromOther", "props": { "sourceRecord": "Lookup.Record" } } ] }
        """);
        var fo = Translate(forms, plain);
        Check(Text(fo.Spec, "locals", 2, "name") == "FromInputRecord" && Text(fo.Spec, "locals", 2, "default") == "Seed" && Text(fo.Spec, "locals", 2, "type") == "Order", "Forms: an input of the same type is the record local's default");
        Check(Text(fo.Spec, "onInitialize") == "OnInitialize" && Text(fo.Spec, "actions", 0, "flow", 0, "assign", "FromLocalRecord") == "Draft", "Forms: a local that nothing assigns is copied in onInitialize");
        Check(fo.Todo.Count == 3 && Has(fo.Todo, "FromBuilt", "FromBuiltRecord") && !fo.Todo.Any(t => t.Contains("FromCurrent")) && Has(fo.Todo, "FromOther", "Lookup.Record")
            && !(At(fo.Spec, "locals") as JsonArray)!.OfType<JsonObject>().Any(l => Text(l, "name") == "FromCurrentRecord"),
            $"Forms: a local the Preparation assigns and an unknown source are Todo lines; the aggregate's own record binds the form without a local: [{string.Join(" | ", fo.Todo)}]");
        Check(At(fo.Spec, "actions")!.AsArray().Count == 1 && Text(fo.Spec, "actions", 0, "flow", 0, "name") == "FillFromLocalRecord" && Text(fo.Spec, "actions", 0, "flow", 1, "name") == "Make", "Forms: the Preparation's own logic (Make) is onInitialize, and the fill is its first node, connected to it");

        f.Done();
    }

    [Fact]
    public void Ajax_refresh_with_targets_becomes_refreshData()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 14. Rule 3: an Ajax Refresh node with `_targets`: a table fed by an aggregate, a container holding two lists, a container fed by nothing, no targets, a name
        //     that is not a widget.
        const string ajaxWhy = "a spec flow has no Ajax Refresh node (Traditional Web only); the properties that could be read are in _props";
        string RefreshAction(string name, string targets) => $$"""
            { "name": "{{name}}", "flow": { "complete": false, "unsupported": [ { "path": "p", "kind": "AjaxRefreshNode", "why": "{{ajaxWhy}}" } ], "nodes": [
              { "kind": "assign", "name": "Set", "assign": { "Msg": "\"x\"" }, "next": "Ajax" },
              { "kind": "AjaxRefreshNode", "name": "Ajax", "_props": { "Visible": "True" }{{targets}}, "next": "End" } ] } }
            """;
        var refresh = Parse("""
        { "kind": "Screen", "name": "Refresh", "flow": "MainFlow", "moduleKind": "Traditional", "locals": [ { "name": "Msg", "type": "Text", "default": "" } ],
          "preparation": { "complete": true, "nodes": [ { "kind": "aggregate", "name": "GetOrders", "sources": ["Order"], "next": "GetCustomers" }, { "kind": "aggregate", "name": "GetCustomers", "sources": ["Customer"], "next": "End" } ] },
          "actions": [ ACTIONS ],
          "widgets": [
            { "kind": "WebTableRecords", "type": "TableRecords", "name": "OrdersTable", "props": { "source": "GetOrders.List" }, "header": [], "row": [] },
            { "kind": "WebContainer", "type": "Container", "name": "Panel", "children": [
              { "kind": "WebListRecords", "type": "ListRecords", "name": "OrderList", "props": { "source": "GetOrders.List" }, "row": [] },
              { "kind": "WebListRecords", "type": "ListRecords", "name": "CustomerList", "props": { "source": "GetCustomers.List" }, "row": [] } ] },
            { "kind": "WebContainer", "type": "Container", "name": "Plain", "children": [ { "kind": "WebExpression", "type": "Expression", "props": { "value": "Msg" } } ] } ] }
        """.Replace("ACTIONS", string.Join(",\n", new[] {
            RefreshAction("ToTable", ", \"_targets\": { \"Widget\": \"OrdersTable\" }"), RefreshAction("ToPanel", ", \"_targets\": { \"Widgets\": [\"Panel\"] }"),
            RefreshAction("ToPlain", ", \"_targets\": { \"Widget\": \"Plain\" }"), RefreshAction("ToNothing", ""), RefreshAction("ToGhost", ", \"_targets\": { \"Widget\": \"Ghost\" }") })));
        var rf = Translate(refresh, plain);
        var rfa = At(rf.Spec, "actions")!.AsArray();
        Check(rfa.Count == 5 && At(rfa[0], "flow")!.AsArray().Count == 2 && Text(rfa[0], "flow", 0, "next") == "Ajax" && Text(rfa[0], "flow", 1, "kind") == "refreshData" && Text(rfa[0], "flow", 1, "dataSource") == "GetOrders" && Text(rfa[0], "flow", 1, "next") == "End" && Text(rfa[0], "flow", 1, "name") == "Ajax",
            "Refresh: a table fed by an aggregate becomes a refreshData node of that aggregate, in the node's place");
        Check(At(rfa[1], "flow")!.AsArray().Count == 3 && Text(rfa[1], "flow", 0, "next") == "Ajax_GetOrders" && Text(rfa[1], "flow", 1, "dataSource") == "GetOrders" && Text(rfa[1], "flow", 1, "next") == "Ajax_GetCustomers"
            && Text(rfa[1], "flow", 2, "dataSource") == "GetCustomers" && Text(rfa[1], "flow", 2, "next") == "End", "Refresh: a container that holds two lists gives two refreshData nodes in a chain");
        Check(At(rfa[2], "flow")!.AsArray().Count == 1 && Text(rfa[2], "flow", 0, "next") == "End" && At(rfa[2], "flow", 0, "_path") is null, "Refresh: a container fed by nothing that needs refreshing is removed without a Todo");
        Check(At(rfa[3], "flow")!.AsArray().Count == 1 && At(rfa[4], "flow")!.AsArray().Count == 1 && rf.Todo.Count == 2 && Has(rf.Todo, "ToNothing", "cannot read which widgets") && Has(rf.Todo, "ToGhost", "Ghost") && !Has(rf.Todo, "ToTable") && !Has(rf.Todo, "ToPlain"),
            $"Refresh: no `_targets`, or a name that is not a widget, removes the node with a Todo: [{string.Join(" | ", rf.Todo)}]");

        f.Done();
    }

    [Fact]
    public void The_table_of_widget_facts_writes_the_value_under_its_key()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 15. Rule 5: the table of widget facts. Every fact is there; turning one on writes the value under the key instead of a Todo.
        var facts = new[] { "confirm", "linkUrl", "icon", "radioGroup", "moreInputTypes", "prompt", "maxLength", "validationMessage", "isDefault", "imageUrl", "imageSize", "tableSort", "tablePaging", "dropdownEmpty" };
        var on = new[] { "confirm", "icon", "radioGroup", "moreInputTypes", "prompt", "maxLength", "isDefault", "imageSize", "dropdownEmpty" };
        Check(facts.All(Run.SpecKeys.ContainsKey) && Run.SpecKeys.Count == facts.Length && Run.SpecKeys.Where(kv => kv.Value is null).Select(kv => kv.Key).Order().SequenceEqual(facts.Except(on).Order()), "Facts: every widget fact is in the table; the ones with a known spec key are on, the others are null");
        var widgetFacts = Parse("""
        { "kind": "Screen", "name": "Facts", "flow": "MainFlow", "moduleKind": "Traditional", "preparation": null, "actions": [ { "name": "Act", "flow": { "complete": true, "nodes": [] } } ],
          "widgets": [
            { "kind": "WebButton", "type": "Button", "name": "Go", "props": { "method": "Submit", "onClick": "Act", "confirm": "\"Sure?\"", "isDefault": "True" }, "children": [ { "kind": "WebText", "type": "Text", "props": { "text": "Go" } } ] },
            { "kind": "WebLink", "type": "Link", "name": "Site", "props": { "url": "\"https://example.com\"" }, "children": [ { "kind": "WebText", "type": "Text", "props": { "text": "Site" } } ] },
            { "kind": "WebIcon", "type": "Icon", "name": "Star", "props": { "icon": "\"star\"" } },
            { "kind": "WebInput", "type": "Input", "name": "Phone", "props": { "variable": "PhoneNo", "validationType": "Phone Number", "validationMessage": "\"Bad\"", "prompt": "\"Phone\"", "maxLength": "20" } },
            { "kind": "WebImage", "type": "Image", "name": "Pic", "props": { "url": "\"https://example.com/a.png\"", "width": "100", "height": "50" } },
            { "kind": "WebRadioButton", "type": "RadioButton", "name": "Opt", "props": { "variable": "Pick", "value": "1" } } ] }
        """);
        var before = Translate(widgetFacts, plain);
        var bw = At(before.Spec, "widgets")!.AsArray();
        Check(before.Todo.Count == 3 && Has(before.Todo, "Site", "https://example.com", "AdvancedHtml") && Has(before.Todo, "Phone", "validation message", "ValidationMessage") && Has(before.Todo, "Pic", "image at")
            && Text(bw[5], "type") == "RadioGroup" && Text(bw[5], "variable") == "Pick" && Text(bw[5], "children", 0, "type") == "RadioButton" && Text(bw[5], "children", 0, "value") == "1"
            && Text(bw[0], "confirmationMessage") == "\"Sure?\"" && Text(bw[0], "isDefault") == "true" && Text(bw[2], "icon") == "\"star\"" && Text(bw[3], "inputType") == "Phone Number" && Text(bw[3], "prompt") == "\"Phone\"" && Text(bw[3], "maxLength") == "20"
            && Text(bw[4], "attributes", "width") == "100" && Text(bw[4], "attributes", "height") == "50", $"Facts: the facts with a key are written, the others are Todo lines with a hint: [{string.Join(" | ", before.Todo)}]");
        var saved = new Dictionary<string, string?>(Run.SpecKeys);
        try
        {
            foreach (var fact in new[] { "linkUrl", "validationMessage", "imageUrl" }) Run.SpecKeys[fact] = fact + "Key";
            Run.SpecKeys["radioGroup"] = "RadioGroup";
            var after2 = Translate(widgetFacts, plain);
            var wf = At(after2.Spec, "widgets")!.AsArray();
            Check(after2.Todo.Count == 0 && Text(wf[1], "linkUrlKey") == "\"https://example.com\"" && Text(wf[3], "validationMessageKey") == "\"Bad\"" && Text(wf[4], "imageUrlKey") == "\"https://example.com/a.png\"" && Text(wf[5], "type") == "RadioGroup" && Text(wf[5], "variable") == "Pick",
                $"Facts: turning a fact on is one table entry: the value is written under the key and the Todo goes: [{string.Join(" | ", after2.Todo)}]");
        }
        finally { foreach (var (k, v) in saved) Run.SpecKeys[k] = v; }

        f.Done();
    }

    [Fact]
    public void Emails_are_translated_or_go_to_the_worklist()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 9. An email without Preparation logic is translated (the spec's emails key); one whose Preparation loads data, another module kind
        //    and a failed export are worklist entries.
        var email = Translate(Parse("""
        { "kind": "Email", "name": "Welcome", "flow": "Emails", "moduleKind": "Traditional", "subject": "\"Hello \" + Name", "inputs": [ { "name": "Name", "type": "Text" } ],
          "widgets": [ { "kind": "InlineExpression", "type": "Expression", "props": { "value": "\"Hi \" + Name", "escapeContent": "True" } }, { "kind": "Text", "props": { "value": "Thanks" } } ] }
        """), layout);
        Check(email.Spec is not null && email.Status == "translated" && email.Kind == "Email" && Text(email.Spec, "subject") == "\"Hello \" + Name" && Text(email.Spec, "flow") == "Emails"
            && Text(email.Spec, "inputs", 0, "name") == "Name" && Text(email.Spec, "widgets", 0, "value") == "\"Hi \" + Name" && Text(email.Spec, "widgets", 1, "text") == "Thanks",
            $"Welcome: an email without Preparation logic is translated: {email.Spec?.ToJsonString()} [{string.Join(" | ", email.Todo)}]");
        var loading = Translate(Parse("""
        { "kind": "Email", "name": "Invoice", "moduleKind": "Traditional", "subject": "\"Invoice\"",
          "preparation": { "complete": true, "nodes": [ { "kind": "aggregate", "name": "GetLines", "sources": ["Line"] } ] } }
        """), layout);
        Check(loading.Spec is null && loading.Status == "worklist" && Has(loading.Todo, "Invoice", "Preparation", "pass it as inputs", "emails key"), "Invoice: an email whose Preparation loads data stays on the worklist");
        var reactive = Translate(Parse("""{ "kind": "Screen", "name": "R", "moduleKind": "Reactive" }"""), layout);
        Check(reactive.Spec is null && reactive.Status == "worklist", "R: a Reactive element is not translated");
        var failed = Translate(Parse("""{ "element": "X", "name": "X", "kind": "Screen", "error": "no such screen" }"""), layout);
        Check(failed.Spec is null && failed.Status == "worklist", "X: an element that failed to export is a worklist entry");
        var broken = Translate(Parse("""{ "kind": "Screen", "name": "Broken", "moduleKind": "Traditional", "actions": [ { "name": "A", "flow": "not an object" } ], "widgets": "no" }"""), layout);
        Check(broken.Status is "partial" or "worklist", "Broken: an unreadable input does not throw");

        f.Done();
    }

    [Fact]
    public void The_export_sample_of_a_Traditional_screen()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 11. tests/export-sample.json (copied next to the test assembly).
        //     No layout, the block WebCard is local, the entity action has its wrapper: the form's record is a local, so onInitialize copies it. The two "method
        //     could not be read" notes are not Todo lines: a screen destination is a Navigate, an action an ordinary Submit.
        var sampleContext = new Context("Shop", new Dictionary<string, string> { ["CreateOrUpdateWebItem"] = "WebItem_CreateOrUpdate" }, new HashSet<string>(), new HashSet<string> { "WebCard" }, null, []);
        var sm = Translate(Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "export-sample.json"))), sampleContext);
        var ss = sm.Spec;
        Check(sm.Status == "translated" && sm.Todo.Count == 0, $"Sample: nothing is left (the form's record is a local, copied at initialize): [{string.Join(" | ", sm.Todo)}]");
        Check(Text(ss, "onInitialize") == "OnInitialize" && Text(ss, "actions", 1, "name") == "OnInitialize" && Text(ss, "actions", 1, "flow", 0, "assign", "ItemFormRecord") == "Item", "Sample: the form record is copied from the local Item in onInitialize");
        Check(Text(ss, "name") == "WebItems" && Text(ss, "flow") == "MainFlow" && Text(ss, "title") == "\"Web items\"" && Text(ss, "access", "registered") == "true" && Text(ss, "locals", 1, "name") == "Item" && Text(ss, "locals", 2, "name") == "ItemFormRecord" && Text(ss, "locals", 2, "type") == "WebItem", "Sample: element facts and the form's record local");
        Check(Text(ss, "aggregates", 0, "name") == "FetchItems" && Text(ss, "aggregates", 0, "sources", 0) == "WebItem" && Text(ss, "aggregates", 0, "maxRecords") == "10" && At(ss, "aggregates", 0, "_path") is null, "Sample: the Preparation aggregate");
        Check(Text(ss, "actions", 0, "flow", 0, "assign", "Item.Name") == "ItemName" && Text(ss, "actions", 0, "flow", 1, "action") == "Shop.WebItem_CreateOrUpdate" && Text(ss, "actions", 0, "flow", 1, "next") == "End" && sm.EntityActions.SequenceEqual(["CreateOrUpdateWebItem"]), "Sample: the Save action, its entity action through the wrapper");
        Check(Text(ss, "widgets", 0, "type") == "Container" && Text(ss, "widgets", 0, "style") == "\"editor\"" && Text(ss, "widgets", 0, "children", 0, "variable") == "ItemName" && Text(ss, "widgets", 0, "children", 1, "onClick") == "Save" && Text(ss, "widgets", 0, "children", 1, "children", 0, "text") == "Save", "Sample: container, input and the button whose method is inferred");
        Check(Text(ss, "widgets", 1, "type") == "BlockInstance" && Text(ss, "widgets", 1, "sourceBlock") == "WebCard" && Text(ss, "widgets", 1, "args", "Caption") == "\"Summary\"", "Sample: the block instance");
        Check(Text(ss, "widgets", 2, "type") == "If" && Text(ss, "widgets", 2, "condition") == "not FetchItems.List.Empty" && Text(ss, "widgets", 2, "trueBranch", 0, "source") == "FetchItems.List" && Text(ss, "widgets", 2, "falseBranch", 0, "text") == "No items"
            && Text(ss, "widgets", 2, "trueBranch", 0, "row", 0, "children", 0, "onClick", "destination") == "WebDetail" && Text(ss, "widgets", 2, "trueBranch", 0, "row", 0, "children", 0, "onClick", "args", "ItemId") == "FetchItems.List.Current.WebItem.Id", "Sample: the If with a table in its true branch and the navigating link");
        Check(Text(ss, "widgets", 3, "type") == "List" && Text(ss, "widgets", 3, "source") == "FetchItems.List" && Text(ss, "widgets", 4, "type") == "Form" && Text(ss, "widgets", 4, "children", 0, "text") == "Edit item", "Sample: the list and the form (rows and cells are flattened)");

        f.Done();
    }

    [Fact]
    public void Layout_and_traditional_only_properties()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 16. Layout and Traditional-only properties, the block preview, a plain HTML table, the Ajax link method and an image named only "Web".
        var lay = Translate(Parse("""
        { "kind": "Block", "name": "Panel", "flow": "Common", "path": "Common/Panel", "access": {}, "widgets": [
          { "kind": "Container", "name": "Box", "props": { "align": "Center", "width": "40char", "display": "ShowBox", "example": "x", "isAjaxRefreshed": "False" }, "children": [] },
          { "kind": "If", "props": { "condition": "\"InWebBlockPreview\"=\"True\"" }, "true": [ { "kind": "Image", "type": "Web", "props": { "type": "Static" } } ],
            "false": [ { "kind": "Expression", "props": { "value": "Total", "example": "1 2 3" } } ] },
          { "kind": "Table", "props": { "width": "100%", "cellSpacing": "0" }, "children": [
            { "kind": "TableRow", "children": [ { "kind": "TableCell", "props": { "columnSpan": "1", "verticalAlignment": "Top" }, "children": [ { "kind": "Text", "props": { "text": "Name" } } ] } ] } ] },
          { "kind": "Link", "name": "More", "props": { "method": "Ajax", "onClick": "ShowMore", "title": "\"Show more\"" }, "children": [] } ],
          "actions": [ { "name": "ShowMore", "flow": [] } ] }
        """), new Context("Shop", new Dictionary<string, string>(), new HashSet<string>(), new HashSet<string>(), null, []));
        var lw = lay.Spec;
        Check(Text(lw, "widgets", 0, "style") == "\"text-align-center\"" && Text(lw, "widgets", 0, "attributes", "style") == "\"width: 40ch\"" && Text(lw, "widgets", 0, "visible") == "ShowBox",
            "Layout: align is a class, a width in characters is CSS, Display is Visible");
        Check(Text(lw, "widgets", 1, "type") == "Container" && Text(lw, "widgets", 1, "children", 0, "type") == "Expression" && At(lw, "widgets", 1, "children", 1) is null,
            "Block preview: only the branch that runs is kept, the preview image is gone");
        Check(Text(lw, "widgets", 2, "type") == "AdvancedHtml" && Text(lw, "widgets", 2, "tag") == "table" && Text(lw, "widgets", 2, "children", 0, "tag") == "tr"
            && Text(lw, "widgets", 2, "children", 0, "children", 0, "tag") == "td" && Text(lw, "widgets", 2, "children", 0, "children", 0, "attributes", "style") == "\"vertical-align: top\""
            && Text(lw, "widgets", 2, "children", 0, "children", 0, "children", 0, "text") == "Name", "HTML table: table, tr and td elements that keep their style and content");
        Check(Text(lw, "widgets", 3, "onClick") == "ShowMore" && Text(lw, "widgets", 3, "attributes", "title") == "\"Show more\"", "Ajax link: On Click runs the action; the title is an attribute");
        Check(!lay.Todo.Any(t => t.Contains("example") || t.Contains("isAjaxRefreshed") || t.Contains("cellSpacing") || t.Contains("no Reactive translation") || t.Contains("align")),
            $"Layout: nothing left about design-time or layout properties: [{string.Join(" | ", lay.Todo)}]");

        f.Done();
    }

    [Fact]
    public void Traditional_UI_library_blocks_by_the_map()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 17. Traditional UI library blocks, by the map: a Card becomes OutSystemsUI.Card, a wait box is dropped, an icon becomes the Icon widget.
        var lib = Translate(Parse("""
        { "kind": "Block", "name": "Tiles", "flow": "Common", "path": "Common/Tiles", "access": {}, "widgets": [
          { "kind": "WebBlockInstance", "sourceBlock": "OutSystemsUIWeb.Card", "args": { "ExtendedClass": "\"tile\"" },
            "placeholders": { "Content": [ { "kind": "Text", "props": { "text": "Inside" } } ] } },
          { "kind": "WebBlockInstance", "sourceBlock": "RichWidgets.Feedback_AjaxWait" },
          { "kind": "WebBlockInstance", "sourceBlock": "RichWidgets.Icon", "args": { "Name": "Entities.IconName.exclamation_circle" } } ] }
        """), new Context("Shop", new Dictionary<string, string>(), new HashSet<string>(), new HashSet<string>(), null, []));
        var lt = lib.Spec;
        Check(Text(lt, "widgets", 0, "sourceBlock") == "OutSystemsUI.Card" && Text(lt, "widgets", 0, "args", "ExtendedClass") == "\"tile\"" && Text(lt, "widgets", 0, "placeholders", "Content", 0, "text") == "Inside",
            "Library: a Traditional Card is an OutSystemsUI Card with its input and placeholder");
        Check(Text(lt, "widgets", 1, "type") == "Icon" && At(lt, "widgets", 2) is null && !lib.Todo.Any(t => t.Contains("Feedback_AjaxWait")),
            $"Library: the wait box is dropped and the RichWidgets icon is an Icon widget: [{string.Join(" | ", lib.Todo)}]");

        f.Done();
    }

    [Fact]
    public void A_scaffolded_list_screen_becomes_native_Reactive()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 18. A list screen as Service Studio scaffolds it in Traditional: List_Navigation pages it, List_SortColumn sorts it, List_Counter counts,
        // a search action resets the page and refreshes the Preparation aggregate. All of it becomes native Reactive: locals, the aggregate's paging
        // and dynamic sort, OutSystems UI Pagination with its handler, an OnSort handler, an If for the Empty Message.
        var list = Translate(Parse("""
        { "kind": "Screen", "name": "Contacts", "flow": "MainFlow", "path": "MainFlow/Contacts", "moduleKind": "Traditional", "access": { "registered": true },
          "preparation": { "complete": true, "nodes": [
            { "kind": "aggregate", "name": "GetContacts", "sources": ["Contact"],
              "sorts": [ { "attribute": "List_SortColumn_GetOrderBy(ContactTable.Id, \"{Contact}.[Name]\")", "dynamic": true } ], "next": "End" } ] },
          "actions": [ { "name": "Search", "inputs": [ { "name": "ResetPagination", "type": "Boolean" } ], "flow": { "complete": false, "nodes": [
              { "kind": "if", "name": "If1", "condition": "ResetPagination", "true": "ResetStartIndex", "false": "RefreshData1" },
              { "kind": "execute", "name": "ResetStartIndex", "action": "RichWidgets.List_Navigation_ResetStartIndex", "args": { "ListWidgetId": "ContactTable.Id" }, "next": "RefreshData1" },
              { "kind": "refreshData", "name": "RefreshData1", "dataSource": "GetContacts", "next": "AjaxRefresh1" },
              { "kind": "AjaxRefreshNode", "name": "AjaxRefresh1", "_targets": { "target": "End", "widgetOrWebBlock": "TableWrapper" }, "next": "End" } ],
            "unsupported": [
              { "kind": "RefreshDataNode", "path": "MainFlow/Contacts/Search/RefreshQuery[0]", "why": "it refreshes GetContacts, which is not an aggregate or data action of a screen or block (a Preparation aggregate); a spec refreshData names one of those" },
              { "kind": "AjaxRefreshNode", "path": "MainFlow/Contacts/Search/AjaxRefresh[0]", "why": "the spec has no Ajax Refresh node" } ] } } ],
          "widgets": [ { "kind": "Container", "name": "TableWrapper", "children": [
            { "kind": "TableRecords", "name": "ContactTable", "props": { "sourceRecordList": "GetContacts.List", "lineCount": "20", "startIndex": "List_Navigation_GetStartIndex(ContactTable.Id, True)",
                "emptyMessage": "\"No contacts\"", "showHeader": "True", "evenLineStyle": "TableRecords_EvenLine", "type": "List of Contact Record" },
              "header": [ { "kind": "TableRecordsHeaderCell", "props": { "verticalAlignment": "Null" }, "children": [ { "kind": "Text", "props": { "text": "Name" } },
                { "kind": "WebBlockInstance", "sourceBlock": "RichWidgets.List_SortColumn", "args": { "Column": "\"{Contact}.[Name]\"" } } ] } ],
              "row": [ { "kind": "TableRecordsDataCell", "children": [ { "kind": "Expression", "props": { "value": "GetContacts.List.Current.Contact.Name" } } ] } ] },
            { "kind": "WebBlockInstance", "sourceBlock": "RichWidgets.List_Counter", "args": { "LineCount": "ContactTable.LineCount", "StartIndex": "List_Navigation_GetStartIndex(ContactTable.Id, True)", "TotalRowCount": "GetContacts.Count" } },
            { "kind": "WebBlockInstance", "sourceBlock": "RichWidgets.List_Navigation", "args": { "ListWidgetId": "ContactTable.Id", "LineCount": "ContactTable.LineCount", "TotalRowCount": "GetContacts.Count", "MaxPageNumbers": "5" } },
            { "kind": "TextArea", "name": "Notes", "props": { "variable": "Note", "textLines": "3", "type": "Text" } } ] } ] }
        """), new Context("Shop", new Dictionary<string, string>(), new HashSet<string>(), new HashSet<string>(), null, []));
        var ls = list.Spec;
        Check(Text(ls, "aggregates", 0, "maxRecords") == "MaxRecords" && Text(ls, "aggregates", 0, "startIndex") == "StartIndex" && Text(ls, "aggregates", 0, "sorts", 0, "attribute") == "TableSort"
            && At(ls, "locals") is JsonArray locs && locs.OfType<JsonObject>().Any(l => Text(l, "name") == "MaxRecords" && Text(l, "default") == "20")
            && locs.OfType<JsonObject>().Any(l => Text(l, "name") == "TableSort" && Text(l, "default") == "\"Contact.Name\""),
            $"List: the aggregate pages and sorts with the locals: {ls?.ToJsonString()}");
        var wrap = At(ls, "widgets", 0, "children") as JsonArray;
        Check(Text(wrap, 0, "type") == "If" && Text(wrap, 0, "condition") == "GetContacts.List.Empty" && Text(wrap, 0, "falseBranch", 0, "type") == "TableRecords"
            && At(wrap, 0, "falseBranch", 0, "headerRow", 0, "children", 1) is null
            && Text(wrap, 1, "type") == "Expression" && (Text(wrap, 1, "value") ?? "").Contains("StartIndex + 1")
            && Text(wrap, 2, "sourceBlock") == "OutSystemsUI.Pagination" && Text(wrap, 2, "events", "OnNavigate") == "GoToPage" && Text(wrap, 3, "type") == "TextArea",
            $"List: empty message, counter, Pagination, no sort block in the header, text area: {wrap?.ToJsonString()}");
        var search = (At(ls, "actions") as JsonArray)!.OfType<JsonObject>().First(a => Text(a, "name") == "Search");
        Check(Text(search, "flow", 1, "kind") == "assign" && Text(search, "flow", 1, "assign", "StartIndex") == "0" && Text(search, "flow", 2, "kind") == "refreshData"
            && (At(search, "flow") as JsonArray)!.Count == 3,
            $"List: the search resets the page and refreshes once: {search.ToJsonString()}");
        Check(list.Todo.Count == 0 && Text(wrap, 0, "falseBranch", 0, "onSort") == "OnSort" && Text(wrap, 0, "falseBranch", 0, "headerRow", 0, "sortAttribute") == "Contact.Name"
            && Text(wrap, 0, "falseBranch", 0, "headerRow", 0, "source") == "GetContacts.List",
            $"List: the table sorts by its header (onSort, the cell's source and Sort Attribute), nothing is left: [{string.Join(" | ", list.Todo)}] {wrap?.ToJsonString()}");

        f.Done();
    }

    [Fact]
    public void Two_server_calls_in_a_row_become_one_server_action()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 19. Two server calls in a row become one server action (one request, one transaction) with the screen's access check; a run that
        //     reads a widget stays as it is. A missing role raises the user exception AccessDenied.
        var mergeIn = Parse("""
        { "kind": "Screen", "name": "Orders", "flow": "MainFlow", "moduleKind": "Traditional", "access": { "registered": true, "roles": ["Manager"] },
          "locals": [ { "name": "Draft", "type": "Order" } ],
          "widgets": [ { "kind": "Input", "name": "NameInput", "props": { "variable": "Draft.Name" } } ],
          "actions": [
            { "name": "Save", "inputs": [ { "name": "Note", "type": "Text" } ], "flow": { "complete": true, "nodes": [
              { "kind": "if", "name": "Ok", "condition": "Draft.Name <> \"\"", "true": "Create", "false": "End" },
              { "kind": "execute", "name": "Create", "action": "CreateDraft", "args": { "Order": "Draft", "Note": "Note" }, "next": "Audit" },
              { "kind": "execute", "name": "Audit", "action": "WriteAudit", "args": { "OrderId": "Create.Id" }, "next": "Show" },
              { "kind": "message", "name": "Show", "message": "\"Saved \" + Create.Id", "type": "info", "next": "End" } ] } },
            { "name": "Check", "flow": { "complete": true, "nodes": [
              { "kind": "execute", "name": "First", "action": "CreateDraft", "args": { "Order": "Draft", "Note": "NameInput.Value" }, "next": "Second" },
              { "kind": "execute", "name": "Second", "action": "WriteAudit", "args": { "OrderId": "First.Id" }, "next": "End" } ] } } ] }
        """);
        var mg = Translate(mergeIn, mergeCx).Spec!;
        var saveFlow = (At(mg, "actions") as JsonArray)!.OfType<JsonObject>().First(a => Text(a, "name") == "Save")["flow"] as JsonArray;
        var srv = At(mg, "_serverActions", 0) as JsonObject;
        Check(srv is not null && Text(srv, "name") == "Orders_Save" && Text(srv, "inputs", 0, "name") == "Draft" && Text(srv, "inputs", 0, "type") == "Order" && Text(srv, "inputs", 1, "name") == "Note"
            && Text(srv, "outputs", 0, "name") == "Create_Id" && Text(srv, "outputs", 0, "type") == "Order Identifier"
            && Text(srv, "flow", 0, "condition") == "GetUserId() <> NullIdentifier()" && Text(srv, "flow", 2, "condition") == "CheckManagerRole()" && Text(srv, "flow", 3, "exception") == "AccessDenied"
            && (At(srv, "flow") as JsonArray)!.OfType<JsonObject>().Any(n => Text(n, "name") == "Audit" && Text(n, "next") == "SetOutputs"),
            $"Merge: one server action with inputs, the output read later and the access check: {srv?.ToJsonString()}");
        Check(saveFlow!.Count == 3 && Text(saveFlow, 0, "true") == "SaveOnServer" && Text(saveFlow, 1, "action") == "Orders_Save" && Text(saveFlow, 1, "args", "Draft") == "Draft"
            && Text(saveFlow, 1, "next") == "Show" && Text(saveFlow, 2, "message") == "\"Saved \" + SaveOnServer.Create_Id",
            $"Merge: the client action calls it once and reads its output: {saveFlow.ToJsonString()}");
        var checkFlow = (At(mg, "actions") as JsonArray)!.OfType<JsonObject>().First(a => Text(a, "name") == "Check")["flow"] as JsonArray;
        Check(checkFlow!.Count == 2 && At(mg, "_serverActions", 1) is null, $"Merge: calls that read a widget stay as they are: {checkFlow.ToJsonString()}");

        f.Done();
    }

    [Fact]
    public void Static_entity_reads()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 20. Static entity reads: a literal record is its value, any other id a client function made once; a stored session variable is read
        //     through the data action SessionValues and written with SetSession_<Name>; an image of the old module is listed for the copy.
        var stIn = Parse("""
        { "kind": "Screen", "name": "Status", "flow": "MainFlow", "moduleKind": "Traditional", "access": { "anonymous": true },
          "locals": [ { "name": "Pick", "type": "State Identifier" } ],
          "actions": [ { "name": "Fill", "flow": { "complete": true, "nodes": [
            { "kind": "assign", "name": "Add", "assign": { "Session.Cart.Total": "Session.Cart.Total + 1" }, "next": "End" } ] } } ],
          "widgets": [
            { "kind": "Expression", "props": { "value": "GetState(Entities.State.Open).State.Label" } },
            { "kind": "Expression", "props": { "value": "GetState(Pick).State.Label + GetState(Pick).State.Id" } },
            { "kind": "Expression", "props": { "value": "Session.Cart.Total" } },
            { "kind": "Image", "props": { "image": "Logo" } } ] }
        """);
        var stCx = new Context("Shop", new Dictionary<string, string>(), new HashSet<string>(), new HashSet<string>(), null, [],
            StaticRecords: new Dictionary<string, IReadOnlyList<(string, IReadOnlyDictionary<string, string>)>>
            {
                ["State"] = [
                ("Open", new Dictionary<string, string> { ["Label"] = "\"Open\"" }), ("Closed", new Dictionary<string, string> { ["Label"] = "\"Closed\"" })]
            },
            StoreVariables: new Dictionary<string, string> { ["Cart"] = "CartState" });
        var sr = Translate(stIn, stCx);
        var sw = sr.Spec!["widgets"] as JsonArray;
        Check(Text(sw, 0, "value") == "\"Open\"" && Text(sw, 1, "value") == "GetStateLabel(Pick) + Pick" && Text(sr.Spec, "_clientActions", 0, "name") == "GetStateLabel"
            && Text(sr.Spec, "_clientActions", 0, "flow", 0, "cases", 1, "condition") == "Id = Entities.State.Closed",
            $"Static: a literal record is its value, Id is the id, another id a client function: {sw?.ToJsonString()} {At(sr.Spec, "_clientActions")?.ToJsonString()}");
        var fillFlow = (At(sr.Spec, "actions") as JsonArray)!.OfType<JsonObject>().First(a => Text(a, "name") == "Fill")["flow"] as JsonArray;
        Check(Text(sw, 2, "value") == "SessionValues.Cart.Total" && Text(sr.Spec, "dataActions", 0, "name") == "SessionValues" && Text(sr.Spec, "dataActions", 0, "flow", 0, "assign", "Cart") == "GetSession_Cart(SessionKey)"
            && Text(fillFlow, 0, "name") == "LoadAdd" && Text(fillFlow, 1, "assign", "SessionCart.Total") == "SessionCart.Total + 1" && Text(fillFlow, 2, "action") == "SetSession_Cart"
            && Text(fillFlow, 3, "kind") == "refreshData" && Text(sr.Spec, "onInitialize") is not null && Text(sr.Spec, "_images", 0) == "Logo" && !sr.Todo.Any(t => t.Contains("Logo") || t.Contains("Session.Cart")),
            $"Store: read through SessionValues, written with SetSession_Cart, the key filled at initialize; the image is copied: {sr.Spec?.ToJsonString()} [{string.Join(" | ", sr.Todo)}]");

        f.Done();
    }

    [Fact]
    public void Gaps_closed_after_comparing_with_Service_Studios_converter()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 21. Gaps closed after comparing with Service Studio's converter: site properties and role checks are read by the data action
        //     ServerValues (an aggregate and a merged server action keep reading them on the server, a secret one is a Todo), Radio Buttons of a
        //     variable become one Radio Group, a Download node is a client node, and calls that mean nothing in a client action are Todo lines.
        var svIn = Parse("""
        { "kind": "Screen", "name": "Admin", "flow": "MainFlow", "moduleKind": "Traditional", "access": { "roles": ["Manager"] },
          "locals": [ { "name": "Draft", "type": "Order" }, { "name": "Pick", "type": "Integer" } ],
          "preparation": { "complete": true, "nodes": [ { "kind": "aggregate", "name": "GetOrders", "sources": ["Order"], "filters": ["Order.Region = Site.Region"] } ] },
          "widgets": [
            { "kind": "Expression", "props": { "value": "Site.AppTitle" } },
            { "kind": "If", "props": { "condition": "CheckManagerRole(GetUserId())" }, "true": [ { "kind": "Text", "props": { "text": "M" } } ] },
            { "kind": "Expression", "props": { "value": "Site.ApiToken" } },
            { "kind": "RadioButton", "name": "One", "props": { "variable": "Pick", "value": "1" } },
            { "kind": "Text", "props": { "text": "One" } },
            { "kind": "RadioButton", "name": "Two", "props": { "variable": "Pick", "value": "2" } },
            { "kind": "Text", "props": { "text": "Two" } } ],
          "actions": [
            { "name": "Save", "flow": { "complete": true, "nodes": [
              { "kind": "execute", "name": "Create", "action": "CreateDraft", "args": { "Order": "Draft", "Note": "Site.AppTitle" }, "next": "Audit" },
              { "kind": "execute", "name": "Audit", "action": "WriteAudit", "args": { "OrderId": "Create.Id" }, "next": "End" } ] } },
            { "name": "Get", "flow": { "complete": true, "nodes": [ { "kind": "download", "name": "File", "fileContent": "Draft.File", "fileName": "\"a.txt\"" } ] } },
            { "name": "Close", "flow": { "complete": true, "nodes": [
              { "kind": "execute", "name": "Shut", "action": "RichWidgets.Popup_Editor_Close", "next": "Commit" },
              { "kind": "execute", "name": "Commit", "action": "CommitTransaction", "next": "Title" },
              { "kind": "assign", "name": "Title", "assign": { "Site.AppTitle": "\"x\"" }, "next": "End" } ] } } ] }
        """);
        var svCx = mergeCx with { SiteProperties = new Dictionary<string, string> { ["AppTitle"] = "Text", ["Region"] = "Text", ["ApiToken"] = "Text" }, Roles = new HashSet<string> { "Manager" } };
        var sv = Translate(svIn, svCx);
        var svw = sv.Spec!["widgets"] as JsonArray;
        var svData = (At(sv.Spec, "dataActions") as JsonArray)?.OfType<JsonObject>().FirstOrDefault(d => Text(d, "name") == "ServerValues");
        Check(Text(svw, 0, "value") == "ServerValues.AppTitle" && Text(svw, 1, "condition") == "ServerValues.HasManagerRole" && Text(svw, 2, "value") == "Site.ApiToken"
            && Text(sv.Spec, "aggregates", 0, "filters", 0) == "Order.Region = Site.Region"
            && svData is not null && Text(svData, "outputs", 0, "name") == "AppTitle" && Text(svData, "outputs", 1, "name") == "HasManagerRole" && Text(svData, "outputs", 1, "type") == "Boolean" && At(svData, "outputs", 2) is null
            && Text(svData, "flow", 0, "assign", "HasManagerRole") == "CheckManagerRole()" && Has(sv.Todo, "Site.ApiToken", "secret"),
            $"ServerValues: Site.X and CheckXRole() in the browser read the data action, an aggregate keeps Site.X, a secret one is a Todo: {sv.Spec?.ToJsonString()} [{string.Join(" | ", sv.Todo)}]");
        Check(Text(svw, 3, "type") == "RadioGroup" && Text(svw, 3, "variable") == "Pick" && Text(svw, 3, "children", 0, "type") == "RadioButton" && Text(svw, 3, "children", 0, "children", 0, "text") == "One"
            && Text(svw, 3, "children", 1, "value") == "2" && At(svw, 3, "children", 2) is null && Text(svw, 4, "text") == "Two" && !Has(sv.Todo, "Radio"),
            $"Radio: the buttons of a variable are one Radio Group, the label after a button is its content: {svw?.ToJsonString()}");
        var svSrv = (At(sv.Spec, "_serverActions") as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
        var svFlows = (At(sv.Spec, "actions") as JsonArray)!.OfType<JsonObject>().ToDictionary(a => Text(a, "name")!, a => a["flow"] as JsonArray);
        Check(svSrv is not null && (At(svSrv, "flow") as JsonArray)!.OfType<JsonObject>().Any(n => Text(n, "name") == "Create" && Text(n, "args", "Note") == "Site.AppTitle")
            && !(At(svSrv, "inputs") as JsonArray ?? []).OfType<JsonObject>().Any(i => Text(i, "name") == "ServerValues"),
            $"ServerValues: a merged server action reads Site.X itself: {svSrv?.ToJsonString()}");
        Check(Text(svFlows["Get"], 0, "kind") == "download" && Text(svFlows["Get"], 0, "fileName") == "\"a.txt\"" && Text(svFlows["Close"], 0, "kind") == "execute"
            && Has(sv.Todo, "Popup_Editor_Close", "Traditional UI library") && Has(sv.Todo, "CommitTransaction", "commits on its own") && Has(sv.Todo, "sets the site property Site.AppTitle"),
            $"Download is a client node; library and page-only calls and a site property set in a screen action are Todo lines: [{string.Join(" | ", sv.Todo)}]");

        f.Done();
    }

    [Fact]
    public void Template_parts_and_traditional_only_calls()
    {
        var f = new Failures();
        void Check(bool ok, string what) => f.Check(ok, what);
        // 22. Template parts and Traditional-only calls: an old layout placeholder the template's layout lacks that holds only blocks the template's
        //     layout shows is left out (one with other content still moves); an External URL Destination goes to RedirectToURL; GetExceptionURL() is
        //     ""; GetUser(GetUserId()).User.Name is read by ServerValues; the map translates AlignCenter's Orientation, IconBadge's Number, Date_PrettyFormat.
        var tp = Translate(Parse("""
        { "kind": "Screen", "name": "Home", "flow": "MainFlow", "moduleKind": "Traditional", "access": {},
          "widgets": [ { "kind": "WebBlockInstance", "props": { "sourceBlock": "LayoutTopMenu" }, "sourceBlock": "LayoutTopMenu", "placeholders": {
            "Left": [ { "kind": "WebBlockInstance", "sourceBlock": "ApplicationTitle" } ],
            "Right": [ { "kind": "WebBlockInstance", "sourceBlock": "LoginInfo" } ],
            "Center": [ { "kind": "WebBlockInstance", "sourceBlock": "ApplicationTitle" }, { "kind": "Text", "props": { "text": "Hi" } } ],
            "MainContent": [
              { "kind": "Expression", "props": { "value": "GetUser(GetUserId()).User.Name + GetExceptionURL()" } },
              { "kind": "Expression", "props": { "value": "Date_PrettyFormat(CurrDate())" } },
              { "kind": "WebBlockInstance", "sourceBlock": "OutSystemsUIWeb.AlignCenter", "args": { "Orientation": "Entities.Orientation.Horizontal" },
                "placeholders": { "Content": [ { "kind": "WebBlockInstance", "sourceBlock": "OutSystemsUIWeb.IconBadge" } ] } } ] } } ],
          "actions": [ { "name": "Go", "flow": { "complete": true, "nodes": [ { "kind": "destination", "name": "Out", "_ref": "ExternalURL", "args": { "URL": "\"https://x\"" } } ] } } ] }
        """), layout with { LocalBlocks = new HashSet<string> { "ApplicationTitle", "LoginInfo" }, LayoutParts = new HashSet<string> { "ApplicationTitle", "Menu", "UserInfo", "LoginInfo" } });
        var tpm = At(tp.Spec, "placeholders", "MainContent") as JsonArray;
        Check(At(tp.Spec, "placeholders", "Left") is null && Text(tp.Spec, "_layoutParts", 0) == "Left: ApplicationTitle" && Text(tp.Spec, "_layoutParts", 1) == "Right: LoginInfo"
            && Text(tpm, 0, "sourceBlock") == "ApplicationTitle" && Text(tpm, 1, "text") == "Hi" && Has(tp.Todo, "Center", "MainContent") && !Has(tp.Todo, "placeholder Left"),
            $"Template parts: a placeholder of only the template's layout parts is left out, a mixed one moves: {tp.Spec?.ToJsonString()} [{string.Join(" | ", tp.Todo)}]");
        var tpData = (At(tp.Spec, "dataActions") as JsonArray)?.OfType<JsonObject>().FirstOrDefault(d => Text(d, "name") == "ServerValues");
        Check(Text(tpm, 2, "value") == "ServerValues.UserName + \"\"" && Has(tp.Todo, "GetExceptionURL", "\"\"") && Text(tpData, "outputs", 0, "name") == "UserName"
            && Text(tpData, "flow", 0, "assign", "UserName") == "GetUser(GetUserId()).User.Name" && Text(tpm, 3, "value") == "DateToText(CurrDate())" && Has(tp.Todo, "Date_PrettyFormat"),
            $"Traditional-only calls: GetUser is read by ServerValues, GetExceptionURL() is \"\", Date_PrettyFormat is DateToText: {tpm?.ToJsonString()} [{string.Join(" | ", tp.Todo)}]");
        Check(Text(tpm, 4, "args", "IsHorizontal") == "True" && Text(tpm, 4, "placeholders", "Content", 0, "args", "Number") == "0" && !Has(tp.Todo, "AlignCenter")
            && Text(tp.Spec, "actions", 0, "flow", 0, "kind") == "destination" && Text(tp.Spec, "actions", 0, "flow", 0, "screen") == "RedirectToURL" && Text(tp.Spec, "actions", 0, "flow", 0, "args", "URL") == "\"https://x\"",
            $"Map values and RedirectToURL: AlignCenter IsHorizontal True, IconBadge Number 0, an External URL is a Destination to RedirectToURL: {tp.Spec?.ToJsonString()} [{string.Join(" | ", tp.Todo)}]");
        f.Done();
    }
}

using System.Text.Json.Nodes;
using OmlCli.Map;

namespace OmlCli.Tests.MapTests;

// oml map overview | brief | uses | data | api | list on the hand-written map of MapFixture (MapCommand.Run, in this process).
// tests/map-check.ps1 builds a map from real modules through oml.exe; this file checks what the queries answer from facts.
[Collection("ProjectConfigState")]
public class MapQueryTests
{
    static string[] Strings(JsonNode? array) => ((JsonArray)array!).Select(x => x!.ToString()).ToArray();

    // ---- overview

    [Fact]
    public void Overview_lists_applications_with_what_their_modules_hold_and_the_totals()
    {
        using var map = new MapFixture();
        var (code, text, json) = map.Run("overview");
        var f = new Failures();
        f.Check(code == 0 && json is not null, "exit 0 and JSON: " + text);
        var apps = (JsonArray)json!["applications"]!;
        f.Check(Strings(new JsonArray(apps.Select(a => (JsonNode)a!["application"]!.ToString()).ToArray())).SequenceEqual(["Billing", "CRM"]), "applications in order, the external module's left out: " + apps.ToJsonString());
        f.Check(apps[1]!["modules"]![0]!["holds"]!.ToString() == "2 entities, 2 server actions", "what Crm holds: " + apps[1]!["modules"]![0]!.ToJsonString());
        f.Check(apps[0]!["modules"]![0]!["holds"]!.ToString() == "1 entities, 2 server actions, 1 consumed APIs", "what Billing holds");
        f.Check(apps[1]!["modules"]![0]!["layer"]!.ToString() == "Foundation" && apps[1]!["modules"]![0]!["kind"]!.ToString() == "Service", "layer and kind");
        var totals = json["totals"]!;
        f.Check((int)totals["applications"]! == 2 && (int)totals["modules"]! == 2 && (int)totals["flows"]! == 4 && (int)totals["processes"]! == 0 && (int)totals["apiMethods"]! == 2, "totals: " + totals.ToJsonString());
        var api = json["consumedApis"]![0]!;
        f.Check(api["api"]!.ToString() == "CrmApi" && api["module"]!.ToString() == "Billing" && api["baseUrl"]!.ToString() == "https://crm.example.com/api" && (int)api["methods"]! == 2, "consumed API: " + api.ToJsonString());
        f.Check(json["project"]!.ToString() == "demo" && json["stale"] is null, "fresh map names its project and says nothing stale");
        f.Check(json["next"]!.ToString().Contains("oml map brief"), "next steps");
        f.Done();
    }

    [Fact]
    public void A_query_with_an_unknown_option_is_refused_with_the_closest_one()
    {
        using var map = new MapFixture();
        var (code, _, json) = map.Run("overview", "--projekt", "demo");
        Assert.Equal(2, code);
        Assert.Contains("Unknown option --projekt", json!["error"]!.ToString());
        Assert.Equal("Run 'oml map --help'.", json["hint"]!.ToString());
    }

    [Fact]
    public void Module_is_for_brief_only()
    {
        using var map = new MapFixture();
        var (code, _, json) = map.Run("overview", "--module", "Crm");
        Assert.Equal(2, code);
        Assert.Equal("--module is for oml map brief only.", json!["error"]!.ToString());
        Assert.Equal("Run 'oml map brief --module <Name>'.", json["hint"]!.ToString());
    }

    [Fact]
    public void An_unknown_map_command_says_how_to_get_help()
    {
        using var map = new MapFixture();
        var (code, _, json) = map.Run("zzz");
        Assert.Equal(2, code);
        Assert.Equal("Unknown map command 'zzz'.", json!["error"]!.ToString());
        Assert.Equal("Run 'oml map --help'.", json["hint"]!.ToString());
    }

    [Fact]
    public void Help_prints_the_usage_and_no_arguments_print_it_with_exit_2()
    {
        using var map = new MapFixture();
        var help = map.Run("--help");
        Assert.Equal(0, help.Code);
        Assert.Contains("oml map brief", help.Text);
        Assert.Equal(2, map.Run().Code);
    }

    // ---- which map

    [Fact]
    public void The_only_map_there_is_used_when_no_project_is_given()
    {
        using var map = new MapFixture();
        Assert.Equal("demo", map.Run("overview").Json!["project"]!.ToString());
    }

    [Fact]
    public void Project_names_are_read_in_lower_case()
    {
        using var map = new MapFixture();
        Assert.Equal("demo", map.Run("overview", "--project", "DEMO").Json!["project"]!.ToString());
    }

    [Fact]
    public void Two_maps_and_no_project_is_asked_for_the_project()
    {
        using var map = new MapFixture();
        Directory.CreateDirectory(Path.Combine(map.ProjectFolder, "..", "second"));
        File.WriteAllText(Path.Combine(map.ProjectFolder, "..", "second", "project.json"), "{}");
        var (code, _, json) = map.Run("overview");
        Assert.Equal(2, code);
        Assert.StartsWith("Which project?", json!["error"]!.ToString());
        Assert.Equal("Give --project <name>, or list the maps: oml map list", json["hint"]!.ToString());
    }

    [Fact]
    public void A_map_that_does_not_exist_names_the_maps_there_are_and_how_to_build_it()
    {
        using var map = new MapFixture();
        var (code, _, json) = map.Run("overview", "--project", "xyzzy");
        Assert.Equal(1, code);
        Assert.Equal("No map named 'xyzzy'. Maps: demo.", json!["error"]!.ToString());
        Assert.Contains("oml map build xyzzy --in <folder of the project's .oap files>", json["hint"]!.ToString());
    }

    [Fact]
    public void A_misspelt_project_gets_the_closest_name()
    {
        using var map = new MapFixture();
        var (code, _, json) = map.Run("overview", "--project", "demp");
        Assert.Equal(1, code);
        Assert.Contains("Closest: demo.", json!["error"]!.ToString());
        Assert.StartsWith("Give --project demo", json["hint"]!.ToString());
    }

    [Fact]
    public void List_shows_each_map_with_its_project_and_a_hint_when_there_is_none()
    {
        using var map = new MapFixture();
        var list = map.Run("list").Json!;
        Assert.Equal("demo", list["maps"]![0]!["project"]!.ToString());
        Assert.Null(list["hint"]);
        Directory.Delete(map.ProjectFolder, recursive: true);
        Assert.StartsWith("No map yet.", map.Run("list").Json!["hint"]!.ToString());
    }

    [Fact]
    public void An_input_that_changed_or_went_away_makes_every_answer_say_stale_with_the_rebuild_command()
    {
        using (var map = new MapFixture(freshInput: false))
            Assert.Equal("1 input file(s) changed and 0 are gone since the map was built. Run: oml map build demo", map.Run("overview").Json!["stale"]!.ToString());
        using (var map = new MapFixture())
        {
            File.Delete(map.InputFile);
            Assert.Equal("0 input file(s) changed and 1 are gone since the map was built. Run: oml map build demo", map.Run("overview").Json!["stale"]!.ToString());
        }
    }

    [Fact]
    public void An_input_read_by_an_older_schema_says_to_rebuild()
    {
        using var map = new MapFixture(schema: "1");
        Assert.Contains("read by an older oml", map.Run("overview").Json!["stale"]!.ToString());
    }

    // ---- brief

    [Fact]
    public void Brief_names_the_entry_points_the_timers_and_the_public_actions_other_modules_call()
    {
        using var map = new MapFixture();
        var (code, text, json) = map.Run("brief");
        var f = new Failures();
        f.Check(code == 0 && json is not null, "exit 0 and JSON: " + text);
        f.Check(json!["scope"]!.ToString() == "project", "scope");
        var entry = json["entryPoints"]!;
        f.Check(Strings(entry["timers"]).SequenceEqual(["Billing.NightlySync -> SyncClient (daily)"]), "timers: " + entry["timers"]);
        f.Check(Strings(entry["publicActions"]).SequenceEqual(["Crm.GetCustomer <- 1 call(s) from Billing"]), "public actions called from other modules: " + entry["publicActions"]);
        f.Check(entry["none"] is null, "no 'none' note when there are entry points");
        f.Done();
    }

    [Fact]
    public void Brief_says_who_writes_and_who_reads_each_entity()
    {
        using var map = new MapFixture();
        var data = map.Run("brief").Json!["data"]!;
        var f = new Failures();
        f.Check(((JsonObject)data).Select(p => p.Key).SequenceEqual(["Billing.Client", "Crm.Audit", "Crm.Customer"]), "entities in order: " + data.ToJsonString());
        f.Check(Strings(data["Crm.Customer"]!["writtenBy"]).SequenceEqual(["Crm/DeleteCustomer (delete)"]), "Customer written by");
        f.Check(Strings(data["Crm.Customer"]!["readBy"]).SequenceEqual(["Crm/GetCustomer"]), "Customer read by");
        f.Check(Strings(data["Billing.Client"]!["writtenBy"]).SequenceEqual(["Billing/SyncClient (create)"]), "Client written by");
        f.Check(Strings(data["Billing.Client"]!["readBy"]).SequenceEqual(["Billing/Report"]), "Client read by (an aggregate read)");
        f.Check((bool)data["Crm.Audit"]!["static"]! && Strings(data["Crm.Audit"]!["writtenBy"]).Length == 0, "a static entity is marked and nothing writes it");
        f.Done();
    }

    [Fact]
    public void Brief_notices_unused_public_actions_and_leaves_a_static_entity_out_of_the_never_written()
    {
        using var map = new MapFixture();
        var notice = map.Run("brief").Json!["notice"]!;
        var f = new Failures();
        f.Check(Strings(notice["unusedPublic"]).SequenceEqual(["Billing.SyncClient", "Crm.DeleteCustomer"]), "unused public: " + notice["unusedPublic"]);
        f.Check(Strings(notice["neverWritten"]).Length == 0 && Strings(notice["neverRead"]).Length == 0, "neverWritten and neverRead are empty");
        f.Check(notice["neitherReadNorWritten"] is null, "a static entity nothing touches is not unused");
        f.Check(notice["note"]!.ToString().StartsWith("Flows only:"), "the note about what the map cannot know");
        f.Done();
    }

    [Fact]
    public void Brief_lists_consumed_rest_methods_with_their_callers()
    {
        using var map = new MapFixture();
        var consumed = Strings(map.Run("brief").Json!["consumedApis"]);
        Assert.Equal(["Billing.CrmApi.GetClient GET /clients/{id} <- Billing/SyncClient", "Billing.CrmApi.ListClients GET /clients <- (no caller)"], consumed);
    }

    [Fact]
    public void Brief_ends_with_next_commands_that_name_the_map_commands_to_try()
    {
        using var map = new MapFixture();
        var next = Strings(map.Run("brief").Json!["next"]);
        Assert.Contains("oml map impact Crm.GetCustomer", next);
        Assert.Contains("oml map api CrmApi.GetClient", next);
        Assert.StartsWith("oml check --in ", next[^1]);
        Assert.True(next.Length <= 8);
    }

    [Fact]
    public void Brief_for_one_module_shows_only_that_module()
    {
        using var map = new MapFixture();
        var json = map.Run("brief", "--module", "billing").Json!;
        Assert.Equal("module Billing", json["scope"]!.ToString());
        Assert.Single((JsonArray)json["applications"]!);
        var data = (JsonObject)json["data"]!;
        Assert.Equal(["Billing.Client"], data.Select(p => p.Key));
    }

    [Fact]
    public void Brief_for_a_module_that_is_not_in_the_map_lists_the_modules_there_are()
    {
        using var map = new MapFixture();
        var (code, _, json) = map.Run("brief", "--module", "Nope");
        Assert.Equal(1, code);
        Assert.Equal("No module named 'Nope' in the map. Its modules: Billing, Crm.", json!["error"]!.ToString());
        Assert.Equal("oml map brief (the whole project)", json["hint"]!.ToString());
    }

    [Fact]
    public void Brief_takes_no_words()
    {
        using var map = new MapFixture();
        var (code, _, json) = map.Run("brief", "Crm");
        Assert.Equal(2, code);
        Assert.StartsWith("Usage: oml map brief", json!["error"]!.ToString());
    }

    // ---- uses

    [Fact]
    public void Uses_names_where_an_action_is_defined_who_calls_it_and_which_modules_refer_to_it()
    {
        using var map = new MapFixture();
        var (code, text, json) = map.Run("uses", "Crm.GetCustomer");
        var f = new Failures();
        f.Check(code == 0 && json is not null, "exit 0 and JSON: " + text);
        var defined = json!["definedIn"]![0]!;
        f.Check(defined["kind"]!.ToString() == "ServerAction" && defined["module"]!.ToString() == "Crm" && (bool)defined["public"]!, "definedIn: " + defined.ToJsonString());
        var caller = json["calledBy"]![0]!;
        f.Check(caller["flow"]!.ToString() == "Billing/Report" && caller["application"]!.ToString() == "Billing" && caller["node"]!.ToString() == "A", "calledBy: " + caller.ToJsonString());
        f.Check(Strings(json["referencedBy"]).SequenceEqual(["Billing"]), "referencedBy");
        f.Check(json["element"]!.ToString() == "Crm.GetCustomer" && json["hint"] is null, "element, no hint");
        f.Done();
    }

    [Fact]
    public void Uses_of_a_bare_name_matches_in_every_module()
    {
        using var map = new MapFixture();
        var json = map.Run("uses", "GetCustomer").Json!;
        Assert.Equal("Crm", json["definedIn"]![0]!["module"]!.ToString());
        Assert.Equal("Billing/Report", json["calledBy"]![0]!["flow"]!.ToString());
    }

    [Fact]
    public void Uses_of_an_entity_finds_its_definition_its_readers_and_the_modules_that_refer_to_it()
    {
        using var map = new MapFixture();
        var json = map.Run("uses", "Customer").Json!;
        Assert.Equal("Entity", json["definedIn"]![0]!["kind"]!.ToString());
        Assert.Equal(["Billing"], Strings(json["referencedBy"]));
        var client = map.Run("uses", "Client").Json!;
        Assert.Equal(["Billing/Report"], Strings(client["readBy"]));
    }

    [Fact]
    public void Uses_of_an_entity_or_an_attribute_says_the_map_does_not_track_uses_inside_flows_and_an_action_does_not()
    {
        using var map = new MapFixture();
        foreach (var element in new[] { "Customer", "Customer.Name" })
        {
            var json = map.Run("uses", element).Json!;
            Assert.False((bool)json["tracked"]!);
            Assert.Contains("getReferrers", json["note"]!.ToString());
            // The map's only input is a package here, so the module's .oml file cannot be walked: the reason says so.
            Assert.False(string.IsNullOrWhiteSpace(json["reason"]?.ToString()));
            Assert.Null(json["usedIn"]);
            Assert.NotNull(json["calledBy"]);
            Assert.Null(json["hint"]);
        }
        var action = map.Run("uses", "Crm.GetCustomer").Json!;
        Assert.Null(action["tracked"]);
        Assert.Null(action["note"]);
    }

    [Fact]
    public void Uses_of_a_timer_or_a_rest_method_is_defined_where_the_model_has_it()
    {
        using var map = new MapFixture();
        var timer = map.Run("uses", "NightlySync").Json!["definedIn"]![0]!;
        Assert.Equal("Timer", timer["kind"]!.ToString());
        Assert.Equal("SyncClient", timer["action"]!.ToString());
        var method = map.Run("uses", "CrmApi.GetClient").Json!;
        Assert.Equal("REST method", method["definedIn"]![0]!["kind"]!.ToString());
        Assert.Equal("Billing/SyncClient", method["calledBy"]![0]!["flow"]!.ToString());
    }

    [Fact]
    public void Uses_of_a_name_the_map_does_not_have_says_so_and_how_names_match()
    {
        using var map = new MapFixture();
        var json = map.Run("uses", "Nothing").Json!;
        Assert.Empty((JsonArray)json["definedIn"]!);
        Assert.Empty((JsonArray)json["calledBy"]!);
        Assert.Equal("Nothing named 'Nothing' in the map. Names are exact (letters case ignored); use Module.Element to pick one module.", json["hint"]!.ToString());
    }

    [Theory]
    [InlineData("uses")]
    [InlineData("uses A B")]
    public void Uses_takes_exactly_one_element(string line)
    {
        using var map = new MapFixture();
        var (code, _, json) = map.Run(line.Split(' '));
        Assert.Equal(2, code);
        Assert.Equal("Usage: oml map uses <element> [--project <name>]", json!["error"]!.ToString());
    }

    // ---- data

    [Fact]
    public void Data_of_an_entity_lists_its_writers_and_readers()
    {
        using var map = new MapFixture();
        var json = map.Run("data", "customer").Json!;
        var f = new Failures();
        f.Check(Strings(json["definedIn"]).SequenceEqual(["Crm"]), "definedIn");
        f.Check(json["writtenBy"]![0]!["flow"]!.ToString() == "Crm/DeleteCustomer" && json["writtenBy"]![0]!["op"]!.ToString() == "delete", "writtenBy: " + json["writtenBy"]);
        f.Check(Strings(json["readBy"]).SequenceEqual(["Crm/GetCustomer"]), "readBy");
        f.Check(json["hint"] is null, "no hint");
        f.Done();
    }

    [Fact]
    public void Data_follows_where_the_values_of_an_attribute_come_from()
    {
        using var map = new MapFixture();
        var from = map.Run("data", "Client").Json!["valuesFrom"]![0]!;
        Assert.Equal("Name", from["attribute"]!.ToString());
        Assert.Equal("api:CrmApi.GetClient.out:Response.Name", from["from"]!.ToString());
        Assert.Equal("Billing/SyncClient", from["via"]!.ToString());
    }

    [Fact]
    public void Data_of_an_entity_the_map_does_not_have_gives_a_hint_and_exit_0()
    {
        using var map = new MapFixture();
        var (code, _, json) = map.Run("data", "Nope");
        Assert.Equal(0, code);
        Assert.Equal("No entity named 'Nope' in the map.", json!["hint"]!.ToString());
        Assert.Empty((JsonArray)json["definedIn"]!);
    }

    [Fact]
    public void Data_takes_exactly_one_entity()
    {
        using var map = new MapFixture();
        var (code, _, json) = map.Run("data");
        Assert.Equal(2, code);
        Assert.Equal("Usage: oml map data <Entity> [--project <name>]", json!["error"]!.ToString());
    }

    // ---- api

    [Theory]
    [InlineData("CrmApi.GetClient")]
    [InlineData("GetClient")]
    [InlineData("crmapi.getclient")]
    public void Api_describes_a_consumed_method_its_callers_and_where_its_output_goes(string text)
    {
        using var map = new MapFixture();
        var (code, output, json) = map.Run("api", text);
        var f = new Failures();
        f.Check(code == 0 && json is not null, "exit 0 and JSON: " + output);
        f.Check(json!["api"]!.ToString() == "CrmApi" && json["method"]!.ToString() == "GetClient" && json["module"]!.ToString() == "Billing", "names");
        f.Check(json["verb"]!.ToString() == "GET" && json["url"]!.ToString() == "/clients/{id}", "verb and url");
        f.Check(json["calledBy"]![0]!["flow"]!.ToString() == "Billing/SyncClient" && json["calledBy"]![0]!["args"]!["Id"]!.ToString() == "ClientId", "calledBy with its arguments: " + json["calledBy"]);
        var to = json["outputsTo"]![0]!;
        f.Check(to["output"]!.ToString() == "Response.Name" && to["to"]!.ToString() == "entity:Client.Name" && to["via"]!.ToString() == "Billing/SyncClient", "outputsTo: " + json["outputsTo"]);
        f.Check(json["hasSample"]!.GetValue<bool>() == false, "hasSample");
        f.Done();
    }

    [Fact]
    public void Api_given_an_api_name_names_its_methods()
    {
        using var map = new MapFixture();
        var (code, _, json) = map.Run("api", "CrmApi");
        Assert.Equal(1, code);
        Assert.Equal("'CrmApi' is a consumed REST API, not a method. Its methods: CrmApi.GetClient, CrmApi.ListClients.", json!["error"]!.ToString());
        Assert.Equal("oml map api CrmApi.GetClient", json["hint"]!.ToString());
    }

    [Fact]
    public void Api_for_a_method_the_map_does_not_have_says_how_to_list_them()
    {
        using var map = new MapFixture();
        var (code, _, json) = map.Run("api", "Nope.Nothing");
        Assert.Equal(1, code);
        Assert.Equal("No REST method named 'Nope.Nothing' in the map, consumed or exposed.", json!["error"]!.ToString());
        Assert.Equal("Use Api.Method, such as CrmApi.GetClient. List them: oml map brief", json["hint"]!.ToString());
    }

    [Fact]
    public void Api_takes_exactly_one_method()
    {
        using var map = new MapFixture();
        var (code, _, json) = map.Run("api");
        Assert.Equal(2, code);
        Assert.Equal("Usage: oml map api <RestMethod> [--project <name>]", json!["error"]!.ToString());
    }

    // ---- the data links the queries read

    // A flow written with single quotes, so the JSON stays readable in C#.
    static (string module, JsonObject flow) Flow(string module, string json) => (module, JsonNode.Parse(json.Replace('\'', '"'))!.AsObject());

    [Fact]
    public void Links_follow_a_wrapper_action_from_the_api_output_to_the_entity_attribute()
    {
        var links = MapCommand.Links(
        [
            Flow("Integ", "{ 'path': 'FetchName', 'inputs': ['Id'], 'outputs': ['Name'], "
                + "'calls': [ { 'type': 'rest', 'node': 'R', 'api': 'CrmApi', 'target': 'GetClient', 'args': { 'Id': 'Id' } } ], "
                + "'assigns': [ { 'to': 'Name', 'value': 'R.Response.Name' } ] }"),
            Flow("App", "{ 'path': 'Save', 'inputs': [], 'outputs': [], "
                + "'calls': [ { 'type': 'action', 'node': 'A', 'module': 'Integ', 'target': 'FetchName', 'args': { 'Id': 'x' } }, "
                + "{ 'type': 'entity', 'node': 'C', 'op': 'create', 'entity': 'Person', 'module': 'App', 'args': { 'Source': 'P' } } ], "
                + "'assigns': [ { 'to': 'P.Name', 'value': 'A.Name' } ] }"),
        ]);
        var link = Assert.Single(links);
        Assert.Equal("api:CrmApi.GetClient.out:Response.Name", link.From);
        Assert.Equal("entity:Person.Name", link.To);
        Assert.Equal("Integ/FetchName -> App/Save", link.Via);
    }

    [Fact]
    public void Links_of_flows_with_no_calls_or_assignments_are_none()
    {
        Assert.Empty(MapCommand.Links([Flow("M", "{ 'path': 'A' }"), Flow("M", "{ 'path': 'B', 'calls': [], 'assigns': [] }")]));
        Assert.Empty(MapCommand.Links([]));
    }

    [Fact]
    public void Links_ignore_a_value_that_comes_from_nowhere_the_map_knows()
    {
        var links = MapCommand.Links(
        [
            Flow("App", "{ 'path': 'Save', 'calls': [ { 'type': 'entity', 'node': 'C', 'op': 'create', 'entity': 'Person', 'args': { 'Source': 'P' } } ], "
                + "'assigns': [ { 'to': 'P.Name', 'value': '42' }, { 'to': 'P.Age', 'value': 'Unknown.Age' } ] }"),
        ]);
        Assert.Empty(links);
    }
}

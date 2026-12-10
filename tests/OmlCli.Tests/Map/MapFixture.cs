using System.Text.Json.Nodes;
using OmlCli.Core.Inspection;
using OmlCli.Map;

namespace OmlCli.Tests.MapTests;

// A small application map written by hand in the shape `oml map build` writes (one project folder with project.json and
// sources/*.json) under a scratch folder, and oml map run against it in this process. LOCALAPPDATA points at the scratch
// folder for the life of the fixture, so Locations.Maps is inside it; the collection keeps it one test at a time.
//
//   CRM application:     Crm      (Foundation)  entities Customer (public), Audit (static); public actions GetCustomer, DeleteCustomer
//   Billing application: Billing  (Core)        entity Client; consumes CrmApi.GetClient; public action SyncClient, action Report
//
//   Billing.SyncClient takes ClientId, calls CrmApi.GetClient(Id: ClientId), saves a Client whose Name is the API's output.
//   Billing.Report calls Crm.GetCustomer and reads Client.  Crm.DeleteCustomer deletes Customer.  Nothing writes Audit.
internal sealed class MapFixture : IDisposable
{
    public const string Project = "demo";

    readonly string root = Path.Combine(Path.GetTempPath(), "oml-tests-map-" + Guid.NewGuid().ToString("N")[..12]);
    readonly string? localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
    readonly TextWriter console = Console.Out;
    public string InputFile { get; }
    public string ProjectFolder => Path.Combine(root, "oml-cli", "maps", Project);

    public MapFixture(bool freshInput = true, string? schema = null, string project = Project)
    {
        Directory.CreateDirectory(Path.Combine(root, "inputs"));
        InputFile = Path.Combine(root, "inputs", "demo.oap");
        File.WriteAllText(InputFile, "stand-in for an input file");
        Environment.SetEnvironmentVariable("LOCALAPPDATA", root);
        var folder = Path.Combine(root, "oml-cli", "maps", project);
        Directory.CreateDirectory(Path.Combine(folder, "sources"));
        File.WriteAllText(Path.Combine(folder, "project.json"), new JsonObject
        {
            ["project"] = project,
            ["inputs"] = new JsonArray(InputFile.Replace('\\', '/')),
            ["builtAt"] = "2026-01-02T03:04:05.0000000Z",
            ["files"] = 1,
        }.ToJsonString());
        var info = new FileInfo(InputFile);
        var source = JsonNode.Parse(SourceText())!.AsObject();
        source["schema"] = schema ?? MapBuild.Schema;
        source["file"] = InputFile.Replace('\\', '/');
        source["size"] = freshInput ? info.Length : info.Length + 1;
        source["mtime"] = info.LastWriteTimeUtc.Ticks;
        File.WriteAllText(Path.Combine(folder, "sources", "demo.json"), source.ToJsonString());
    }

    // oml map <args> in this process: the exit code and what was printed.
    public (int Code, string Text, JsonNode? Json) Run(params string[] args)
    {
        var writer = new StringWriter();
        Console.SetOut(writer);
        int code;
        try { code = MapCommand.Run(args); }
        finally { Console.SetOut(console); }
        var text = writer.ToString().Trim();
        JsonNode? json = null;
        try { json = JsonNode.Parse(text); } catch (System.Text.Json.JsonException) { }
        return (code, text, json);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("LOCALAPPDATA", localAppData);
        Console.SetOut(console);
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static string SourceText() => """
    {
      "modules": [
        { "name": "Crm", "application": "CRM", "layer": "Foundation", "kind": "Service", "counts": { "entities": 2, "serverActions": 2 } },
        { "name": "Billing", "application": "Billing", "layer": "Core", "kind": "Service", "counts": { "entities": 1, "serverActions": 2, "restConsumed": 1 } },
        { "name": "Elsewhere", "application": "Other", "layer": "Foundation", "kind": "Library", "external": true, "counts": { "entities": 9 } }
      ],
      "edges": [ { "from": "Billing", "to": "Crm", "elements": [ { "name": "GetCustomer" }, { "name": "Customer" } ] } ],
      "facts": [
        {
          "name": "Crm", "application": "CRM",
          "entities": [ { "name": "Customer", "public": true }, { "name": "Audit", "static": true } ],
          "actions": [ { "name": "GetCustomer" }, { "name": "DeleteCustomer" } ],
          "flows": [
            { "path": "GetCustomer", "kind": "ServerAction", "public": true, "inputs": [ "Id" ], "outputs": [ "Customer" ],
              "calls": [ { "type": "entity", "node": "G", "op": "get", "entity": "Customer", "module": "Crm" } ] },
            { "path": "DeleteCustomer", "kind": "ServerAction", "public": true, "inputs": [ "Id" ], "outputs": [],
              "calls": [ { "type": "entity", "node": "D", "op": "delete", "entity": "Customer", "module": "Crm" } ] }
          ]
        },
        {
          "name": "Billing", "application": "Billing",
          "entities": [ { "name": "Client", "public": false } ],
          "restConsumed": [ { "name": "CrmApi", "baseUrl": "https://crm.example.com/api",
            "methods": [ { "name": "GetClient", "verb": "GET", "url": "/clients/{id}", "inputs": [ { "name": "Id" } ], "outputs": [ { "name": "Response" } ] },
                         { "name": "ListClients", "verb": "GET", "url": "/clients", "inputs": [], "outputs": [] } ] } ],
          "timers": [ { "name": "NightlySync", "action": "SyncClient", "schedule": "daily" } ],
          "flows": [
            { "path": "SyncClient", "kind": "ServerAction", "public": true, "inputs": [ "ClientId" ], "outputs": [],
              "calls": [
                { "type": "rest", "node": "R", "api": "CrmApi", "target": "GetClient", "args": { "Id": "ClientId" } },
                { "type": "entity", "node": "C", "op": "create", "entity": "Client", "module": "Billing", "args": { "Source": "NewClient" } }
              ],
              "assigns": [ { "to": "NewClient.Name", "value": "R.Response.Name" } ] },
            { "path": "Report", "kind": "ServerAction", "public": false, "inputs": [], "outputs": [],
              "calls": [ { "type": "action", "node": "A", "module": "Crm", "target": "GetCustomer" } ],
              "reads": [ { "node": "L", "entities": [ "Client" ] } ] }
          ]
        }
      ]
    }
    """;
}

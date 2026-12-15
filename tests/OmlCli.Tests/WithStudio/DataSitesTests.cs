using System.Text.Json;
using OmlCli.Core.Authoring;
using OmlCli.Core.Models;
using OutSystems.Model;

namespace OmlCli.Tests.WithStudio;

// Builder.DataSites, which oml find <Element> <module.oml> --uses and so oml map uses / oml map impact read: every site
// inside a module that uses an entity, an attribute or a structure. The module is loaded by the Model API; Service
// Studio is not started.
[Collection(StudioCollection.Name)]
public sealed class DataSitesTests(StudioFixture studio) : StudioTest(studio)
{
    const string Spec = """
        {
          "entities": [{ "name": "Applicant", "attributes": [{ "name": "Code", "type": "Long Integer" }, { "name": "Name", "type": "Text" }] }],
          "structures": [{ "name": "Summary", "attributes": [{ "name": "LastCode", "type": "Long Integer" }] }],
          "serverActions": [
            { "name": "Collect", "inputs": [{ "name": "Brief", "type": "Summary" }], "locals": [{ "name": "Rec", "type": "Applicant" }], "flow": [
              { "kind": "assign", "name": "Fill", "assign": { "Rec.Code": "7" } },
              { "kind": "execute", "action": "CreateOrUpdateApplicant", "name": "Save", "args": { "Source": "Rec" } } ] },
            { "name": "Idle", "flow": [] }
          ]
        }
        """;

    [Fact]
    public void An_entity_attribute_and_structure_list_their_assignments_saves_and_variables()
    {
        var (blank, dir, failures) = Start();
        Body(blank, dir, failures);
    }

    // Model types load only after Start() has skipped a machine without Service Studio.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    void Body(string blank, string dir, List<string> failures)
    {
        var spec = Path.Combine(dir, "sites-spec.json");
        File.WriteAllText(spec, Spec);
        var built = Path.Combine(dir, "sites.oml");
        var (code, report) = OmlCli.Core.Specs.Apply.Execute(blank, spec, built);
        if (code != 0) { failures.Add("build: " + JsonSerializer.Serialize(report)); Done(failures); return; }
        using (var m = Model.Load(built))
        {
            var entity = Builder.DataSites(ElementPaths.Resolve(m, "Applicant"), forUses: true);
            var paths = string.Join(", ", entity.Select(s => s.Key + "=" + s.Value));
            if (entity.GetValueOrDefault("Collect/Fill/Assignment[0]") != "Assignment") failures.Add("the assignment of Rec.Code is a site of the entity: " + paths);
            if (entity.GetValueOrDefault("Collect/Save") != "ExecuteAction") failures.Add("the Save call is a site of the entity: " + paths);
            if (entity.GetValueOrDefault("Collect/Rec") != "LocalVariable") failures.Add("the local variable of its type is a site of the entity: " + paths);
            if (entity.Keys.Any(k => k.StartsWith("Idle", StringComparison.Ordinal))) failures.Add("an action that does not use it is no site: " + paths);
            if (entity.ContainsValue("ParsedExpression")) failures.Add("a parsed expression is reported as the node that holds it: " + paths);

            var attribute = Builder.DataSites(ElementPaths.Resolve(m, "Applicant/Code"), forUses: true);
            if (!attribute.ContainsKey("Collect/Fill/Assignment[0]")) failures.Add("the assignment of Applicant.Code: " + string.Join(", ", attribute.Keys));
            if (attribute.ContainsKey("Collect/Rec")) failures.Add("a variable of the entity's type does not use the attribute: " + string.Join(", ", attribute.Keys));

            var structure = Builder.DataSites(ElementPaths.Resolve(m, "Summary"), forUses: true);
            if (structure.GetValueOrDefault("Collect/Brief") is null) failures.Add("the input of the structure's type: " + string.Join(", ", structure.Keys));

            // The delete check keeps its own answer: paths only, nothing added for the entity.
            var usages = Builder.DataUsages(ElementPaths.Resolve(m, "Applicant/Code"));
            if (!usages.Contains("Collect/Fill/Assignment[0]/ParsedExpression[0]")) failures.Add("the delete check sees the assignment: " + string.Join(", ", usages));
        }
        Done(failures);
    }
}

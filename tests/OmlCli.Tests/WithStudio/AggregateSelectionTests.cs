using OmlCli.Core.Checks;
using OmlCli.Core.Models;
using OmlCli.Core.Specs;
using OmlCli.Shared.Checks;
using OutSystems.Model.Logic.Aggregates;
using OutSystems.Model.Types;
namespace OmlCli.Tests.WithStudio;

// The attribute selection of a screen aggregate: the attributes of a source that are visible in its data tab
// (IAliasedSource.AttributesInPreview, read by enumeration). An aggregate that oml builds selects none, the default. Service
// Studio's getDataExposure reads the same collection with ToList(), which copies every attribute of the entity (the collection's
// Count and CopyTo ignore visibility), so it reports them all and attributesAreDefault false whatever the selection is.
// The optional rule aggregate-unused-attributes flags a selection that the screen does not read. Both read the Model API only.
[Collection(StudioCollection.Name)]
public sealed class AggregateSelectionTests(StudioFixture studio) : StudioTest(studio)
{
    const string Spec = """
        {
          "entities": [{ "name": "Part", "attributes": [{ "name": "Name" }, { "name": "Price" }, { "name": "Notes" }] }],
          "screens": [{ "name": "PartList",
            "aggregates": [{ "name": "GetParts", "sources": ["Part"], "maxRecords": 50 }],
            "widgets": [{ "type": "TableRecords", "source": "GetParts.List", "row": [
              { "type": "RowCell", "children": [{ "type": "Expression", "value": "GetParts.List.Current.Part.Name" }] }] }] }]
        }
        """;

    [Fact]
    public void An_aggregate_built_from_a_spec_keeps_the_default_selection()
    {
        var (blank, dir, failures) = Start();
        var module = Build(blank, dir, failures);
        Check(failures, module is not null, "the spec applies");
        if (module is not null) Default(module, failures);
        Done(failures);
    }

    [Fact]
    public void The_rule_flags_a_selection_that_the_screen_does_not_read_and_only_that()
    {
        var (blank, dir, failures) = Start();
        var module = Build(blank, dir, failures);
        Check(failures, module is not null, "the spec applies");
        if (module is not null) Rule(module, failures);
        Done(failures);
    }

    static void Check(List<string> failures, bool condition, string message) { if (!condition) failures.Add(message); }

    static string? Build(string blank, string dir, List<string> failures)
    {
        var spec = Path.Combine(dir, "spec.json");
        File.WriteAllText(spec, Spec);
        var output = Path.Combine(dir, "out.oml");
        var (code, report) = Apply.Execute(blank, spec, output);
        if (code == 0) return output;
        failures.Add("apply: " + System.Text.Json.JsonSerializer.Serialize(report));
        return null;
    }

    static IEnumerable<OutSystems.Model.IObjectSignature> Walk(OutSystems.Model.IObjectSignature root)
    {
        foreach (var child in root.Children)
        {
            if (child is OutSystems.Model.IReference) continue;
            yield return child;
            foreach (var nested in Walk(child)) yield return nested;
        }
    }

    static IAggregate Aggregate(OutSystems.Model.Applications.IModule module, string name) =>
        Walk((OutSystems.Model.IObjectSignature)module).OfType<IAggregate>().Single(a => Model.NameOf(a) == name);

    static void Default(string path, List<string> failures)
    {
        var module = Model.Load(path);
        var sources = Aggregate((OutSystems.Model.Applications.IModule)module, "GetParts").AsDatabaseAggregate!.Sources.ToList();
        Check(failures, sources.Count == 1, "GetParts has one source");
        foreach (var source in sources)
        {
            // Enumerated (foreach): the selected attributes. Any(), Count() and ToList() on this collection read its
            // Count and CopyTo, which hold every attribute of the entity, selected or not (Service Studio's
            // AttributesInPreviewWrapper); getDataExposure reads it with ToList(), so it reports all of them.
            var selected = new List<IAttributeSignature>();
            foreach (var a in source.AttributesInPreview) selected.Add(a);
            Check(failures, selected.Count == 0, "no attribute of " + Model.NameOf(source) + " is selected: the default");
            Check(failures, source.AttributesInPreview.ToList().Count == 4,
                "ToList() on the selection copies all 4 attributes of Part, as getDataExposure does");
        }
        var hits = CheckRules.Run(module, _ => true, (r, k) => CheckCatalog.All.Single(x => x.Id == r).Options![k]).Hits;
        Check(failures, !hits.Any(h => h.Rule == "aggregate-unused-attributes"), "the rule is silent on the default selection");
    }

    static void Rule(string path, List<string> failures)
    {
        var module = Model.Load(path);
        List<CheckRules.Hit> Hits() =>
            CheckRules.Run(module, _ => true, (r, k) => CheckCatalog.All.Single(x => x.Id == r).Options![k]).Hits
                .Where(h => h.Rule == "aggregate-unused-attributes").ToList();
        var rule = CheckCatalog.All.Single(r => r.Id == "aggregate-unused-attributes");
        Check(failures, !rule.Default, "the rule is off by default");
        Check(failures, !CheckCatalog.Classic.Contains(rule.Id), "the rule is not one of the classic rules");

        var source = Aggregate((OutSystems.Model.Applications.IModule)module, "GetParts").AsDatabaseAggregate!.Sources.Single();
        var attributes = ((OutSystems.Model.Data.IEntitySignature)source.Source).Attributes.Cast<IAttributeSignature>()
            .ToDictionary(a => Model.NameOf(a)!, a => a);
        Check(failures, Hits().Count == 0, "no hit on the default selection");

        // Only what the screen reads: no hit.
        source.AttributesInPreview.Add(attributes["Name"]);
        Check(failures, Hits().Count == 0, "no hit when the selection is what the screen reads");

        // The whole entity selected: Id, Price and Notes are not read.
        foreach (var a in attributes.Values) if (!source.AttributesInPreview.Contains(a)) source.AttributesInPreview.Add(a);
        var hits = Hits();
        Check(failures, hits.Count == 1, "one hit on the full selection: " + hits.Count);
        if (hits.Count == 1)
        {
            var text = System.Text.Json.JsonSerializer.Serialize(hits[0]);
            foreach (var read in new[] { "Id", "Price", "Notes" })
                Check(failures, text.Contains(read), "the hit names the unread attribute " + read + ": " + text);
            Check(failures, text.Contains("selects 4 attributes of Part and PartList reads 1"), "the hit counts them: " + text);
        }
    }
}

using OmlCli.Core.Models;
using OmlCli.Core.Specs;
using OutSystems.Model;
using OutSystems.Model.Enumerations;

namespace OmlCli.Tests.WithStudio;

[Collection(StudioCollection.Name)]
public sealed class ScaffoldTests(StudioFixture studio) : StudioTest(studio)
{
    // A clash with a generated CRUD action must be refused, not renamed.
    [Fact]
    public void A_name_clash_with_a_generated_CRUD_action_is_refused()
    {
        var (blank, dir, failures) = Start();
        var spec = Path.Combine(dir, "spec.json");
        File.WriteAllText(spec, """{ "entities": [ { "name": "Order", "attributes": [{ "name": "Name" }] } ], "serverActions": [ { "name": "GetOrder" } ] }""");
        var (clashCode, _) = Apply.Execute(blank, spec, Path.Combine(dir, "clash.oml"));
        if (clashCode == 0) failures.Add("name clash with a CRUD action was not detected");
        Done(failures);
    }

    // Scaffolding on a bare module, including a dependency-owned layout's placeholder proxies; an invalid layout or template is never saved.
    [Fact]
    public void List_and_detail_screens_scaffold_with_a_referenced_layout()
    {
        var (blank, dir, failures) = Start();
        Scaffold(blank, dir, failures);
        Done(failures);
    }

    static void Scaffold(string blank, string dir, List<string> failures)
    {
        var services = Model.Services();
        var spec = Path.Combine(dir, "spec.json");
        var scaffoldSource = Path.Combine(dir, "scaffold-source.oml");
        using (var producer = services.CreateESpace(SegmentationKind.CrossDevice, "Layouts", "", false, services.NewKey()))
        using (var consumer = Model.Load(blank))
        {
            var block = producer.CreateMobileFlow("Common", services.NewKey()).CreateBlock("TestLayout", services.NewKey());
            Reflect.Property(block, "Public", writable: true)!.SetValue(block, true);
            foreach (var placeholder in new[] { "Title", "Actions", "MainContent", "Footer" })
                block.CreateWidget<OutSystems.Model.UI.Mobile.Widgets.IPlaceholderWidget>(placeholder, services.NewKey());
            consumer.AddDependency<OutSystems.Model.UI.Mobile.IMobileBlock, OutSystems.Model.UI.Mobile.IMobileBlockSignature>(block);
            var theme = consumer.CreateMobileTheme("ScaffoldTheme", services.NewKey());
            Reflect.Property(consumer, "DefaultMobileTheme", writable: true)!.SetValue(consumer, theme);
            Model.Save(consumer, scaffoldSource);
        }
        File.WriteAllText(spec, """
            { "entities": [{ "name": "Category", "attributes": [{ "name": "Name" }] }, { "name": "Item", "attributes": [
                { "name": "Name", "mandatory": true, "length": 50 }, { "name": "Active", "type": "Boolean" },
                { "name": "CategoryId", "type": "Category Identifier" } ] }],
              "screens": [
                { "name": "Items", "template": "list", "entity": "Item", "layout": "TestLayout",
                  "title": [{ "type": "Text", "text": "Items" }],
                  "placeholders": { "Actions": [{ "type": "Text", "text": "Toolbar" }], "Footer": [{ "type": "Text", "text": "Footer content" }] } },
                { "name": "ItemDetail", "template": "detail", "entity": "Item", "layout": "TestLayout" },
                { "name": "BareItems", "template": "list", "entity": "Item" } ] }
            """);
        var scaffoldOut = Path.Combine(dir, "scaffold.oml");
        var (scaffoldCode, scaffoldReport) = Apply.Execute(scaffoldSource, spec, scaffoldOut);
        if (scaffoldCode != 0) failures.Add("scaffold: " + System.Text.Json.JsonSerializer.Serialize(scaffoldReport));
        else
        {
            using var built = Model.Load(scaffoldOut);
            var all = Descendants(built).ToList();
            if (!all.Any(o => Reflect.Get(o, "Action") is { } action && Model.NameOf(action) == "CreateOrUpdateItem"))
                failures.Add("scaffold Save lost its CRUD reference");
            foreach (var destination in new[] { "Items", "ItemDetail" })
                if (!all.Any(o => Reflect.Get(o, "Destination") is { } d && Model.NameOf(d) == destination))
                    failures.Add("scaffold navigation missing: " + destination);
            if (!all.Any(o => Reflect.Get(o, "SourceBlock") is { } b && Model.NameOf(b) == "TestLayout"))
                failures.Add("scaffold referenced layout missing");
            if (!all.OfType<OutSystems.Model.UI.Mobile.Widgets.IPlaceholderContentWidgetSignature>()
                .Any(p => p.Placeholder.Name == "Footer" && p.Widgets.Any()))
                failures.Add("scaffold named placeholder content missing");
            if (!all.OfType<IExpression>().Any(e => e.Text == "FetchItemRecords.List.Current.Item.Name"))
                failures.Add("scaffold form bindings missing");
            if (!all.OfType<IExpression>().Any(e => e.Text == "\"btn btn-primary\""))
                failures.Add("scaffold theme classes missing");
            // List tables leave out the identifier column; only the detail link passes the Id (both lists link to ItemDetail).
            var idUses = new[] { "Items", "BareItems" }.Sum(s => Descendants(ElementPaths.Resolve(built, s))
                .OfType<IExpression>().Count(e => e.Text == "FetchItemRecords.List.Current.Item.Id"));
            if (idUses != 2) failures.Add($"scaffold list shows the identifier column ({idUses} Id expressions, expected 2 link arguments)");
        }
        foreach (var invalid in new[] {
            """{ "screens": [{ "name": "MissingLayout", "layout": "NoSuchLayout" }] }""",
            """{ "screens": [{ "name": "BadSlot", "layout": "TestLayout", "placeholders": { "Wrong": [] } }] }""",
            """{ "screens": [{ "name": "BadTemplate", "template": "unknown", "entity": "Item" }] }"""
        })
        {
            File.WriteAllText(spec, invalid);
            var rejectedOut = Path.Combine(dir, "rejected.oml");
            var (invalidCode, _) = Apply.Execute(scaffoldSource, spec, rejectedOut);
            if (invalidCode == 0 || File.Exists(rejectedOut)) failures.Add("invalid scaffold/layout spec was saved: " + invalid);
        }
    }
}

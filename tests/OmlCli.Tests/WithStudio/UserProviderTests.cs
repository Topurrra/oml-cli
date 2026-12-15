using System.Text.Json;
using OmlCli.Core.Models;
using OmlCli.Core.Specs;
using OutSystems.Model;
using OutSystems.Model.Enumerations;

namespace OmlCli.Tests.WithStudio;

// module.userProvider sets the User Provider to a referenced producer module. Loads the Model API like the other
// WithStudio tests; Service Studio itself is not started.
[Collection(StudioCollection.Name)]
public sealed class UserProviderTests(StudioFixture studio) : StudioTest(studio)
{
    [Fact]
    public void User_provider_is_set_from_a_reference_and_refused_without_one()
    {
        var (blank, dir, failures) = Start();
        Body(blank, dir, failures);
    }

    // Model types load only after Start() has skipped a machine without Service Studio.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    void Body(string blank, string dir, List<string> failures)
    {
        var producerPath = Path.Combine(dir, "users.oml");
        using (var module = Model.Services().CreateESpace(SegmentationKind.CrossDevice, "Users", "", false, Model.Services().NewKey()))
            Model.Save(module, producerPath);
        var spec = Path.Combine(dir, "user-provider.json");
        File.WriteAllText(spec, JsonSerializer.Serialize(new
        {
            entities = new[] { new { name = "Account", @public = true, attributes = new[] { new { name = "Name" } } } }
        }));
        var producerWithData = Path.Combine(dir, "users-data.oml");
        if (Apply.Execute(producerPath, spec, producerWithData).code != 0) { failures.Add("producer setup failed"); Done(failures); return; }

        // Refused without a reference: a clear message, nothing saved.
        File.WriteAllText(spec, """{ "module": { "userProvider": "Users" } }""");
        var refused = Apply.Execute(blank, spec, Path.Combine(dir, "refused.oml"));
        var text = JsonSerializer.Serialize(refused.report);
        if (refused.code == 0 || !text.Contains("Add the reference first")) failures.Add("userProvider without a reference was not refused clearly: " + text);

        // A reference in the same spec is applied first.
        File.WriteAllText(spec, JsonSerializer.Serialize(new
        {
            references = new[] { new { producer = producerWithData, elements = new[] { "Account" } } },
            module = new { userProvider = "Users" }
        }));
        var output = Path.Combine(dir, "provider.oml");
        var (code, report) = Apply.Execute(blank, spec, output);
        if (code != 0) failures.Add("userProvider apply: " + JsonSerializer.Serialize(report));
        else
        {
            using var m = Model.Load(output);
            var reference = m.References.FirstOrDefault(r => r.Name == "Users");
            if (Reflect.Get(m, "UserProviderESpaceName")?.ToString() != "Users") failures.Add("UserProviderESpaceName is not Users");
            if (reference is null || Reflect.Get(m, "UserProviderESpaceKey") is not { } stored || stored.ToString() != reference.ModuleKey.ToString()) failures.Add("UserProviderESpaceKey is not the referenced module's key");
        }
        Done(failures);
    }
}

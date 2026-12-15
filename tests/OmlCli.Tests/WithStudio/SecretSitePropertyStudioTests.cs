using System.Text.Json;
using OmlCli.Core.Inspection;
using OmlCli.Core.Models;
using OmlCli.Core.Reviews;
using OmlCli.Core.Specs;

namespace OmlCli.Tests.WithStudio;

// A secret site property's default never reaches inspect, the review snapshot or the search documents; a plain one
// does. Loads the Model API like the other WithStudio tests; Service Studio itself is not started.
[Collection(StudioCollection.Name)]
public sealed class SecretSitePropertyStudioTests(StudioFixture studio) : StudioTest(studio)
{
    const string Placeholder = "placeholder-not-a-value";

    [Fact]
    public void Secret_default_is_masked_everywhere_oml_prints_or_stores_it()
    {
        var (blank, dir, failures) = Start();
        Body(blank, dir, failures);
    }

    // Model types load only after Start() has skipped a machine without Service Studio.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    void Body(string blank, string dir, List<string> failures)
    {
        var spec = Path.Combine(dir, "secret.json");
        var output = Path.Combine(dir, "secret.oml");
        File.WriteAllText(spec, """
            { "siteProperties": [
              { "name": "ApiKey", "type": "Text", "default": "\"placeholder-not-a-value\"" },
              { "name": "Token", "type": "Text", "secret": true },
              { "name": "Region", "type": "Text", "default": "\"eu-plain\"" } ] }
            """);
        var (code, report) = Apply.Execute(blank, spec, output);
        if (code != 0) failures.Add("apply: " + JsonSerializer.Serialize(report));
        else
        {
            if (JsonSerializer.Serialize(report).Contains(Placeholder, StringComparison.Ordinal))
                failures.Add("apply report carries the secret default");
            using var built = Model.Load(output);
            if (!built.SiteProperties.Single(p => p.Name == "Token").IsSecret) failures.Add("spec secret key not applied");
            // Service Studio's build refuses a secret property that still has a default, so the flag is set here in
            // memory only (never saved): the model as it stands before the default is cleared.
            var key = built.SiteProperties.Single(p => p.Name == "ApiKey");
            key.IsSecret = true;
            key.SetDefaultValue("\"" + Placeholder + "\""); // marking it secret may clear the default

            var inspect = JsonSerializer.Serialize(Inspect.Filter(built, true, "siteProperties"));
            if (inspect.Contains(Placeholder, StringComparison.Ordinal)) failures.Add("inspect prints the secret default");
            if (!inspect.Contains(SecretValue.Mask, StringComparison.Ordinal)) failures.Add("inspect shows no mask");
            if (!inspect.Contains("\"secret\":true", StringComparison.Ordinal)) failures.Add("inspect lacks secret: true");
            if (!inspect.Contains("eu-plain", StringComparison.Ordinal)) failures.Add("inspect lost a plain default");

            var snapshot = ReviewModel.Read(built);
            var props = snapshot.Items.Values.Where(i => i.Name == "ApiKey").Single().Props;
            if (props.GetValueOrDefault("DefaultValue") != SecretValue.Mask) failures.Add("review snapshot is not masked");
            if (snapshot.Items.Values.Any(i => i.Props.Values.Any(v => v.Contains(Placeholder, StringComparison.Ordinal))))
                failures.Add("review snapshot carries the secret default");

            var docs = ModuleSearch.Read(built).docs;
            if (docs.Any(d => d.Body.Contains(Placeholder, StringComparison.Ordinal)
                || d.Keys.Contains(Placeholder, StringComparison.Ordinal)))
                failures.Add("search documents carry the secret default");
        }
        Done(failures);
    }
}

using System.Text.Json;
using OmlCli.Core.Inspection;
using OmlCli.Core.Models;
using OutSystems.Model;

namespace OmlCli.Tests.WithStudio;

[Collection(StudioCollection.Name)]
public sealed class DescribeTests(StudioFixture studio) : StudioTest(studio)
{
    [Fact]
    public void Describe_reads_the_built_module()
    {
        var (_, _, failures) = Start();
        CheckBuilt(BuiltModule(), failures);
        Done(failures);
    }

    // A test method names no model type itself, so that without Service Studio it skips instead of failing to compile.
    static void CheckBuilt(string path, List<string> failures)
    {
        using var built = Model.Load(path);
        Check(built, failures);
    }

    static void Check(IESpace module, List<string> failures)
    {
        var result = JsonSerializer.SerializeToElement(Describe.Run(module, "FetchOrder", 0, []));
        var text = result.GetProperty("text").GetString()!;
        foreach (var line in new[] { "query GetOrders:", "if GetOrders.List.Empty:", "else:", "for each GetOrders.List:", "call CreateOrUpdateOrder(Source = Rec)  [entity action]", "raise SelfTestError(\"none\")" })
            if (!text.Contains(line, StringComparison.Ordinal)) failures.Add("describe missing: " + line);
        var screen = JsonSerializer.SerializeToElement(Describe.Run(module, "MainFlow/Orders", 1, []));
        if (!screen.GetProperty("text").GetString()!.Contains("OnInitialize -> Init")) failures.Add("describe missing screen lifecycle");
    }
}


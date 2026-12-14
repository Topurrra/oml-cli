using OmlCli.Core.Models;
using OmlCli.Core.Specs;
using OmlCli.Core.StudioLink;

namespace OmlCli.Tests.WithStudio;

// The write-back after `oml publish <file>` on an open module: the open copy goes over the file only when the file holds
// nothing the open copy lacks.
[Collection(StudioCollection.Name)]
public sealed class StudioPushTests(StudioFixture studio) : StudioTest(studio)
{
    [Fact]
    public void Write_back_never_replaces_a_file_that_differs_from_the_open_copy()
    {
        var (_, dir, failures) = Start();
        Run(BuiltModule(), dir, failures);
        Done(failures);
    }

    static void Run(string built, string dir, List<string> failures)
    {
        var spec = Path.Combine(dir, "more.json");
        File.WriteAllText(spec, """{ "entities": [ { "name": "OmlNote", "attributes": [ { "name": "Text", "type": "Text" } ] } ] }""");
        var more = Path.Combine(dir, "more.oml");
        if (Apply.Execute(built, spec, more).code != 0) { failures.Add("push: the apply that adds an entity failed"); return; }
        var (name, same, differs) = Decide(built, more);
        if (same is not null) failures.Add("push: a file equal to the open copy was refused: " + same);
        if (differs is null) failures.Add("push: a file with an entity the open copy lacks may be overwritten");
        else if (!differs.Contains("OmlNote", StringComparison.Ordinal) || !differs.Contains("kept", StringComparison.Ordinal))
            failures.Add($"push: the refusal for '{name}' does not name the difference and say the file was kept: {differs}");
        // The other way round (the file lacks what the open copy has) is a difference too.
        if (Decide(more, built).differs is null) failures.Add("push: a file that lacks an element of the open copy may be overwritten");
    }

    // The refusal for the file equal to the open copy, and for the file that differs from it.
    static (string name, string? same, string? differs) Decide(string open, string file)
    {
        using var a = Model.Load(open);
        using var b = Model.Load(file);
        using var again = Model.Load(open);
        return (((OutSystems.Model.Applications.IModule)a).Name, StudioPush.WriteBackRefusal("M", a, again), StudioPush.WriteBackRefusal("M", a, b));
    }
}

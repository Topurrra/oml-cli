using OmlCli.Shared;
namespace OmlCli.Tests.Shared;

// Each sentence of ProfileSteps under each profile. The profile reaches ProfileSteps through the InternalEnv mirrors, which are
// set here and restored after: process-wide state, so the class is in the ProcessState collection.
[Collection(ProcessStateCollection.Name)]
public sealed class ProfileStepsTests : IDisposable
{
    static readonly string[] Names = [InternalEnv.CommandsOff, InternalEnv.AutoApproveInstall, InternalEnv.AutoApprovePublish, InternalEnv.AutoApproveReferences];

    readonly Dictionary<string, string?> saved = Names.ToDictionary(n => n, InternalEnv.Get);

    public void Dispose() { foreach (var (n, v) in saved) InternalEnv.Set(n, v); }

    static void Set(string? off = null, params string[] on)
    {
        foreach (var n in Names) InternalEnv.Set(n, null);
        InternalEnv.Set(InternalEnv.CommandsOff, off);
        foreach (var n in on) InternalEnv.Set(n, "1");
    }

    [Fact]
    public void Default_profile_asks_before_install_and_says_nothing_of_publish_and_references()
    {
        var f = new Failures();
        Set();
        Expect(f, "install default", ProfileSteps.Install("oml install S.oml M.oml"), "ask before oml install.");
        Expect(f, "install batch default", ProfileSteps.Install("oml install --batch i.json"), "ask before oml install --batch.");
        Expect(f, "publish default", ProfileSteps.Publish("M"), null);
        Expect(f, "publish default asked", ProfileSteps.Publish("M", "Ask first."), "Ask first.");
        Expect(f, "references default", ProfileSteps.References("C"), null);
        Expect(f, "long way default", ProfileSteps.LongWay("M.oml", "s.json"), null);
        f.Done();
    }

    [Fact]
    public void With_autoApprove_on_each_step_runs_without_asking_and_names_the_setting()
    {
        var f = new Failures();
        Set(null, InternalEnv.AutoApproveInstall, InternalEnv.AutoApprovePublish, InternalEnv.AutoApproveReferences);
        Expect(f, "install on", ProfileSteps.Install("oml install S.oml M.oml"), "then install without asking: oml install S.oml M.oml (project profile: autoApprove.install).");
        Expect(f, "publish on", ProfileSteps.Publish("M"), "Publish without asking when the task needs it: oml publish M (project profile: autoApprove.publish).");
        Expect(f, "references on", ProfileSteps.References("C"), "Refresh references without asking: oml references C (project profile: autoApprove.references).");
        Expect(f, "long way on", ProfileSteps.LongWay("M.oml", "s.json"),
            "autoApprove.install is on: next time run oml apply M.oml s.json without a staged path; it backs up, changes and checks the module in one step.");
        f.Done();
    }

    // A command turned off wins over its autoApprove setting.
    [Fact]
    public void A_command_turned_off_wins_over_its_autoApprove_setting()
    {
        var f = new Failures();
        Set("install,publish,references", InternalEnv.AutoApprovePublish, InternalEnv.AutoApproveReferences);
        Expect(f, "install off", ProfileSteps.Install("oml install S.oml M.oml"), "the user installs (project profile: commands.install is off): tell them the command, oml install S.oml M.oml, for after they turn it on (only the user does: oml config set commands.install on).");
        Expect(f, "publish off", ProfileSteps.Publish("M"), "The user publishes M in Service Studio (project profile: commands.publish is off).");
        Expect(f, "references off", ProfileSteps.References("C"), "The user refreshes references in Service Studio (project profile: commands.references is off).");
        f.Done();
    }

    static void Expect(Failures f, string label, string? actual, string? expected) =>
        f.Check(actual == expected, $"{label}: got '{actual}', expected '{expected}'");
}

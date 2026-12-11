namespace OmlCli.Shared;

// The next step of a command, when it names a gated step (install, publish, references), follows the project
// profile (.oml/oml-config.json): agents follow `next`, not a profile they read once, so `next` says what THIS project
// wants, in one sentence with the exact command. A step the profile lets run without asking (autoApprove.*) says to run
// it and names the setting; a command the profile turns off (commands.*) is the user's step; otherwise the text is what
// it was before profiles (no change for a project without one).
// The launcher mirrors the profile into InternalEnv on every run (ProjectConfig.ApplyEnvironment): Core runs in its own
// load context, so the mirrors are how the profile reaches here. No model types: the launcher compiles this file too.
static class ProfileSteps
{
    enum Mode { Ask, Now, User }

    // The gated commands the profile turns off (install, publish, references, studio), comma-separated.
    internal static bool Off(string command) =>
        (InternalEnv.Get(InternalEnv.CommandsOff) ?? "").Split(',', StringSplitOptions.TrimEntries).Contains(command);

    static Mode Of(string command, string mirror) =>
        Off(command) ? Mode.User : InternalEnv.Is(mirror) ? Mode.Now : Mode.Ask;

    // After a staged apply: the install of `command` (oml install <staged> <target>, or oml install --batch <index>).
    internal static string Install(string command) => Of("install", InternalEnv.AutoApproveInstall) switch
    {
        Mode.Now => $"then install without asking: {command} (project profile: autoApprove.install).",
        Mode
            .User => $"the user installs (project profile: commands.install is off): tell them the command, {command}, for after they turn it on (only the user does: oml config set commands.install on).",
        _ => "ask before " + (command.Contains("--batch") ? "oml install --batch." : "oml install."),
    };

    // After a change that is in the module (install, apply in place, references): its publish. `asked` is the text
    // while the project asks first (null: none).
    internal static string? Publish(string module, string? asked = null) =>
        Of("publish", InternalEnv.AutoApprovePublish) switch
        {
            Mode
                .Now => $"Publish without asking when the task needs it: oml publish {module} (project profile: autoApprove.publish).",
            Mode.User => $"The user publishes {module} in Service Studio (project profile: commands.publish is off).",
            _ => asked,
        };

    // The reference refresh of `module` (a consumer of a changed public element).
    internal static string? References(string module, string? asked = null) =>
        Of("references", InternalEnv.AutoApproveReferences) switch
        {
            Mode
                .Now => $"Refresh references without asking: oml references {module} (project profile: autoApprove.references).",
            Mode.User => "The user refreshes references in Service Studio (project profile: commands.references is off).",
            _ => asked,
        };

    // apply with a staged path where the profile lets it change the module itself: the shorter way, for the saved
    // report.
    internal static string? LongWay(string module, string specs) =>
        InternalEnv.Is(InternalEnv.AutoApproveInstall)
            ? $"autoApprove.install is on: next time run oml apply {module} {specs} without a staged path; it backs up, changes and checks the module in one step."
            : null;

    // The plain summary `oml config` starts with: what the next change will do, in four lines. `on` answers a setting
    // key (autoApprove.*, commands.*) with true or false; the words are the ones the next steps above use.
    internal static string[] Summary(Func<string, bool> on)
    {
        bool inPlace = on("autoApprove.install") && on("commands.install");
        string Say(string command, string approve)
        {
            if (!on("commands." + command)) return $"the user's step (commands.{command} is off)";
            return on(approve) ? "no question (autoApprove." + approve.Split('.')[1] + ")" : "ask first";
        }
        var apply =
            inPlace ? "Apply changes the module itself after a backup, with no staged copy"
            : "Apply writes a staged copy; the module changes only at install";
        apply +=
            on("autoApprove.apply") ? "; agents run it without asking."
            : "; agents show the spec and ask before each apply.";
        var install = inPlace ? "Install: part of apply, no question."
            : "Install: "
                + (on("commands.install") ? "agents ask first." : "the user's step (commands.install is off).");
        return
        [
            apply,
            install,
            $"Publish: {Say("publish", "autoApprove.publish")}. References: {Say("references", "autoApprove.references")}.",
            $"Deleting an existing element: {(on("autoApprove.deletes") ? "no question" : "ask first")}. Changing or deleting data: {(on("autoApprove.dataDeletion") ? "no question" : "ask first")}.",
        ];
    }
}

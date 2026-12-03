namespace OmlCli;

// The next step of a command, when it names a gated step (install, publish, references, LifeTime), follows the project
// profile (.oml/oml-config.json): agents follow `next`, not a profile they read once, so `next` says what THIS project
// wants, in one sentence with the exact command. A step the profile lets run without asking (autoApprove.*) says to run
// it and names the setting; a command the profile turns off (commands.*) is the user's step; otherwise the text is what
// it was before profiles (no change for a project without one).
// The launcher sets the variables from the profile on every run (ProjectConfig.ApplyEnvironment), never from the
// caller's environment: Core runs in its own load context and a warm worker gets the caller's environment, so
// variables are how the profile reaches here. No model types: the launcher compiles this file too (lifetime).
static class ProfileSteps
{
    enum Mode { Ask, Now, User }

    // OML_COMMANDS_OFF: the gated commands the profile turns off (install, publish, references, lifetime, studio), comma-separated.
    internal static bool Off(string command) =>
        (Environment.GetEnvironmentVariable("OML_COMMANDS_OFF") ?? "").Split(',', StringSplitOptions.TrimEntries).Contains(command);

    static Mode Of(string command, string variable) =>
        Off(command) ? Mode.User : Environment.GetEnvironmentVariable(variable) == "1" ? Mode.Now : Mode.Ask;

    // After a staged apply: the install of `command` (oml install <staged> <target>, or oml install --batch <index>).
    internal static string Install(string command) => Of("install", "OML_AUTO_APPROVE_INSTALL") switch
    {
        Mode.Now => $"then install without asking: {command} (project profile: autoApprove.install).",
        Mode.User => $"the user installs (project profile: commands.install is off): tell them the command, {command}, for after they turn it on (only the user does: oml config set commands.install on).",
        _ => "ask before " + (command.Contains("--batch") ? "oml install --batch." : "oml install."),
    };

    // After a change that is in the module (install, apply in place, references): its publish. `asked` is the text while
    // the project asks first (null: none).
    internal static string? Publish(string module, string? asked = null) => Of("publish", "OML_AUTO_APPROVE_PUBLISH") switch
    {
        Mode.Now => $"Publish without asking when the task needs it: oml publish {module} (project profile: autoApprove.publish).",
        Mode.User => $"The user publishes {module} in Service Studio (project profile: commands.publish is off).",
        _ => asked,
    };

    // The reference refresh of `module` (a consumer of a changed public element).
    internal static string? References(string module, string? asked = null) => Of("references", "OML_AUTO_APPROVE_REFERENCES") switch
    {
        Mode.Now => $"Refresh references without asking: oml references {module} (project profile: autoApprove.references).",
        Mode.User => "The user refreshes references in Service Studio (project profile: commands.references is off).",
        _ => asked,
    };

    // A LifeTime step: `step` is the subcommand and its arguments (tag, deploy, abort, continue).
    internal static string? LifeTime(string step, string? asked = null) => Of("lifetime", "OML_AUTO_APPROVE_DEPLOY") switch
    {
        Mode.Now => $"Run it without asking: oml lifetime {step} (project profile: autoApprove.deploy).",
        Mode.User => "The user does this step in LifeTime (project profile: commands.lifetime is off).",
        _ => asked,
    };

    // apply with a staged path where the profile lets it change the module itself: the shorter way, for the saved report.
    internal static string? LongWay(string module, string specs) =>
        Environment.GetEnvironmentVariable("OML_AUTO_APPROVE_INSTALL") == "1"
            ? $"autoApprove.install is on: next time run oml apply {module} {specs} without a staged path; it backs up, changes and checks the module in one step."
            : null;

    // The plain summary `oml config` starts with: what the next change will do, in four lines. `on` answers a setting key
    // (autoApprove.*, commands.*) with true or false; the words are the ones the next steps above use.
    internal static string[] Summary(Func<string, bool> on)
    {
        bool inPlace = on("autoApprove.install") && on("commands.install");
        string Say(string command, string approve)
        {
            if (!on("commands." + command)) return $"the user's step (commands.{command} is off)";
            return on(approve) ? "no question (autoApprove." + approve.Split('.')[1] + ")" : "ask first";
        }
        var apply = inPlace ? "Apply changes the module itself after a backup, with no staged copy" : "Apply writes a staged copy; the module changes only at install";
        apply += on("autoApprove.apply") ? "; agents run it without asking." : "; agents show the spec and ask before each apply.";
        var install = inPlace ? "Install: part of apply, no question."
            : "Install: " + (on("commands.install") ? "agents ask first." : "the user's step (commands.install is off).");
        return
        [
            apply,
            install,
            $"Publish: {Say("publish", "autoApprove.publish")}. References: {Say("references", "autoApprove.references")}. LifeTime steps: {Say("lifetime", "autoApprove.deploy")}.",
            $"Deleting an existing element: {(on("autoApprove.deletes") ? "no question" : "ask first")}. Changing or deleting data: {(on("autoApprove.dataDeletion") ? "no question" : "ask first")}.",
        ];
    }

    // `oml profile-steps-test`: each sentence under each profile, with the variables set here and restored after.
    internal static string SelfTest()
    {
        string[] names = ["OML_COMMANDS_OFF", "OML_AUTO_APPROVE_INSTALL", "OML_AUTO_APPROVE_PUBLISH", "OML_AUTO_APPROVE_REFERENCES", "OML_AUTO_APPROVE_DEPLOY"];
        var saved = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        var failures = new List<string>();
        void Expect(string label, string? actual, string? expected)
        {
            if (actual != expected) failures.Add($"{label}: got '{actual}', expected '{expected}'");
        }
        void Set(string? off = null, params string[] on)
        {
            foreach (var n in names) Environment.SetEnvironmentVariable(n, null);
            Environment.SetEnvironmentVariable("OML_COMMANDS_OFF", off);
            foreach (var n in on) Environment.SetEnvironmentVariable(n, "1");
        }
        try
        {
            Set();
            Expect("install default", Install("oml install S.oml M.oml"), "ask before oml install.");
            Expect("install batch default", Install("oml install --batch i.json"), "ask before oml install --batch.");
            Expect("publish default", Publish("M"), null);
            Expect("publish default asked", Publish("M", "Ask first."), "Ask first.");
            Expect("references default", References("C"), null);
            Expect("lifetime default", LifeTime("continue K"), null);
            Expect("long way default", LongWay("M.oml", "s.json"), null);

            Set(null, "OML_AUTO_APPROVE_INSTALL", "OML_AUTO_APPROVE_PUBLISH", "OML_AUTO_APPROVE_REFERENCES", "OML_AUTO_APPROVE_DEPLOY");
            Expect("install on", Install("oml install S.oml M.oml"), "then install without asking: oml install S.oml M.oml (project profile: autoApprove.install).");
            Expect("publish on", Publish("M"), "Publish without asking when the task needs it: oml publish M (project profile: autoApprove.publish).");
            Expect("references on", References("C"), "Refresh references without asking: oml references C (project profile: autoApprove.references).");
            Expect("lifetime on", LifeTime("continue K"), "Run it without asking: oml lifetime continue K (project profile: autoApprove.deploy).");
            Expect("long way on", LongWay("M.oml", "s.json"),
                "autoApprove.install is on: next time run oml apply M.oml s.json without a staged path; it backs up, changes and checks the module in one step.");

            // A command turned off wins over its autoApprove setting.
            Set("install,publish,references,lifetime", "OML_AUTO_APPROVE_PUBLISH", "OML_AUTO_APPROVE_REFERENCES", "OML_AUTO_APPROVE_DEPLOY");
            Expect("install off", Install("oml install S.oml M.oml"), "the user installs (project profile: commands.install is off): tell them the command, oml install S.oml M.oml, for after they turn it on (only the user does: oml config set commands.install on).");
            Expect("publish off", Publish("M"), "The user publishes M in Service Studio (project profile: commands.publish is off).");
            Expect("references off", References("C"), "The user refreshes references in Service Studio (project profile: commands.references is off).");
            Expect("lifetime off", LifeTime("continue K"), "The user does this step in LifeTime (project profile: commands.lifetime is off).");
        }
        finally { foreach (var (n, v) in saved) Environment.SetEnvironmentVariable(n, v); }
        return failures.Count == 0 ? "ok" : string.Join(Environment.NewLine, failures);
    }
}

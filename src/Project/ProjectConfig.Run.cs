using System.Text.Json.Nodes;
using OmlCli.Shared.Terminal;

namespace OmlCli.Project;

static partial class ProjectConfig
{
    public static int Run(string[] args)
    {
        if (args is ["--help" or "-h"]) { Console.WriteLine(CliUsage.For("config")); return 0; }
        string? dir = null;
        var dryRun = false;
        var rest = new List<string>();
        string? token = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--dir" && i + 1 < args.Length) dir = args[++i];
            else if (args[i] == "--dry-run") dryRun = true;
            else if (args[i] == "--from-dashboard" && i + 1 < args.Length) token = args[++i];
            else rest.Add(args[i]);
        }
        // An option this command does not take is refused, never ignored: `config set k v --dry-run` must not write.
        var takesDryRun = rest is ["preset", ..];
        if (dryRun && !takesDryRun)
            return Fail(
                $"Unknown option --dry-run for oml config{(rest.Count > 0 ? " " + rest[0] : "")}. Valid options: --dir <project folder>. Nothing was changed.",
                Usage);
        foreach (var word in rest)
        {
            if (!word.StartsWith("--", StringComparison.Ordinal) || word is "--help") continue;
            var valid = takesDryRun ? "--dir <project folder>, --dry-run" : "--dir <project folder>";
            return Fail(word is "--dir" or "--from-dashboard" ? $"{word} needs a value. Nothing was changed."
                : $"Unknown option {word} for oml config{(rest.Count > 0 && !rest[0].StartsWith("--", StringComparison.Ordinal) ? " " + rest[0] : "")}. Valid options: {valid}. Nothing was changed.", Usage);
        }
        if (token is not null && token != DashboardToken)
            return Fail(
                "--from-dashboard is for the dashboard's own Settings page; its proof is valid only inside that dashboard. Nothing was changed.");
        var previous = fromDashboard;
        fromDashboard = token is not null;
        askAtTerminal = true;
        try { return RunConfig(rest, dir, dryRun); }
        finally { fromDashboard = previous; askAtTerminal = false; }
    }

    static int RunConfig(List<string> rest, string? dir, bool dryRun)
    {
        if (dir is not null && !Directory.Exists(dir)) return Fail($"Folder not found: {dir}");
        var start = Path.GetFullPath(dir ?? Environment.CurrentDirectory);
        // The folder a write goes to: the project root, or the folder itself when it has no file yet.
        var target = RootOf(start) ?? start;
        var targetFile = PathIn(target);
        switch (rest)
        {
            case []:
                return PrintProfile(start);
            case ["show"]:
                return PrintSettings(start, targetFile);
            case ["example"]:
                Console.Write(Example());
                return 0;
            case ["presets"]:
                return PrintPresets(start);
            case ["preset", var presetName]:
                return SetPreset(presetName, target, targetFile, dryRun);
            case ["preset"]:
                return Fail($"Name a preset: {string.Join(", ", Presets.Select(p => p.Name))}. {Usage}");
            case ["init"]:
                return InitFile(target, targetFile);
            case ["set"] or ["set", _] when Prompt.Person():
                return SetAsked(rest.Count > 1 ? rest[1] : null, target, targetFile);
            case ["set", var key, .. var words] when words.Count > 0:
                return SetFromWords(key, words, target, targetFile);
            default:
                return Fail(
                    $"Unknown or incomplete config command. {Usage}"
                        + (rest.FirstOrDefault() == "set"
                        ? " A person can add --ask to be asked for the setting and its value." : ""));
        }
    }

    // oml config: the lines an agent follows, with the problems of the file.
    static int PrintProfile(string start)
    {
        var v = Load(start);
        var summary = ProfileSteps.Summary(v.On).ToList();
        TerminalOutput.PrintObject(new
        {
            summary,
            profile = Profile(v),
            file = v.File,
            error = v.Error,
            problems = v.Problems.Count == 0 ? null : v.Problems,
            oldGlobal = OldGlobalNote(v),
            note = v.File is null
                ? "No .oml/oml-config.json here or above: these are the defaults. oml config init writes the file."
                : Path.GetFileName(v.File) == LegacyFileName
                    ? $"{v.File} is the older name: oml config init renames it to {FileName}, and oml config set writes the new name." : null,
        });
        return v.Error is null ? 0 : 1;
    }

    static string ChoicesText(Setting s) => s.Kind switch
    {
        "bool" => "on, off",
        "text" => null!,
        "number" => $"a whole number from {s.Min} to {s.Max}",
        "url" or "url-local" => "an address, or \"\" to clear it",
        "paths" => "one or more folders (oml config set docs.folders <folder> [<folder> ...]); \"\" clears the list",
        _ => string.Join(", ", s.Choices!) + (s.Kind == "list" ? " (one or more, comma-separated)" : ""),
    };

    // oml config show: every setting with its value, source, choices and what it does.
    static int PrintSettings(string start, string targetFile)
    {
        var all = Load(start);
        TerminalOutput.PrintObject(new
        {
            file = all.File ?? targetFile + " (not there yet)",
            error = all.Error,
            problems = all.Problems.Count == 0 ? null : all.Problems,
            oldGlobal = OldGlobalNote(all),
            defaultsChanged = DefaultsChangedNote(all),
            ignoredVariables = RemovedVariables.Lines() is { Count: > 0 } ignored ? ignored : null,
            settings = Settings.Select(s => new
            {
                key = s.Key,
                value = all.Get(s.Key),
                source = all.Origin(s.Key),
                @default = all.Get(s.Key) == s.Default ? null : s.Default,
                choices = ChoicesText(s),
                locked = s.Locked ? true : (bool?)null,
                about = s.About,
            }),
            next = "oml config set <key> <value> changes one; agents read the result with oml config.",
        });
        return all.Error is null ? 0 : 1;
    }

    static int PrintPresets(string start)
    {
        var known = Load(start);
        // Built as a tree: PrintObject drops empty values, and `current` null and empty lists belong to the shape.
        TerminalOutput.PrintNode(new JsonObject
        {
            ["presets"] =
                new JsonArray(
                    Presets.Select(
                        p => (JsonNode)new JsonObject
                        {
                            ["name"] = p.Name,
                            ["title"] = p.Title,
                            ["summary"] = p.Summary,
                            ["set"] = SetNode(p.Set)
                        }).ToArray()),
            ["current"] = CurrentPreset(known),
        });
        return known.Error is null ? 0 : 1;
    }

    static int SetPreset(string presetName, string target, string targetFile, bool dryRun)
    {
        if (Presets.FirstOrDefault(
            p => p.Name.Equals(presetName, StringComparison.OrdinalIgnoreCase)) is not { } chosenPreset)
            return Fail(
                $"Unknown preset '{presetName}'. The presets are {string.Join(", ", Presets.Select(p => p.Name))}.",
                "oml config presets lists them with what each sets.");
        var (presetProblem, presetChanged, presetSame, presetLocked) = ApplyPreset(target, chosenPreset, dryRun);
        if (presetProblem is not null) return Fail(presetProblem);
        TerminalOutput.PrintNode(PresetReport(chosenPreset, targetFile, presetChanged, presetSame, presetLocked,
            dryRun ? $"Dry run: nothing was written. oml config preset {chosenPreset.Name} writes it."
                : "Agents see it in a new session (the session-start hook), or at once with oml config."));
        return 0;
    }

    static int InitFile(string target, string targetFile)
    {
        if (File.Exists(targetFile))
            return Fail($"{targetFile} exists.", "Change it with oml config set <key> <value>, or edit the file.");
        var old = Load(target);   // an older .oml/config.json: its values move to the new file
        if (old.Error is not null) return Fail(old.Error, "Fix or remove the file first. Nothing was changed.");
        var copied = CopyOldGlobal(old);
        FillAuthor(old);
        Save(target, old);
        TerminalOutput.PrintObject(
            new
            {
                file = targetFile,
                copiedFromOldGlobal = OldGlobalCopiedNote(
                copied),
                next = "Edit the file or use oml config set <key> <value>. oml config show explains every setting."
            });
        return 0;
    }

    // oml config set at a terminal with the setting (or a work style) not given in full: the person is asked for it and
    // its value.
    static int SetAsked(string? given, string target, string targetFile)
    {
        var asked =
            given
            ?? Prompt.Ask(
                "Setting (such as ui.targets or testing.browser; oml config show lists them), or a work style: "
                    + string.Join(", ", Presets.Select(p => p.Name)));
        if (asked is not null
            && Presets.FirstOrDefault(p => p.Name.Equals(asked, StringComparison.OrdinalIgnoreCase)) is { } asPreset)
        {
            Prompt.Same($"oml config preset {asPreset.Name}");
            var (askedProblem, askedChanged, askedSame, askedLocked) = ApplyPreset(target, asPreset, false);
            if (askedProblem is not null) return Fail(askedProblem);
            TerminalOutput.PrintNode(PresetReport(asPreset, targetFile, askedChanged, askedSame, askedLocked, null));
            return 0;
        }
        if (asked is null || Find(asked) is not { } chosen)
            return Fail(
                asked is null ? "Nothing was changed." : UnknownSetting(asked), "oml config show lists the settings.");
        Console.WriteLine(TerminalColors.Paint("  " + chosen.About, TerminalColors.Dim));
        var now = Load(target).Get(chosen.Key);
        var value = chosen.Kind switch
        {
            "bool" => Prompt.Choose(chosen.Key, [("on", ""), ("off", "")], now == "true" ? "on" : "off"),
            "choice" => Prompt.Choose(chosen.Key, chosen.Choices!.Select(c => (c, "")).ToList(), now),
            "list" => Prompt.Ask(
                $"{chosen.Key}: one or more of {string.Join(", ", chosen.Choices!)}, comma-separated", now),
            _ => Prompt.Ask(chosen.Key, now),
        };
        if (value is null) return Fail("Nothing was changed.");
        Prompt.Same($"oml config set {chosen.Key} {(value.Contains(' ') ? $"\"{value}\"" : value)}");
        var (askedBad, askedHint, askedSaved, askedCurrent) = Change(target, chosen, value);
        if (askedBad is not null) return Fail(askedBad, askedHint);
        if (Warning(chosen, askedSaved) is { } askedWarning) Console.Error.WriteLine("oml config: " + askedWarning);
        TerminalOutput.PrintObject(
            new
            {
                file = targetFile,
                key = chosen.Key,
                value = askedSaved,
                profile = Profile(
                askedCurrent!),
                warning = Warning(chosen, askedSaved)
            });
        return 0;
    }

    static int SetFromWords(string key, List<string> words, string target, string targetFile)
    {
        if (Find(key) is not { } setting) return Fail(UnknownSetting(key), "oml config show lists the settings.");
        var (bad, hint, saved, current) =
            Change(
                target,
                setting,
                string.Join(setting.Kind == "list" ? "," : setting.Kind == "paths" ? "|" : " ", words));
        if (bad is not null) return Fail(bad, hint);
        if (Warning(setting, saved) is { } warning) Console.Error.WriteLine("oml config: " + warning);
        TerminalOutput.PrintObject(
            new
            {
                file = targetFile,
                key = setting.Key,
                value = saved,
                profile = Profile(current!),
                warning = Warning(
                setting,
                saved),
                note = "Agents see it in a new session (the session-start hook), or at once with oml config."
            });
        return 0;
    }

    // One change, validated and saved: the path of `oml config set` and of the menu's settings editor, so both follow
    // the same rules. Problem is null when the file was written; Saved is then the values as written.
    internal static (string? Problem, string? Hint, string Value, Values? Saved) Change(
        string root, Setting setting, string text)
    {
        if (Normalize(setting, text, out var value) is { } problem)
            return ($"{setting.Key}: {problem}", null, value, null);
        if (setting.Locked && value != setting.Default)
            return ($"{setting.Key} cannot be turned off.", setting.About, value, null);
        var current = Load(root);
        if (current.Error is not null)
            return (current.Error, "Fix or remove the file first. Nothing was changed.", value, null);
        if (TurnOnRefusal(current, [(setting.Key, value)]) is { } refused)
            return (refused, $"{setting.Key}: {setting.About}", value, null);
        if (LoosenRefusal(root, current, [(setting.Key, value)]) is { } loosened)
            return (loosened, $"{setting.Key}: {setting.About}", value, null);
        if (setting.Key.StartsWith("agents.models.", StringComparison.Ordinal) && !fromDashboard && !PersonAtTerminal())
            return (
                $"{setting.Key} names the model of the agent files, and only the user sets it: at their own terminal (oml config set {setting.Key} \"<id>\") or in the Settings page of a dashboard they started themselves. An agent must not change this setting. Nothing was changed.",
                setting.About,
                value,
                null);
        current.Put(setting.Key, value);
        Save(root, current);
        return (null, null, value, current);
    }

    static int Fail(string message, string? hint = null)
    {
        TerminalOutput.PrintObject(new { error = message, hint });
        return 2;
    }
}

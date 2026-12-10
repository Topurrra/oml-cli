using System.Text.RegularExpressions;

namespace OmlCli;

// `oml config-test` (hidden; tests/config-check.ps1): the pure parts of the project config, over scratch folders and injected
// inputs: author detection (with a hosts.yml that holds a token), the defaults snapshot against Settings, the writer and its
// round trip, the old defaults helper and the old per-user file.
static class ConfigTest
{
    public static string Run()
    {
        var failures = new List<string>();
        void Check(bool ok, string what) { if (!ok) failures.Add(what); }
        var scratch = Path.Combine(Path.GetTempPath(), "oml-config-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(scratch);
        var savedApp = Environment.GetEnvironmentVariable("APPDATA");
        try
        {
            Detection(scratch, Check);
            Snapshot(Check);
            Writer(scratch, Check);
            OldDefaults(Check);
            OldGlobal(scratch, Check);
        }
        catch (Exception e) { failures.Add("threw " + e.GetType().Name + ": " + e.Message); }
        finally
        {
            Environment.SetEnvironmentVariable("APPDATA", savedApp);
            try { Directory.Delete(scratch, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return failures.Count == 0 ? "ok" : string.Join("\n", failures);
    }

    static Func<string, string?> Env(Dictionary<string, string> values) => name => values.TryGetValue(name, out var v) ? v : null;

    // Author detection: the user name first, then only the `user:` line of hosts.yml; the token on another line is never seen.
    static void Detection(string scratch, Action<bool, string> check)
    {
        const string token = "gho_SECRETtokenSECRET0123456789abcdef";
        var gh = Path.Combine(scratch, "gh");
        Directory.CreateDirectory(gh);
        File.WriteAllText(Path.Combine(gh, "hosts.yml"),
            $"example.com:\n    user: other-person\n    oauth_token: {token}\ngithub.com:\n    users:\n        octocat:\n            oauth_token: {token}\n    oauth_token: {token}\n    git_protocol: https\n    user: octocat\n");
        var withGh = Env(new() { ["GH_CONFIG_DIR"] = gh });
        var none = Env(new() { ["GH_CONFIG_DIR"] = Path.Combine(scratch, "no-gh") });

        var (previous, sink) = (Console.Out, new StringWriter());
        Console.SetOut(sink);
        string?[] results;
        try
        {
            results =
            [
                AuthorDetect.Detect("Ana", withGh, ""),             // 0: the user name wins, lower-cased
                AuthorDetect.Detect("USER", withGh, ""),            // 1: shared name: the GitHub name
                AuthorDetect.Detect("Administrator", withGh, ""),   // 2
                AuthorDetect.Detect("admin", withGh, ""),           // 3
                AuthorDetect.Detect("user", none, ""),              // 4: nothing: null
                AuthorDetect.Detect("", none, ""),                  // 5
                AuthorDetect.Detect("Ana", Env(new() { ["OML_AUTHOR_DETECT"] = "0" }), ""),   // 6: off
                AuthorDetect.Detect("user", Env(new() { ["APPDATA"] = scratch }), ""),          // 7: no GitHub CLI folder under APPDATA
            ];
        }
        finally { Console.SetOut(previous); }
        check(results[0] == "ana", "user name Ana is detected as ana, got " + results[0]);
        check(results[1] == "octocat" && results[2] == "octocat" && results[3] == "octocat", "a shared Windows name falls to the GitHub name: " + string.Join("|", results[1], results[2], results[3]));
        check(results[4] is null && results[5] is null, "no name and no hosts.yml gives null: " + results[4] + "|" + results[5]);
        check(results[6] is null, "OML_AUTHOR_DETECT=0 turns detection off");
        check(results[7] is null, "APPDATA without a GitHub CLI folder gives null");
        check(sink.ToString().Length == 0, "detection printed something: " + sink);
        check(results.All(r => r is null || !r.Contains(token, StringComparison.Ordinal)), "a result holds the token");

        // APPDATA\GitHub CLI\hosts.yml is the default place; a token in the user: value is refused.
        var app = Path.Combine(scratch, "appdata");
        Directory.CreateDirectory(Path.Combine(app, "GitHub CLI"));
        File.WriteAllText(Path.Combine(app, "GitHub CLI", "hosts.yml"), "github.com:\n    user: from-appdata\n    oauth_token: " + token + "\n");
        check(AuthorDetect.Detect("user", Env(new() { ["APPDATA"] = app }), "") == "from-appdata", "hosts.yml under APPDATA\\GitHub CLI is read");
        File.WriteAllText(Path.Combine(app, "GitHub CLI", "hosts.yml"), "github.com:\n    user: " + token + "\n    oauth_token: " + token + "\n");
        check(AuthorDetect.Detect("user", Env(new() { ["APPDATA"] = app }), "") is null, "a token on the user: line is refused");
        File.WriteAllText(Path.Combine(app, "GitHub CLI", "hosts.yml"), "github.com:\n    oauth_token: " + token + "\n");
        check(AuthorDetect.Detect("user", Env(new() { ["APPDATA"] = app }), "") is null, "a hosts.yml with only a token gives null");
        // The user name goes through the same limits as the setting.
        check(AuthorDetect.FromUserName(new string('a', 101)) is null && AuthorDetect.FromUserName("a\tb") is null, "a long or control-character user name is refused");
    }

    static void Snapshot(Action<bool, string> check)
    {
        if (ProjectConfig.SnapshotProblem() is { } problem) check(false, problem);
        var now = ProjectConfig.CurrentDefaults();
        check(now.Count == ProjectConfig.Settings.Length, "CurrentDefaults holds every setting");
        check(ProjectConfig.DefaultsFor("0.0.1") is null, "a version older than the first entry has no defaults");
        check(ProjectConfig.DefaultsFor("not a version") is null, "no version, no defaults");
    }

    static void Writer(string scratch, Action<bool, string> check)
    {
        var root = Path.Combine(scratch, "writer");
        Directory.CreateDirectory(root);
        ProjectConfig.Save(root, new ProjectConfig.Values());
        var file = ProjectConfig.PathIn(root);
        var text = File.ReadAllText(file);
        check(text.StartsWith("// .oml/oml-config.json", StringComparison.Ordinal) && !text.Contains('\r'), "the file starts with its header and uses \\n");
        check(text.Contains("\"version\": 1,\n  \"omlVersion\": \"" + ProjectConfig.CurrentVersion + "\"", StringComparison.Ordinal), "version and omlVersion are written");
        var loaded = ProjectConfig.Load(root);
        check(loaded.Error is null && loaded.Problems.Count == 0, "the written file reads back clean: " + loaded.Error + string.Join("; ", loaded.Problems));
        check(ProjectConfig.Settings.All(s => loaded.IsSet(s.Key) && loaded.Get(s.Key) == s.Default), "every setting is in the file with its default: " + string.Join(", ", ProjectConfig.Settings.Where(s => !loaded.IsSet(s.Key) || loaded.Get(s.Key) != s.Default).Select(s => s.Key)));
        var lines = text.Split('\n');
        var commentsAbove = ProjectConfig.Settings.Count(s =>
        {
            var name = "\"" + s.Key[(s.Key.IndexOf('.') + 1)..] + "\":";
            var i = Array.FindIndex(lines, l => l.TrimStart().StartsWith("// " + s.About, StringComparison.Ordinal));
            return i >= 0 && i + 1 < lines.Length && lines[i + 1].TrimStart().StartsWith(name, StringComparison.Ordinal);
        });
        check(commentsAbove == ProjectConfig.Settings.Length, $"{commentsAbove} of {ProjectConfig.Settings.Length} settings have their About text on the line above");

        // The example is the same writer with no stamp, and no group is written twice.
        var example = ProjectConfig.Example();
        check(!example.Contains("omlVersion", StringComparison.Ordinal) && example.Contains("\"ui\": {", StringComparison.Ordinal), "the example has the sections and no stamp");
        var groups = Regex.Matches(example, "^  \"(\\w+)\": \\{$", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
        check(groups.Count == groups.Distinct().Count(), "a section is written twice: " + string.Join(", ", groups.GroupBy(g => g).Where(g => g.Count() > 1).Select(g => g.Key)));

        // Sparse file of 2.7.0: a missing key is the default until the next write, which makes the file whole and stamps it.
        var sparse = Path.Combine(scratch, "sparse");
        Directory.CreateDirectory(Path.Combine(sparse, ".oml"));
        File.WriteAllText(ProjectConfig.PathIn(sparse), "{ \"version\": 1, \"ui\": { \"rtl\": true }, \"mystery\": 5, \"foo\": { \"bar\": \"x\" } }");
        var old = ProjectConfig.Load(sparse);
        check(old.On("ui.rtl") && !old.IsSet("ui.accessibility") && old.On("ui.accessibility") && old.OmlVersion is null, "a sparse file keeps its value and the defaults for the rest");
        var change = ProjectConfig.Change(sparse, ProjectConfig.Find("ui.translations")!, "on");
        var rewritten = File.ReadAllText(ProjectConfig.PathIn(sparse));
        var after = ProjectConfig.Load(sparse);
        check(change.Problem is null && after.On("ui.rtl") && after.On("ui.translations") && ProjectConfig.Settings.All(s => after.IsSet(s.Key)), "a write makes the sparse file whole: " + change.Problem);
        check(rewritten.Contains("\"mystery\": 5", StringComparison.Ordinal) && rewritten.Contains("\"foo.bar\": \"x\"", StringComparison.Ordinal) && rewritten.IndexOf("\"mystery\"", StringComparison.Ordinal) > rewritten.IndexOf("\"teamRules\"", StringComparison.Ordinal), "unknown keys are kept in a last section");
        check(after.OmlVersion == ProjectConfig.CurrentVersion, "a file without a stamp gets this oml's");

        // A stamp of an older oml stays on a write (its untouched values are that oml's defaults).
        var stamped = Path.Combine(scratch, "stamped");
        Directory.CreateDirectory(Path.Combine(stamped, ".oml"));
        File.WriteAllText(ProjectConfig.PathIn(stamped), "{ \"version\": 1, \"omlVersion\": \"2.0.0\" }");
        ProjectConfig.Change(stamped, ProjectConfig.Find("ui.rtl")!, "on");
        check(ProjectConfig.Load(stamped).OmlVersion == "2.0.0", "an older omlVersion stays on a write");
    }

    static void OldDefaults(Action<bool, string> check)
    {
        // Fake old defaults: ui.rtl was true (today false), ui.accessibility was false (today true), checks.review was true (as today).
        var old = new Dictionary<string, string> { ["ui.rtl"] = "true", ["ui.accessibility"] = "false", ["checks.review"] = "true", ["author"] = "" };
        var v = new ProjectConfig.Values();
        v.Put("ui.rtl", "true");            // equals the old default, differs from today's: untouched
        v.Put("ui.accessibility", "true");  // equals today's default, not the old one: chosen
        v.Put("checks.review", "true");     // old default is today's default: nothing to move
        v.Put("ui.translations", "true");   // not in the old defaults: ignored
        var untouched = ProjectConfig.UntouchedAgainst(v, old);
        check(untouched.Count == 1 && untouched[0] == ("ui.rtl", "true", "false"), "untouched old defaults: " + string.Join("; ", untouched));
        var unset = new ProjectConfig.Values();
        check(ProjectConfig.UntouchedAgainst(unset, old).Count == 0, "a key the file does not set is never untouched");
        check(!ProjectConfig.WrittenByOlder(v) && ProjectConfig.UntouchedOldDefaults(v).Count == 0, "a value with no stamp lists nothing");
        v.OmlVersion = "0.0.1";
        check(ProjectConfig.WrittenByOlder(v) && ProjectConfig.UntouchedOldDefaults(v).Count == 0, "no snapshot before the first entry lists nothing");
    }

    static void OldGlobal(string scratch, Action<bool, string> check)
    {
        var app = Path.Combine(scratch, "oldapp");
        Directory.CreateDirectory(Path.Combine(app, "oml-cli"));
        var file = Path.Combine(app, "oml-cli", "oml-config.json");
        var content = "{ \"version\": 1, \"ui\": { \"themes\": [\"dark\"] }, \"author\": \"Old Name\", \"checks\": { \"review\": true } }";
        File.WriteAllText(file, content);
        Environment.SetEnvironmentVariable("APPDATA", app);
        check(ProjectConfig.OldGlobalPath() == file, "the old file is %APPDATA%\\oml-cli\\oml-config.json");
        var project = Path.Combine(scratch, "oldproject");
        Directory.CreateDirectory(project);
        check(ProjectConfig.Load(project).List("ui.themes").Length == 2, "the old file is never read for a setting");
        var note = ProjectConfig.OldGlobalNote(new ProjectConfig.Values());
        check(note is not null && note.Contains(file, StringComparison.Ordinal) && note.Contains("oml config set ui.themes dark", StringComparison.Ordinal) && note.Contains("oml config set author \"Old Name\"", StringComparison.Ordinal) && !note.Contains("checks.review", StringComparison.Ordinal), "the note names the file and the commands for the differing keys only: " + note);
        var target = new ProjectConfig.Values();
        var copied = ProjectConfig.CopyOldGlobal(target);
        check(copied.Count == 2 && target.Get("author") == "Old Name" && target.Get("ui.themes") == "dark" && ProjectConfig.OldGlobalCopiedNote(copied)!.Contains("ui.themes", StringComparison.Ordinal), "create copies the non-default values and says which");
        var same = new ProjectConfig.Values();
        same.Put("ui.themes", "dark");
        same.Put("author", "Old Name");
        check(ProjectConfig.OldGlobalNote(same) is null, "no note when the project already has the old values");
        check(File.ReadAllText(file) == content, "the old file was changed");
        Environment.SetEnvironmentVariable("APPDATA", Path.Combine(scratch, "none"));
        check(ProjectConfig.OldGlobalNote(new ProjectConfig.Values()) is null && ProjectConfig.CopyOldGlobal(new ProjectConfig.Values()).Count == 0, "no old file, no note and nothing to copy");
    }
}

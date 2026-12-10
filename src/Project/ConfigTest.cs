using System.Text.RegularExpressions;

namespace OmlCli;

// `oml config-test` (hidden; tests/config-check.ps1): the pure parts of the project config, over scratch folders and injected
// inputs: author detection, the defaults snapshot against Settings (across the testing.* renames), old test keys read into
// the new ones, the writer and its round trip, the old defaults helper and the old per-user file.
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
            Detection(Check);
            Snapshot(Check);
            DefaultsNotice(scratch, Check);
            OldTestKeys(scratch, Check);
            Writer(scratch, Check);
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

    // Author detection: the Windows user name, lower-cased, unless it is a shared name. The user name is handed in, so the
    // result does not depend on the machine; the profile line is checked with an injected detector for the same reason.
    static void Detection(Action<bool, string> check)
    {
        check(AuthorDetect.FromUserName("user") is null && AuthorDetect.FromUserName("Admin") is null && AuthorDetect.FromUserName("Administrator") is null && AuthorDetect.FromUserName("") is null && AuthorDetect.FromUserName(null) is null,
            "a shared or empty Windows name gives null");
        check(AuthorDetect.FromUserName("Nika") == "nika" && AuthorDetect.FromUserName("  Ana ") == "ana", "a user name is detected, lower-cased");
        check(AuthorDetect.FromUserName(new string('a', 101)) is null && AuthorDetect.FromUserName("a\tb") is null, "a long or control-character user name is refused");

        var v = new ProjectConfig.Values();
        var none = string.Join(" ", ProjectConfig.Profile(v, () => null));
        check(none.Contains("ask the user which author name", StringComparison.Ordinal) && !none.Contains("GitHub", StringComparison.OrdinalIgnoreCase), "nothing found: the profile says to ask, and names no GitHub: " + none);
        var found = string.Join(" ", ProjectConfig.Profile(v, () => AuthorDetect.FromUserName("Nika")));
        check(found.Contains("Author for what you create: nika.", StringComparison.Ordinal) && !found.Contains("ask the user which author", StringComparison.Ordinal), "a detected name is the author: " + found);
        v.Put("author", "Ana Silva");
        check(string.Join(" ", ProjectConfig.Profile(v, () => "nika")).Contains("Author for what you create: Ana Silva.", StringComparison.Ordinal), "the setting wins over detection");
    }

    // The notice of changed defaults and the helper that feeds it, with fake old defaults (the snapshot has one entry only).
    static void DefaultsNotice(string scratch, Action<bool, string> check)
    {
        var dir = Path.Combine(scratch, "notice");
        Directory.CreateDirectory(Path.Combine(dir, ".oml"));
        File.WriteAllText(ProjectConfig.PathIn(dir), """{ "version": 1, "omlVersion": "2.6.0", "ui": { "rtl": true, "accessibility": false } }""");
        var before = File.ReadAllText(ProjectConfig.PathIn(dir));
        // Old defaults: ui.rtl true (today false), ui.accessibility false (today true), checks.review true (as today), ui.translations true (today false, not in the file).
        var old = new Dictionary<string, string> { ["ui.rtl"] = "true", ["ui.accessibility"] = "false", ["checks.review"] = "true", ["ui.translations"] = "true" };
        var v = ProjectConfig.Load(dir);
        var changed = ProjectConfig.ChangedAgainst(v, old);
        check(changed.Count == 3 && changed.Contains(("ui.rtl", "true", "false", "true")) && changed.Contains(("ui.accessibility", "false", "true", "false")) && changed.Contains(("ui.translations", "true", "false", null)),
            "changed defaults with the file's value: " + string.Join("; ", changed));
        var note = ProjectConfig.DefaultsChangedNote(v, old);
        check(note is not null && note.Contains("2.6.0", StringComparison.Ordinal) && note.Contains("ui.rtl on -> off (yours: on)", StringComparison.Ordinal) && note.Contains("ui.translations on -> off (not in your file", StringComparison.Ordinal)
            && note.Contains("Your values were not changed", StringComparison.Ordinal) && note.Contains(ProjectConfig.PathIn(dir), StringComparison.Ordinal) && note.Contains("oml config set <key> <value>", StringComparison.Ordinal), "the notice: " + note);
        // oml project refresh lists the exact command for each changed default the file set to another value (not ui.translations: not in the file).
        var adopt = ProjectCommand.Adopt(changed);
        check(adopt.Count == 2 && adopt.Contains("oml config set ui.rtl off") && adopt.Contains("oml config set ui.accessibility on"), "the adopt commands: " + string.Join("; ", adopt));
        check(ProjectConfig.DefaultsChangedNote(v, new Dictionary<string, string> { ["ui.rtl"] = "false", ["checks.review"] = "true" }) is null, "no notice when no default changed");
        check(ProjectConfig.DefaultsChangedNote(new ProjectConfig.Values(), old) is null, "no notice without a file");
        var noStamp = new ProjectConfig.Values { File = ProjectConfig.PathIn(dir) };
        check(ProjectConfig.DefaultsChangedNote(noStamp, old) is null, "no notice for a file with no stamp");
        // The real snapshot: this version is the newest entry, so a file of this version has nothing to say; 0.0.1 is before the first entry.
        check(ProjectConfig.ChangedDefaults(new ProjectConfig.Values { OmlVersion = ProjectConfig.CurrentVersion }).Count == 0 && ProjectConfig.ChangedDefaults(new ProjectConfig.Values { OmlVersion = "0.0.1" }).Count == 0, "no changed defaults for this version or one before the snapshot");
        // The old keys of a shipped entry are read in today's keys, so a renamed setting is compared too.
        var oldTesting = ProjectConfig.Translate(new Dictionary<string, string> { ["ask.testing"] = "false", ["ask.testScenarios"] = "true", ["ask.devUrl"] = "true", ["ui.rtl"] = "false" });
        var w = new ProjectConfig.Values();
        w.Put("testing.ask", "false");
        check(ProjectConfig.ChangedAgainst(w, oldTesting) is [("testing.ask", "false", "true", "false")], "changed defaults work across the renames");
        // Nothing changed the file, and the next write stamps this version and makes the notice go.
        check(File.ReadAllText(ProjectConfig.PathIn(dir)) == before && v.On("ui.rtl") && !v.On("ui.accessibility"), "reading changed no value");
        var change = ProjectConfig.Change(dir, ProjectConfig.Find("ui.translations")!, "off");
        var after = ProjectConfig.Load(dir);
        check(change.Problem is null && after.OmlVersion == ProjectConfig.CurrentVersion && after.On("ui.rtl") && !after.On("ui.accessibility") && ProjectConfig.DefaultsChangedNote(after, old) is null && ProjectConfig.DefaultsChangedNote(change.Saved!, old) is null,
            "a write stamps this version, keeps the values and ends the notice: " + change.Problem);
    }

    static void Snapshot(Action<bool, string> check)
    {
        if (ProjectConfig.SnapshotProblem() is { } problem) check(false, problem);
        var now = ProjectConfig.CurrentDefaults();
        check(now.Count == ProjectConfig.Settings.Length, "CurrentDefaults holds every setting");
        check(ProjectConfig.DefaultsFor("0.0.1") is null, "a version older than the first entry has no defaults");
        check(ProjectConfig.DefaultsFor("not a version") is null, "no version, no defaults");
        // The 2.7.0 entry is kept as it shipped (old keys) and read in today's keys.
        var shipped = ProjectConfig.DefaultsFor("2.7.0");
        check(shipped is not null && !shipped.ContainsKey("checks.browser") && !shipped.ContainsKey("app.devUrl") && shipped["testing.browser"] == "oml" && shipped["testing.ask"] == "true" && shipped.ContainsKey("testing.beforeInstall"),
            "the 2.7.0 entry is translated into the testing.* keys");
        // Translate: an entry with old keys, one setting off each way.
        var translated = ProjectConfig.Translate(new Dictionary<string, string> { ["ui.rtl"] = "true", ["checks.browser"] = "false", ["browser"] = "agent", ["checks.checkDiff"] = "true", ["checks.validate"] = "false", ["app.devUrl"] = "https://x.example.com/" });
        check(translated["ui.rtl"] == "true" && translated["testing.browser"] == "off" && translated["testing.beforeInstall"] == "false" && translated["testing.devUrl"] == "https://x.example.com/" && !translated.ContainsKey("browser"),
            "Translate maps old keys: " + string.Join(", ", translated.Select(kv => kv.Key + "=" + kv.Value)));
        var same = new Dictionary<string, string> { ["ui.rtl"] = "true" };
        check(ReferenceEquals(ProjectConfig.Translate(same), same), "an entry with no old key is left as it is");
        check(ProjectConfig.ChangedAgainst(new ProjectConfig.Values(), shipped!).Count == 0, "the translated 2.7.0 defaults equal today's: no changed default");
    }

    // Files with the old test keys: each merge rule, the new key winning over an old one, a refused value, the next write.
    static void OldTestKeys(string scratch, Action<bool, string> check)
    {
        ProjectConfig.Values Read(string name, string json)
        {
            var dir = Path.Combine(scratch, "old-" + name);
            Directory.CreateDirectory(Path.Combine(dir, ".oml"));
            File.WriteAllText(ProjectConfig.PathIn(dir), json);
            return ProjectConfig.Load(dir);
        }
        string Browser(string json) => Read("b" + Guid.NewGuid().ToString("N")[..6], json).Get("testing.browser");
        check(Browser("{}") == "oml", "no old key: testing.browser is oml");
        check(Browser("""{ "browser": "agent" }""") == "agent", "browser=agent gives testing.browser agent");
        check(Browser("""{ "browser": "oml" }""") == "oml", "browser=oml gives oml");
        check(Browser("""{ "checks": { "browser": false } }""") == "off", "checks.browser=false gives off");
        check(Browser("""{ "checks": { "browser": false }, "browser": "agent" }""") == "off", "checks.browser=false wins over browser=agent");
        check(Browser("""{ "checks": { "browser": true }, "browser": "agent" }""") == "agent", "checks.browser=true with browser=agent gives agent");
        check(Browser("""{ "checks": { "browser": true } }""") == "oml", "checks.browser=true alone gives oml");
        check(Browser("""{ "checks": { "qa": false } }""") == "off", "the older checks.qa=false gives off");
        check(Browser("""{ "checks": { "browser": false }, "testing": { "browser": "agent" } }""") == "agent", "a new key wins over an old one");

        var one = Read("one", """{ "checks": { "uiPreview": false, "testScenarios": false, "testData": false }, "app": { "devUrl": "https://dev.example.com/Orders" } }""");
        check(!one.On("testing.uiPreview") && !one.On("testing.scenarios") && !one.On("testing.data") && one.Get("testing.devUrl") == "https://dev.example.com/Orders", "one-to-one renames: uiPreview, scenarios, data, devUrl");
        check(one.Problems.Count == 0, "old keys are no problem: " + string.Join("; ", one.Problems));

        var diff = Read("diff", """{ "checks": { "checkDiff": true, "validate": false } }""");
        check(!diff.On("testing.beforeInstall"), "beforeInstall is off when one of checkDiff and validate was off");
        var diffOn = Read("diffon", """{ "checks": { "checkDiff": true, "validate": true } }""");
        check(diffOn.On("testing.beforeInstall"), "beforeInstall is on when both were on");
        var diffOne = Read("diffone", """{ "checks": { "checkDiff": false } }""");
        check(!diffOne.On("testing.beforeInstall"), "beforeInstall is off when the only old key given was off");

        var ask = Read("ask", """{ "ask": { "testing": true, "testScenarios": true, "devUrl": false, "producerChoice": false } }""");
        check(!ask.On("testing.ask") && !ask.On("ask.producerChoice"), "testing.ask is off when any of the three was off; producerChoice is its own");
        check(Read("askon", """{ "ask": { "testing": true, "devUrl": true } }""").On("testing.ask"), "testing.ask is on when the given old ones were on");

        var bad = Read("bad", """{ "browser": "firefox", "checks": { "testData": "maybe" } }""");
        check(bad.Get("testing.browser") == "oml" && bad.On("testing.data") && bad.Problems.Count == 2, "a wrong old value is ignored and named: " + string.Join("; ", bad.Problems));

        // The next write saves only the new keys, with the mapped values.
        var dir = Path.Combine(scratch, "old-write");
        Directory.CreateDirectory(Path.Combine(dir, ".oml"));
        File.WriteAllText(ProjectConfig.PathIn(dir), """{ "omlVersion": "2.7.0", "checks": { "browser": false, "validate": false }, "browser": "agent", "ask": { "testing": false }, "app": { "devUrl": "https://d.example.com/" } }""");
        var change = ProjectConfig.Change(dir, ProjectConfig.Find("ui.rtl")!, "on");
        var text = File.ReadAllText(ProjectConfig.PathIn(dir));
        var again = ProjectConfig.Load(dir);
        check(change.Problem is null && again.Get("testing.browser") == "off" && !again.On("testing.beforeInstall") && !again.On("testing.ask") && again.Get("testing.devUrl") == "https://d.example.com/", "the rewritten file keeps the mapped values: " + change.Problem);
        check(!text.Contains("\"validate\"", StringComparison.Ordinal) && !text.Contains("\"checkDiff\"", StringComparison.Ordinal) && !text.Contains("\"app\"", StringComparison.Ordinal) && !Regex.IsMatch(text, "^  \"browser\": \"", RegexOptions.Multiline)
            && !text.Contains("\"mystery\"", StringComparison.Ordinal) && again.Problems.Count == 0 && again.OmlVersion == ProjectConfig.CurrentVersion, "the next write saves only the new keys and stamps this version");

        // Setting an old key names the new one.
        var message = ProjectConfig.UnknownSetting("checks.testData");
        check(message.Contains("testing.data", StringComparison.Ordinal) && ProjectConfig.UnknownSetting("browser").Contains("testing.browser", StringComparison.Ordinal)
            && ProjectConfig.UnknownSetting("ask.devUrl").Contains("testing.ask", StringComparison.Ordinal) && ProjectConfig.UnknownSetting("nope").StartsWith("Unknown setting", StringComparison.Ordinal), "an old key is named with the new one: " + message);
        check(ProjectConfig.Renamed.Values.All(k => ProjectConfig.Find(k) is not null) && ProjectConfig.Renamed.Keys.All(k => ProjectConfig.Find(k) is null), "every old key maps to a real setting and is no setting itself");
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

        // A write stamps the file with this oml's version, whatever it had.
        var stamped = Path.Combine(scratch, "stamped");
        Directory.CreateDirectory(Path.Combine(stamped, ".oml"));
        File.WriteAllText(ProjectConfig.PathIn(stamped), "{ \"version\": 1, \"omlVersion\": \"2.0.0\" }");
        ProjectConfig.Change(stamped, ProjectConfig.Find("ui.rtl")!, "on");
        check(ProjectConfig.Load(stamped).OmlVersion == ProjectConfig.CurrentVersion, "an older omlVersion is replaced by this oml's on a write");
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

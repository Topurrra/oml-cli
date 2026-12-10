using System.Text.RegularExpressions;
using OmlCli.Project;

namespace OmlCli.Tests.Project;

// The pure parts of the project config, over scratch folders and injected inputs: author detection, the defaults snapshot
// against Settings (across the testing.* renames), old test keys read into the new ones, the writer and its round trip,
// the old defaults helper and the old per-user file. The old per-user file case sets APPDATA, so the class is in the
// ProcessState collection and puts the variable back.
[Collection(ProcessStateCollection.Name)]
public sealed class ConfigTests : IDisposable
{
    readonly string scratch = Path.Combine(Path.GetTempPath(), "oml-config-test-" + Guid.NewGuid().ToString("N")[..8]);
    readonly string? savedApp = Environment.GetEnvironmentVariable("APPDATA");

    public ConfigTests() => Directory.CreateDirectory(scratch);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("APPDATA", savedApp);
        try { Directory.Delete(scratch, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // Author detection: the Windows user name, lower-cased, unless it is a shared name. The user name is handed in, so the
    // result does not depend on the machine; the profile line is checked with an injected detector for the same reason.
    [Fact]
    public void Detection()
    {
        var f = new Failures();
        f.Try("detection", () =>
        {
            f.Check(AuthorDetect.FromUserName("user") is null && AuthorDetect.FromUserName("Admin") is null && AuthorDetect.FromUserName("Administrator") is null && AuthorDetect.FromUserName("") is null && AuthorDetect.FromUserName(null) is null,
                "a shared or empty Windows name gives null");
            f.Check(AuthorDetect.FromUserName("Nika") == "nika" && AuthorDetect.FromUserName("  Ana ") == "ana", "a user name is detected, lower-cased");
            f.Check(AuthorDetect.FromUserName(new string('a', 101)) is null && AuthorDetect.FromUserName("a\tb") is null, "a long or control-character user name is refused");

            var v = new ProjectConfig.Values();
            var none = string.Join(" ", ProjectConfig.Profile(v, () => null));
            f.Check(none.Contains("ask the user which author name", StringComparison.Ordinal) && !none.Contains("GitHub", StringComparison.OrdinalIgnoreCase), "nothing found: the profile says to ask, and names no GitHub: " + none);
            var found = string.Join(" ", ProjectConfig.Profile(v, () => AuthorDetect.FromUserName("Nika")));
            f.Check(found.Contains("Author for what you create: nika.", StringComparison.Ordinal) && !found.Contains("ask the user which author", StringComparison.Ordinal), "a detected name is the author: " + found);
            v.Put("author", "Ana Silva");
            f.Check(string.Join(" ", ProjectConfig.Profile(v, () => "nika")).Contains("Author for what you create: Ana Silva.", StringComparison.Ordinal), "the setting wins over detection");
        });
        f.Done();
    }

    // The notice of changed defaults and the helper that feeds it, with fake old defaults (the snapshot has one entry only).
    [Fact]
    public void DefaultsNotice()
    {
        var f = new Failures();
        f.Try("defaults notice", () =>
        {
            var dir = Path.Combine(scratch, "notice");
            Directory.CreateDirectory(Path.Combine(dir, ".oml"));
            File.WriteAllText(ProjectConfig.PathIn(dir), """{ "version": 1, "omlVersion": "2.6.0", "ui": { "rtl": true, "accessibility": false } }""");
            var before = File.ReadAllText(ProjectConfig.PathIn(dir));
            // Old defaults: ui.rtl true (today false), ui.accessibility false (today true), checks.review true (as today), ui.translations true (today false, not in the file).
            var old = new Dictionary<string, string> { ["ui.rtl"] = "true", ["ui.accessibility"] = "false", ["checks.review"] = "true", ["ui.translations"] = "true" };
            var v = ProjectConfig.Load(dir);
            var changed = ProjectConfig.ChangedAgainst(v, old);
            f.Check(changed.Count == 3 && changed.Contains(("ui.rtl", "true", "false", "true")) && changed.Contains(("ui.accessibility", "false", "true", "false")) && changed.Contains(("ui.translations", "true", "false", null)),
                "changed defaults with the file's value: " + string.Join("; ", changed));
            var note = ProjectConfig.DefaultsChangedNote(v, old);
            f.Check(note is not null && note.Contains("2.6.0", StringComparison.Ordinal) && note.Contains("ui.rtl on -> off (yours: on)", StringComparison.Ordinal) && note.Contains("ui.translations on -> off (not in your file", StringComparison.Ordinal)
                && note.Contains("Your values were not changed", StringComparison.Ordinal) && note.Contains(ProjectConfig.PathIn(dir), StringComparison.Ordinal) && note.Contains("oml config set <key> <value>", StringComparison.Ordinal), "the notice: " + note);
            // oml project refresh lists the exact command for each changed default the file set to another value (not ui.translations: not in the file).
            var adopt = ProjectCommand.Adopt(changed);
            f.Check(adopt.Count == 2 && adopt.Contains("oml config set ui.rtl off") && adopt.Contains("oml config set ui.accessibility on"), "the adopt commands: " + string.Join("; ", adopt));
            f.Check(ProjectConfig.DefaultsChangedNote(v, new Dictionary<string, string> { ["ui.rtl"] = "false", ["checks.review"] = "true" }) is null, "no notice when no default changed");
            f.Check(ProjectConfig.DefaultsChangedNote(new ProjectConfig.Values(), old) is null, "no notice without a file");
            var noStamp = new ProjectConfig.Values { File = ProjectConfig.PathIn(dir) };
            f.Check(ProjectConfig.DefaultsChangedNote(noStamp, old) is null, "no notice for a file with no stamp");
            // The real snapshot: this version is the newest entry, so a file of this version has nothing to say; 0.0.1 is before the first entry.
            f.Check(ProjectConfig.ChangedDefaults(new ProjectConfig.Values { OmlVersion = ProjectConfig.CurrentVersion }).Count == 0 && ProjectConfig.ChangedDefaults(new ProjectConfig.Values { OmlVersion = "0.0.1" }).Count == 0, "no changed defaults for this version or one before the snapshot");
            // The old keys of a shipped entry are read in today's keys, so a renamed setting is compared too.
            var oldTesting = ProjectConfig.Translate(new Dictionary<string, string> { ["ask.testing"] = "false", ["ask.testScenarios"] = "true", ["ask.devUrl"] = "true", ["ui.rtl"] = "false" });
            var w = new ProjectConfig.Values();
            w.Put("testing.ask", "false");
            f.Check(ProjectConfig.ChangedAgainst(w, oldTesting) is [("testing.ask", "false", "true", "false")], "changed defaults work across the renames");
            // Nothing changed the file, and the next write stamps this version and makes the notice go.
            f.Check(File.ReadAllText(ProjectConfig.PathIn(dir)) == before && v.On("ui.rtl") && !v.On("ui.accessibility"), "reading changed no value");
            var change = ProjectConfig.Change(dir, ProjectConfig.Find("ui.translations")!, "off");
            var after = ProjectConfig.Load(dir);
            f.Check(change.Problem is null && after.OmlVersion == ProjectConfig.CurrentVersion && after.On("ui.rtl") && !after.On("ui.accessibility") && ProjectConfig.DefaultsChangedNote(after, old) is null && ProjectConfig.DefaultsChangedNote(change.Saved!, old) is null,
                "a write stamps this version, keeps the values and ends the notice: " + change.Problem);
        });
        f.Done();
    }

    [Fact]
    public void Snapshot()
    {
        var f = new Failures();
        f.Try("snapshot", () =>
        {
            if (ProjectConfig.SnapshotProblem() is { } problem) f.Check(false, problem);
            var now = ProjectConfig.CurrentDefaults();
            f.Check(now.Count == ProjectConfig.Settings.Length, "CurrentDefaults holds every setting");
            f.Check(ProjectConfig.DefaultsFor("0.0.1") is null, "a version older than the first entry has no defaults");
            f.Check(ProjectConfig.DefaultsFor("not a version") is null, "no version, no defaults");
            // The 2.7.0 entry is kept as it shipped (old keys) and read in today's keys.
            var shipped = ProjectConfig.DefaultsFor("2.7.0");
            f.Check(shipped is not null && !shipped.ContainsKey("checks.browser") && !shipped.ContainsKey("app.devUrl") && shipped["testing.browser"] == "oml" && shipped["testing.ask"] == "true" && shipped.ContainsKey("testing.beforeInstall"),
                "the 2.7.0 entry is translated into the testing.* keys");
            // Translate: an entry with old keys, one setting off each way.
            var translated = ProjectConfig.Translate(new Dictionary<string, string> { ["ui.rtl"] = "true", ["checks.browser"] = "false", ["browser"] = "agent", ["checks.checkDiff"] = "true", ["checks.validate"] = "false", ["app.devUrl"] = "https://x.example.com/" });
            f.Check(translated["ui.rtl"] == "true" && translated["testing.browser"] == "off" && translated["testing.beforeInstall"] == "false" && translated["testing.devUrl"] == "https://x.example.com/" && !translated.ContainsKey("browser"),
                "Translate maps old keys: " + string.Join(", ", translated.Select(kv => kv.Key + "=" + kv.Value)));
            var same = new Dictionary<string, string> { ["ui.rtl"] = "true" };
            f.Check(ReferenceEquals(ProjectConfig.Translate(same), same), "an entry with no old key is left as it is");
            f.Check(ProjectConfig.ChangedAgainst(new ProjectConfig.Values(), shipped!).Count == 0, "the translated 2.7.0 defaults equal today's: no changed default");
        });
        f.Done();
    }

    ProjectConfig.Values Read(string name, string json)
    {
        var dir = Path.Combine(scratch, "old-" + name);
        Directory.CreateDirectory(Path.Combine(dir, ".oml"));
        File.WriteAllText(ProjectConfig.PathIn(dir), json);
        return ProjectConfig.Load(dir);
    }

    string Browser(string json) => Read("b" + Guid.NewGuid().ToString("N")[..6], json).Get("testing.browser");

    // Files with the old test keys: each merge rule, the new key winning over an old one, a refused value.
    [Theory]
    [InlineData("{}", "oml", "no old key: testing.browser is oml")]
    [InlineData("""{ "browser": "agent" }""", "agent", "browser=agent gives testing.browser agent")]
    [InlineData("""{ "browser": "oml" }""", "oml", "browser=oml gives oml")]
    [InlineData("""{ "checks": { "browser": false } }""", "off", "checks.browser=false gives off")]
    [InlineData("""{ "checks": { "browser": false }, "browser": "agent" }""", "off", "checks.browser=false wins over browser=agent")]
    [InlineData("""{ "checks": { "browser": true }, "browser": "agent" }""", "agent", "checks.browser=true with browser=agent gives agent")]
    [InlineData("""{ "checks": { "browser": true } }""", "oml", "checks.browser=true alone gives oml")]
    [InlineData("""{ "checks": { "qa": false } }""", "off", "the older checks.qa=false gives off")]
    [InlineData("""{ "checks": { "browser": false }, "testing": { "browser": "agent" } }""", "agent", "a new key wins over an old one")]
    public void OldTestKeys_browser(string json, string want, string what) => Assert.True(Browser(json) == want, what);

    [Fact]
    public void OldTestKeys_one_to_one_renames()
    {
        var one = Read("one", """{ "checks": { "uiPreview": false, "testScenarios": false, "testData": false }, "app": { "devUrl": "https://dev.example.com/Orders" } }""");
        Assert.True(!one.On("testing.uiPreview") && !one.On("testing.scenarios") && !one.On("testing.data") && one.Get("testing.devUrl") == "https://dev.example.com/Orders", "one-to-one renames: uiPreview, scenarios, data, devUrl");
        Assert.True(one.Problems.Count == 0, "old keys are no problem: " + string.Join("; ", one.Problems));
    }

    [Fact]
    public void OldTestKeys_beforeInstall_merges_checkDiff_and_validate()
    {
        var f = new Failures();
        f.Check(!Read("diff", """{ "checks": { "checkDiff": true, "validate": false } }""").On("testing.beforeInstall"), "beforeInstall is off when one of checkDiff and validate was off");
        f.Check(Read("diffon", """{ "checks": { "checkDiff": true, "validate": true } }""").On("testing.beforeInstall"), "beforeInstall is on when both were on");
        f.Check(!Read("diffone", """{ "checks": { "checkDiff": false } }""").On("testing.beforeInstall"), "beforeInstall is off when the only old key given was off");
        f.Done();
    }

    [Fact]
    public void OldTestKeys_ask_merges_the_three_old_asks()
    {
        var f = new Failures();
        var ask = Read("ask", """{ "ask": { "testing": true, "testScenarios": true, "devUrl": false, "producerChoice": false } }""");
        f.Check(!ask.On("testing.ask") && !ask.On("ask.producerChoice"), "testing.ask is off when any of the three was off; producerChoice is its own");
        f.Check(Read("askon", """{ "ask": { "testing": true, "devUrl": true } }""").On("testing.ask"), "testing.ask is on when the given old ones were on");
        f.Done();
    }

    [Fact]
    public void OldTestKeys_a_wrong_old_value_is_ignored_and_named()
    {
        var bad = Read("bad", """{ "browser": "firefox", "checks": { "testData": "maybe" } }""");
        Assert.True(bad.Get("testing.browser") == "oml" && bad.On("testing.data") && bad.Problems.Count == 2, "a wrong old value is ignored and named: " + string.Join("; ", bad.Problems));
    }

    [Fact]
    public void OldTestKeys_the_next_write_saves_only_the_new_keys()
    {
        var f = new Failures();
        var dir = Path.Combine(scratch, "old-write");
        Directory.CreateDirectory(Path.Combine(dir, ".oml"));
        File.WriteAllText(ProjectConfig.PathIn(dir), """{ "omlVersion": "2.7.0", "checks": { "browser": false, "validate": false }, "browser": "agent", "ask": { "testing": false }, "app": { "devUrl": "https://d.example.com/" } }""");
        var change = ProjectConfig.Change(dir, ProjectConfig.Find("ui.rtl")!, "on");
        var text = File.ReadAllText(ProjectConfig.PathIn(dir));
        var again = ProjectConfig.Load(dir);
        f.Check(change.Problem is null && again.Get("testing.browser") == "off" && !again.On("testing.beforeInstall") && !again.On("testing.ask") && again.Get("testing.devUrl") == "https://d.example.com/", "the rewritten file keeps the mapped values: " + change.Problem);
        f.Check(!text.Contains("\"validate\"", StringComparison.Ordinal) && !text.Contains("\"checkDiff\"", StringComparison.Ordinal) && !text.Contains("\"app\"", StringComparison.Ordinal) && !Regex.IsMatch(text, "^  \"browser\": \"", RegexOptions.Multiline)
            && !text.Contains("\"mystery\"", StringComparison.Ordinal) && again.Problems.Count == 0 && again.OmlVersion == ProjectConfig.CurrentVersion, "the next write saves only the new keys and stamps this version");
        f.Done();
    }

    [Fact]
    public void OldTestKeys_setting_an_old_key_names_the_new_one()
    {
        var f = new Failures();
        var message = ProjectConfig.UnknownSetting("checks.testData");
        f.Check(message.Contains("testing.data", StringComparison.Ordinal) && ProjectConfig.UnknownSetting("browser").Contains("testing.browser", StringComparison.Ordinal)
            && ProjectConfig.UnknownSetting("ask.devUrl").Contains("testing.ask", StringComparison.Ordinal) && ProjectConfig.UnknownSetting("nope").StartsWith("Unknown setting", StringComparison.Ordinal), "an old key is named with the new one: " + message);
        f.Check(ProjectConfig.Renamed.Values.All(k => ProjectConfig.Find(k) is not null) && ProjectConfig.Renamed.Keys.All(k => ProjectConfig.Find(k) is null), "every old key maps to a real setting and is no setting itself");
        f.Done();
    }

    [Fact]
    public void Writer_writes_the_header_every_setting_with_its_About_text_and_reads_back_clean()
    {
        var f = new Failures();
        var root = Path.Combine(scratch, "writer");
        Directory.CreateDirectory(root);
        ProjectConfig.Save(root, new ProjectConfig.Values());
        var file = ProjectConfig.PathIn(root);
        var text = File.ReadAllText(file);
        f.Check(text.StartsWith("// .oml/oml-config.json", StringComparison.Ordinal) && !text.Contains('\r'), "the file starts with its header and uses \\n");
        f.Check(text.Contains("\"version\": 1,\n  \"omlVersion\": \"" + ProjectConfig.CurrentVersion + "\"", StringComparison.Ordinal), "version and omlVersion are written");
        var loaded = ProjectConfig.Load(root);
        f.Check(loaded.Error is null && loaded.Problems.Count == 0, "the written file reads back clean: " + loaded.Error + string.Join("; ", loaded.Problems));
        f.Check(ProjectConfig.Settings.All(s => loaded.IsSet(s.Key) && loaded.Get(s.Key) == s.Default), "every setting is in the file with its default: " + string.Join(", ", ProjectConfig.Settings.Where(s => !loaded.IsSet(s.Key) || loaded.Get(s.Key) != s.Default).Select(s => s.Key)));
        var lines = text.Split('\n');
        var commentsAbove = ProjectConfig.Settings.Count(s =>
        {
            var name = "\"" + s.Key[(s.Key.IndexOf('.') + 1)..] + "\":";
            var i = Array.FindIndex(lines, l => l.TrimStart().StartsWith("// " + s.About, StringComparison.Ordinal));
            return i >= 0 && i + 1 < lines.Length && lines[i + 1].TrimStart().StartsWith(name, StringComparison.Ordinal);
        });
        f.Check(commentsAbove == ProjectConfig.Settings.Length, $"{commentsAbove} of {ProjectConfig.Settings.Length} settings have their About text on the line above");

        // The example is the same writer with no stamp, and no group is written twice.
        var example = ProjectConfig.Example();
        f.Check(!example.Contains("omlVersion", StringComparison.Ordinal) && example.Contains("\"ui\": {", StringComparison.Ordinal), "the example has the sections and no stamp");
        var groups = Regex.Matches(example, "^  \"(\\w+)\": \\{$", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
        f.Check(groups.Count == groups.Distinct().Count(), "a section is written twice: " + string.Join(", ", groups.GroupBy(g => g).Where(g => g.Count() > 1).Select(g => g.Key)));
        f.Done();
    }

    [Fact]
    public void Writer_makes_a_sparse_file_whole_and_stamps_it()
    {
        var f = new Failures();
        // Sparse file of 2.7.0: a missing key is the default until the next write, which makes the file whole and stamps it.
        var sparse = Path.Combine(scratch, "sparse");
        Directory.CreateDirectory(Path.Combine(sparse, ".oml"));
        File.WriteAllText(ProjectConfig.PathIn(sparse), "{ \"version\": 1, \"ui\": { \"rtl\": true }, \"mystery\": 5, \"foo\": { \"bar\": \"x\" } }");
        var old = ProjectConfig.Load(sparse);
        f.Check(old.On("ui.rtl") && !old.IsSet("ui.accessibility") && old.On("ui.accessibility") && old.OmlVersion is null, "a sparse file keeps its value and the defaults for the rest");
        var change = ProjectConfig.Change(sparse, ProjectConfig.Find("ui.translations")!, "on");
        var rewritten = File.ReadAllText(ProjectConfig.PathIn(sparse));
        var after = ProjectConfig.Load(sparse);
        f.Check(change.Problem is null && after.On("ui.rtl") && after.On("ui.translations") && ProjectConfig.Settings.All(s => after.IsSet(s.Key)), "a write makes the sparse file whole: " + change.Problem);
        f.Check(rewritten.Contains("\"mystery\": 5", StringComparison.Ordinal) && rewritten.Contains("\"foo.bar\": \"x\"", StringComparison.Ordinal) && rewritten.IndexOf("\"mystery\"", StringComparison.Ordinal) > rewritten.IndexOf("\"skills\"", StringComparison.Ordinal), "unknown keys are kept in a last section");
        f.Check(after.OmlVersion == ProjectConfig.CurrentVersion, "a file without a stamp gets this oml's");
        f.Done();
    }

    [Fact]
    public void Writer_replaces_an_older_omlVersion_on_a_write()
    {
        var stamped = Path.Combine(scratch, "stamped");
        Directory.CreateDirectory(Path.Combine(stamped, ".oml"));
        File.WriteAllText(ProjectConfig.PathIn(stamped), "{ \"version\": 1, \"omlVersion\": \"2.0.0\" }");
        ProjectConfig.Change(stamped, ProjectConfig.Find("ui.rtl")!, "on");
        Assert.True(ProjectConfig.Load(stamped).OmlVersion == ProjectConfig.CurrentVersion, "an older omlVersion is replaced by this oml's on a write");
    }

    [Fact]
    public void OldGlobal_file_is_noted_copied_on_create_and_never_read_for_a_setting_or_changed()
    {
        var f = new Failures();
        var app = Path.Combine(scratch, "oldapp");
        Directory.CreateDirectory(Path.Combine(app, "oml-cli"));
        var file = Path.Combine(app, "oml-cli", "oml-config.json");
        var content = "{ \"version\": 1, \"ui\": { \"themes\": [\"dark\"] }, \"author\": \"Old Name\", \"checks\": { \"review\": true } }";
        File.WriteAllText(file, content);
        Environment.SetEnvironmentVariable("APPDATA", app);
        f.Check(ProjectConfig.OldGlobalPath() == file, "the old file is %APPDATA%\\oml-cli\\oml-config.json");
        var project = Path.Combine(scratch, "oldproject");
        Directory.CreateDirectory(project);
        f.Check(ProjectConfig.Load(project).List("ui.themes").Length == 2, "the old file is never read for a setting");
        var note = ProjectConfig.OldGlobalNote(new ProjectConfig.Values());
        f.Check(note is not null && note.Contains(file, StringComparison.Ordinal) && note.Contains("oml config set ui.themes dark", StringComparison.Ordinal) && note.Contains("oml config set author \"Old Name\"", StringComparison.Ordinal) && !note.Contains("checks.review", StringComparison.Ordinal), "the note names the file and the commands for the differing keys only: " + note);
        var target = new ProjectConfig.Values();
        var copied = ProjectConfig.CopyOldGlobal(target);
        f.Check(copied.Count == 2 && target.Get("author") == "Old Name" && target.Get("ui.themes") == "dark" && ProjectConfig.OldGlobalCopiedNote(copied)!.Contains("ui.themes", StringComparison.Ordinal), "create copies the non-default values and says which");
        var same = new ProjectConfig.Values();
        same.Put("ui.themes", "dark");
        same.Put("author", "Old Name");
        f.Check(ProjectConfig.OldGlobalNote(same) is null, "no note when the project already has the old values");
        f.Check(File.ReadAllText(file) == content, "the old file was changed");
        Environment.SetEnvironmentVariable("APPDATA", Path.Combine(scratch, "none"));
        f.Check(ProjectConfig.OldGlobalNote(new ProjectConfig.Values()) is null && ProjectConfig.CopyOldGlobal(new ProjectConfig.Values()).Count == 0, "no old file, no note and nothing to copy");
        f.Done();
    }
}

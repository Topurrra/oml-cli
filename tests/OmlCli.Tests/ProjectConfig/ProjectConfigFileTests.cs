using System.Text.Json.Nodes;
using OmlCli.Project;

namespace OmlCli.Tests.ProjectConfigTests;

// Reading, writing and changing the project's file .oml/oml-config.json in a scratch folder. The process-wide switches
// ProjectConfig has are set through StateScope and put back; the collection keeps these tests one at a time.
[Collection("ProjectConfigState")]
public class ProjectConfigFileTests
{
    static ProjectConfig.Values Read(string json)
    {
        using var project = new ScratchProject(json);
        using var _ = new StateScope();
        return ProjectConfig.Load(project.Root);
    }

    [Fact]
    public void A_folder_with_no_file_has_every_default()
    {
        using var project = new ScratchProject();
        using var _ = new StateScope();
        var v = ProjectConfig.Load(project.Root);
        var f = new Failures();
        f.Check(v.File is null && v.Error is null && v.Problems.Count == 0, "no file, no error, no problem");
        f.Check(v.Get("project.prefix") == "" && v.Get("ui.targets") == "desktop,tablet,phone" && v.On("ui.accessibility") && !v.On("ui.rtl"), "defaults");
        f.Check(v.Origin("ui.rtl") == "default" && !v.IsSet("ui.rtl"), "origin of a default");
        f.Done();
    }

    [Fact]
    public void A_nested_file_sets_values_over_the_defaults()
    {
        var v = Read("""{ "ui": { "targets": ["phone", "desktop"], "rtl": true }, "author": "Ana", "project": { "prefix": "CIB,CBS" } }""");
        var f = new Failures();
        f.Check(v.Problems.Count == 0 && v.Error is null, "no problem: " + string.Join("; ", v.Problems));
        f.Check(v.Get("ui.targets") == "desktop,phone", "list in the order of its choices: " + v.Get("ui.targets"));
        f.Check(v.On("ui.rtl") && v.Origin("ui.rtl") == "project", "bool from the file");
        f.Check(v.Get("author") == "Ana", "top level text");
        f.Check(v.Get("project.prefix") == "CIB,CBS" && v.List("project.prefix").SequenceEqual(["CIB", "CBS"]), "project.prefix: " + v.Get("project.prefix"));
        f.Check(v.File is not null && v.File.EndsWith("oml-config.json"), "File names the file");
        f.Done();
    }

    [Fact]
    public void A_dotted_key_at_the_top_is_read_too() =>
        Assert.Equal("CIB", Read("""{ "project.prefix": "CIB", "ui.rtl": "yes" }""").Get("project.prefix"));

    [Fact]
    public void Comments_and_trailing_commas_are_allowed()
    {
        var v = Read("""
            // a comment
            { "ui": { "rtl": true, /* inline */ }, "author": "Ana", }
            """);
        Assert.Null(v.Error);
        Assert.True(v.On("ui.rtl"));
        Assert.Equal("Ana", v.Get("author"));
    }

    [Fact]
    public void The_version_stamp_is_kept_and_the_schema_version_is_ignored()
    {
        var v = Read("""{ "version": 1, "omlVersion": "2.5.0" }""");
        Assert.Equal("2.5.0", v.OmlVersion);
        Assert.Empty(v.Problems);
    }

    [Fact]
    public void A_bad_value_keeps_the_default_and_says_which_setting_and_why()
    {
        var v = Read("""{ "ui": { "rtl": "maybe", "targets": ["watch"] }, "project": { "prefix": "A,,B" } }""");
        var f = new Failures();
        f.Check(!v.On("ui.rtl") && !v.IsSet("ui.rtl"), "bool keeps its default");
        f.Check(v.Get("ui.targets") == "desktop,tablet,phone", "list keeps its default");
        f.Check(v.Get("project.prefix") == "", "prefix keeps its default");
        f.Check(v.Problems.Contains("ui.rtl: 'maybe' is not on or off. The default applies."), "problem for ui.rtl: " + string.Join(" | ", v.Problems));
        f.Check(v.Problems.Contains("ui.targets: 'watch' is not one of desktop, tablet, phone. The default applies."), "problem for ui.targets");
        f.Check(v.Problems.Any(p => p.StartsWith("project.prefix: an empty entry in the list")), "problem for project.prefix");
        f.Check(v.Error is null, "a bad value is a problem, not an error");
        f.Done();
    }

    [Fact]
    public void A_value_of_the_wrong_json_type_is_read_as_text_and_refused_when_it_does_not_fit()
    {
        var v = Read("""{ "ui": { "rtl": 5 }, "browser": { "screenshotMaxWidth": "wide" }, "author": 42 }""");
        var f = new Failures();
        f.Check(v.Problems.Any(p => p.StartsWith("ui.rtl: '5' is not on or off.")), "number for a bool: " + string.Join(" | ", v.Problems));
        f.Check(v.Problems.Any(p => p.StartsWith("browser.screenshotMaxWidth: 'wide' is not a whole number")), "text for a number");
        f.Check(v.Get("author") == "42", "a number for a text is its text");
        f.Done();
    }

    [Fact]
    public void An_unknown_key_is_a_problem_and_is_kept_for_the_next_write()
    {
        var v = Read("""{ "uii": { "rtl": true }, "note": "keep me", "ui": { "colour": "red" } }""");
        var keys = v.Unknown.Select(u => u.Key).ToList();
        Assert.Contains("uii.rtl", keys);
        Assert.Contains("note", keys);
        Assert.Contains("ui.colour", keys);
        Assert.Contains("note: unknown setting (ignored).", v.Problems);
        Assert.Contains("ui.colour: unknown setting (ignored).", v.Problems);
    }

    [Fact]
    public void A_replaced_setting_says_what_replaced_it()
    {
        var v = Read("""{ "ask": { "install": false }, "output": { "cap": 100 } }""");
        Assert.Contains(v.Problems, p => p.StartsWith("ask.install: replaced by autoApprove.install") && p.EndsWith("(ignored)"));
        Assert.Contains(v.Problems, p => p.StartsWith("output.cap: removed:"));
    }

    [Fact]
    public void A_locked_setting_cannot_be_turned_off_in_the_file()
    {
        var v = Read("""{ "hooks": { "omlWrites": false } }""");
        Assert.True(v.On("hooks.omlWrites"));
        Assert.Contains("hooks.omlWrites: cannot be turned off. It stays true.", v.Problems);
    }

    [Fact]
    public void The_retired_default_of_code_maxResultChars_reads_as_todays_default()
    {
        var v = Read("""{ "code": { "maxResultChars": 24000 } }""");
        Assert.Equal("0", v.Get("code.maxResultChars"));
        Assert.Contains(v.Problems, p => p.StartsWith("code.maxResultChars: 24000 was oml's old default"));
        Assert.Equal("1000", Read("""{ "code": { "maxResultChars": 1000 } }""").Get("code.maxResultChars"));
    }

    [Fact]
    public void Old_test_keys_feed_the_new_ones_unless_the_file_sets_the_new_key()
    {
        var v = Read("""{ "checks": { "qa": false, "uiPreview": false }, "testing": { "uiPreview": true }, "app": { "devUrl": "https://dev.example.com/Orders" } }""");
        var f = new Failures();
        f.Check(v.Get("testing.browser") == "off", "checks.qa off gives testing.browser off: " + v.Get("testing.browser"));
        f.Check(v.Get("testing.uiPreview") == "true", "the new key in the file wins");
        f.Check(v.Get("testing.devUrl") == "https://dev.example.com/Orders", "app.devUrl feeds testing.devUrl");
        f.Done();
    }

    [Fact]
    public void An_old_key_with_a_bad_value_is_ignored_with_a_problem()
    {
        var v = Read("""{ "browser": "robot", "checks": { "validate": "perhaps" } }""");
        Assert.Contains(v.Problems, p => p.StartsWith("browser: 'robot' is not one of oml, agent."));
        Assert.Contains(v.Problems, p => p.StartsWith("checks.validate: 'perhaps' is not on or off."));
        Assert.Equal("oml", v.Get("testing.browser"));
    }

    [Theory]
    [InlineData("{ \"ui\": ", "cannot be read")]
    [InlineData("not json at all", "cannot be read")]
    [InlineData("[1, 2]", "is not a JSON object")]
    [InlineData("\"text\"", "is not a JSON object")]
    public void A_file_that_cannot_be_read_gives_the_defaults_and_an_error_that_names_the_file(string text, string message)
    {
        var v = Read(text);
        Assert.NotNull(v.Error);
        Assert.Contains(message, v.Error);
        Assert.EndsWith("the defaults apply.", v.Error);
        Assert.Contains("oml-config.json", v.ErrorFile);
        Assert.False(v.On("ui.rtl"));
    }

    [Fact]
    public void An_empty_file_is_an_error_not_a_crash()
    {
        var v = Read("");
        Assert.NotNull(v.Error);
        Assert.Equal("desktop,tablet,phone", v.Get("ui.targets"));
    }

    [Fact]
    public void The_older_file_name_is_read_while_it_is_the_only_one()
    {
        using var project = new ScratchProject("""{ "project": { "prefix": "OLD" } }""", ProjectConfig.LegacyFileName);
        using var _ = new StateScope();
        var v = ProjectConfig.Load(project.Root);
        Assert.Equal("OLD", v.Get("project.prefix"));
        Assert.EndsWith(ProjectConfig.LegacyFileName, v.File);
        Assert.EndsWith(ProjectConfig.FileName, ProjectConfig.PathIn(project.Root));
    }

    [Fact]
    public void The_new_file_wins_over_the_older_one()
    {
        using var project = new ScratchProject("""{ "project": { "prefix": "NEW" } }""");
        File.WriteAllText(Path.Combine(project.Root, ".oml", ProjectConfig.LegacyFileName), """{ "project": { "prefix": "OLD" } }""");
        using var _ = new StateScope();
        Assert.Equal("NEW", ProjectConfig.Load(project.Root).Get("project.prefix"));
    }

    [Fact]
    public void RootOf_looks_upwards_and_finds_nothing_where_there_is_no_file()
    {
        using var project = new ScratchProject("{}");
        var deep = Path.Combine(project.Root, "a", "b");
        Directory.CreateDirectory(deep);
        using var _ = new StateScope();
        Assert.Equal(project.Root, ProjectConfig.RootOf(deep));
        using var empty = new ScratchProject();
        Assert.Null(ProjectConfig.RootOf(empty.Root));
    }

    [Fact]
    public void DefaultsOnly_hides_every_project()
    {
        using var project = new ScratchProject("""{ "project": { "prefix": "CIB" } }""");
        using var _ = new StateScope(defaultsOnly: true);
        var v = ProjectConfig.Load(project.Root);
        Assert.Null(ProjectConfig.RootOf(project.Root));
        Assert.Null(v.File);
        Assert.Equal("", v.Get("project.prefix"));
    }

    // ---- Save and Load

    [Fact]
    public void Save_then_Load_gives_the_same_values_for_every_kind_of_setting()
    {
        using var project = new ScratchProject();
        using var _ = new StateScope();
        var values = new ProjectConfig.Values();
        values.Put("project.prefix", "CIB,CBS");
        values.Put("ui.targets", "desktop,phone");
        values.Put("ui.rtl", "true");
        values.Put("author", "Ana \"the\" Silva");
        values.Put("docs.folders", "C:/Notes|D:/Vault");
        values.Put("browser.screenshotMaxWidth", "1200");
        values.Put("testing.browser", "agent");
        values.Put("outsystems.mcpServer", "http://127.0.0.1:50000/");
        ProjectConfig.Save(project.Root, values);

        var back = ProjectConfig.Load(project.Root);
        var f = new Failures();
        f.Check(back.Error is null && back.Problems.Count == 0, "reads back clean: " + back.Error + string.Join("; ", back.Problems));
        foreach (var s in ProjectConfig.Settings) f.Check(back.Get(s.Key) == values.Get(s.Key), $"{s.Key}: wrote '{values.Get(s.Key)}', read '{back.Get(s.Key)}'");
        f.Check(back.OmlVersion == ProjectConfig.CurrentVersion, "the file carries the version of the oml that wrote it");
        f.Done();
    }

    [Fact]
    public void Save_writes_every_setting_with_a_comment_and_valid_json()
    {
        using var project = new ScratchProject();
        ProjectConfig.Save(project.Root, new ProjectConfig.Values());
        var text = File.ReadAllText(project.ConfigPath);
        var json = JsonNode.Parse(text, documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip })!.AsObject();
        Assert.Equal("1", json["version"]!.ToString());
        Assert.Equal("", json["project"]!["prefix"]!.ToString());
        Assert.Contains("// The name prefix of this project's applications", text);
        Assert.True(json["ui"]!["targets"] is JsonArray);
        Assert.True(json["ui"]!["rtl"]!.GetValue<bool>() == false);
    }

    [Fact]
    public void Writing_what_was_read_twice_gives_the_same_file()
    {
        using var project = new ScratchProject();
        using var _ = new StateScope();
        var values = new ProjectConfig.Values();
        values.Put("project.prefix", "CIB");
        ProjectConfig.Save(project.Root, values);
        var first = File.ReadAllText(project.ConfigPath);
        ProjectConfig.Save(project.Root, ProjectConfig.Load(project.Root));
        Assert.Equal(first, File.ReadAllText(project.ConfigPath));
    }

    [Fact]
    public void Save_keeps_keys_oml_does_not_know_and_drops_the_older_file()
    {
        using var project = new ScratchProject("""{ "note": { "a": 1 }, "ui": { "rtl": true } }""");
        File.WriteAllText(Path.Combine(project.Root, ".oml", ProjectConfig.LegacyFileName), "{}");
        using var _ = new StateScope();
        var v = ProjectConfig.Load(project.Root);
        ProjectConfig.Save(project.Root, v);
        var back = ProjectConfig.Load(project.Root);
        Assert.Contains(back.Unknown, u => u.Key == "note.a" && u.Value!.ToJsonString() == "1");
        Assert.True(back.On("ui.rtl"));
        Assert.False(File.Exists(Path.Combine(project.Root, ".oml", ProjectConfig.LegacyFileName)));
    }

    [Fact]
    public void Save_creates_the_dot_oml_folder()
    {
        var root = Path.Combine(Path.GetTempPath(), "oml-tests-config-" + Guid.NewGuid().ToString("N")[..12]);
        try
        {
            ProjectConfig.Save(root, new ProjectConfig.Values());
            Assert.True(File.Exists(ProjectConfig.PathIn(root)));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void The_example_has_every_default_no_version_stamp_and_parses()
    {
        var example = ProjectConfig.Example();
        var json = JsonNode.Parse(example, documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip })!.AsObject();
        Assert.False(json.ContainsKey("omlVersion"));
        Assert.StartsWith("// .oml/oml-config.json: every setting with its default.", example);
        Assert.Contains("\"prefix\": \"\"", example);
    }

    // ---- Change (oml config set)

    [Fact]
    public void Change_validates_writes_and_returns_the_values_as_written()
    {
        using var project = new ScratchProject();
        using var _ = new StateScope(asAgent: true);
        var (problem, hint, value, saved) = ProjectConfig.Change(project.Root, ProjectConfig.Find("project.prefix")!, "cib, CBS");
        var f = new Failures();
        f.Check(problem is null && hint is null, "no problem: " + problem);
        f.Check(value == "cib,CBS", "value: " + value);
        f.Check(saved?.Get("project.prefix") == "cib,CBS", "saved values");
        f.Check(ProjectConfig.Load(project.Root).Get("project.prefix") == "cib,CBS", "the file holds it");
        f.Done();
    }

    [Fact]
    public void Change_refuses_a_bad_value_with_the_setting_named_and_writes_nothing()
    {
        using var project = new ScratchProject();
        using var _ = new StateScope(asAgent: true);
        var (problem, _, _, saved) = ProjectConfig.Change(project.Root, ProjectConfig.Find("project.prefix")!, "CIB,,CBS");
        Assert.StartsWith("project.prefix: an empty entry in the list", problem);
        Assert.Null(saved);
        Assert.False(File.Exists(project.ConfigPath));
    }

    [Fact]
    public void Change_refuses_to_empty_the_project_prefix_and_says_how_to_remove_it()
    {
        using var project = new ScratchProject();
        using var _ = new StateScope(asAgent: true);
        var (problem, _, _, saved) = ProjectConfig.Change(project.Root, ProjectConfig.Find("project.prefix")!, "");
        Assert.StartsWith("project.prefix: give a prefix such as CIB", problem);
        Assert.Null(saved);
    }

    [Fact]
    public void Change_does_not_write_over_a_file_it_cannot_read()
    {
        using var project = new ScratchProject("{ broken");
        using var _ = new StateScope(asAgent: true);
        var (problem, hint, _, saved) = ProjectConfig.Change(project.Root, ProjectConfig.Find("author")!, "Ana");
        Assert.Contains("cannot be read", problem);
        Assert.Equal("Fix or remove the file first. Nothing was changed.", hint);
        Assert.Null(saved);
        Assert.Equal("{ broken", File.ReadAllText(project.ConfigPath));
    }

    [Fact]
    public void An_agent_cannot_loosen_a_safety_setting_and_gets_the_command_for_the_user()
    {
        using var project = new ScratchProject();
        using var _ = new StateScope(asAgent: true);
        var (problem, hint, _, saved) = ProjectConfig.Change(project.Root, ProjectConfig.Find("autoApprove.install")!, "on");
        Assert.NotNull(problem);
        Assert.Contains("would loosen a safety setting", problem);
        Assert.Contains($"oml config set autoApprove.install on --dir \"{project.Root}\"", problem);
        Assert.StartsWith("autoApprove.install: ", hint);
        Assert.Null(saved);
        Assert.False(File.Exists(project.ConfigPath));
    }

    [Fact]
    public void An_agent_may_tighten_a_safety_setting_and_set_an_everyday_one()
    {
        using var project = new ScratchProject("""{ "autoApprove": { "apply": true } }""");
        using var _ = new StateScope(asAgent: true);
        Assert.Null(ProjectConfig.Change(project.Root, ProjectConfig.Find("autoApprove.apply")!, "off").Problem);
        Assert.Null(ProjectConfig.Change(project.Root, ProjectConfig.Find("ui.rtl")!, "on").Problem);
    }

    [Fact]
    public void A_person_may_loosen_a_safety_setting()
    {
        using var project = new ScratchProject();
        using var _ = new StateScope(person: true);
        var (problem, _, _, saved) = ProjectConfig.Change(project.Root, ProjectConfig.Find("autoApprove.install")!, "on");
        Assert.Null(problem);
        Assert.True(saved!.On("autoApprove.install"));
    }

    [Fact]
    public void An_agent_cannot_turn_a_command_back_on_that_the_user_turned_off()
    {
        using var project = new ScratchProject("""{ "commands": { "install": false } }""");
        using var _ = new StateScope(asAgent: true);
        var (problem, _, _, saved) = ProjectConfig.Change(project.Root, ProjectConfig.Find("commands.install")!, "on");
        Assert.Contains("would turn a command on that the user turned off", problem);
        Assert.Null(saved);
        Assert.False(ProjectConfig.Load(project.Root).On("commands.install"));
    }

    [Fact]
    public void Turning_a_command_off_is_always_allowed()
    {
        using var project = new ScratchProject();
        using var _ = new StateScope(asAgent: true);
        var (problem, _, _, saved) = ProjectConfig.Change(project.Root, ProjectConfig.Find("commands.publish")!, "off");
        Assert.Null(problem);
        Assert.False(saved!.On("commands.publish"));
    }

    [Fact]
    public void Only_a_person_sets_the_model_of_the_agent_files()
    {
        var model = ProjectConfig.Settings.FirstOrDefault(s => s.Key.StartsWith("agents.models.", StringComparison.Ordinal));
        if (model is null) return;
        using var project = new ScratchProject();
        using var _ = new StateScope(asAgent: true);
        Assert.NotNull(ProjectConfig.Change(project.Root, model, "some-model").Problem);
    }

    // ---- the gate of commands.*

    [Fact]
    public void A_command_turned_off_in_the_project_is_refused_with_the_setting_and_the_next_step()
    {
        using var project = new ScratchProject("""{ "commands": { "install": false } }""");
        using var _ = new StateScope();
        var refusal = ProjectConfig.Gate(["install", "x.oml"], project.Root);
        Assert.NotNull(refusal);
        Assert.Equal("commands.install", refusal.Setting);
        Assert.Contains("commands.install is off for this project", refusal.Error);
        Assert.Contains("oml install is not run", refusal.Error);
        Assert.Contains("oml config set commands.install on", refusal.Next);
    }

    [Fact]
    public void A_project_file_that_cannot_be_read_refuses_a_guarded_command()
    {
        using var project = new ScratchProject("{ broken");
        using var _ = new StateScope();
        var refusal = ProjectConfig.Gate(["publish", "M"], project.Root);
        Assert.NotNull(refusal);
        Assert.Contains("cannot be read", refusal.Error);
        Assert.Contains("oml cannot tell whether commands.publish is off", refusal.Error);
    }

    [Fact]
    public void The_library_search_and_memory_gates_have_their_own_messages()
    {
        using var project = new ScratchProject("""{ "docs": { "library": false }, "memory": { "recall": false } }""");
        using var _ = new StateScope();
        var library = ProjectConfig.Gate(["doc", "--search", "x", "--library"], project.Root);
        var memory = ProjectConfig.Gate(["memory", "recall", "x"], project.Root);
        Assert.Contains("the downloaded OutSystems docs are not searched", library!.Error);
        Assert.Contains("project memory is not recalled", memory!.Error);
    }

    [Fact]
    public void The_refusal_of_a_gate_is_found_through_any_dir_value()
    {
        using var current = new ScratchProject();
        using var other = new ScratchProject("""{ "commands": { "references": false } }""");
        using var _ = new StateScope();
        var refusal = ProjectConfig.Gate(["references", "M", "--dir", other.Root], current.Root);
        Assert.Equal("commands.references", refusal?.Setting);
    }

    // ---- the profile agents read

    [Fact]
    public void The_profile_names_the_project_prefix_only_when_one_is_set()
    {
        var none = new ProjectConfig.Values();
        Assert.DoesNotContain(ProjectConfig.Profile(none, () => null), l => l.StartsWith("Project prefix:"));
        var set = new ProjectConfig.Values();
        set.Put("project.prefix", "CIB,CBS");
        var line = ProjectConfig.Profile(set, () => null).Single(l => l.StartsWith("Project prefix:"));
        Assert.StartsWith("Project prefix: CIB,CBS.", line);
        Assert.Contains("--all --no-prefix", line);
    }

    [Fact]
    public void A_preset_dry_run_writes_nothing_and_lists_what_would_change()
    {
        using var project = new ScratchProject();
        using var _ = new StateScope(asAgent: true);
        var preset = ProjectConfig.Presets.Single(p => p.Name == "readonly");
        var (problem, changed, unchanged, _) = ProjectConfig.ApplyPreset(project.Root, preset, dryRun: true);
        Assert.Null(problem);
        Assert.Equal("false", changed["commands.install"]);
        Assert.Contains("autoApprove.install", unchanged);
        Assert.False(File.Exists(project.ConfigPath));
    }

    [Fact]
    public void A_preset_applied_by_a_person_is_the_current_preset_afterwards()
    {
        using var project = new ScratchProject();
        using var _ = new StateScope(person: true);
        var preset = ProjectConfig.Presets.Single(p => p.Name == "solo");
        Assert.Null(ProjectConfig.ApplyPreset(project.Root, preset, dryRun: false).Problem);
        Assert.Equal("solo", ProjectConfig.CurrentPreset(ProjectConfig.Load(project.Root)));
    }

    [Fact]
    public void A_preset_that_loosens_is_refused_to_an_agent()
    {
        using var project = new ScratchProject();
        using var _ = new StateScope(asAgent: true);
        var preset = ProjectConfig.Presets.Single(p => p.Name == "devfast");
        var (problem, _, _, _) = ProjectConfig.ApplyPreset(project.Root, preset, dryRun: false);
        Assert.Contains("would loosen a safety setting", problem);
        Assert.False(File.Exists(project.ConfigPath));
    }
}

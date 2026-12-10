using OmlCli.Project;
namespace OmlCli.Tests.ProjectConfigTests;

// The checks a setting's value goes through (ProjectConfig.Normalize) and the shape of the settings table: no file, no process state.
public class ProjectConfigValueTests
{
    static ProjectConfig.Setting Of(string key) => ProjectConfig.Find(key) ?? throw new InvalidOperationException(key);

    static string? Check(string key, string text, out string value, bool fromFile = false) => ProjectConfig.Normalize(Of(key), text, out value, fromFile);

    [Theory]
    [InlineData("true", "true")]
    [InlineData("on", "true")]
    [InlineData("YES", "true")]
    [InlineData("1", "true")]
    [InlineData("  On  ", "true")]
    [InlineData("false", "false")]
    [InlineData("Off", "false")]
    [InlineData("no", "false")]
    [InlineData("0", "false")]
    public void A_bool_takes_on_off_and_their_spellings(string text, string stored)
    {
        Assert.Null(Check("ui.rtl", text, out var value));
        Assert.Equal(stored, value);
    }

    [Theory]
    [InlineData("maybe")]
    [InlineData("")]
    [InlineData("2")]
    public void A_bool_refuses_anything_else_and_says_what_is_expected(string text) =>
        Assert.Equal($"'{text}' is not on or off.", Check("ui.rtl", text, out _));

    [Fact]
    public void A_choice_is_read_in_lower_case_and_refuses_what_is_not_offered()
    {
        Assert.Null(Check("testing.browser", "AGENT", out var value));
        Assert.Equal("agent", value);
        Assert.Equal("'robot' is not one of oml, agent, off.", Check("testing.browser", "robot", out _));
    }

    [Fact]
    public void A_list_is_deduplicated_and_kept_in_the_order_of_its_choices()
    {
        Assert.Null(Check("ui.targets", "Phone, desktop,phone", out var value));
        Assert.Equal("desktop,phone", value);
    }

    [Theory]
    [InlineData("", "give at least one of desktop, tablet, phone.")]
    [InlineData(" , ", "give at least one of desktop, tablet, phone.")]
    [InlineData("desktop,watch", "'watch' is not one of desktop, tablet, phone.")]
    public void A_list_refuses_an_empty_value_and_an_unknown_item(string text, string message) =>
        Assert.Equal(message, Check("ui.targets", text, out _));

    [Theory]
    [InlineData("0", "0")]
    [InlineData("32", "32")]
    [InlineData(" 007 ", "7")]
    public void A_number_is_a_whole_number_in_range(string text, string stored)
    {
        var setting = new ProjectConfig.Setting("x", "number", "0", null, "", Max: 100, Min: 0);
        Assert.Null(ProjectConfig.Normalize(setting, text, out var value));
        Assert.Equal(stored, value);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("101")]
    [InlineData("+5")]
    public void A_number_refuses_signs_fractions_text_and_values_out_of_range(string text)
    {
        var setting = new ProjectConfig.Setting("x", "number", "0", null, "", Max: 100, Min: 0);
        Assert.Equal($"'{text}' is not a whole number from 0 to 100.", ProjectConfig.Normalize(setting, text, out _));
    }

    [Fact]
    public void A_number_below_its_minimum_is_refused()
    {
        var setting = new ProjectConfig.Setting("x", "number", "5", null, "", Max: 100, Min: 5);
        Assert.Equal("'4' is not a whole number from 5 to 100.", ProjectConfig.Normalize(setting, "4", out _));
    }

    [Theory]
    [InlineData("outsystems.odcMcpServer", "https://tenant.example.com/mcp")]
    [InlineData("outsystems.odcMcpServer", "http://localhost:8080/mcp")]
    [InlineData("outsystems.odcMcpServer", "")]
    [InlineData("outsystems.mcpServer", "http://127.0.0.1:50000/")]
    [InlineData("outsystems.mcpServer", "http://localhost:50000")]
    public void An_address_that_is_https_or_local_passes(string key, string text) => Assert.Null(Check(key, text, out _));

    [Theory]
    [InlineData("outsystems.odcMcpServer", "http://tenant.example.com/mcp", "use an https address.")]
    [InlineData("outsystems.mcpServer", "http://dev.example.com:50000/", "Service Studio's MCP server runs on this computer: use 127.0.0.1 or localhost.")]
    [InlineData("outsystems.mcpServer", "https://dev.example.com/", "Service Studio's MCP server runs on this computer: use 127.0.0.1 or localhost.")]
    public void An_address_that_would_leave_the_computer_is_refused_with_the_fix(string key, string text, string message) =>
        Assert.Equal(message, Check(key, text, out _));

    [Theory]
    [InlineData("ftp://example.com/x")]
    [InlineData("not a url")]
    [InlineData("example.com/mcp")]
    [InlineData("https://user:secret@example.com/mcp")]
    public void An_address_must_be_http_or_https_without_a_user_name_or_password(string text) =>
        Assert.Equal($"'{text}' is not an http or https address (and it holds no user name or password).", Check("outsystems.odcMcpServer", text, out _));

    [Fact]
    public void Paths_are_split_cleaned_and_deduplicated_ignoring_case()
    {
        Assert.Null(Check("docs.folders", "\"C:/Notes\" | c:/notes|D:/Vault||", out var value));
        Assert.Equal("C:/Notes|D:/Vault", value);
    }

    [Fact]
    public void Paths_refuse_a_control_character_and_a_value_that_is_too_long()
    {
        Assert.Equal("a folder path on one line.", Check("docs.folders", "C:/a\nC:/b", out _));
        var max = Of("docs.folders").Max;
        Assert.Equal($"at most {max} characters of folder paths.", Check("docs.folders", new string('x', max + 1), out _));
    }

    [Fact]
    public void A_text_is_one_line_and_not_too_long()
    {
        Assert.Null(Check("author", "  Ana Silva  ", out var value));
        Assert.Equal("Ana Silva", value);
        var max = Of("author").Max;
        Assert.Equal($"a text of at most {max} characters on one line.", Check("author", new string('a', max + 1), out _));
        Assert.Equal($"a text of at most {max} characters on one line.", Check("author", "a\nb", out _));
        Assert.Null(Check("author", new string('a', max), out _));
    }

    [Theory]
    [InlineData("true", "on")]
    [InlineData("yes", "on")]
    [InlineData("1", "on")]
    [InlineData("false", "off")]
    [InlineData("no", "off")]
    [InlineData("0", "off")]
    [InlineData("gated", "gated")]
    public void The_old_boolean_values_of_search_semantic_still_mean_on_and_off(string text, string stored)
    {
        Assert.Null(Check("search.semantic", text, out var value));
        Assert.Equal(stored, value);
    }

    [Fact]
    public void Search_semantic_refuses_a_word_it_does_not_have() =>
        Assert.Equal("'sometimes' is not one of off, gated, on.", Check("search.semantic", "sometimes", out _));

    // ---- project.prefix

    [Theory]
    [InlineData("CIB", "CIB")]
    [InlineData(" CIB ", "CIB")]
    [InlineData("CIB,CBS", "CIB,CBS")]
    [InlineData("CIB, CBS ,cib", "CIB,CBS")]
    public void The_project_prefix_is_one_prefix_or_a_list_without_repeats(string text, string stored)
    {
        Assert.Null(Check("project.prefix", text, out var value));
        Assert.Equal(stored, value);
    }

    [Theory]
    [InlineData("CIB,,CBS")]
    [InlineData("CIB,")]
    [InlineData(",CIB")]
    [InlineData("CIB, ,CBS")]
    public void The_project_prefix_list_refuses_an_empty_entry(string text) =>
        Assert.Equal("an empty entry in the list: write the prefixes as CIB,CBS, each with at least one character.", Check("project.prefix", text, out _));

    [Fact]
    public void An_empty_project_prefix_is_the_unset_state_in_a_file_but_not_a_value_a_person_sets()
    {
        Assert.Null(Check("project.prefix", "", out var value, fromFile: true));
        Assert.Equal("", value);
        var message = Check("project.prefix", "  ", out _);
        Assert.NotNull(message);
        Assert.StartsWith("give a prefix such as CIB (several: CIB,CBS).", message);
        Assert.Contains("oml studio pull --all --no-prefix", message);
    }

    [Fact]
    public void The_project_prefix_is_a_text_with_no_default_prefix()
    {
        var setting = Of("project.prefix");
        Assert.Equal("text", setting.Kind);
        Assert.Equal("", setting.Default);
        Assert.False(setting.Locked);
    }

    // ---- the table

    [Fact]
    public void Setting_keys_are_unique_ignoring_case()
    {
        var twice = ProjectConfig.Settings.GroupBy(s => s.Key, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Assert.True(twice.Count == 0, "twice: " + string.Join(", ", twice));
    }

    [Fact]
    public void Every_default_is_a_value_its_own_setting_accepts_and_stores_as_written()
    {
        var f = new Failures();
        foreach (var s in ProjectConfig.Settings)
        {
            var problem = ProjectConfig.Normalize(s, s.Default, out var value, fromFile: true);
            f.Check(problem is null, $"{s.Key}: the default '{s.Default}' is refused: {problem}");
            f.Check(problem is not null || value == s.Default, $"{s.Key}: the default '{s.Default}' is stored as '{value}'");
            f.Check(s.About.Length > 0, $"{s.Key}: no description");
            if (s.Kind is "choice" or "list") f.Check(s.Choices is { Length: > 0 }, $"{s.Key}: a {s.Kind} with no choices");
            if (s.Kind == "choice") f.Check(s.Choices!.Contains(s.Default), $"{s.Key}: the default is not one of the choices");
        }
        f.Done();
    }

    [Fact]
    public void Every_setting_kind_is_one_Normalize_knows()
    {
        var known = new[] { "bool", "choice", "list", "paths", "number", "url", "url-local", "text" };
        var unknown = ProjectConfig.Settings.Where(s => !known.Contains(s.Kind)).Select(s => $"{s.Key} ({s.Kind})").ToList();
        Assert.True(unknown.Count == 0, string.Join(", ", unknown));
    }

    [Fact]
    public void A_locked_setting_defaults_to_on() =>
        Assert.All(ProjectConfig.Settings.Where(s => s.Locked), s => Assert.Equal("true", s.Default));

    [Fact]
    public void Find_ignores_case_and_knows_nothing_of_an_unknown_key()
    {
        Assert.Same(Of("project.prefix"), ProjectConfig.Find("PROJECT.Prefix"));
        Assert.Null(ProjectConfig.Find("project.prefixx"));
        Assert.Null(ProjectConfig.Find(""));
    }

    [Fact]
    public void Renamed_settings_point_at_settings_that_exist_and_are_not_settings_themselves()
    {
        var f = new Failures();
        foreach (var (old, to) in ProjectConfig.Renamed)
        {
            f.Check(ProjectConfig.Find(to) is not null, $"{old} -> {to}: no such setting");
            f.Check(ProjectConfig.Find(old) is null, $"{old} is renamed and still a setting");
        }
        f.Done();
    }

    [Fact]
    public void Every_guarded_key_or_prefix_belongs_to_a_setting()
    {
        var f = new Failures();
        foreach (var g in ProjectConfig.Guarded)
            f.Check(g.Key.EndsWith(".*") ? ProjectConfig.Settings.Any(s => s.Key.StartsWith(g.Key[..^1])) : ProjectConfig.Find(g.Key) is not null, $"{g.Key}: guards nothing");
        f.Done();
    }

    [Theory]
    [InlineData("autoApprove.install", "autoApprove.*")]
    [InlineData("AUTOAPPROVE.publish", "autoApprove.*")]
    [InlineData("hooks.bigDocs", "hooks.*")]
    [InlineData("code.requireTerminal", "code.requireTerminal")]
    [InlineData("testing.dataHosts", "testing.dataHosts")]
    public void GuardOf_matches_a_key_or_a_prefix(string key, string guard) => Assert.Equal(guard, ProjectConfig.GuardOf(key)?.Key);

    [Theory]
    [InlineData("ui.rtl")]
    [InlineData("author")]
    [InlineData("project.prefix")]
    [InlineData("code.use")]
    public void An_everyday_setting_is_not_guarded(string key) => Assert.Null(ProjectConfig.GuardOf(key));

    [Fact]
    public void Presets_name_known_settings_with_values_those_settings_accept()
    {
        var f = new Failures();
        foreach (var p in ProjectConfig.Presets)
            foreach (var (key, value) in p.Set)
            {
                var s = ProjectConfig.Find(key);
                f.Check(s is not null, $"{p.Name}: {key} is no setting");
                if (s is not null) f.Check(ProjectConfig.Normalize(s, value, out _, fromFile: true) is null, $"{p.Name}: {key}={value} is refused");
            }
        f.Check(ProjectConfig.Presets.Select(p => p.Name).Distinct().Count() == ProjectConfig.Presets.Length, "preset names are unique");
        f.Check(ProjectConfig.Presets.Select(p => p.Set.Length).Distinct().Count() == 1, "every preset names every one of the same keys");
        f.Done();
    }

    [Theory]
    [InlineData("checks.qa", "testing.browser")]
    [InlineData("app.devUrl", "testing.devUrl")]
    [InlineData("ask.testScenarios", "testing.ask")]
    public void The_message_for_a_renamed_setting_names_the_new_key_and_the_command(string old, string to)
    {
        var message = ProjectConfig.UnknownSetting(old);
        Assert.Contains($"{old} was renamed to {to}", message);
        Assert.Contains($"Use oml config set {to} <value>.", message);
    }

    [Fact]
    public void The_message_for_an_unknown_setting_names_it() =>
        Assert.Equal("Unknown setting 'ui.colour'.", ProjectConfig.UnknownSetting("ui.colour"));

    [Fact]
    public void ResolveLegacy_turns_old_test_keys_into_the_new_ones()
    {
        var old = new Dictionary<string, string>
        {
            ["checks.qa"] = "false",
            ["checks.uiPreview"] = "false",
            ["checks.checkDiff"] = "true",
            ["checks.validate"] = "false",
            ["app.devUrl"] = "https://dev.example.com/Orders",
        };
        var result = ProjectConfig.ResolveLegacy(old);
        Assert.Equal("off", result["testing.browser"]);
        Assert.Equal("false", result["testing.uiPreview"]);
        Assert.Equal("false", result["testing.beforeInstall"]);
        Assert.Equal("https://dev.example.com/Orders", result["testing.devUrl"]);
        Assert.DoesNotContain("testing.ask", result.Keys);
    }

    [Theory]
    [InlineData("browser", "agent", "agent")]
    [InlineData("checks.browser", "true", "oml")]
    public void ResolveLegacy_reads_the_old_browser_keys(string key, string value, string expected) =>
        Assert.Equal(expected, ProjectConfig.ResolveLegacy(new Dictionary<string, string> { [key] = value })["testing.browser"]);

    [Fact]
    public void ResolveLegacy_of_nothing_is_nothing() => Assert.Empty(ProjectConfig.ResolveLegacy(new Dictionary<string, string>()));

    [Fact]
    public void Warning_is_only_for_turning_the_terminal_requirement_off()
    {
        Assert.NotNull(ProjectConfig.Warning(Of("code.requireTerminal"), "false"));
        Assert.Null(ProjectConfig.Warning(Of("code.requireTerminal"), "true"));
        Assert.Null(ProjectConfig.Warning(Of("ui.rtl"), "false"));
    }

    [Theory]
    [InlineData("install", "commands.install", "oml install")]
    [InlineData("publish", "commands.publish", "oml publish")]
    [InlineData("memory recall x", "memory.recall", "oml memory recall")]
    [InlineData("memory add x", "memory.write", "oml memory add")]
    [InlineData("memory dream --import", "memory.write", "oml memory dream --import")]
    [InlineData("doc --search x --library", "docs.library", "oml doc --search --library")]
    [InlineData("context --session", "context.session", "oml context --session")]
    [InlineData("watch", "commands.studio", "oml watch")]
    public void GateOf_names_the_setting_that_guards_a_command(string line, string key, string command)
    {
        var gate = ProjectConfig.GateOf(line.Split(' '));
        Assert.Equal(key, gate?.Key);
        Assert.Equal(command, gate?.Command);
    }

    [Theory]
    [InlineData("find Customer A.oml")]
    [InlineData("memory list")]
    [InlineData("memory dream --prepare")]
    [InlineData("doc --search x")]
    [InlineData("context Orders")]
    public void GateOf_is_null_for_a_command_nothing_guards(string line) => Assert.Null(ProjectConfig.GateOf(line.Split(' ')));

    [Fact]
    public void GateOf_is_null_without_arguments() => Assert.Null(ProjectConfig.GateOf([]));

    [Fact]
    public void GateFolders_holds_each_folder_once_with_every_dir_value_in_either_form()
    {
        var folders = ProjectConfig.GateFolders(["pull", "--dir", "C:/a", "--dir=C:/b", "--dir", "\"C:/c\"", "--dir", "C:/A"]);
        Assert.Contains("C:/a", folders);
        Assert.Contains("C:/b", folders);
        Assert.Contains("\"C:/c\"", folders);
        Assert.Contains("C:/c", folders);
        Assert.DoesNotContain("C:/A", folders);   // the same folder as C:/a
    }
}

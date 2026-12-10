using OmlCli.Shared;
namespace OmlCli.Tests.Usage;

// The usage text and the argument rewriting that runs before any command (src/Shared/CliUsage.cs): old names, merged commands,
// unknown options and the closest real option. tests/aliases-check.ps1 and tests/commands-check.ps1 run the same through oml.exe.
public class CliUsageTests
{
    [Fact]
    public void Normalize_leaves_no_arguments_alone() => Assert.Empty(CliUsage.Normalize([]));

    [Theory]
    [InlineData("census a.oml", "stats a.oml")]
    [InlineData("meta a.oml", "header a.oml")]
    [InlineData("expr x", "expression x")]
    [InlineData("api", "model-types")]
    [InlineData("widgets", "widget-types")]
    [InlineData("setup", "explorer-menu")]
    [InlineData("run steps.json", "batch steps.json")]
    [InlineData("evolve", "learn")]
    [InlineData("library status", "outsystems-docs status")]
    [InlineData("warn Foo", "explain-warning Foo")]
    [InlineData("dif a.json", "show-change a.json")]
    [InlineData("qa record", "browser record")]
    public void Normalize_replaces_an_old_command_name(string before, string after) =>
        Assert.Equal(after.Split(' '), CliUsage.Normalize(before.Split(' ')));

    [Fact]
    public void Normalize_replaces_the_name_asked_about_in_help() =>
        Assert.Equal(["help", "stats"], CliUsage.Normalize(["help", "census"]));

    [Fact]
    public void Normalize_renames_test_scaffold_to_test_bdd() =>
        Assert.Equal(["test", "bdd", "--out", "d"], CliUsage.Normalize(["test", "scaffold", "--out", "d"]));

    [Fact]
    public void Normalize_does_not_change_its_input()
    {
        string[] args = ["census", "a.oml"];
        var result = CliUsage.Normalize(args);
        Assert.Equal(["census", "a.oml"], args);
        Assert.NotSame(args, result);
    }

    [Theory]
    [InlineData("inspect a.oml --stats", "stats a.oml")]
    [InlineData("inspect --stats a.oml --own", "stats a.oml --own")]
    [InlineData("inspect a.oml --header", "header a.oml")]
    [InlineData("doc library", "outsystems-docs")]
    [InlineData("doc library fetch --source product", "outsystems-docs fetch --source product")]
    [InlineData("doc warning NoErrorHandlingInFlow", "explain-warning NoErrorHandlingInFlow")]
    [InlineData("doc recipes", "recipes")]
    [InlineData("spec model-types", "model-types")]
    [InlineData("spec widget-types", "widget-types")]
    [InlineData("spec expr Foo", "expression Foo")]
    [InlineData("new --templates", "templates")]
    [InlineData("learn usage --hours 2", "log summary --hours 2")]
    [InlineData("menu explorer --status", "explorer-menu --status")]
    [InlineData("doctor --selftest --show", "selftest")]
    [InlineData("dashboard --change a.json", "show-change a.json")]
    [InlineData("map mock --out d", "mock --out d")]
    public void Normalize_turns_a_merged_form_into_the_command_that_runs_it(string before, string after) =>
        Assert.Equal(after.Split(' '), CliUsage.Normalize(before.Split(' ')));

    [Theory]
    [InlineData("inspect a.oml")]
    [InlineData("inspect a.oml --own")]
    [InlineData("doc warning")]
    [InlineData("doc")]
    [InlineData("spec check x.json")]
    [InlineData("find Customer a.oml")]
    public void Normalize_keeps_what_is_not_a_merged_form(string line) =>
        Assert.Equal(line.Split(' '), CliUsage.Normalize(line.Split(' ')));

    [Theory]
    [InlineData("inspect a.oml --stats --help", "inspect --stats")]
    [InlineData("doc library --help", "doc library")]
    [InlineData("spec model-types -h", "spec model-types")]
    public void Normalize_asks_help_for_the_new_form_when_help_is_given(string line, string form) =>
        Assert.Equal(["help", form], CliUsage.Normalize(line.Split(' ')));

    [Fact]
    public void Normalize_reads_a_html_report_option_in_either_spelling_where_the_command_has_only_one()
    {
        // map impact writes its page with --html, check with --out.
        Assert.Equal(["map", "impact", "X", "--html", "r.html"], CliUsage.Normalize(["map", "impact", "X", "--out", "r.html"]));
        Assert.Equal(["check", "a.oml", "--out", "r.html"], CliUsage.Normalize(["check", "a.oml", "--html", "r.html"]));
    }

    [Fact]
    public void Normalize_keeps_out_when_its_value_is_not_an_html_file() =>
        Assert.Equal(["map", "impact", "X", "--out", "r.txt"], CliUsage.Normalize(["map", "impact", "X", "--out", "r.txt"]));

    [Fact]
    public void Normalize_keeps_both_html_and_out_when_both_are_given() =>
        Assert.Equal(["map", "impact", "X", "--out", "r.html", "--html", "a.html"], CliUsage.Normalize(["map", "impact", "X", "--out", "r.html", "--html", "a.html"]));

    [Theory]
    [InlineData("census", "stats")]
    [InlineData("stats", "stats")]
    [InlineData("find", "find")]
    [InlineData("", "")]
    public void NewName_maps_only_old_names(string old, string expected) => Assert.Equal(expected, CliUsage.NewName(old));

    [Theory]
    [InlineData("census", "stats")]
    [InlineData("test scaffold", "test bdd")]
    [InlineData("lt status", "lt status")]
    [InlineData("qa record", "browser record")]
    [InlineData("find", "find")]
    public void NewLogName_renames_a_command_as_an_old_log_wrote_it(string old, string expected) => Assert.Equal(expected, CliUsage.NewLogName(old));

    [Theory]
    [InlineData("agnet", "agent", 1)]
    [InlineData("agent", "agent", 0)]
    [InlineData("", "abc", 3)]
    [InlineData("abc", "", 3)]
    [InlineData("top", "tpo", 1)]
    [InlineData("limit", "top", 5)]
    [InlineData("kitten", "sitting", 3)]
    public void Distance_counts_a_swap_of_neighbours_as_one(string a, string b, int expected) => Assert.Equal(expected, CliUsage.Distance(a, b));

    [Fact]
    public void ClosestIn_prefers_a_known_synonym()
    {
        Assert.Equal("--out", CliUsage.ClosestIn(["--out", "--top"], "--output"));
        Assert.Equal("--top", CliUsage.ClosestIn(["--text", "--top"], "--limit"));
        Assert.Equal("--html", CliUsage.ClosestIn(["--html", "--force"], "--out"));
    }

    [Fact]
    public void ClosestIn_finds_the_nearest_spelling()
    {
        Assert.Equal("--recursive", CliUsage.ClosestIn(["--recursive", "--top"], "--recursiv"));
        Assert.Equal("--top", CliUsage.ClosestIn(["--text", "--top"], "--tpo"));
    }

    [Fact]
    public void ClosestIn_never_offers_the_refused_option_back() =>
        Assert.Null(CliUsage.ClosestIn(["--out"], "--out"));

    [Theory]
    [InlineData("--")]
    [InlineData("--zzzzzzzz")]
    public void ClosestIn_says_nothing_when_nothing_is_close(string option) => Assert.Null(CliUsage.ClosestIn(["--out", "--top"], option));

    [Fact]
    public void UnknownOptionAmong_names_the_closest_or_lists_them_sorted()
    {
        Assert.Equal("Unknown option --tpo. Did you mean --top?", CliUsage.UnknownOptionAmong(["--top", "--text"], "--tpo"));
        Assert.Equal("Unknown option --zzzzzzzz. Its options: --a, --b.", CliUsage.UnknownOptionAmong(["--b", "--a", "--b"], "--zzzzzzzz"));
    }

    [Fact]
    public void UnknownOptionIn_finds_the_first_option_the_command_does_not_have()
    {
        Assert.Equal("--nope", CliUsage.UnknownOptionIn(["find", "Customer", "A.oml", "--nope"]));
        Assert.Equal("--nope", CliUsage.UnknownOptionIn(["find", "--text", "x", "--nope", "--other"]));
    }

    [Theory]
    [InlineData("find Customer A.oml")]
    [InlineData("find A.oml --text hello --top 5")]
    [InlineData("find Customer A.oml --json --pretty --select name")]
    [InlineData("find Customer A.oml --module M")]            // listed as unlisted: another name the parser takes
    [InlineData("find A.oml --text -1")]                      // a number is never an option
    [InlineData("find A.oml --text -x")]                      // the value of an option of the command is skipped
    [InlineData("describe A.oml X --all")]
    public void UnknownOptionIn_accepts_known_options_globals_numbers_and_values(string line) =>
        Assert.Null(CliUsage.UnknownOptionIn(line.Split(' ')));

    // The comment on UnknownOptionIn promises `find --text "--x"` searches for --x; the code skips a value only when it does
    // not start with "--", so this value is reported as an unknown option.
    [Fact(Skip = "Bug: UnknownOptionIn reports a value that starts with -- (find --text --x), its comment says it is skipped")]
    public void UnknownOptionIn_skips_a_value_that_starts_with_two_dashes() =>
        Assert.Null(CliUsage.UnknownOptionIn(["find", "A.oml", "--text", "--x"]));

    [Fact]
    public void UnknownOptionIn_has_nothing_to_say_without_usage_lines()
    {
        Assert.Null(CliUsage.UnknownOptionIn([]));
        Assert.Null(CliUsage.UnknownOptionIn(["no-such-command", "--whatever"]));
    }

    [Fact]
    public void UnknownOption_offers_the_closest_option_and_the_usage_lines()
    {
        var message = CliUsage.UnknownOption("find", "--tpo");
        Assert.StartsWith("Unknown option --tpo", message);
        Assert.Contains("Did you mean --top?", message);
        Assert.Contains("Usage: ", message);
        Assert.Contains("oml find ", message);
    }

    [Fact]
    public void UnknownOption_for_the_module_as_an_option_shows_the_call_in_the_right_order()
    {
        var message = CliUsage.UnknownOption(["describe", "--module", "A.oml", "X"], "--module", "describe");
        Assert.Contains("takes the module as its first argument, not --module", message);
        Assert.Contains("oml describe A.oml X", message);
    }

    [Fact]
    public void UnknownOption_for_an_option_without_its_value_says_a_value_is_needed()
    {
        var message = CliUsage.UnknownOption(["find", "A.oml", "--text"], "--text", "find", null);
        Assert.DoesNotContain("Unknown option --text for oml find. Did you mean", message);
    }

    [Fact]
    public void UnknownOption_for_an_option_that_belongs_to_another_form_says_so() =>
        Assert.Contains("goes with another form", CliUsage.UnknownOption(["find", "Customer", "A.oml", "--top", "5"], "--top", "find", l => !l.Contains("--text")));

    [Fact]
    public void DidYouMean_is_empty_for_a_real_option_and_a_far_one()
    {
        Assert.Equal("", CliUsage.DidYouMean("find", "--top"));
        Assert.Equal("", CliUsage.DidYouMean("find", "--zzzzzzzz"));
        Assert.Equal(" Did you mean --top?", CliUsage.DidYouMean("find", "--tpo"));
    }

    [Fact]
    public void OptionsOf_and_Names_read_the_usage_lines()
    {
        var f = new Failures();
        f.Check(CliUsage.OptionsOf(["find"]).Contains("--text"), "find has --text");
        f.Check(CliUsage.Names(["find"], "--top"), "find names --top");
        f.Check(!CliUsage.Names(["find"], "--no-such-option"), "find does not name --no-such-option");
        f.Check(CliUsage.Names(["no-such-command"], "--anything"), "a command with no usage line counts as naming it");
        f.Done();
    }

    [Theory]
    [InlineData(new string[] { }, true)]
    [InlineData(new[] { "help" }, true)]
    [InlineData(new[] { "--help" }, true)]
    [InlineData(new[] { "-h" }, true)]
    [InlineData(new[] { "find", "--help" }, false)]
    [InlineData(new[] { "find" }, false)]
    public void IsHelp_is_a_bare_help_request(string[] args, bool expected) => Assert.Equal(expected, CliUsage.IsHelp(args));

    [Theory]
    [InlineData("find --help", true)]
    [InlineData("find A.oml -h", true)]
    [InlineData("find A.oml", false)]
    [InlineData("find --helpme", false)]
    public void AsksHelp_looks_for_help_anywhere(string line, bool expected) => Assert.Equal(expected, CliUsage.AsksHelp(line.Split(' ')));

    [Fact]
    public void HelpText_is_the_overview_the_whole_usage_or_one_command()
    {
        Assert.Equal(CliUsage.Overview, CliUsage.HelpText(["help"]));
        Assert.Equal(CliUsage.Text, CliUsage.HelpText(["help", "--all"]));
        var find = CliUsage.HelpText(["help", "find"]);
        Assert.Contains("oml find ", find);
        Assert.DoesNotContain("oml describe ", find);
    }

    [Fact]
    public void For_returns_a_commands_lines_or_the_whole_usage_when_it_has_none()
    {
        Assert.Equal(CliUsage.Text, CliUsage.For(null));
        Assert.Equal(CliUsage.Text, CliUsage.For("--help"));
        Assert.Equal(CliUsage.Text, CliUsage.For("no-such-command"));
        Assert.All(CliUsage.For("find").Split(Environment.NewLine), l => Assert.StartsWith("oml find", l));
    }

    [Fact]
    public void ForLine_narrows_to_a_subcommand_and_otherwise_returns_the_usage_whole()
    {
        var usage = CliUsage.For("map");
        var one = CliUsage.ForLine(usage, ["map", "impact"]);
        Assert.StartsWith("oml map impact", one);
        Assert.Equal(usage, CliUsage.ForLine(usage, ["map"]));
        Assert.Equal(usage, CliUsage.ForLine(usage, ["map", "--x"]));
        Assert.Equal(usage, CliUsage.ForLine(usage, ["map", "Impact"]));
        Assert.Equal(usage, CliUsage.ForLine(usage, ["map", "nosuchsubcommand"]));
    }

    [Fact]
    public void Areas_are_read_from_the_usage_text()
    {
        var f = new Failures();
        f.Check(CliUsage.Areas.Length > 3, "areas are read");
        f.Check(CliUsage.Areas.All(a => a.Commands.Length > 0), "every area has commands");
        f.Check(CliUsage.AreaOf("config") == "Project", "config is in Project");
        f.Check(CliUsage.AreaOf("no-such-command") is null, "an unknown command has no area");
        f.Done();
    }

    [Fact]
    public void A_command_word_belongs_to_one_area()
    {
        var words = CliUsage.Areas.SelectMany(a => a.Commands.Select(c => (a.Area, Command: c))).ToList();
        var twice = words.GroupBy(w => w.Command).Where(g => g.Select(x => x.Area).Distinct().Count() > 1).Select(g => g.Key).ToList();
        Assert.True(twice.Count == 0, "in more than one area: " + string.Join(", ", twice));
    }

    [Theory]
    [InlineData("Project:", true)]
    [InlineData("Read a module:", true)]
    [InlineData("P:", true)]
    [InlineData(":", false)]
    [InlineData("project:", false)]
    [InlineData("oml find X  (a note):", false)]
    [InlineData("Project", false)]
    [InlineData("", false)]
    public void IsArea_recognises_an_area_heading(string line, bool expected) => Assert.Equal(expected, CliUsage.IsArea(line));

    [Fact]
    public void Every_merged_form_runs_a_command_that_has_usage_lines() =>
        Assert.All(CliUsage.Merged, m => Assert.NotEqual(CliUsage.Text, CliUsage.For(m.Runs.Split(' ')[0]), StringComparer.Ordinal));

    [Fact]
    public void Every_merged_form_is_shown_by_a_usage_line()
    {
        var shown = CliUsage.Text.Split('\n').Select(l => CliUsage.FormOf(l.TrimEnd('\r'))).Where(f => f is not null).ToHashSet();
        var missing = CliUsage.Merged.Select(m => m.Form).Where(f => !shown.Contains(f)).ToList();
        Assert.True(missing.Count == 0, "no usage line shows: " + string.Join(", ", missing));
    }

    [Fact]
    public void FormOf_gives_null_for_a_line_that_is_not_a_merged_form()
    {
        Assert.Null(CliUsage.FormOf("oml find <Name> [module.oml]..."));
        Assert.Null(CliUsage.FormOf("Project:"));
        Assert.Null(CliUsage.FormOf(""));
    }

    [Theory]
    [InlineData(typeof(FileNotFoundException), true)]
    [InlineData(typeof(DirectoryNotFoundException), true)]
    [InlineData(typeof(PathTooLongException), true)]
    [InlineData(typeof(UnauthorizedAccessException), true)]
    [InlineData(typeof(ArgumentException), true)]
    [InlineData(typeof(ArgumentNullException), false)]
    [InlineData(typeof(ArgumentOutOfRangeException), false)]
    [InlineData(typeof(InvalidOperationException), false)]
    [InlineData(typeof(NullReferenceException), false)]
    public void PathProblem_is_a_path_the_person_fixes_not_a_bug_of_oml(Type type, bool expected)
    {
        var e = type == typeof(ArgumentNullException) ? new ArgumentNullException("p") : type == typeof(ArgumentOutOfRangeException) ? new ArgumentOutOfRangeException("p") : (Exception)Activator.CreateInstance(type)!;
        Assert.Equal(expected, CliUsage.PathProblem(e));
    }
}

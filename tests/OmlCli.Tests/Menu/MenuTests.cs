using System.Text.RegularExpressions;
using OmlCli.Cli;
using OmlCli.Menu;
using OmlCli.Project;

namespace OmlCli.Tests.Menu;

// The menu without a terminal: scripted keys, an in-memory writer, a temp folder. The scripted keys stand for a person at
// the menu, so every test sets ProjectConfig.PersonInSelfTest; that static is why the class is in the ProcessState collection.
[Collection(ProcessStateCollection.Name)]
public sealed class MenuTests : IDisposable
{
    static readonly Regex Ansi = new("\x1b\\[[0-9;?]*[A-Za-z]");

    readonly string tmp = Path.Combine(Path.GetTempPath(), "oml-menu-test-" + Guid.NewGuid().ToString("N")[..8]);

    public MenuTests()
    {
        Directory.CreateDirectory(tmp);
        ProjectConfig.PersonInSelfTest = true;
    }

    public void Dispose()
    {
        ProjectConfig.PersonInSelfTest = false;
        try { Directory.Delete(tmp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static (Screen Screen, StringWriter Text, ScriptedKeys Keys) Make(string script, bool cursor = true)
    {
        var text = new StringWriter();
        var keys = new ScriptedKeys(script);
        return (new Screen(text, keys, cursor, () => (100, 30)), text, keys);
    }

    static Item[] Rows(params string[] labels) => labels.Select(l => new Item(l, l + " row")).ToArray();

    [Fact]
    public void Every_task_builds_a_command_of_the_table_or_the_usage_text_with_options_of_that_commands_usage_lines_only()
    {
        var f = new Failures();
        f.Try("tasks", () =>
        {
            var names = CommandTable.All.Select(c => c.Name).Concat(MenuModel.Commands().Select(c => c.Name)).ToHashSet();
            foreach (var (group, task) in MenuModel.AllTasks())
                foreach (var args in new[] { task.Before, task.Build(MenuModel.Sample(task)) }.Where(a => a is not null))
                {
                    var line = MenuModel.Line(args!);
                    f.Check(names.Contains(args![0]), $"{task.Title}: {args[0]} is not a command ({line})");
                    var usage = string.Join("\n", MenuModel.UsageLines().Where(l => l == "oml " + args[0] || l.StartsWith("oml " + args[0] + " ")));
                    foreach (var option in args.Where(a => a.StartsWith("--")))
                        f.Check(usage.Contains(option), $"{task.Title}: {option} is not in the usage of {args[0]} ({line})");
                    f.Check(MenuModel.Refusal(args) is null, $"{task.Title}: asks for a yes, so it must not be in the menu ({line})");
                }
            f.Check(MenuModel.Groups.SelectMany(g => g.Tasks).All(t => t.Needs is null || MenuModel.Offered(t) == MenuModel.UsageLines().Any(l => l.StartsWith("oml " + t.Needs))), "Needs follows the usage text");
            f.Check(MenuModel.Words("describe \"a b.oml\" X") is ["describe", "a b.oml", "X"], "Words keeps quoted parts together");
            f.Check(MenuModel.Refusal(["install", "a.oml", "b.oml"]) is not null && MenuModel.Refusal(["describe", "a.oml", "X"]) is null, "Refusal");
        });
        f.Done();
    }

    [Fact]
    public void Filtering_finds_a_task_by_a_word_of_its_description_and_all_words_of_a_query_have_to_match()
    {
        var f = new Failures();
        f.Try("filter", () =>
        {
            foreach (var (_, task) in MenuModel.AllTasks())
            {
                var word = task.About.Split(' ', ',', '.', '(', ')', ':').OrderByDescending(w => w.Length).First();
                f.Check(MenuModel.Search(word).Any(x => x.Task == task), $"search '{word}' does not find '{task.Title}'");
            }
            f.Check(MenuModel.Search("favicon").Any(x => x.Task.Title == "Make an ICO"), "search favicon finds Make an ICO");
            f.Check(MenuModel.Search("favicon zzzz").Count == 0, "all words must match");
            var (s, text, keys) = Make("t:ico Enter");
            var shown = s.Pick("T", Rows("Make an ICO", "Check it", "Other"), new PickState(), "hint", deep: q => MenuModel.Search(q).Select(x => new Item(x.Task.Title, "", x.Task)).ToList());
            f.Check(shown?.Item.Label == "Make an ICO", "typing ico then Enter picks the ICO task");
        });
        f.Done();
    }

    [Fact]
    public void Keys_move_choose_go_back_and_quit_and_the_main_loop_runs_a_task()
    {
        var f = new Failures();
        f.Try("keys", () =>
        {
            var items = Rows("one", "two", "three");
            f.Check(Make("j j Enter").Screen.Pick("T", items, new PickState(), "h")?.Item.Label == "three", "j j Enter picks the third row");
            f.Check(Make("Down Down Up Enter").Screen.Pick("T", items, new PickState(), "h")?.Item.Label == "two", "Down Down Up Enter picks the second row");
            f.Check(Make("Esc").Screen.Pick("T", items, new PickState(), "h") is null, "Esc goes back");
            f.Check(Make("Left").Screen.Pick("T", items, new PickState(), "h") is null, "Left goes back");
            f.Check(Make("t:thr Esc Esc").Screen.Pick("T", items, new PickState(), "h") is null, "Esc clears a filter first, then goes back");
            var quit = false;
            try { Make("q").Screen.Pick("T", items, new PickState(), "h"); } catch (QuitMenu) { quit = true; }
            f.Check(quit, "q quits");
            quit = false;
            try { Make("CtrlC").Screen.Pick("T", items, new PickState(), "h"); } catch (QuitMenu) { quit = true; }
            f.Check(quit, "Ctrl+C quits");
            f.Check(Make("/ q Enter").Screen.Pick("T", Rows("quiet", "loud"), new PickState(), "h")?.Item.Label == "quiet", "/ then q filters instead of quitting");
            f.Check(Make("2 Enter", cursor: false).Screen.Pick("T", items, new PickState(), "h")?.Item.Label == "two", "plain mode: Type a number");
            var line = Make("t:abcd Left Left Back t:X Home Del Enter").Screen.ReadLine("> ", "");
            f.Check(line == "Xcd", $"line editing gave '{line}', want Xcd");
            f.Check(Make("t:abc Esc").Screen.ReadLine("> ") is null, "Esc cancels a line");

            // The main loop: Enter (Start), Enter (Check my setup), Enter (run it), a key, Esc back, q.
            var calls = new List<string>();
            var (s, text, keys) = Make("Enter Enter Enter Enter Esc q");
            MenuApp.Loop(s, a => { calls.Add(string.Join(' ', a)); return 0; }, tmp);
            f.Check(calls.SequenceEqual(["doctor --text"]), "the main loop ran: " + string.Join("; ", calls));
            f.Check(keys.Left == 0, "the main loop used every key");
            f.Check(Ansi.Replace(text.ToString(), "").Contains("oml doctor --text"), "the command line is shown before it runs");
            var (s2, _, keys2) = Make("Enter Esc Esc");
            MenuApp.Loop(s2, a => 0, tmp);
            f.Check(keys2.Left == 0, "Esc leaves the group and then the menu");
        });
        f.Done();
    }

    [Fact]
    public void The_settings_editor_toggles_cycles_ticks_prompts_and_refuses_and_the_file_reads_back_with_no_problems()
    {
        var f = new Failures();
        f.Try("settings", () =>
        {
            var empty = Path.Combine(tmp, "empty");
            Directory.CreateDirectory(empty);
            var (c0, _, _) = Make("Enter Esc");
            MenuApp.Settings(c0, empty);
            f.Check(File.Exists(ProjectConfig.PathIn(empty)), "the editor creates the profile when it is missing");

            var root = Path.Combine(tmp, "project");
            Directory.CreateDirectory(root);
            ProjectConfig.Save(root, new ProjectConfig.Values());
            var shown = "";
            void Edit(string script)
            {
                var (s, text, keys) = Make(script);
                MenuApp.Settings(s, root);
                shown = Ansi.Replace(text.ToString(), "");
                f.Check(keys.Left == 0, $"settings script '{script}' left {keys.Left} keys");
            }
            f.Check(ProjectConfig.Load(root).On("testing.uiPreview"), "testing.uiPreview starts on");
            Edit("t:testing.uiPreview Enter Esc Esc");
            f.Check(!ProjectConfig.Load(root).On("testing.uiPreview"), "Enter toggles a boolean off");
            f.Check(shown.Contains("Saved: testing.uiPreview = off"), "the screen says it saved");
            Edit("t:testing.uiPreview Enter Esc Esc");
            f.Check(ProjectConfig.Load(root).On("testing.uiPreview"), "Enter toggles it back on");
            Edit("t:testing.browser Enter Esc Esc");
            f.Check(ProjectConfig.Load(root).Get("testing.browser") == "agent", "Enter cycles a choice");
            Edit("t:testing.browser Enter Esc Esc");
            f.Check(ProjectConfig.Load(root).Get("testing.browser") == "off", "a choice goes on to its last value");
            Edit("t:testing.browser Enter Esc Esc");
            f.Check(ProjectConfig.Load(root).Get("testing.browser") == "oml", "a choice wraps around");
            Edit("t:hooks.omlWrites Enter Esc Esc");
            f.Check(shown.Contains("locked") && ProjectConfig.Load(root).On("hooks.omlWrites"), "a locked setting is refused");
            Edit("t:autoApprove.install Enter Esc Esc");
            f.Check(ProjectConfig.Load(root).On("autoApprove.install") && ProjectConfig.Profile(ProjectConfig.Load(root)).Any(l => l.StartsWith("Change modules in place")),
                "autoApprove.install turns on and the profile says to change modules in place");
            Edit("t:ui.targets Enter Space Enter Esc Esc");
            f.Check(ProjectConfig.Load(root).Get("ui.targets") == "tablet,phone", "a tick-list changes a list setting: " + ProjectConfig.Load(root).Get("ui.targets"));
            Edit("t:ui.themes Enter Space Space Enter Esc Esc");
            f.Check(ProjectConfig.Load(root).Get("ui.themes") == "light,dark", "a tick-list left as it was");
            Edit("t:dev.example Enter t:https://dev.example.com Enter Esc Esc");
            f.Check(ProjectConfig.Load(root).Get("testing.devUrl").StartsWith("https://dev.example.com"), "a text prompt saves an address: " + shown[^Math.Min(shown.Length, 300)..]);
            Edit("t:outsystems.odcMcpServer Enter t:http://example.com Enter Esc Esc");
            f.Check(shown.Contains("https") && ProjectConfig.Load(root).Get("outsystems.odcMcpServer") == "", "a bad address is refused with the reason");
            var back = ProjectConfig.Load(root);
            f.Check(back.Error is null && back.Problems.Count == 0, "the saved file reads back with no problems: " + string.Join("; ", back.Problems));
        });
        f.Done();
    }

    [Fact]
    public void The_older_config_file_is_read_a_replaced_key_is_named_and_the_next_save_writes_the_new_name_only()
    {
        var f = new Failures();
        f.Try("legacy", () =>
        {
            var legacy = Path.Combine(tmp, "legacy");
            Directory.CreateDirectory(Path.Combine(legacy, ".oml"));
            File.WriteAllText(Path.Combine(legacy, ".oml", ProjectConfig.LegacyFileName), """{ "checks": { "qa": false }, "ask": { "install": true } }""");
            var old = ProjectConfig.Load(legacy);
            f.Check(old.Get("testing.browser") == "off" && old.Problems.Any(p => p.Contains("autoApprove.install")), "the older config.json is read and ask.install points to autoApprove: " + string.Join("; ", old.Problems));
            ProjectConfig.Save(legacy, old);
            f.Check(File.Exists(ProjectConfig.PathIn(legacy)) && !File.Exists(Path.Combine(legacy, ".oml", ProjectConfig.LegacyFileName)) && ProjectConfig.Load(legacy).Get("testing.browser") == "off",
                "a save writes oml-config.json with the old values and removes config.json");
        });
        f.Done();
    }

    [Fact]
    public void The_file_picker_lists_files_of_this_folder_and_modules_newest_first_and_folders()
    {
        var f = new Failures();
        f.Try("picker", () =>
        {
            var work = Path.Combine(tmp, "work");
            Directory.CreateDirectory(Path.Combine(work, "modules"));
            File.WriteAllText(Path.Combine(work, "a.oml"), "");
            File.WriteAllText(Path.Combine(work, "notes.txt"), "");
            File.WriteAllText(Path.Combine(work, "modules", "b.oml"), "");
            File.SetLastWriteTime(Path.Combine(work, "a.oml"), DateTime.Now.AddDays(-2));
            var files = MenuModel.Files(work, [".oml"]).Select(x => x.Path).ToArray();
            f.Check(files.Length == 2 && files[0] == Path.Combine("modules", "b.oml") && files[1] == "a.oml", "files, newest first: " + string.Join(", ", files));
            f.Check(MenuModel.Folders(work).Select(x => x.Path).SequenceEqual(["modules"]), "folders");
            var (s, _, _) = Make("Enter");
            f.Check(MenuApp.PickPath(s, "Which?", [".oml"], false, work) == Path.Combine("modules", "b.oml"), "Enter picks the newest file");
            var typed = Path.Combine(work, "a.oml");
            var (s2, _, _) = Make("Down Down Enter t:" + typed + " Enter");
            f.Check(MenuApp.PickPath(s2, "Which?", [".oml"], false, work) == typed, "Type a path... takes a path");
        });
        f.Done();
    }
}

using System.Text.Json.Nodes;
using OmlCli.Core.Models;
using OmlCli.Core.StudioLink;
using OmlCli.Shared;
using OmlCli.Shared.Studio;

namespace OmlCli.Tests.Core;

// The decisions behind oml studio close and oml publish, on fake data: no Service Studio window or call.
public class StudioDecisionsTests
{
    static StudioTabs.Tab T(int i, string? label) => new(1, i, label);

    [Fact]
    public void Tab_labels_are_parsed()
    {
        Assert.True(StudioTabs.ParseLabel("* MCP_Core (OUIAI)") == ("MCP_Core", "OUIAI", true), "label with mark and application");
        Assert.True(StudioTabs.ParseLabel("OUI") == ("OUI", null, false), "plain label");
    }

    [Fact]
    public void Pick_chooses_one_tab_or_refuses()
    {
        var tabs = new[] { T(0, "OUI"), T(1, "OUIAI"), T(2, "MCP_API (OUIAI)"), T(3, "* MCP_Core"), T(4, null) };
        Assert.True(StudioTabs.Pick(tabs, "OUIAI").tab?.Index == 1, "exact label, not the longer name");
        Assert.True(StudioTabs.Pick(tabs, "MCP_API").tab?.Index == 2, "label with application");
        Assert.True(StudioTabs.Pick(tabs, "MCP_Core").refusal?.Contains("unsaved") == true, "an unsaved tab is refused");
        Assert.True(StudioTabs.Pick(tabs, "MCP_Core").refusal?.Contains("tab 3 \"* MCP_Core\"") == true, "an unsaved tab is named by index and label");
        Assert.True(StudioTabs.Pick(tabs, "OU").tab is null, "a near match is no match");
        Assert.True(StudioTabs.Pick([T(0, "OUI"), T(1, "OUI")], "OUI").refusal is not null, "two tabs with the label are refused");
        Assert.True(StudioTabs.Pick([T(0, "OUI"), T(5, "OUI")], "OUI").refusal is { } twin && twin.Contains("tab 0 \"OUI\"") && twin.Contains("tab 5 \"OUI\""), "two tabs with the label are named");
    }

    [Fact]
    public void CheckAfter_reports_what_closed()
    {
        Assert.True(StudioTabs.CheckAfter("A", ["A", "B"], ["B"]) is null, "the module closed");
        Assert.True(StudioTabs.CheckAfter("A", ["A", "B"], ["A", "B"])?.Contains("still open") == true, "the module stayed open");
        Assert.True(StudioTabs.CheckAfter("A", ["A", "B"], [])?.Contains('B') == true, "another module closed");
    }

    [Fact]
    public void Scan_results_and_missing_windows()
    {
        var scan = JsonNode.Parse("""{"windows":[{"window":9,"tabs":[{"index":0,"label":"OUI"},{"index":1,"label":null}]}]}""");
        Assert.True(StudioTabs.Read(scan) is [{ Window: 9, Label: "OUI" }, { Index: 1, Label: null }], "scan result");
        // Service Studio with a window and no module tab: an empty list, not an error; no process or no window: an error naming which.
        var empty = JsonNode.Parse("""{"windows":[],"studioWindows":1}""");
        Assert.True(StudioTabs.Read(empty).Count == 0 && StudioTabs.Windows(empty) == 1 && StudioTabs.NoWindow(1, StudioTabs.Windows(empty), 0) is null, "a window with no tab is an empty list");
        Assert.True(StudioTabs.Windows(scan) == 1 && StudioTabs.Windows(null) == 0, "windows of an older scan without the count");
        Assert.True(StudioTabs.NoWindow(0, 0, 0) is { } notRunning && notRunning.Contains("not running") && notRunning.Contains("`oml studio start`") && !notRunning.Contains("ask the user"), "no Service Studio process: the command, no ask");
        Assert.True(StudioTabs.NoWindow(2, 0, 0) is { } noWindow && noWindow.Contains("no Service Studio window was found") && noWindow.Contains("2 ServiceStudio processes"), "running, no window");
        Assert.True(StudioTabs.NoTabNext.Contains("oml studio open"), "no tab: the next step opens a module");
    }

    [Fact]
    public void Refusal_texts_name_the_next_step()
    {
        Assert.True(Model.ProtectedModuleMessage.Contains("oml inspect <your module.oml> --only references"), "protected module: the references command");
        var refusal = StudioLaunch.FileRefusalText("X.oml", null, null);
        Assert.True(refusal.Contains("oml mcp's gated tool") && refusal.Contains("in their own terminal"), "publish from an agent shell: the refusal names the gated tool and the person's own terminal");
    }

    // The permit's creation answer keeps `created` the time, as the show answer has it, and adds new: true.
    [Fact]
    public void Permit_creation_answer_keeps_created_a_time()
    {
        var shownPermit = StudioLaunch.DescribePermit(new StudioLaunch.Permit("h.example.com", DateTime.UtcNow.AddHours(1), DateTime.UtcNow, "u", "m"));
        var madePermit = StudioLaunch.Created(shownPermit);
        Assert.True(madePermit["new"]?.GetValue<bool>() == true && madePermit["created"]?.GetValueKind() == System.Text.Json.JsonValueKind.String && madePermit["createdLocal"] is not null, "permit creation: created is a time, new is true");
    }

    // An empty list the documented answer names is kept; other empty lists and nulls are still left out.
    [Fact]
    public void Kept_empty_list_survives_serialization()
    {
        var keptAnswer = JsonOutput.Serialize(new JsonObject { ["tabs"] = JsonOutput.Keep(new JsonArray()), ["windows"] = 1, ["other"] = new JsonArray(), ["gone"] = null });
        Assert.True(keptAnswer == """{"tabs":[],"windows":1}""", $"studio tabs with no tab keeps tabs: [] ({keptAnswer})");
    }

    // The version-0 note is said only when the publish did not succeed; with 'concurrent publication' only what is new.
    [Fact]
    public void Version_zero_note_is_said_only_after_a_failed_publish()
    {
        const string zeroNote = "Module 'M' has version 0 in Service Studio. ...";
        Assert.True(StudioGuards.VersionZeroAfter("M", zeroNote, published: true, concurrent: false) is null, "a publish that succeeded has no version-0 warning");
        Assert.True(StudioGuards.VersionZeroAfter("M", zeroNote, published: true, concurrent: true) is null, "published, whatever the text says");
        Assert.True(StudioGuards.VersionZeroAfter("M", zeroNote, published: false, concurrent: false) == zeroNote, "a failed publish keeps the note");
        Assert.True(StudioGuards.VersionZeroAfter("M", zeroNote, published: false, concurrent: true) is { } fits && fits.Contains("showed version 0 for 'M'") && !fits.Contains("concurrent"), "concurrent: only the version 0 is new");
        Assert.True(StudioGuards.VersionZeroAfter("M", null, published: false, concurrent: true) is null, "no version 0, no note");
    }

    // What a publish leaves for oml studio: the module and when; the newest time is what oml studio drops its kept lists
    // before. Gone after a day; a time ahead of the clock counts as now for a minute, further ahead it is ignored and dropped.
    [Fact]
    public void Publish_record_keeps_the_newest_recent_time()
    {
        var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var record = StudioPublishRecord.With(new JsonObject { ["Old"] = now.AddDays(-2).ToString("o"), ["Bad"] = "x", ["Ahead"] = now.AddHours(1).ToString("o") }, "B", now.AddSeconds(-400));
        record = StudioPublishRecord.With(record, "A", now.AddSeconds(-100));
        Assert.True(record["Old"] is null && record["Ahead"] is null && record["A"] is not null && record["B"] is not null, "the record drops entries older than a day or far ahead of the clock");
        Assert.True(StudioPublishRecord.Newest(record, now) == now.AddSeconds(-100), "the newest publish");
        Assert.True(StudioPublishRecord.Newest(null, now) is null && StudioPublishRecord.Newest(new JsonObject { ["Bad"] = "x" }, now) is null, "no record, no time");
        Assert.True(StudioPublishRecord.Newest(new JsonObject { ["A"] = now.AddSeconds(30).ToString("o") }, now) == now, "a time a little ahead counts as now");
        Assert.True(StudioPublishRecord.Newest(new JsonObject { ["A"] = now.AddHours(2).ToString("o"), ["B"] = now.AddSeconds(-50).ToString("o") }, now) == now.AddSeconds(-50), "a time far ahead is ignored (it never expired)");
        Assert.True(StudioPublishRecord.Newest(new JsonObject { ["A"] = now.AddDays(-2).ToString("o") }, now) is null, "a publish a day old is not read");
    }

    [Fact]
    public void StaleBase_refuses_only_a_file_known_to_be_older()
    {
        Assert.True(StudioPush.StaleBase("M", "own", ["own", "pub", "old"], "f", ["pub", "old"]) is null, "the file holds the last saved version");
        Assert.True(StudioPush.StaleBase("M", "own", ["own", "pub", "old"], "f", ["old"])?.Contains("concurrent publication") == true, "an older file is refused");
        Assert.True(StudioPush.StaleBase("M", "own", ["own"], "f", ["old"]) is null, "only the session's own save: unknown");
        Assert.True(StudioPush.StaleBase("M", "own", ["own", "pub"], "f", []) is null, "a file without history: unknown");
        Assert.True(StudioPush.StaleBase("M", "own", ["own", "pub"], "pub", ["x"]) is null, "the file is the last saved version");
    }

    [Fact]
    public void A_session_save_that_is_the_file_itself_is_no_open_copy()
    {
        var file = Path.Combine(Path.GetTempPath(), "oml-cli", "M.oml");
        Assert.True(StudioPush.IsTheFile(file, file), "the same path");
        Assert.True(StudioPush.IsTheFile(file.ToUpperInvariant(), file), "the same path in another case");
        Assert.True(!StudioPush.IsTheFile(Path.Combine(Path.GetTempPath(), "oml-cli", "other", "M.oml"), file), "another folder");
    }

    [Fact]
    public void Concurrent_publication_after_a_publish_names_the_pull_and_apply_again()
    {
        var text = StudioGuards.ConcurrentAfterPublish("Mod");
        Assert.True(text.Contains("oml studio pull Mod --out", StringComparison.Ordinal), "the pull command");
        Assert.True(text.Contains("apply the spec", StringComparison.Ordinal) && text.Contains("publish the new file", StringComparison.Ordinal), "apply again, then publish");
        Assert.True(!text.Contains("concurrent publication", StringComparison.OrdinalIgnoreCase), "the phrase stays once in the warning");
    }

    [Fact]
    public void ReplaceWithBackup_keeps_the_old_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "oml-cli", "writeback-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var (target, copy) = (Path.Combine(dir, "m.oml"), Path.Combine(dir, "c.oml"));
            File.WriteAllText(target, "old"); File.WriteAllText(copy, "new");
            var backup = StudioPush.ReplaceWithBackup(target, copy);
            Assert.True(File.ReadAllText(target) == "new" && File.ReadAllText(backup) == "old" && backup.EndsWith(".bak", StringComparison.Ordinal), "write back with a backup");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Publish_answers_name_consumers_and_concurrent_publication()
    {
        var outdated = JsonNode.Parse("""{"messages":["Outdated Consumer: 'OUIAI' uses an older version of 'OUI'"],"details":[{"message":"Outdated Consumer","extraInfo":"MCP_API;key"}]}""");
        Assert.True(StudioGuards.OutdatedConsumers(outdated, "OUI") is ["MCP_API", "OUIAI"], "consumers from the publish result");
        Assert.True(StudioGuards.OutdatedConsumers(JsonNode.Parse("""{"messages":["Published"]}"""), "OUI").Count == 0, "no consumers named");
        Assert.True(StudioGuards.ConcurrentPublication(JsonNode.Parse("""{"messages":["A concurrent publication was detected"]}""")), "concurrent publication answer");
    }

    [Fact]
    public void Mac_helpers_parse_lsappinfo_bridge_tabs_and_command_lines()
    {
        Assert.Equal("com.outsystems.servicestudio", StudioTabs.ParseMacFrontBundleId("\"CFBundleIdentifier\"=\"com.outsystems.servicestudio\""));
        Assert.Equal("com.openai.codex", StudioTabs.ParseMacFrontBundleId("    bundleID=\"com.openai.codex\""));
        Assert.Null(StudioTabs.ParseMacFrontBundleId("no bundle here"));

        var status = JsonNode.Parse("""
            {
              "Tabs": [
                { "Module": "OrderCore", "Application": "Sales", "Unsaved": true, "Label": "* OrderCore (Sales)" },
                { "Module": "Billing", "Unsaved": false }
              ],
              "Windows": [
                { "Title": "Service Studio", "Visible": true, "Dialog": false },
                { "Title": "Message", "Visible": true, "Dialog": true }
              ]
            }
            """);
        var parsed = StudioTabs.ReadBridgeStatus(status);
        Assert.NotNull(parsed);
        Assert.Equal(1, parsed!.Value.windows);
        Assert.Equal(2, parsed.Value.tabs.Count);
        Assert.Equal(("* OrderCore (Sales)", "OrderCore", "Sales", true), (parsed.Value.tabs[0].label, parsed.Value.tabs[0].module, parsed.Value.tabs[0].app, parsed.Value.tabs[0].unsaved));
        Assert.Equal(("Billing", "Billing", null, false), (parsed.Value.tabs[1].label, parsed.Value.tabs[1].module, parsed.Value.tabs[1].app, parsed.Value.tabs[1].unsaved));

        var tokens = StudioLaunch.SplitCommandLine("\"/Applications/Service Studio.app/Contents/MacOS/ServiceStudio\" \"/tmp/my module.oml\" --flag");
        Assert.Equal(["/Applications/Service Studio.app/Contents/MacOS/ServiceStudio", "/tmp/my module.oml", "--flag"], tokens);
    }
}

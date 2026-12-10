using System.Text.Json.Nodes;

namespace OmlCli;

// The decisions behind oml studio close and oml publish, on fake data: no Service Studio window or call.
static class StudioUiSelfTest
{
    public static void Run(List<string> failures)
    {
        void Check(bool ok, string what) { if (!ok) failures.Add("studio decisions: " + what); }
        var parsed = StudioTabs.ParseLabel("* MCP_Core (OUIAI)");
        Check(parsed == ("MCP_Core", "OUIAI", true), "label with mark and application");
        Check(StudioTabs.ParseLabel("OUI") == ("OUI", null, false), "plain label");
        StudioTabs.Tab T(int i, string? label) => new(1, i, label);
        var tabs = new[] { T(0, "OUI"), T(1, "OUIAI"), T(2, "MCP_API (OUIAI)"), T(3, "* MCP_Core"), T(4, null) };
        Check(StudioTabs.Pick(tabs, "OUIAI").tab?.Index == 1, "exact label, not the longer name");
        Check(StudioTabs.Pick(tabs, "MCP_API").tab?.Index == 2, "label with application");
        Check(StudioTabs.Pick(tabs, "MCP_Core").refusal?.Contains("unsaved") == true, "an unsaved tab is refused");
        Check(StudioTabs.Pick(tabs, "MCP_Core").refusal?.Contains("tab 3 \"* MCP_Core\"") == true, "an unsaved tab is named by index and label");
        Check(StudioTabs.Pick(tabs, "OU").tab is null, "a near match is no match");
        Check(StudioTabs.Pick([T(0, "OUI"), T(1, "OUI")], "OUI").refusal is not null, "two tabs with the label are refused");
        Check(StudioTabs.Pick([T(0, "OUI"), T(5, "OUI")], "OUI").refusal is { } twin && twin.Contains("tab 0 \"OUI\"") && twin.Contains("tab 5 \"OUI\""), "two tabs with the label are named");
        Check(StudioTabs.CheckAfter("A", ["A", "B"], ["B"]) is null, "the module closed");
        Check(StudioTabs.CheckAfter("A", ["A", "B"], ["A", "B"])?.Contains("still open") == true, "the module stayed open");
        Check(StudioTabs.CheckAfter("A", ["A", "B"], [])?.Contains('B') == true, "another module closed");
        var scan = JsonNode.Parse("""{"windows":[{"window":9,"tabs":[{"index":0,"label":"OUI"},{"index":1,"label":null}]}]}""");
        Check(StudioTabs.Read(scan) is [{ Window: 9, Label: "OUI" }, { Index: 1, Label: null }], "scan result");
        // Service Studio with a window and no module tab: an empty list, not an error; no process or no window: an error naming which.
        var empty = JsonNode.Parse("""{"windows":[],"studioWindows":1}""");
        Check(StudioTabs.Read(empty).Count == 0 && StudioTabs.Windows(empty) == 1 && StudioTabs.NoWindow(1, StudioTabs.Windows(empty), 0) is null, "a window with no tab is an empty list");
        Check(StudioTabs.Windows(scan) == 1 && StudioTabs.Windows(null) == 0, "windows of an older scan without the count");
        Check(StudioTabs.NoWindow(0, 0, 0) is { } notRunning && notRunning.Contains("not running") && notRunning.Contains("`oml studio start`") && !notRunning.Contains("ask the user"), "no Service Studio process: the command, no ask");
        Check(Model.ProtectedModuleMessage.Contains("oml inspect <your module.oml> --only references"), "protected module: the references command");
        var refusal = StudioLaunch.FileRefusalText("X.oml", null, null);
        Check(refusal.Contains("oml mcp's gated tool") && refusal.Contains("in their own terminal"), "publish from an agent shell: the refusal names the gated tool and the person's own terminal");
        Check(StudioTabs.NoWindow(2, 0, 0) is { } noWindow && noWindow.Contains("no Service Studio window was found") && noWindow.Contains("2 ServiceStudio processes"), "running, no window");
        Check(StudioTabs.NoTabNext.Contains("oml studio open"), "no tab: the next step opens a module");
        // The permit's creation answer keeps `created` the time, as the show answer has it, and adds new: true.
        var shownPermit = StudioLaunch.DescribePermit(new StudioLaunch.Permit("h.example.com", DateTime.UtcNow.AddHours(1), DateTime.UtcNow, "u", "m"));
        var madePermit = StudioLaunch.Created(shownPermit);
        Check(madePermit["new"]?.GetValue<bool>() == true && madePermit["created"]?.GetValueKind() == System.Text.Json.JsonValueKind.String && madePermit["createdLocal"] is not null, "permit creation: created is a time, new is true");
        // An empty list the documented answer names is kept; other empty lists and nulls are still left out.
        var keptAnswer = JsonOutput.Serialize(new JsonObject { ["tabs"] = JsonOutput.Keep(new JsonArray()), ["windows"] = 1, ["other"] = new JsonArray(), ["gone"] = null });
        Check(keptAnswer == """{"tabs":[],"windows":1}""", $"studio tabs with no tab keeps tabs: [] ({keptAnswer})");

        // The version-0 note is said only when the publish did not succeed; with 'concurrent publication' only what is new.
        const string zeroNote = "Module 'M' has version 0 in Service Studio. ...";
        Check(StudioGuards.VersionZeroAfter("M", zeroNote, published: true, concurrent: false) is null, "a publish that succeeded has no version-0 warning");
        Check(StudioGuards.VersionZeroAfter("M", zeroNote, published: true, concurrent: true) is null, "published, whatever the text says");
        Check(StudioGuards.VersionZeroAfter("M", zeroNote, published: false, concurrent: false) == zeroNote, "a failed publish keeps the note");
        Check(StudioGuards.VersionZeroAfter("M", zeroNote, published: false, concurrent: true) is { } fits && fits.Contains("showed version 0 for 'M'") && !fits.Contains("concurrent"), "concurrent: only the version 0 is new");
        Check(StudioGuards.VersionZeroAfter("M", null, published: false, concurrent: true) is null, "no version 0, no note");

        // What a publish leaves for oml studio: the module and when; the newest time is what oml studio drops its kept lists
        // before. Gone after a day; a time ahead of the clock counts as now for a minute, further ahead it is ignored and dropped.
        var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var record = StudioPublishRecord.With(new JsonObject { ["Old"] = now.AddDays(-2).ToString("o"), ["Bad"] = "x", ["Ahead"] = now.AddHours(1).ToString("o") }, "B", now.AddSeconds(-400));
        record = StudioPublishRecord.With(record, "A", now.AddSeconds(-100));
        Check(record["Old"] is null && record["Ahead"] is null && record["A"] is not null && record["B"] is not null, "the record drops entries older than a day or far ahead of the clock");
        Check(StudioPublishRecord.Newest(record, now) == now.AddSeconds(-100), "the newest publish");
        Check(StudioPublishRecord.Newest(null, now) is null && StudioPublishRecord.Newest(new JsonObject { ["Bad"] = "x" }, now) is null, "no record, no time");
        Check(StudioPublishRecord.Newest(new JsonObject { ["A"] = now.AddSeconds(30).ToString("o") }, now) == now, "a time a little ahead counts as now");
        Check(StudioPublishRecord.Newest(new JsonObject { ["A"] = now.AddHours(2).ToString("o"), ["B"] = now.AddSeconds(-50).ToString("o") }, now) == now.AddSeconds(-50), "a time far ahead is ignored (it never expired)");
        Check(StudioPublishRecord.Newest(new JsonObject { ["A"] = now.AddDays(-2).ToString("o") }, now) is null, "a publish a day old is not read");

        Check(StudioPush.StaleBase("M", "own", ["own", "pub", "old"], "f", ["pub", "old"]) is null, "the file holds the last saved version");
        Check(StudioPush.StaleBase("M", "own", ["own", "pub", "old"], "f", ["old"])?.Contains("concurrent publication") == true, "an older file is refused");
        Check(StudioPush.StaleBase("M", "own", ["own"], "f", ["old"]) is null, "only the session's own save: unknown");
        Check(StudioPush.StaleBase("M", "own", ["own", "pub"], "f", []) is null, "a file without history: unknown");
        Check(StudioPush.StaleBase("M", "own", ["own", "pub"], "pub", ["x"]) is null, "the file is the last saved version");

        var dir = Path.Combine(Path.GetTempPath(), "oml-cli", "writeback-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var (target, copy) = (Path.Combine(dir, "m.oml"), Path.Combine(dir, "c.oml"));
            File.WriteAllText(target, "old"); File.WriteAllText(copy, "new");
            var backup = StudioPush.ReplaceWithBackup(target, copy);
            Check(File.ReadAllText(target) == "new" && File.ReadAllText(backup) == "old" && backup.EndsWith(".bak", StringComparison.Ordinal), "write back with a backup");
        }
        finally { Directory.Delete(dir, recursive: true); }

        var outdated = JsonNode.Parse("""{"messages":["Outdated Consumer: 'OUIAI' uses an older version of 'OUI'"],"details":[{"message":"Outdated Consumer","extraInfo":"MCP_API;key"}]}""");
        Check(StudioGuards.OutdatedConsumers(outdated, "OUI") is ["MCP_API", "OUIAI"], "consumers from the publish result");
        Check(StudioGuards.OutdatedConsumers(JsonNode.Parse("""{"messages":["Published"]}"""), "OUI").Count == 0, "no consumers named");
        Check(StudioGuards.ConcurrentPublication(JsonNode.Parse("""{"messages":["A concurrent publication was detected"]}""")), "concurrent publication answer");
    }
}

using System.Text.Json.Nodes;
using OmlCli.Shared;
using OmlCli.Studio;

namespace OmlCli.Tests.Studio;

// How a watch run takes one module's review or check, with a fake Core (StudioBridge.CoreRunner) instead of Service Studio's
// model. A review that could not read a part or had a rule fail keeps that in the module's row, the report warnings, report.md
// and next (it used to say "Nothing new to fix."); a module Service Studio's model refuses (one OutSystems protects) is skipped
// with a note, not counted as a failure; a Core that throws is that module's error, never the end of the run (it ended the run
// with exit 4), and neither it nor references not read leave next at "Nothing new to fix". Also server check's Core capture,
// which runs inside the same guard. CoreRunner and UsageLog.CrashType are statics, so the class is in the ProcessState collection.
[Collection(ProcessStateCollection.Name)]
public sealed class StudioWatchTests : IDisposable
{
    readonly Func<string[], int> saved = StudioBridge.CoreRunner;
    readonly string folder = Path.Combine(Path.GetTempPath(), "oml-watch-test-" + Guid.NewGuid().ToString("N")[..8]);

    public StudioWatchTests() => Directory.CreateDirectory(folder);

    public void Dispose()
    {
        StudioBridge.CoreRunner = saved;
        try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void A_review_with_an_unreadable_part_a_failed_rule_and_nothing_new_keeps_both_in_row_warnings_and_report()
    {
        var f = new Failures();
        StudioBridge.CoreRunner = _ =>
        {
            Console.WriteLine(new JsonObject
            {
                ["summary"] = new JsonObject { ["risks"] = 0, ["newFindings"] = 0 },
                ["newFindings"] = new JsonArray(),
                ["risks"] = new JsonArray(),
                ["warnings"] = new JsonArray("1 part of the modules could not be read; it is not compared. It is listed in \"unreadable\"."),
                ["skipped"] = new JsonArray("Rule R9 failed on the after module: boom"),
                ["unreadable"] = new JsonArray(new JsonObject { ["part"] = "MainFlow/Main/Choice property SourceEntity", ["reason"] = "InvalidCastException: no" }),
            }.ToJsonString());
            return 0;
        };
        var fails = 0;
        var found = new JsonArray();
        var entry = new JsonObject { ["module"] = "Trad", ["application"] = "Apps", ["change"] = "changed" };
        StudioBridge.ReviewModule(entry, Path.Combine(folder, "a.oml"), Path.Combine(folder, "b.oml"), folder, "Trad", found, ref fails);
        f.Check(fails == 0 && entry["review"] is not null, $"review: no failure and a review file: {entry.ToJsonString()}");
        f.Check((entry["unreadable"] as JsonArray)?.Count == 1, $"review: the unreadable part is kept in the row: {entry.ToJsonString()}");
        f.Check((entry["warnings"] as JsonArray)?.Count == 2, $"review: its warning and the failed rule are kept in the row: {entry.ToJsonString()}");
        var warnings = new JsonArray();
        StudioBridge.TakeCoverage(entry, true, warnings);
        f.Check(warnings.Count == 2 && warnings.All(w => w!.GetValue<string>().StartsWith("Trad (Apps), oml review: ")), $"review: report warnings: {warnings.ToJsonString()}");
        var changed = new JsonArray(entry.DeepClone());
        var (modules, notRead, parts, line) = StudioBridge.Coverage(changed);
        f.Check(modules == 1 && notRead == 0 && parts == 1 && line.Contains("Not everything was compared") && line.Contains("1 part not read"), $"review: coverage: {modules} {notRead} {parts} {line}");
        var md = StudioBridge.WatchMarkdown(new JsonObject { ["run"] = new JsonObject { ["environment"] = "e" }, ["changed"] = changed, ["warnings"] = warnings.DeepClone() });
        f.Check(md.Contains("Part not read (not compared): part: MainFlow/Main/Choice property SourceEntity") && md.Contains("Not covered: Rule R9 failed") && md.Contains("## Warnings"), $"review: report.md: {md}");
        f.Done();
    }

    [Fact]
    public void A_module_the_model_refuses_is_skipped_with_a_note_the_download_named_and_no_failure()
    {
        var f = new Failures();
        StudioBridge.CoreRunner = _ => throw new InvalidOperationException("Load is not allowed for this module.");
        var fails = 0;
        var found = new JsonArray();
        var entry = new JsonObject { ["module"] = "Sample_Customer_CS", ["application"] = "OutSystems Sample Data", ["change"] = "new" };
        StudioBridge.ReviewModule(entry, null, Path.Combine(folder, "Sample_Customer_CS.oml"), folder, "Sample_Customer_CS", found, ref fails);
        f.Check(fails == 0 && entry["error"] is null && entry["notRead"]?.GetValue<string>() is { } note && note.Contains("Sample_Customer_CS.oml") && note.Contains("Service Studio"), $"refused: notRead, no failure: {entry.ToJsonString()}");
        var warnings = new JsonArray();
        StudioBridge.TakeCoverage(entry, false, warnings);
        f.Check(warnings.Count == 1 && warnings[0]!.GetValue<string>().StartsWith("Sample_Customer_CS (OutSystems Sample Data) was not checked and its references were not read: "), $"refused: report warning: {warnings.ToJsonString()}");
        var (modules, notRead, _, line) = StudioBridge.Coverage(new JsonArray(entry.DeepClone()));
        f.Check(modules == 1 && notRead == 1 && line.Contains("cannot read at all"), $"refused: coverage: {line}");
        f.Done();
    }

    // A Core that crashes on a module: that module's error (counted), the run goes on, the usage log does not call the
    // run a crash, and next never says "Nothing new to fix" (it did: Coverage counted only notRead, warnings, unreadable).
    [Fact]
    public void A_Core_that_crashes_on_a_module_is_that_modules_error_and_next_never_says_nothing_new_to_fix()
    {
        var f = new Failures();
        StudioBridge.CoreRunner = _ => throw new NullReferenceException("a bug");
        var fails = 0;
        var found = new JsonArray();
        var savedCrash = UsageLog.CrashType;
        try
        {
            UsageLog.CrashType = null;
            var entry = new JsonObject { ["module"] = "X", ["change"] = "changed" };
            try { StudioBridge.ReviewModule(entry, Path.Combine(folder, "a.oml"), Path.Combine(folder, "b.oml"), folder, "X", found, ref fails); }
            catch (Exception e) { f.Add($"crash: the exception left ReviewModule: {e.Message}"); }
            f.Check(fails == 1 && entry["error"]?.GetValue<string>() == "a bug" && entry["notRead"] is null, $"crash: the module's error: {entry.ToJsonString()}");
            f.Check(UsageLog.CrashType is null, $"crash: a module's crash marks the watch run as a crash in the usage log ({UsageLog.CrashType})");
            var (modules, _, _, line) = StudioBridge.Coverage(new JsonArray(entry.DeepClone()));
            var next = StudioBridge.NothingNewLine(line, folder);
            f.Check(modules == 1 && line.Contains("review or check failed") && !next.Contains("Nothing new to fix"), $"crash: coverage and next: {modules} {next}");
        }
        finally { UsageLog.CrashType = savedCrash; }
        f.Done();
    }

    [Fact]
    public void References_not_read_and_a_module_list_cut_short_are_not_everything_compared()
    {
        var f = new Failures();
        var refs = new JsonObject { ["module"] = "Y", ["change"] = "changed", ["referencesNotRead"] = "oml inspect could not read the references of this module." };
        var (modules, _, _, line) = StudioBridge.Coverage(new JsonArray(refs));
        f.Check(modules == 1 && line.Contains("references oml inspect could not read") && !StudioBridge.NothingNewLine(line, folder).Contains("Nothing new to fix"), $"references not read: {modules} {line}");
        var clean = new JsonObject { ["module"] = "Z", ["change"] = "changed", ["newFindings"] = 0 };
        (modules, _, _, line) = StudioBridge.Coverage(new JsonArray(clean.DeepClone()));
        f.Check(modules == 0 && line.Length == 0 && StudioBridge.NothingNewLine(line, folder).StartsWith("Nothing new to fix"), $"all compared: {modules} {line}");
        (modules, _, _, line) = StudioBridge.Coverage(new JsonArray(clean.DeepClone()), referencesSkipped: true);
        f.Check(line.Contains("broken references were not checked") && !StudioBridge.NothingNewLine(line, folder).Contains("Nothing new to fix"), $"module list incomplete: {line}");
        f.Done();
    }

    // A module that changed but failed to download is not reviewed: next never says "Nothing new to fix" next to a clean
    // one, nor "No module changed" when it is the only one (both did; pull.failed only reached the exit code).
    [Fact]
    public void A_module_that_changed_but_failed_to_download_is_not_reviewed_and_next_says_so()
    {
        var f = new Failures();
        var refs = new JsonObject { ["module"] = "Y", ["change"] = "changed", ["referencesNotRead"] = "oml inspect could not read the references of this module." };
        var clean = new JsonObject { ["module"] = "Z", ["change"] = "changed", ["newFindings"] = 0 };
        var (_, _, _, line) = StudioBridge.Coverage(new JsonArray(clean.DeepClone()), failedToDownload: 1);
        var next = StudioBridge.WatchNext(false, 1, 0, 1, line, "", folder, folder);
        f.Check(line.Contains("1 module that changed could not be downloaded, so it was not reviewed (see pull.failed") && !next.Contains("Nothing new to fix")
            && next.StartsWith("Nothing new found in what was compared, but not everything was."), $"failed download next to a clean module: {next}");
        (_, _, _, line) = StudioBridge.Coverage(new JsonArray(), failedToDownload: 2);
        next = StudioBridge.WatchNext(false, 0, 0, 2, line, "", folder, folder);
        f.Check(next.StartsWith("No module was reviewed: 2 modules that changed could not be downloaded, so they were not reviewed") && !next.Contains("No module changed"), $"only failed downloads: {next}");
        (_, _, _, line) = StudioBridge.Coverage(new JsonArray(refs.DeepClone()), failedToDownload: 1);
        f.Check(line.Contains("references oml inspect could not read") && line.Contains("see warnings; 1 module that changed could not be downloaded"), $"failed download with another gap: {line}");
        f.Check(StudioBridge.WatchNext(false, 0, 0, 0, "", "", folder, folder).StartsWith("No module changed since the last run")
            && StudioBridge.WatchNext(false, 1, 0, 0, StudioBridge.Coverage(new JsonArray(clean.DeepClone())).Line, "", folder, folder).StartsWith("Nothing new to fix"), "nothing failed: next as before");
        f.Done();
    }
}

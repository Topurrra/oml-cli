using System.Text.Json.Nodes;

namespace OmlCli;

// oml watch-test (hidden, tests/watch-check.ps1): how a run takes one module's review or check, with a fake Core (CoreRunner)
// instead of Service Studio's model. A review that could not read a part or had a rule fail keeps that in the module's row, the
// report warnings, report.md and next (it used to say "Nothing new to fix."); a module Service Studio's model refuses (one
// OutSystems protects) is skipped with a note, not counted as a failure; a Core that throws is that module's error, never the
// end of the run (it ended the run with exit 4).
static partial class StudioBridge
{
    internal static string WatchSelfTest()
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        var saved = CoreRunner;
        var folder = Path.Combine(Path.GetTempPath(), "oml-watch-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        try
        {
            // 1. A review with an unreadable part, a rule that failed and nothing new.
            CoreRunner = _ =>
            {
                Console.WriteLine(new JsonObject
                {
                    ["summary"] = new JsonObject { ["risks"] = 0, ["newFindings"] = 0 },
                    ["newFindings"] = new JsonArray(), ["risks"] = new JsonArray(),
                    ["warnings"] = new JsonArray("1 part of the modules could not be read; it is not compared. It is listed in \"unreadable\"."),
                    ["skipped"] = new JsonArray("Rule R9 failed on the after module: boom"),
                    ["unreadable"] = new JsonArray(new JsonObject { ["part"] = "MainFlow/Main/Choice property SourceEntity", ["reason"] = "InvalidCastException: no" }),
                }.ToJsonString());
                return 0;
            };
            var fails = 0;
            var found = new JsonArray();
            var entry = new JsonObject { ["module"] = "Trad", ["application"] = "Apps", ["change"] = "changed" };
            ReviewModule(entry, Path.Combine(folder, "a.oml"), Path.Combine(folder, "b.oml"), folder, "Trad", found, ref fails);
            Expect(fails == 0 && entry["review"] is not null, $"review: no failure and a review file: {entry.ToJsonString()}");
            Expect((entry["unreadable"] as JsonArray)?.Count == 1, $"review: the unreadable part is kept in the row: {entry.ToJsonString()}");
            Expect((entry["warnings"] as JsonArray)?.Count == 2, $"review: its warning and the failed rule are kept in the row: {entry.ToJsonString()}");
            var warnings = new JsonArray();
            TakeCoverage(entry, true, warnings);
            Expect(warnings.Count == 2 && warnings.All(w => w!.GetValue<string>().StartsWith("Trad (Apps), oml review: ")), $"review: report warnings: {warnings.ToJsonString()}");
            var changed = new JsonArray(entry.DeepClone());
            var (modules, notRead, parts, line) = Coverage(changed);
            Expect(modules == 1 && notRead == 0 && parts == 1 && line.Contains("Not everything was compared") && line.Contains("1 part not read"), $"review: coverage: {modules} {notRead} {parts} {line}");
            var md = WatchMarkdown(new JsonObject { ["run"] = new JsonObject { ["environment"] = "e" }, ["changed"] = changed, ["warnings"] = warnings.DeepClone() });
            Expect(md.Contains("Part not read (not compared): part: MainFlow/Main/Choice property SourceEntity") && md.Contains("Not covered: Rule R9 failed") && md.Contains("## Warnings"), $"review: report.md: {md}");

            // 2. A module Service Studio's model refuses: skipped with a note, the download named, no failure.
            CoreRunner = _ => throw new InvalidOperationException("Load is not allowed for this module.");
            fails = 0;
            entry = new JsonObject { ["module"] = "Sample_Customer_CS", ["application"] = "OutSystems Sample Data", ["change"] = "new" };
            ReviewModule(entry, null, Path.Combine(folder, "Sample_Customer_CS.oml"), folder, "Sample_Customer_CS", found, ref fails);
            Expect(fails == 0 && entry["error"] is null && entry["notRead"]?.GetValue<string>() is { } note && note.Contains("Sample_Customer_CS.oml") && note.Contains("Service Studio"), $"refused: notRead, no failure: {entry.ToJsonString()}");
            warnings = new JsonArray();
            TakeCoverage(entry, false, warnings);
            Expect(warnings.Count == 1 && warnings[0]!.GetValue<string>().StartsWith("Sample_Customer_CS (OutSystems Sample Data) was not checked and its references were not read: "), $"refused: report warning: {warnings.ToJsonString()}");
            (modules, notRead, _, line) = Coverage(new JsonArray(entry.DeepClone()));
            Expect(modules == 1 && notRead == 1 && line.Contains("cannot read at all"), $"refused: coverage: {line}");

            // 3. A Core that crashes on a module: that module's error (counted), the run goes on.
            CoreRunner = _ => throw new NullReferenceException("a bug");
            fails = 0;
            entry = new JsonObject { ["module"] = "X", ["change"] = "changed" };
            try { ReviewModule(entry, Path.Combine(folder, "a.oml"), Path.Combine(folder, "b.oml"), folder, "X", found, ref fails); }
            catch (Exception e) { failures.Add($"crash: the exception left ReviewModule: {e.Message}"); }
            Expect(fails == 1 && entry["error"]?.GetValue<string>() == "a bug" && entry["notRead"] is null, $"crash: the module's error: {entry.ToJsonString()}");
            UsageLog.CrashType = null;   // the crash above was this test's own
        }
        finally
        {
            CoreRunner = saved;
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return failures.Count == 0 ? "ok" : string.Join(Environment.NewLine, failures);
    }
}

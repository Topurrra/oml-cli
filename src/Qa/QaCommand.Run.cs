using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Qa.Cache;
using OmlCli.Qa.Engines;
using OmlCli.Qa.Report;
using OmlCli.Qa.Runner;
using OmlCli.Shared.Terminal;

namespace OmlCli.Qa;

// `oml browser run`: reads a script, runs its steps (with retries) and writes the report.
static partial class QaCommand
{
    // What one `run` needs, read once from the script and the switches; each attempt reads it, none changes it.
    sealed record RunPlan(string File, Settings O, JsonElement Root, JsonElement Steps, Uri? BaseUrl, int Width,
        int Height, int Timeout, string OutDir, bool KeepGoing, int Retries, string TraceMode, string? Junit,
        (IQaEngine Engine, string? Note)? Shared, QaHandoff? Person, Stopwatch Clock);

    static RunPlan ReadPlan(string file, Settings o, (IQaEngine Engine, string? Note)? shared, QaHandoff? person)
    {
        var root = ReadQaFile(file);
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("steps", out var steps)
            || steps.ValueKind != JsonValueKind.Array)
            throw new QaUsage($"{file}: give {{\"baseUrl\": \"https://<env>/<App>/\", \"steps\": [...]}}.");
        var baseText = o.Get("--base-url") ?? (root.TryGetProperty("baseUrl", out var b) ? b.GetString() : null);
        Uri? baseUrl = null;
        if (baseText is not null
            && !Uri.TryCreate(baseText.EndsWith('/') ? baseText : baseText + "/", UriKind.Absolute, out baseUrl))
            throw new QaUsage($"baseUrl {baseText} is not an absolute URL.");
        var viewport = root.TryGetProperty("viewport", out var vp) ? vp : default;
        var width = o.Int("--width", viewport.ValueKind == JsonValueKind.Object && vp.TryGetProperty("width", out var w)
            ? w.GetInt32() : 1366);
        var height =
            o.Int("--height", viewport.ValueKind == JsonValueKind.Object && vp.TryGetProperty("height", out var h)
                ? h.GetInt32() : 900);
        var timeout = o.Int("--timeout", root.TryGetProperty("timeout", out var t) ? t.GetInt32() : 15_000);
        var outDir = o.Get("--out")
            ?? Path.Combine(Path.GetTempPath(), "oml-browser",
                DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        var keepGoing = o.Has("--continue");
        var retries = o.Get("--retries") is { } rt ? int.TryParse(rt, CultureInfo.InvariantCulture, out var rn)
            && rn is >= 0 and <= 10 ? rn : throw new QaUsage("--retries takes a number from 0 to 10.") : 0;
        var traceMode = o.Get("--trace") ?? "retain-on-failure";
        if (traceMode is not ("on" or "off" or "retain-on-failure"))
            throw new QaUsage("--trace takes on, off or retain-on-failure (the default).");
        var junit = o.Get("--junit") is { } jf ? Path.GetFullPath(jf) : null;
        if (junit is not null && Directory.Exists(junit))
            throw new QaUsage($"--junit: {junit} is a folder; give a file name such as junit.xml.");
        return new RunPlan(file, o, root, steps, baseUrl, width, height, timeout, outDir, keepGoing, retries, traceMode,
            junit, shared, person, Stopwatch.StartNew());
    }

    static async Task<(int, JsonObject)> RunFile(string file, Settings o, (IQaEngine Engine, string? Note)? shared,
        QaHandoff? person)
    {
        var plan = ReadPlan(file, o, shared, person);
        var retries = plan.Retries;
        var earlier = new List<QaJunit.Earlier>();
        Attempted done;
        for (var attempt = 1; ; attempt++)
        {
            done = await RunAttempt(plan, attempt);
            // A failed step is run again from the start, in a fresh page. A script that stops for an agent (3), a
            // strict-cache miss (5) and a usage error (thrown) are not failures of the app: not retried.
            if (done.Code != 1 || attempt > retries) break;
            earlier.Add(new QaJunit.Earlier(attempt, done.Results));
        }
        return await Finish(plan, done, earlier);
    }

    static async Task<(int, JsonObject)> Finish(RunPlan plan, Attempted done, List<QaJunit.Earlier> earlier)
    {
        var (file, o, outDir, junit) = (plan.File, plan.O, plan.OutDir, plan.Junit);
        var final = done.Report;
        var flaky = done.Code == 0 && earlier.Count > 0;
        if (plan.Retries > 0)
        {
            final["attempts"] = earlier.Count + 1;
            if (flaky) final["flaky"] = true;
            if (earlier.Count > 0)
                final["earlierAttempts"] =
                new JsonArray(
                    [.. earlier.Select(e =>
                        (JsonNode)new JsonObject { ["attempt"] = e.Attempt, ["failed"] = FirstFailure(e.Steps) })]);
        }
        final["ms"] = plan.Clock.ElapsedMilliseconds;
        // trace.md: with --trace on, or when a step failed (or passed only on a retry): next to --out, else in
        // <project>/.oml/browser-runs/<time>.
        if (done.Trace is { } kept
            && (plan.TraceMode == "on" || plan.TraceMode == "retain-on-failure"
                && (done.Code == 1 || done.Code == QaCache.StrictExit || flaky)))
        {
            var folder = o.Has("--out") ? outDir
                : Path.Combine(QaCache.RootFor(file), ".oml", "browser-runs",
                    DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
            var outcome = flaky ? "flaky: failed, then passed on a retry" : done.Code == 0 ? "passed" : "failed";
            final["trace"] =
                kept.Write(folder,
                    kept.Render(outcome, earlier.Count + 1, earlier.Count + 1,
                        earlier.Select(e => $"attempt {e.Attempt} failed: {FirstFailure(e.Steps)}").ToList(), done.Mode,
                        done.Secrets));
        }
        if (junit is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(junit)!);
            await File.WriteAllTextAsync(junit,
                QaJunit.Build(file, done.Results, plan.Clock.ElapsedMilliseconds, earlier, flaky, done.Secrets));
            final["junit"] = junit;
        }
        if (o.Has("--out"))
        {
            Directory.CreateDirectory(outDir);
            var written = Path.Combine(outDir, "browser-report.json");
            await File.WriteAllTextAsync(written, final.ToJsonString(JsonOutput.EscapedIndented));
            final["report"] = Path.GetFullPath(written);
        }
        return (done.Code, Prune(final));
    }

    static async Task<Attempted> RunAttempt(RunPlan plan, int attempt)
    {
        var (file, o) = (plan.File, plan.O);
        var (browser, engineNote) = plan.Shared ?? await Engine(o, plan.Width, plan.Height);
        try
        {
            if (attempt > 1 && plan.Shared is not null) await browser.Navigate("about:blank");
            var save = o.Get("--save") is { } s ? Path.GetFullPath(s) : null;
            if (save is not null
                && (File.Exists(save)
                    || string.Equals(save, Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase)))
                throw new QaUsage($"--save: {save} exists. Save to a new file; the file you ran stays as it is.");
            // Agent steps ({"act": ...}): their recordings live in the script's project (QaCache).
            QaCache.Awaiting = null;
            var cache = new QaCache.Context(file, plan.BaseUrl, o.Has("--strict-cache"));
            var trace = plan.TraceMode == "off" ? null : new QaTrace(Path.GetFullPath(file), plan.BaseUrl);
            var runner =
                new QaRunner(browser, plan.BaseUrl, plan.Timeout, plan.OutDir, capture: save is not null,
                    shots: QaShot.From(o), person: plan.Person ?? QaHandoff.FromConsole(), cache: cache,
                snapshots: new QaSnapshots(Path.GetFullPath(file), Path.GetFullPath(plan.OutDir),
                    o.Has("--update-snapshots"), o.Has("--strict-cache")))
                { Trace = trace };
            var run = await RunSteps(runner, plan.Steps, plan.KeepGoing);
            var report = new JsonObject
            {
                ["ok"] = run.Failed == 0,
                ["passed"] = run.Passed,
                ["failed"] = run.Failed,
                ["skipped"] = run.N - run.Passed - run.Failed,
                ["ms"] = plan.Clock.ElapsedMilliseconds,
                ["baseUrl"] = plan.BaseUrl?.AbsoluteUri,
                ["engine"] = browser.Mode,
                ["engineNote"] = engineNote,
                ["session"] = plan.Shared is null ? null : true,
                ["agent"] = run.Agent?.DeepClone(),
                ["cacheNotes"] = run.CacheNotes,
                ["steps"] = run.Results,
            };
            if (save is not null)
            {
                if (run.Failed > 0) report["saved"] = "Nothing saved: a step failed. Fix it and run again with --save.";
                else
                {
                    await File.WriteAllTextAsync(save,
                        Saved(plan.Root, plan.Steps, run.Results, browser.Mode, plan.BaseUrl));
                    report["saved"] = save;
                    report["replay"] = $"oml browser run {save}";
                }
            }
            return new Attempted(run.Agent is not null ? run.AgentStrict ? QaCache.StrictExit : QaCache.AgentExit
                : run.Failed == 0 ? 0 : 1, report, run.Results, trace, runner.Secrets, browser.Mode);
        }
        finally { if (plan.Shared is null) browser.Dispose(); }
    }

    sealed record StepsRun(JsonArray Results, int Passed, int Failed, int N, JsonObject? Agent, bool AgentStrict,
        JsonArray CacheNotes);

    static async Task<StepsRun> RunSteps(QaRunner runner, JsonElement steps, bool keepGoing)
    {
        var results = new JsonArray();
        int passed = 0, failed = 0, n = 0;
        JsonObject? agent = null;
        var agentStrict = false;
        var cacheNotes = new JsonArray();
        QaUnique.NewRun();
        foreach (var step in QaUnique.Expand(steps).EnumerateArray())
        {
            n++;
            if ((failed > 0 && !keepGoing) || agent is not null)
            {
                results.Add(new JsonObject { ["n"] = n, ["skipped"] = true });
                continue;
            }
            var r = await runner.Step(n, step);
            results.Add(r);
            if (r["agent"] is JsonObject need)
            {
                agent = need;
                agentStrict = r["strict"] is not null;
                failed++;
                continue;
            }
            if (r["ok"]!.GetValue<bool>())
            {
                passed++;
                // A new recording is saved when the next exact check after it passes (the agent step's own expect, or a
                // later one).
                if (runner.Pending is { } p)
                {
                    if (step.ValueKind == JsonValueKind.Object && step.TryGetProperty("expect", out _))
                        r["cache"] = "saved " + await runner.SavePending();
                    else if (n > p.Step) p.Moved = true;
                }
            }
            else
            {
                failed++;
                if (runner.Pending is { } p)
                {
                    cacheNotes.Add(
                        $"The new recording of step {p.Step} was not saved: step {n} failed before a check passed.");
                    runner.Pending = null;
                }
            }
        }
        if (runner.Pending is { } left)
            cacheNotes.Add(
                $"The new recording of step {left.Step} was not saved: no check after it passed. Add an expect to the agent step or a step after it; a recording is saved only when a check proves the step worked.");
        // Soft checks that failed: the steps went on, and the list ends with one failure that names them all.
        if (runner.SoftFailures.Count > 0)
        {
            n++; failed++;
            var count = runner.SoftFailures.Count;
            results.Add(new JsonObject
            {
                ["n"] = n,
                ["do"] = "soft checks",
                ["ok"] = false,
                ["ms"] = 0,
                ["error"] = $"{count} soft check{(count == 1 ? "" : "s")} failed:\n"
                    + string.Join("\n", runner.SoftFailures.Select((m, i) => $"{i + 1}. {m}")),
            });
        }
        return new StepsRun(results, passed, failed, n, agent, agentStrict, cacheNotes);
    }

    // One run of a script's steps (an attempt, with --retries): its exit code, report, step results, trace and the
    // secrets it typed.
    sealed record Attempted(int Code, JsonObject Report, JsonArray Results, QaTrace? Trace, List<string> Secrets,
        string Mode);

    static string FirstFailure(JsonArray steps) =>
        steps.OfType<JsonObject>().FirstOrDefault(s => s["ok"]?.GetValue<bool>() == false) is { } s
            ? $"step {s["n"]} ({s["do"]}): {s["error"]?.GetValue<string>()?.Split('\n')[0]}" : "no failed step";
}

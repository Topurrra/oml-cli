using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Shared.Terminal;

namespace OmlCli.Qa;

// `oml browser` (formerly `oml browser`, still accepted): the agent's browser and computer use for a running OutSystems
// web app, in a browser of its own (see IQaEngine). browser page <url> what is on the screen, compactly: actions,
// inputs, tables, messages, layout, calls, errors, a11y;
//                              --snapshot <file.json> also saves a record of it for browser diff
//   browser run <script>       run a browser script: open, click, fill, select, press, wait, screenshot, expect
//   browser record <url>       open a window, record what a person does in it, write a browser script
//   browser look <url> <el>    one element: widget path, box, computed values, the winning CSS rules (BrowserTools)
//   browser sweep <url>        the page at each supported width: overflow and its cause, layout, widgets per width
// browser try <url> --css .. a preview of planned UI injected into the running page (golden rule 1); nothing is saved
// browser diff <a> <b|url> what changed between two snapshots, as text browser start | stop keep one browser open
// between runs (QaSession): no cold start, logins stay;
//                              --attach: a new tab in the user's own Chrome (CdpEngine.Attach)
//   browser raw <Method> [..]  any DevTools method on the session's page (CdpEngine.RawRefusal says what is refused)
static class QaCommand
{
    public static int Run(string[] args)
    {
        try
        {
            if (args.Length == 0) throw new QaUsage(CliUsage.For("browser"));
            switch (args[0])
            {
                case "start": return QaSession.Start(Options(args[1..]));
                case "accounts" when args.Length == 1: return TestAccounts.List();
                case "stop": return QaSession.Stop();
                case "serve" when args.Length >= 2: return QaSession.Serve(args[1], Options(args[2..]));
                case "record" when args.Length >= 2:
                    return QaRecorder.Run(args[1], Options(args[2..])).GetAwaiter()
                    .GetResult();
                // Agent steps: the recording cache, the recorder snippet for the agent's own browser, one action in the
                // session.
                case "cache": return QaCache.Command(args[1..]);
                case "recorder": return QaCache.Recorder(args[1..]);
                case "do" when args.Length >= 2:
                    if (QaSession.Forward(args) is not { } done)
                        throw new QaUsage(
                            "browser do acts in a browser session: run oml browser start, then oml browser run <script> (it stops at the agent step), then oml browser do.");
                    TerminalOutput.PrintNode(done.Output);
                    return done.Code;
                // Any DevTools method on the session's page; refused before the session when it is never allowed.
                case "raw" when args.Length is 2 or 3:
                    if (CdpEngine.RawRefusal(args[1], default, attached: false, null) is { } refused)
                        throw new QaUsage(refused);
                    if (QaSession.Forward(args) is not { } answer)
                        throw new QaUsage(
                            "browser raw works on a browser session. Run oml browser start (or oml browser start --attach) first.");
                    TerminalOutput.PrintNode(answer.Output);
                    return answer.Code;
                // Two snapshot files compare at once; a URL as the second side is the page now, taken by a browser.
                case "diff" when args.Length >= 3
                    && !(Uri.TryCreate(args[2], UriKind.Absolute, out var live)
                        && live.Scheme.StartsWith("http", StringComparison.Ordinal)):
                    if (args.Length > 3)
                        throw new QaUsage("diff takes two snapshot files, or a snapshot file and a URL.");
                    TerminalOutput.PrintNode(
                        BrowserTools.Diff(BrowserTools.ReadSnapshot(args[1]), BrowserTools.ReadSnapshot(args[2])));
                    return 0;
                case "look" or "diff" when args.Length >= 3:
                case "run" or "page" or "sweep" or "try" when args.Length >= 2:
                    args = QaShot.WithSettings(args);
                    var options = Options(args[0] is "look" or "diff" ? args[3..] : args[2..]);
                    // --attach on one command attaches for that command only, past any session.
                    if (!options.Has("--no-session") && !options.Has("--attach")
                        && QaSession.Forward(args) is { } forwarded)
                    {
                        TerminalOutput.PrintNode(forwarded.Output);
                        return forwarded.Code;
                    }
                    var (code, output) = Execute(args, null).GetAwaiter().GetResult();
                    TerminalOutput.PrintNode(output);
                    return code;
                default: throw new QaUsage(CliUsage.For("browser"));
            }
        }
        catch (QaUsage e) { TerminalOutput.PrintObject(new { error = e.Message }); return 2; }
        catch (Exception e)
            when (e is CdpException or QaFailure or HttpRequestException or IOException
                or System.Net.WebSockets.WebSocketException or TaskCanceledException)
        {
            TerminalOutput.PrintObject(new { error = e.Message });
            return 2;
        }
    }

    // A run or page request, on its own browser or on the session's (shared, which stays open).
    // person: how a handoff step reaches the person (null: this process's console).
    public static async Task<(int Code, JsonObject Output)> Execute(string[] args,
        (IQaEngine Engine, string? Note)? shared, QaHandoff? person = null)
    {
        if (args[0] == "raw") return await Raw(args, shared);
        if (args[0] == "do") return await QaCache.Do(args, shared);
        var options = Options(args[0] is "look" or "diff" ? args[3..] : args[2..]);
        return args[0] switch
        {
            "run" => await RunFile(args[1], options, shared, person),
            "look" => await Closer(options, shared, b => BrowserTools.Look(b, args[1], args[2], options)),
            "sweep" => await Closer(options, shared, b => BrowserTools.Sweep(b, args[1], options)),
            "try" => await Closer(options, shared, b => BrowserTools.Try(b, args[1], options)),
            "diff" => await Closer(options, shared, async b =>
            {
                await b.Navigate(args[2]);
                await b.WaitReady(Math.Max(options.Int("--timeout", 15_000), 30_000));
                var after = JsonNode.Parse((await b.Helper("snapshot")).GetRawText())!.AsObject();
                return BrowserTools.Diff(BrowserTools.ReadSnapshot(args[1]), after);
            }),
            _ => await Page(args[1], options, shared),
        };
    }

    // look, sweep and diff: on the session's browser, or on one of their own that closes after.
    static async Task<(int, JsonObject)> Closer(Settings o, (IQaEngine Engine, string? Note)? shared, Func<IQaEngine,
        Task<JsonObject>> work)
    {
        var (browser, note) = shared ?? await Engine(o, o.Int("--width", 1366), o.Int("--height", 900));
        try
        {
            var result = await work(browser);
            if (note is not null) result["engineNote"] = note;
            if (shared is not null) result["session"] = true;
            return (result["error"] is null ? 0 : 2, result);
        }
        finally
        {
            if (shared is null) browser.Dispose();
            else if (browser is CdpEngine cdp && o.Has("--theme")) // the session's browser goes back to the normal
                                                                   // color scheme
                await cdp.Cdp.TrySend("Emulation.setEmulatedMedia", new { features = Array.Empty<object>() });
        }
    }

    public sealed record Settings(Dictionary<string, string?> Values)
    {
        public bool Has(string name) => Values.ContainsKey(name);
        public string? Get(string name) => Values.GetValueOrDefault(name);
        public int Int(string name, int fallback) => Get(name) is { } v
            ? int.TryParse(v, CultureInfo.InvariantCulture, out var n) && n > 0 ? n
            : throw new QaUsage($"{name} takes a positive number.") : fallback;
    }

    public static readonly string[] Valued =
        ["--base-url", "--width", "--height", "--timeout", "--out", "--screenshot", "--engine", "--save",
            "--style-conflicts",
        "--state", "--theme", "--widths", "--snapshot", "--css", "--html", "--append", "--js", "--max-width",
        "--max-height", "--retries", "--trace", "--junit"];
    // --hidden-desktop is for tests only (never documented): the --headed window opens on a desktop of its own, where
    // nobody sees it.
    static readonly string[] Flags =
        ["--headed", "--continue", "--no-session", "--strict-cache", "--update-snapshots", "--hidden-desktop"];

    public static Settings Options(string[] args)
    {
        var values = new Dictionary<string, string?>();
        for (var i = 0; i < args.Length; i++)
        {
            // --attach [<port> | <ws url>]: the value is optional (9222 when none is given).
            if (args[i] == "--attach") values[args[i]] = i + 1 < args.Length
                && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : null;
            else if (Flags.Contains(args[i])) values[args[i]] = null;
            else if (Valued.Contains(args[i]) && i + 1 < args.Length) values[args[i]] = args[++i];
            else throw new QaUsage(
                $"Unknown or incomplete option {args[i]}.{CliUsage.DidYouMean("browser", args[i])} {CliUsage.For("browser")}");
        }
        return new Settings(values);
    }

    // auto: DevTools when the browser allows it, else UI Automation (a RemoteDebuggingAllowed=0 policy, or DevTools
    // that did not start). The note says why the fallback was taken and what it cannot check.
    public static async Task<(IQaEngine Engine, string? Note)> Engine(Settings o, int width, int height,
        bool? headed = null)
    {
        var mode = o.Get("--engine") ?? "auto";
        var show = headed ?? o.Has("--headed");
        if (mode is not ("auto" or "cdp" or "uia")) throw new QaUsage("--engine takes auto, cdp or uia.");
        if (o.Has("--attach"))
        {
            if (mode == "uia")
                throw new QaUsage("--attach drives your browser over DevTools; it does not work with --engine uia.");
            var attached = await CdpEngine.Attach(o.Get("--attach"), width, height);
            return (attached,
                $"Attached to your browser at {attached.Attached}: oml works in a new tab of its own and acts as you there.");
        }
        const string Limits =
            "UI Automation sees what the screen shows; it has no network checks (call), JavaScript errors, key presses or css: targets.";
        if (mode == "uia") return (new UiaEngine(show, width, height), Limits);
        if (mode == "auto" && QaPolicy.BlocksDevTools() is { } policy)
            return (new UiaEngine(show, width, height), $"{policy}: using UI Automation. {Limits}");
        try { return (await CdpEngine.Start(show, width, height, o.Has("--hidden-desktop")), null); }
        catch (QaUsage e) when (mode == "auto" && e.Message.Contains("DevTools", StringComparison.Ordinal))
        {
            return (new UiaEngine(show, width, height), $"{e.Message} Using UI Automation. {Limits}");
        }
    }

    internal static JsonElement ReadQaFile(string file)
    {
        if (!File.Exists(file)) throw new QaUsage($"No browser script at {file}.");
        try
        {
            return JsonElement.Parse(File.ReadAllText(file),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException e) { throw new QaUsage($"{file} is not valid JSON: {e.Message}"); }
    }

    // browser raw <Method> [<params json | file.json>]: on the session's page only (forwarded, so shared is set there).
    static async Task<(int, JsonObject)> Raw(string[] args, (IQaEngine Engine, string? Note)? shared)
    {
        if (shared?.Engine is not CdpEngine cdp)
            throw new QaUsage(shared is null
                ? "browser raw works on a browser session. Run oml browser start (or oml browser start --attach) first."
                : "browser raw needs the DevTools engine; this session uses UI Automation.");
        var parameters = default(JsonElement);
        if (args.Length > 2)
        {
            var text = args[2].TrimStart().StartsWith('{') ? args[2] : File.Exists(args[2]) ? File.ReadAllText(args[2])
                : throw new QaUsage($"browser raw: {args[2]} is not a JSON object or a .json file.");
            try { parameters = JsonElement.Parse(text); }
            catch (JsonException e)
            {
                throw new QaUsage($"browser raw: the parameters are not valid JSON: {e.Message}");
            }
            if (parameters.ValueKind != JsonValueKind.Object)
                throw new QaUsage(
                    "browser raw: the parameters are a JSON object, such as {\"expression\": \"document.title\"}.");
        }
        var result = await cdp.Raw(args[1], parameters);
        return (0, new JsonObject { ["method"] = args[1], ["result"] = RawResult(result), ["session"] = true });
    }

    // A raw result as it came, or, when it is large (a screenshot, a whole DOM), the path of a file that holds it.
    public static JsonNode? RawResult(JsonElement result)
    {
        var text = result.ValueKind == JsonValueKind.Undefined ? "{}" : result.GetRawText();
        if (text.Length <= 20_000) return JsonNode.Parse(text);
        var file = Path.Combine(Path.GetTempPath(), "oml-browser",
            $"raw-{DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        return new JsonObject
        {
            ["chars"] = text.Length,
            ["file"] = file,
            ["note"] = "The result is large; it is in the file."
        };
    }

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

    static async Task<(int, JsonObject)> Page(string url, Settings o, (IQaEngine Engine, string? Note)? shared)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !uri.Scheme.StartsWith("http", StringComparison.Ordinal))
            throw new QaUsage($"{url} is not an http(s) URL.");
        var clock = Stopwatch.StartNew();
        var (browser, engineNote) = shared ?? await Engine(o, o.Int("--width", 1366), o.Int("--height", 900));
        try
        {
            // A session's browser keeps what earlier requests saw: count only what this page does.
            var seq = browser.Network.Seq;
            var (exceptionCount, consoleCount) = browser.ErrorCounts();
            await browser.Navigate(uri.AbsoluteUri);
            var ready = await browser.WaitReady(Math.Max(o.Int("--timeout", 15_000), 30_000));
            var summary = JsonNode.Parse((await browser.Helper("summary")).GetRawText())!.AsObject();
            var now = await browser.Url();
            var path = new Uri(now).AbsolutePath.TrimEnd('/');
            var page = new JsonObject
            {
                ["url"] = now,
                ["screen"] = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]),
                ["engine"] = browser.Mode,
                ["engineNote"] = engineNote
            };
            foreach (var (key, value) in summary.ToList()) { summary.Remove(key); page[key] = value; }
            // Each iframe, same origin or not, read in its own document, with the frame locator that reaches it.
            if (browser is CdpEngine framed && await framed.FrameSummaries() is { Count: > 0 } frames)
                page["frames"] = frames;
            page["login"] = await QaRunner.LoginHint(browser);
            var calls = new JsonArray();
            var slow = new JsonArray();
            foreach (var r in browser.Network.CallsSince(seq).Where(r => r.Done))
            {
                var read = await browser.ReadCall(r);
                calls.Add(new JsonObject
                {
                    ["name"] = r.Call,
                    ["status"] = r.Status,
                    ["rows"] = read.Rows,
                    ["exception"] = read.Exception,
                    ["ms"] = r.Ms > 0 ? r.Ms : null
                });
                if (r.Ms >= SlowMs)
                    slow.Add($"{r.Call} took {r.Ms} ms{(read.Rows is { } rows ? $" for {rows} rows" : "")}");
            }
            page["calls"] = calls;
            page["slowCalls"] = slow;
            page["a11y"] = await BrowserTools.A11y(browser);
            if (o.Get("--snapshot") is { } snapshot) page["snapshot"] = await BrowserTools.Snapshot(browser, snapshot);
            var boxes = await browser.Helper("boxes");
            page["layout"] = new JsonArray([.. QaLayout.Findings(boxes).Select(f => (JsonNode)f)]);
            // A browser window has a minimum width (about 500 px for Edge), so UI Automation cannot show a phone width.
            var viewport = boxes.GetProperty("viewport");
            page["viewport"] =
                new JsonObject
                {
                    ["width"] = Math.Round(viewport.GetProperty("w").GetDouble()),
                    ["height"] = Math.Round(viewport.GetProperty("h").GetDouble())
                };
            var (exceptions, console) = browser.ErrorsSince(exceptionCount, consoleCount);
            page["errors"] = new JsonArray([.. exceptions.Select(e => (JsonNode)("JavaScript error: " + e)),
                .. browser.Network.FailedSince(seq)
                    .Select(r =>
                        (
                            JsonNode)$"request failed: {r.Call ?? QaNetwork.Short(r.Url)} {r.Failed ?? "HTTP " + r.Status}")]);
            if (console.Count > 0) page["console"] = new JsonArray([.. console.Select(c => (JsonNode)c)]);
            if (o.Get("--screenshot") is { } shot) await QaShot.Take(browser, shot, QaShot.From(o), page);
            if (o.Get("--style-conflicts") is { } prefix)
                page["styleConflicts"] = browser is CdpEngine cdp ? await QaStyle.Conflicts(cdp.Cdp, prefix)
                    : new JsonObject
                    {
                        ["error"] =
                        "--style-conflicts needs DevTools; this browser runs under UI Automation (a policy blocks DevTools)."
                    };
            page["session"] = shared is null ? null : true;
            page["readyMs"] = ready;
            page["ms"] = clock.ElapsedMilliseconds;
            return (0, Prune(page));
        }
        finally { if (shared is null) browser.Dispose(); }
    }

    // A passing run as a browser script to replay without an agent: the same steps, each action with a time limit from
    // what it took (three times as long, at least 2 seconds; never a fixed wait), and, where a step checked nothing,
    // the screen it ended on and the calls it made (DevTools only). Secrets stay "$env:NAME" references, as the file
    // had them.
    static string Saved(JsonElement root, JsonElement steps, JsonArray results, string mode, Uri? baseUrl)
    {
        var file = JsonNode.Parse(root.GetRawText())!.AsObject();
        if (baseUrl is not null) file["baseUrl"] = baseUrl.AbsoluteUri;
        var saved = new JsonArray();
        var i = 0;
        foreach (var step in steps.EnumerateArray())
        {
            var s = JsonNode.Parse(step.GetRawText())!.AsObject();
            var r = results[i++]!.AsObject();
            var action = s.Select(p => p.Key)
                .FirstOrDefault(k => k is "open" or "click" or "fill" or "select" or "press");
            if (action is not null)
            {
                var ms = r["ms"]?.GetValue<long>() ?? 0;
                s["maxMs"] ??= (long)Math.Ceiling(Math.Max(ms * 3, 2000) / 500.0) * 500;
                if (s["expect"] is null && action is not "fill")
                {
                    var expect = new JsonObject();
                    if (r["screen"]?.GetValue<string>() is { Length: > 0 } screen) expect["screen"] = screen;
                    if (mode == "cdp" && r["calls"] is JsonArray calls
                        && calls.OfType<JsonObject>().Select(c => c["name"]?.GetValue<string>())
                        .FirstOrDefault(n => n is { Length: > 0 }) is { } call)
                        expect["call"] = call;
                    if (expect.Count > 0) s["expect"] = expect;
                }
            }
            saved.Add(s);
        }
        file["steps"] = saved;
        file["saved"] =
            $"oml browser run --save, {DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}: a passing run. Replay it with oml browser run; no agent needed.";
        return file.ToJsonString(JsonOutput.EscapedIndented) + "\n";
    }

    const long SlowMs = 1000; // a server call this slow is worth a look (an aggregate fetching too much, a missing
    // index)

    // Drops empty arrays and nulls, so an agent reads only what is there.
    public static JsonObject Prune(JsonObject o)
    {
        foreach (var (key, value) in o.ToList())
            if (value is null || value is JsonArray { Count: 0 }) o.Remove(key);
            else if (value is JsonObject child) Prune(child);
            else if (value is JsonArray list) foreach (var item in list) if (item is JsonObject x) Prune(x);
        return o;
    }
}

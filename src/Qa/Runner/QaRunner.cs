using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Qa.Cache;
using OmlCli.Qa.Engines;
using OmlCli.Qa.Report;

namespace OmlCli.Qa.Runner;

// Runs the steps of a browser script like a tester would: one action per step, then wait until the screen is ready,
// then the step's expectations (retried until they hold or the timeout passes), then the checks every step gets for
// free: no JavaScript exception, no failed request, no server exception from an OutSystems call, no error feedback
// message. capture: also report the screen each step ended on, for `browser run --save`. person: how a handoff step
// reaches the person who logs in (see QaHandoff). cache: the recording cache of agent steps ("act", see QaRunner.Act.cs
// and QaCache); null where a script cannot have them.
sealed partial class QaRunner(IQaEngine browser, Uri? baseUrl, int timeoutMs, string shotDir, bool capture = false,
    QaShot.Limit shots = default, QaHandoff? person = null, QaCache.Context? cache = null,
    QaSnapshots? snapshots = null)
{
    static readonly string[] Actions =
        ["open", "click", "fill", "select", "press", "wait", "screenshot", "handoff", "raw", "login", "check",
            "uncheck", "upload", "drag", "act", "expect"];
    const int HandoffMs = 300_000;   // a handoff waits 5 minutes unless the step gives "timeout"
    // Words that make a click destructive. Such a click needs "allowDestructive": true in its step.
    // No word boundaries: widget names run words together (DeleteButton, BtnRemoveUser).
    static readonly Regex Destructive =
        new("delete|remove|erase|destroy|purge|apagar|eliminar|excluir",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static string ActionOf(int n, JsonElement step)
    {
        if (step.ValueKind != JsonValueKind.Object)
            throw new QaUsage($"step {n}: a step is an object such as {{\"click\": \"SaveButton\"}}.");
        var action = Actions.FirstOrDefault(a => step.TryGetProperty(a, out _))
            ?? throw new QaUsage($"step {n}: no action. Use one of: {string.Join(", ", Actions)}.");
        var others = Actions.Where(a => a != action && a != "expect" && step.TryGetProperty(a, out _)).ToList();
        if (others.Count > 0) throw new QaUsage($"step {n}: one action per step ({action} and {others[0]} given).");
        return action;
    }

    // Returns the network position after the action: an open moves it.
    async Task<int> RunAction(int n, string action, JsonElement step, int seq, JsonObject result, JsonArray notes)
    {
        var value = step.GetProperty(action);
        switch (action)
        {
            case "open": seq = await Open(value, seq, notes); break;
            case "click": await Click(value, step); break;
            case "fill": await Fill(value, notes); break;
            case "login": await Login(value, notes); break;
            case "select": await Select(value); break;
            case "press": await Press(value); break;
            case "check": case "uncheck": await Check(value, action == "check"); break;
            case "upload": await Upload(value); break;
            case "drag": await Drag(value); break;
            case "wait": await Wait(value); break;
            case "screenshot":
                await QaShot.Take(browser, Path.Combine(shotDir, $"step-{n}-{Safe(value.GetString() ?? "shot")}.png"),
                    shots, result); break;
            case "handoff": result["handoff"] = await Handoff(value, step); break;
            case "raw": result["raw"] = await Raw(value, step); break;
            case "act": await Act(n, value, step, result, notes); break;
        }
        return seq;
    }

    async Task RecordSoftFailures(int n, JsonObject result, JsonArray soft)
    {
        result["soft"] = soft;
        foreach (var m in soft)
            SoftFailures.Add($"step {n} ({result["do"]!.GetValue<string>()}): {m!.GetValue<string>()}");
        // The screen as it was when the check failed, for the trace.
        if (Trace is not null)
        {
            browser.OperationLimitMs = stepLimit = 5_000;
            try { await QaShot.Take(browser, Path.Combine(shotDir, $"step-{n}-soft.png"), shots, result); }
            catch (Exception x) when (x is not QaUsage) { /* no shot: the failure is reported without it */ }
        }
    }

    public async Task<JsonObject> Step(int n, JsonElement step)
    {
        var action = ActionOf(n, step);
        var result = new JsonObject { ["n"] = n, ["do"] = Describe(action, step.GetProperty(action)) };
        var clock = Stopwatch.StartNew();
        var seq = browser.Network.Seq;
        var (exceptions, console) = browser.ErrorCounts();
        var notes = new JsonArray();
        stepNotes = notes;
        stepSnapshots = new JsonArray();
        var logMark = browser is CdpEngine traced ? traced.AppLog.Mark : 0;
        landed.Clear();
        var soft = new JsonArray();
        var stepSoft = step.TryGetProperty("soft", out var sf)
            && sf.ValueKind is JsonValueKind.True or JsonValueKind.False ? sf.GetBoolean()
            : step.TryGetProperty("soft", out _) ? throw new QaUsage($"step {n}: \"soft\" is true or false.") : false;
        // One call to the browser may take as long as the step's timeout (a page that hangs fails the step then),
        // except where a call is long on purpose: opening, a screenshot, a handoff.
        browser.BeginStep(stepDeadline = action is "open" or "screenshot" or "handoff" or "raw" or "login" ? 0
            : timeoutMs);
        browser.OperationLimitMs = stepLimit = action is "open" or "screenshot" or "handoff" or "raw" or "login" ? 0
            : timeoutMs;
        try
        {
            seq = await RunAction(n, action, step, seq, result, notes);
            // Opening also covers the browser's cold start and the app's first load: at least 30 seconds.
            if (action is "open" or "click" or "fill" or "select" or "press" or "handoff" or "login" or "check"
                or "uncheck" or "upload" or "drag" or "act")
                result["readyMs"] = await browser.WaitReady(action == "open" ? Math.Max(timeoutMs, 30_000) : timeoutMs);
            // A time limit from a saved run: slower than it means the app got slower, not that the test should wait
            // longer.
            if (step.TryGetProperty("maxMs", out var max) && max.TryGetInt64(out var limit)
                && clock.ElapsedMilliseconds > limit)
                throw new QaFailure(
                    $"{action} took {clock.ElapsedMilliseconds} ms; the limit is {limit} ms (maxMs). The app is slower than when the file was saved.");
            if (capture && action is not ("wait" or "screenshot"))
            {
                var path = new Uri(await browser.Url()).AbsolutePath.TrimEnd('/');
                result["screen"] = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
            }
            if (step.TryGetProperty("expect", out var expect)) await Expect(expect, seq, stepSoft, soft);
            if (soft.Count > 0) await RecordSoftFailures(n, result, soft);
            // What happens on a login page while a person logs in (an identity provider's scripts) is not the app under
            // test.
            var allowErrors = action is "handoff" or "login" || step.TryGetProperty("allowErrors", out var ae)
                && ae.GetBoolean();
            var calls = await Calls(seq);
            if (calls.Count > 0) result["calls"] = calls;
            var problems = allowErrors ? [] : await Problems(seq, exceptions, console, notes, step);
            if (problems.Count > 0) throw new QaFailure(string.Join(" | ", problems));
            result["ok"] = true;
        }
        // An agent step with no recording to replay: the run stops here and the agent reads what to do
        // (QaRunner.Act.cs).
        catch (QaAgentNeeded need)
        {
            result["ok"] = false;
            result["agent"] = need.Payload;
            result["strict"] = need.Strict ? true : null;
            try { result["url"] = await browser.Url(); }
            catch (Exception x) when (x is not QaUsage) { /* no url in the report */ }
        }
        // A usage error stops the run; anything else (a failed check, an element that went away, a browser error) fails
        // this step only, with a screenshot, so one surprise does not lose the report of the steps before it.
        catch (Exception e) when (e is not QaUsage)
        {
            result["ok"] = false;
            result["error"] = e is QaFailure ? e.Message
                : e is CdpTimeout hung
                    ? $"{action}: the page did not answer within {hung.WaitedMs} ms: a script that never ends, or a dialog (alert, confirm) waiting for an answer, holds it. {hung.Message}"
                : $"{e.GetType().Name}: {e.Message}";
            // What a failure looks like is read with short calls: a page that hung would otherwise hold the report for
            // as long again.
            browser.OperationLimitMs = stepLimit = 5_000;
            // Broad on purpose: a browser that died mid-step can fail these reads with any exception; the step already
            // carries its error.
            try { await QaShot.Take(browser, Path.Combine(shotDir, $"step-{n}-failed.png"), shots, result); }
            catch (Exception x) when (x is not QaUsage) { /* no shot */ }
            try { result["url"] = await browser.Url(); } catch (Exception x) when (x is not QaUsage) { /* no url */ }
            if (action != "handoff" && await LoginHint(browser) is { } login) result["hint"] = login;
        }
        browser.OperationLimitMs = stepLimit = 0;
        if (notes.Count > 0) result["notes"] = notes;
        if (stepSnapshots.Count > 0) result["snapshots"] = stepSnapshots;
        result["ms"] = clock.ElapsedMilliseconds;
        if (Trace is not null)
            await Trace.Record(browser, n, result, landed, logMark, seq,
                evidence: (result["ok"]!.GetValue<bool>() == false && result["agent"] is null) || soft.Count > 0);
        return result;
    }

    // trace.md (null: no trace, --trace off). The elements actions landed on in the step being run, for the trace.
    public QaTrace? Trace { get; init; }
    readonly List<JsonObject> landed = [];
    // Texts the script typed as secrets: no trace or report shows them.
    public List<string> Secrets { get; } = [];
    // The soft checks that failed so far, one line each (the run reports them all at its end).
    public List<string> SoftFailures { get; } = [];

    // A visible password field: the screen asks to log in. Only a hint; oml types a password only from "$env:NAME".
    public static async Task<string?> LoginHint(IQaEngine browser)
    {
        try
        {
            var at = await browser.Helper("locate", "css:input[type=password]", null, true);
            if (at.TryGetProperty("ambiguous", out _) || at.TryGetProperty("found", out var f) && f.GetInt32() > 0
                && at.GetProperty("visible").GetBoolean())
                return "This screen asks to log in. Attach to a browser where you are logged in (oml browser start --attach), or add a handoff step so a person logs in.";
        }
        catch (Exception e) when (e is not QaUsage) { /* a hint only: any failure of the probe means no hint */ }
        return null;
    }

    // Finds the target, waiting for it to appear and (for an action) to be visible, enabled and not covered.
    // For an action the answer is read twice, the second time just before the input: a screen that moves or gains a
    // duplicate between the two (a transition showing the old page and the new together) is found out then, and the
    // target is resolved again, where one read would click at a place that is not there any more. Two matches still
    // fail, a duplicate that went away lets the action run. An action never starts after its timeout ran out. enabled:
    // false for a target that only receives (a drop target).
    async Task<JsonElement> Locate(string target, int? nth, bool field, bool actionable, bool enabled = true)
    {
        JsonElement at = default;
        for (var attempt = 0; ; attempt++)
        {
            var took = await Until(async () =>
                {
                    var read = await Resolve(target, nth, field, actionable, enabled); at = read.At;
                    return read.Problem;
                });
            if (!actionable) return at;
            if (took > timeoutMs)
                throw new QaFailure(
                    $"{target}: found {took} ms after it was first looked for, past the timeout of {timeoutMs} ms, so nothing was sent. Raise \"timeout\", or find out why the screen is slow.");
            // UI Automation reads are slow and act through patterns, not at a point: no second read there.
            if (browser.Mode != "cdp") return at;
            var (again, problem) = await Resolve(target, nth, field, actionable, enabled);
            if (problem is null)
            {
                // `browser do`: what the target is, read before the input changes or removes it (QaCache.Do).
                if (DescribeNext && browser is CdpEngine cdp)
                {
                    DescribeNext = false;
                    Described = await QaCache.Describe(cdp);
                }
                // The trace says what each action landed on, read before the input changes or removes it.
                if (Trace is not null && browser is CdpEngine traced)
                    try { if (await QaCache.Describe(traced) is { } d) landed.Add(d); }
                    catch (Exception x) when (x is not QaUsage)
                    {
                        /* the trace misses this target; the action itself runs */
                    }
                return again;
            }
            if (attempt >= 2) throw new QaFailure(problem + " (the element changed between the read and the input)");
        }
    }

    // One read of the target: the page's answer and what is wrong with it (null: nothing). Ambiguity and a broken
    // locator throw.
    async Task<(JsonElement At, string? Problem)> Resolve(string target, int? nth, bool field, bool actionable,
        bool enabled)
    {
        JsonElement at = default;
        var problem = await ((Func<Task<string?>>)(async () =>
        {
            at = await browser.Helper("locate", target, nth, field);
            // A locator of the new kind (role:, label:, ... or a JSON object): the page said what it found per step.
            // More than one match fails at once; none, or an error of the locator itself, is retried until the timeout
            // (a usage error such as a bad regular expression is not).
            if (at.TryGetProperty("how", out var how) && how.GetString() == "e2e")
            {
                if (at.TryGetProperty("ambiguous", out _)) throw new QaFailure(QaE2e.Explain(target, at));
                if (at.TryGetProperty("error", out var bad)
                    && bad.GetString()!.Contains("is not valid", StringComparison.Ordinal))
                    throw new QaFailure(QaE2e.Explain(target, at));
                if (at.GetProperty("found").GetInt32() == 0) return QaE2e.Explain(target, at);
            }
            if (at.TryGetProperty("ambiguous", out var many))
                throw new QaFailure(
                    $"{target}: {at.GetProperty("found")} elements match ({string.Join(", ", many.EnumerateArray().Select(e => e.ToString()))}). Add \"#0\", \"#1\", ... to the target, or use a widget Name.");
            if (at.TryGetProperty("error", out var error)) throw new QaFailure($"{target}: {error.GetString()}");
            if (at.GetProperty("found").GetInt32() == 0)
                return $"no widget named {target} and no {(field ? "field labelled" : "button or link with the text")} {Quote(target)} on the screen";
            if (!actionable) return null;
            if (!at.GetProperty("visible").GetBoolean()) return $"{target} is not visible";
            if (enabled && at.GetProperty("disabled").GetBoolean()) return $"{target} is disabled";
            if (at.TryGetProperty("covered", out var c)) return $"{target} is covered by {c}";
            return null;
        }))();
        return (at, problem);
    }

    // The pause before a wait's next read, `elapsed` ms after the wait began: until the next time on its timeline (20
    // ms, 50 ms, then every 100 ms from the start) that is at least 10 ms away, never longer than 100 ms. Most waits
    // end within a frame or two of the first miss (a render, a request settling); a late state is seen no later than
    // with a read every 100 ms.
    internal static int PollDelay(long elapsed)
    {
        var earliest = elapsed + 10;
        var next = earliest <= 20 ? 20 : earliest <= 50 ? 50 : (long)Math.Ceiling(earliest / 100.0) * 100;
        return (int)Math.Min(next - elapsed, 100);
    }

    // Retries the check until it returns null (holds) or the timeout passes; then fails with its last answer. Returns
    // when it held, in ms from the start. No sleep runs past the deadline, so the last read starts at it. Each read may
    // take what is left of the time plus the longest read so far, so a page that hangs fails the wait at its own
    // timeout, not at the browser call's.
    async Task<long> Until(Func<Task<string?>> check)
    {
        var clock = Stopwatch.StartNew();
        long slowest = 0;
        try
        {
            while (true)
            {
                var began = clock.ElapsedMilliseconds;
                browser.OperationLimitMs = (int)Math.Max(1_000, timeoutMs - began + slowest);
                var problem = await check();
                var now = clock.ElapsedMilliseconds;
                if (problem is null) return now;
                slowest = Math.Max(slowest, now - began);
                if (now >= timeoutMs) throw new QaFailure(problem + $" (after {timeoutMs} ms)");
                await Task.Delay((int)Math.Min(PollDelay(now), timeoutMs - now));
            }
        }
        finally { browser.OperationLimitMs = stepLimit; }
    }

    int stepLimit, stepDeadline;
    // A step that works on several targets (fill, select, a replayed recording) gives each its own deadline for its
    // inputs.
    void NextTarget() => browser.BeginStep(stepDeadline);

    // The step's checks, polled until they hold or the timeout passes. A hard check that does not hold fails the step.
    // A soft one (the step's "soft": true, or a check inside {"soft": {...}}) is kept in `kept`, and the run goes on.
    async Task Expect(JsonElement expect, int seq, bool stepSoft, JsonArray kept)
    {
        if (expect.ValueKind != JsonValueKind.Object)
            throw new QaUsage("expect: give an object, such as {\"text\": \"Saved\"}.");
        var checks = QaExpect.Flatten(expect).Select(c => c with { Soft = c.Soft || stepSoft }).ToList();
        if (browser.Mode == "uia" && checks.Any(c => c.Key == "call"))
            throw new QaFailure(
                "expect call: needs the DevTools engine to see the network; this run uses UI Automation. Check what the screen shows instead (table, text, count).");
        // Screenshot checks keep what they saw between polls, so each is one object for the whole step.
        var shots = checks.Where(c => c.Key == "screenshot")
            .ToDictionary(c => c, c => QaExpect.Screenshot(snapshots, browser, c.Value));
        Task<string?> Evaluate(QaCheck c) => shots.TryGetValue(c, out var shot) ? shot.Poll()
            : QaExpect.Evaluate(browser, c, seq);
        // What a screenshot check says in the report: its entry and, when it wrote a baseline, the note. A failed one
        // also writes its files.
        async Task<string> Finish(QaCheck c)
        {
            var shot = shots[c];
            var text = shot.Passed ? "" : await shot.Report();
            if (shot.Note is { } note) stepNotes!.Add(note);
            stepSnapshots!.Add(shot.Entry);
            return text;
        }
        var hard = checks.Where(c => !c.Soft).ToList();
        if (hard.Count > 0)
        {
            try
            {
                await Until(async () =>
                {
                    var failed = new List<string>();
                    foreach (var c in hard)
                        if (await Evaluate(c) is { } problem) failed.Add(problem);
                    return failed.Count == 0 ? null : string.Join("; ", failed);
                });
            }
            catch (QaFailure e) when (hard.Any(c => shots.ContainsKey(c)))
            {
                var files = "";
                foreach (var c in hard.Where(c => shots.ContainsKey(c))) files += await Finish(c);
                throw new QaFailure(e.Message + files);
            }
            foreach (var c in hard.Where(c => shots.ContainsKey(c))) await Finish(c);
        }
        // Soft checks: each is polled to the timeout like a hard one, together, and one that holds once stays passed.
        var pending = checks.Where(c => c.Soft).ToList();
        if (pending.Count == 0) return;
        var last = new Dictionary<QaCheck, string>();
        try
        {
            await Until(async () =>
            {
                foreach (var c in pending.ToList())
                {
                    string? problem;
                    // A check that can never hold (two matches, a locator that is not valid) fails at once, soft or
                    // not.
                    try { problem = await Evaluate(c); }
                    catch (QaFailure f)
                    {
                        kept.Add(f.Message + (shots.ContainsKey(c) ? await Finish(c) : ""));
                        pending.Remove(c);
                        continue;
                    }
                    if (problem is null) { pending.Remove(c); if (shots.ContainsKey(c)) await Finish(c); }
                    else last[c] = problem;
                }
                return pending.Count == 0 ? null
                    : string.Join("; ", pending.Select(c => last.GetValueOrDefault(c, "not checked")));
            });
        }
        catch (QaFailure)
        {
            foreach (var c in pending)
                kept.Add($"{last.GetValueOrDefault(c, "not checked")} (after {timeoutMs} ms)"
                    + (shots.ContainsKey(c) ? await Finish(c) : ""));
        }
    }

    // What a check that keeps notes and a report of its own adds to the step being run.
    JsonArray? stepNotes, stepSnapshots;

    async Task<JsonArray> Calls(int seq)
    {
        var list = new JsonArray();
        foreach (var r in browser.Network.CallsSince(seq).Where(r => r.Done))
        {
            var read = await browser.ReadCall(r);
            list.Add(new JsonObject
            {
                ["name"] = r.Call,
                ["status"] = r.Status,
                ["rows"] = read.Rows,
                ["exception"] = read.Exception
            });
        }
        return list;
    }

    async Task<List<string>> Problems(int seq, int exceptions, int console, JsonArray notes, JsonElement step)
    {
        var problems = new List<string>();
        var (newExceptions, newConsole) = browser.ErrorsSince(exceptions, console);
        problems.AddRange(newExceptions.Select(e => "JavaScript error: " + e));
        foreach (var c in newConsole) notes.Add("console: " + c);
        // A failed request to the app's own server is a defect; one to another host (analytics, a CDN) is a note.
        var host = new Uri(await browser.Url()).Host;
        foreach (var r in browser.Network.FailedSince(seq))
        {
            var line = $"{r.Call ?? QaNetwork.Short(r.Url)} {(r.Failed ?? "HTTP " + r.Status)}";
            if (Uri.TryCreate(r.Url, UriKind.Absolute, out var u)
                && u.Host.Equals(host, StringComparison.OrdinalIgnoreCase)) problems.Add("request failed: " + line);
            else notes.Add("request failed: " + line);
        }
        foreach (var r in browser.Network.CallsSince(seq).Where(r => r.Done && r.Status < 400))
            if ((await browser.ReadCall(r)).Exception is { } ex) problems.Add($"server exception in {r.Call}: {ex}");
        var expectsError = step.TryGetProperty("expect", out var e) && e.TryGetProperty("feedback", out var f)
            && f.ToString().Contains("error", StringComparison.OrdinalIgnoreCase);
        if (!expectsError)
            foreach (var m in (await browser.Helper("feedback")).EnumerateArray()
                .Where(m => m.GetProperty("type").GetString() == "error"))
                problems.Add("error message on screen: " + m.GetProperty("text").GetString());
        return problems;
    }

    static (string Target, int? Nth) Target(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => Target(value.GetString()!),
        JsonValueKind.Object when value.TryGetProperty("target", out var t) =>
            (t.ValueKind == JsonValueKind.Object ? t.GetRawText() : t.GetString()!,
                value.TryGetProperty("nth", out var n) ? n.GetInt32() : null),
        // A locator object of the new kind ({"role": "button", "name": "Save"}, see QaLocator) is carried as its JSON
        // text.
        JsonValueKind.Object => (value.GetRawText(), null),
        _ => throw new QaUsage(
            "A target is a widget Name, \"text:<label>\", \"css:<selector>\", a locator such as role:button[name=\"Save\"] or {\"role\": \"button\", \"name\": \"Save\"}, or {\"target\": ..., \"nth\": N}."),
    };
    static (string, int?) Target(string text) => (text, null);

    // "$env:NAME" reads the variable, so a test user's password never sits in the file or the report.
    // {"login": "<Role>"} on a login page: the role's test account (TestAccounts) in the first text field of the page
    // and the password field, then Enter. Works on the OutSystems login screens of Reactive and Traditional Web apps.
    async Task Login(JsonElement value, JsonArray notes)
    {
        var role = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.TryGetProperty("as", out var a)
            ? a.GetString() ?? "" : "";
        if (role.Length == 0)
            throw new QaUsage(
                "login: give a role from .oml/test-accounts.local.json, such as {\"login\": \"Manager\"}.");
        TestAccounts.Find(role); // a clear message before the page is touched
        var fields = new JsonObject
        {
            [
                "css:input:not([type=hidden]):not([type=password]):not([type=checkbox]):not([type=radio]):not([type=submit]):not([type=button])"] =
                $"$account:{role}.username",
            ["css:input[type=password]"] = $"$account:{role}.password",
        };
        using var doc = JsonDocument.Parse(fields.ToJsonString());
        await Fill(doc.RootElement, notes);
        await browser.Press("Enter");
    }

    static (string Text, bool Secret) Value(JsonElement value)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.ToString();
        // "$account:<Role>.username" or ".password": a test account by role; the password is a secret.
        if (text.StartsWith("$account:", StringComparison.Ordinal) && text.LastIndexOf('.') is var dot and > 9)
        {
            var account = TestAccounts.Find(text[9..dot]);
            return text[(dot + 1)..] switch
            {
                "username" => (account.Username, false),
                "password" => (account.Password, true),
                var other =>
                    throw new QaUsage(
                        $"{text}: use $account:<role>.username or $account:<role>.password, not .{other}."),
            };
        }
        if (!text.StartsWith("$env:", StringComparison.Ordinal)) return (text, false);
        var name = text[5..];
        return (Environment.GetEnvironmentVariable(name)
            ?? throw new QaUsage($"The environment variable {name} is not set."), true);
    }

    static string Describe(string action, JsonElement value) => action switch
    {
        "fill" or "select" when value.ValueKind == JsonValueKind.Object =>
            action + " "
                + string.Join(", ",
                    value.EnumerateObject()
                    .Select(p =>
                        $"{p.Name}={(p.Value.ToString().StartsWith("$env:", StringComparison.Ordinal) || p.Value.ToString().StartsWith("$account:", StringComparison.Ordinal) ? p.Value.ToString() : Quote(p.Value.ToString()))}")),
        "expect" => "expect " + JsonSerializer.Serialize(value), // one line, however the file indents it
        _ => action + " " + value,
    };

    internal static string Quote(string s) => JsonSerializer.Serialize(s);
    static string Safe(string name) => Regex.Replace(name, @"[^\w\-]+", "_");
}

// How a handoff step reaches the person: where the attention line goes, and, when there is a terminal, a task that ends
// when they press Enter. A session passes both through its pipe to the caller's terminal (QaSession).
sealed class QaHandoff(Action<string> attention, Func<CancellationToken, Task>? enter)
{
    public Action<string> Attention { get; } = attention;
    public Func<CancellationToken, Task>? Enter { get; } = enter;

    // stderr, so stdout stays one JSON report; Enter only when stdin is a terminal (an agent's run has none).
    public static QaHandoff FromConsole() =>
        new(line => Console.Error.WriteLine(line), Console.IsInputRedirected ? null : async cancel =>
    {
        if (await Task.Run(Console.ReadLine) is null) await Task.Delay(Timeout.Infinite, cancel);
    });
}

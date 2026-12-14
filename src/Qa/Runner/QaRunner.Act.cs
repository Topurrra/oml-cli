using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Qa.Cache;
using OmlCli.Qa.Engines;

namespace OmlCli.Qa.Runner;

// Agent steps: {"act": "<instruction>"} (optionally "cache": "<name>"). The agent that runs oml does the step; oml
// never calls a model. With a saved recording (QaCache) the step replays it: each action's target is found again by
// tiers, then the recorded end anchors must hold. With none, the run stops (exit 3) and tells the agent how to do the
// step and get it recorded; under
// --strict-cache a missing, truncated or stale recording fails the run (exit 5) and nothing is written.
sealed partial class QaRunner
{
    // A pending recording replayed by this run: RunFile saves it when the next exact check passes.
    public Candidate? Pending { get; set; }
    // `browser do`: describe the next target found for an action (QaCache.Do reads Described).
    public bool DescribeNext { get; set; }
    public JsonObject? Described { get; private set; }

    public sealed class Candidate(string file, JsonObject recording, int step, JsonNode? start, JsonNode? end,
        List<string> secrets)
    {
        public string File { get; } = file;
        public JsonObject Recording { get; } = recording;
        public int Step { get; } = step;
        public JsonNode? Start { get; } = start;
        public JsonNode? End { get; set; } = end;
        public List<string> Secrets { get; } = secrets;
        public bool Moved { get; set; }   // an action step ran between the agent step and its check
    }

    async Task Act(int n, JsonElement value, JsonElement step, JsonObject result, JsonArray notes)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } instruction)
            throw new QaUsage(
                "act: give the instruction for the agent, such as {\"act\": \"add a todo called milk\"}.");
        if (browser is not CdpEngine cdp)
            throw new QaUsage(
                "act: an agent step needs the DevTools engine (oml finds its targets again by role and name); this run uses UI Automation. Run with --engine cdp.");
        if (cache is null) throw new QaUsage("act: agent steps run in oml browser run <script>.");
        var name = step.TryGetProperty("cache", out var c) ? c.GetString() : null;
        var route = QaUnique.TemplateCurrent(QaCache.Route(await browser.Url(), cache.BaseUrl));
        var key = cache.Key(n, instruction, name, route, browser.Mode);
        var savedFile = cache.SavedFile(key);
        var saved = QaCache.Read(savedFile);
        result["key"] = QaCache.Id(key);

        if (saved is not null && !QaCache.Truncated(saved))
        {
            var start = await QaCache.Snapshot(cdp);
            try { await Replay(saved, step, notes); }
            catch (QaStale stale)
            {
                if (cache.Strict)
                    throw new QaAgentNeeded(StrictPayload(n, instruction, "stale: " + stale.Message, savedFile),
                        strict: true);
                // Set aside, so the next run asks the agent at the step's start instead of failing on it again.
                File.Move(savedFile, cache.StaleFile(key), overwrite: true);
                throw new QaAgentNeeded(
                    await AskPayload(n, instruction, key, "stale: " + stale.Message
                        + $" The recording was set aside ({cache.StaleFile(key)}).", midStep: true), strict: false);
            }
            var anchors = saved["anchors"] as JsonObject ?? new JsonObject();
            List<string> unmet = [];
            try
            {
                await Until(async () =>
                    {
                        unmet = QaCache.Unmet(anchors, start, await QaCache.Snapshot(cdp), cache.BaseUrl);
                        return unmet.Count == 0 ? null : "x";
                    });
            }
            catch (QaFailure)
            {
                throw new QaFailure(
                    $"act \"{instruction}\": the recorded actions ran, but the step's effect did not happen again: {string.Join("; ", unmet)} (after {timeoutMs} ms; recording {savedFile}).");
            }
            result["cache"] = "replayed";
            result["recording"] = savedFile;
            return;
        }
        if (cache.Strict)
            throw new QaAgentNeeded(
                StrictPayload(n, instruction, saved is null ? "missing"
                    : "truncated (over 50 actions or a typed text over 4096 characters)", saved is null ? null
                    : savedFile), strict: true);

        var pendingFile = cache.PendingFile(key);
        var pending = QaCache.Read(pendingFile);
        if (pending is not null && QaCache.Actions(pending).Count > 0 && !QaCache.Truncated(pending))
        {
            var start = await QaCache.Snapshot(cdp);
            List<string> secrets;
            try { secrets = await Replay(pending, step, notes); }
            catch (QaStale stale)
            {
                File.Delete(pendingFile);
                throw new QaAgentNeeded(
                    await AskPayload(n, instruction, key, "the new recording does not replay: " + stale.Message
                        + " It was removed.", midStep: true), strict: false);
            }
            await browser.WaitReady(timeoutMs);
            Secrets.AddRange(secrets);
            Pending = new Candidate(pendingFile, pending, n, start, await QaCache.Snapshot(cdp), secrets);
            result["cache"] = "replayed a new recording; oml saves it when the next check passes";
            return;
        }
        var reason = saved is not null
            ? "the recording is truncated (over 50 actions or a typed text over 4096 characters): split the step into smaller agent steps"
            : pending is not null && QaCache.Truncated(pending)
                ? "the new recording is truncated (over 50 actions or a typed text over 4096 characters): split the step into smaller agent steps"
            : "no recording yet";
        var stub = QaCache.Stub(cache, key, n, instruction, name, route, browser.Mode);
        QaCache.Write(pendingFile, stub);
        QaCache.Awaiting = pendingFile;
        throw new QaAgentNeeded(await AskPayload(n, instruction, key, reason, midStep: false), strict: false);
    }

    // Runs a recording's actions, each target found again by tiers. Returns the secret values it typed (anchors never
    // hold them).
    async Task<List<string>> Replay(JsonObject recording, JsonElement step, JsonArray notes)
    {
        var secrets = new List<string>();
        var i = 0;
        foreach (var a in QaCache.Actions(recording).OfType<JsonObject>())
        {
            i++;
            NextTarget();
            var kind = a["do"]?.GetValue<string>() ?? "";
            var target = QaUnique.Map(a["target"], QaUnique.Fill) as JsonObject;
            var at = target is null ? null : await Relocate(target, kind is "fill" or "select", i);
            var text = a["value"]?.GetValue<string>() is { } raw ? QaUnique.Fill(raw) : null;
            if (text is not null
                && (text.StartsWith("$env:", StringComparison.Ordinal)
                    || text.StartsWith("$account:", StringComparison.Ordinal)))
                secrets.Add(Value(JsonSerializer.SerializeToElement(text)).Text);
            JsonElement J(JsonNode node) => JsonSerializer.SerializeToElement(node);
            switch (kind)
            {
                case "click": await Click(J(JsonNode.Parse(at!)!), step); break;
                case "fill": await Fill(J(new JsonObject { [at!] = text }), notes); break;
                case "select": await Select(J(new JsonObject { [at!] = text })); break;
                case "check": case "uncheck": await Check(J(JsonNode.Parse(at!)!), kind == "check"); break;
                case "press":
                    var key = a["key"]?.GetValue<string>() ?? throw new QaStale($"action {i}: a press with no key");
                    await Press(at is null ? J(JsonValue.Create(key))
                        : J(new JsonObject { ["key"] = key, ["target"] = JsonNode.Parse(at) }));
                    break;
                default: throw new QaStale($"action {i}: \"{kind}\" is not an action oml replays");
            }
            await browser.WaitReady(timeoutMs);
        }
        return secrets;
    }

    // The one locator that finds the target now: tier by tier, exactly one match; none at all waits on the step's poll
    // schedule up to its timeout; several is stale.
    async Task<string> Relocate(JsonObject target, bool field, int i)
    {
        var tiers = QaCache.Tiers(target);
        if (tiers.Count == 0)
            throw new QaStale($"action {i}: its target has no test id, name, label, placeholder or text to find it by");
        var clock = Stopwatch.StartNew();
        while (true)
        {
            foreach (var tier in tiers)
            {
                var at = await browser.Helper("locate", tier, null, field);
                if (at.TryGetProperty("ambiguous", out _))
                    throw new QaStale(
                        $"action {i}: {QaCache.Show(target)} is now {at.GetProperty("found")} elements ({tier})");
                if (at.TryGetProperty("found", out var f) && f.GetInt32() == 1 && !at.TryGetProperty("error", out _))
                    return tier;
            }
            var now = clock.ElapsedMilliseconds;
            if (now >= timeoutMs)
                throw new QaStale(
                    $"action {i}: no element is {QaCache.Show(target)} any more (looked by {string.Join(", then ", tiers)} for {timeoutMs} ms)");
            await Task.Delay((int)Math.Min(PollDelay(now), timeoutMs - now));
        }
    }

    // What the agent reads when the run stops at its step: the instruction, the page, and the three routes to record
    // it.
    async Task<JsonObject> AskPayload(int n, string instruction, string key, string reason, bool midStep)
    {
        JsonNode? page = null;
        try
        {
            var summary = JsonNode.Parse((await browser.Helper("summary")).GetRawText())!.AsObject();
            summary["url"] = await browser.Url();
            // The iframes, each with the frame locator a browser do target starts with.
            if (browser is CdpEngine framed && await framed.FrameSummaries() is { Count: > 0 } frames)
                summary["frames"] = frames;
            page = QaCommand.Prune(summary);
        }
        catch (Exception e) when (e is not QaUsage)
        {
            /* the page summary is optional: a dead or busy browser leaves it out */
        }
        var script = cache!.Script;
        var again = $"oml browser run {script}";
        var session = QaCache.InSession;
        return new JsonObject
        {
            ["step"] = n,
            ["instruction"] = QaUnique.Expand(instruction),
            ["reason"] = reason,
            ["key"] = QaCache.Id(key),
            ["page"] = page,
            ["uniques"] = QaUnique.Used(),
            ["do"] = midStep
                ? $"The page is part way through the step. Run {again} again: it stops at the start of step {n}; then do the step by one of the routes below."
                : $"Do this step yourself (you are the model; oml calls none), by one route below. oml records what you do; then run {again} again: oml replays it and saves the recording when the next check passes. Next time the step replays with no agent.",
            ["routes"] = new JsonObject
            {
                ["session"] = session
                    ? $"oml browser do <action> <target> [<text>] now, one per action (click, fill, select, check, uncheck, press <key> [<target>]), in this session's browser, which is at the start of step {n}; targets are locators such as role:button[name=\"Add\"], label:Todo, testid:save. oml records each. Then {again}."
                    : $"oml browser start (headless Edge), then {again} (it stops here again, in the session's browser), then oml browser do <action> <target> [<text>] per action (click, fill, select, check, uncheck, press <key> [<target>]). oml records each. Then {again}.",
                ["ownBrowser"] =
                    $"In your own built-in browser: run the snippet that oml browser recorder prints with your JavaScript tool in the app's page (then window.__omlRecording.clear() once), and again after every page load; do the step there; evaluate JSON.stringify(window.__omlRecording.take()) and write it to a file; then oml browser cache save --script {script} --step {n} <file>, then {again}.",
                ["attach"] =
                    "Only for a DevTools port the user opened for this: oml browser start --attach <port>, then as the session route.",
            },
            ["secrets"] =
                "Type a password only as \"$env:NAME\" or \"$account:<role>.password\" (browser do fill <target> \"$env:NAME\"); a recording never stores a secret's value.",
        };
    }

    JsonObject StrictPayload(int n, string instruction, string reason, string? file) => new()
    {
        ["step"] = n,
        ["instruction"] = instruction,
        ["reason"] = reason,
        ["recording"] = file,
        ["fix"] =
            $"--strict-cache never asks an agent. Run oml browser run {cache!.Script} without --strict-cache where an agent can do the step, then commit .oml/browser-cache/ with the script.",
    };

    // RunFile: the pending recording's check passed. Saved with its end anchors; the pending file goes.
    public async Task<string> SavePending()
    {
        var p = Pending!;
        Pending = null;
        if (!p.Moved && browser is CdpEngine cdp) p.End = await QaCache.Snapshot(cdp);
        var r = (JsonObject)p.Recording.DeepClone();
        r.Remove("uniques");
        r["anchors"] = QaCache.Delta(p.Start, p.End, cache!.BaseUrl, p.Secrets);
        r["saved"] = DateTime.Now.ToString("s");
        var file = cache.SavedFile(r["key"]!.GetValue<string>());
        QaCache.Write(file, r);
        File.Delete(p.File);
        File.Delete(cache.StaleFile(r["key"]!.GetValue<string>()));
        return file;
    }
}

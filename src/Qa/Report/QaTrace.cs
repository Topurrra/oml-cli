using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Qa.Cache;
using OmlCli.Qa.Engines;

namespace OmlCli.Qa.Report;

// What the page wrote to its console and the exceptions it threw, in order (CdpEngine.AppLog). Memory stays bounded:
// past MaxLines the later lines are only counted, and trace.md says so.
sealed class QaLog
{
    public readonly record struct Line(string Kind, string Text);
    public const int MaxLines = 20_000;
    public const int MaxLineChars = 2_000;
    readonly object gate = new();
    readonly List<Line> lines = [];
    public int Dropped { get; private set; }

    public int Mark { get { lock (gate) return lines.Count + Dropped; } }

    public void Add(string kind, string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length > MaxLineChars) t = t[..MaxLineChars]
            + $" ... [{t.Length - MaxLineChars} more characters not kept]";
        lock (gate) { if (lines.Count >= MaxLines) Dropped++; else lines.Add(new Line(kind, t)); }
    }

    public List<Line> Since(int mark) { lock (gate) return lines.Skip(Math.Max(0, mark)).ToList(); }
}

// trace.md: what a failed run (or any run, with --trace on) did, written so an AI agent can fix the test or the app.
// Per step: the step, the element it landed on (role and name), what changed on the screen (what appeared and vanished,
// QaCache.Delta), and at the first failure the screenshot and the screen as a tree. The app log (console, exceptions,
// failed requests) is at the end, with each line's step; it is capped as e2e caps it (200 errors and warnings, 100
// other lines) and says what it left out. A secret the script typed is replaced wherever it would show.
sealed class QaTrace(string script, Uri? baseUrl)
{
    public const int MaxErrors = 200, MaxOther = 100, MaxTree = 300;
    static readonly string[] Loud = ["error", "warning", "warn", "exception", "request"];

    readonly List<JsonObject> steps = [];
    readonly List<(int Step, string Kind, string Text)> log = [];
    JsonNode? previous;
    readonly List<string> files = []; // the actual and diff images of failed screenshot checks, copied next to trace.md
    JsonObject? failure;
    int logDropped;

    public bool Failed => failure is not null;

    // After a step has run (and failed or passed): its record, its screen delta and app log lines, and, the first time,
    // the evidence of a failure.
    public async Task Record(IQaEngine browser, int n, JsonObject result, IReadOnlyList<JsonObject> landed, int logMark,
        int seq, bool evidence)
    {
        var step = new JsonObject
        {
            ["n"] = n,
            ["do"] = result["do"]?.GetValue<string>(),
            ["ok"] = result["ok"]?.GetValue<bool>() == true,
            ["ms"] = result["ms"]?.GetValue<long>()
        };
        if (result["error"] is { } e) step["error"] = e.GetValue<string>();
        if (result["agent"] is not null) step["agent"] = true;
        if (result["soft"] is JsonArray soft) step["soft"] = soft.DeepClone();
        if (landed.Count > 0) step["landed"] = new JsonArray([.. landed.Select(d => (JsonNode)QaCache.Show(d))]);
        if (browser is CdpEngine cdp)
        {
            browser.OperationLimitMs = 5_000;
            try
            {
                var now = await QaCache.Snapshot(cdp);
                if (previous is not null && now is not null)
                {
                    var delta = QaCache.Delta(previous, now, baseUrl, []);
                    step["appeared"] =
                        new JsonArray(
                            [.. (delta["appeared"] as JsonArray ?? []).OfType<JsonObject>()
                                .Select(a => (JsonNode)(QaCache.Show(a) + QaCache.States(a)))]);
                    step["vanished"] =
                        new JsonArray(
                            [.. (delta["vanished"] as JsonArray ?? []).OfType<JsonObject>()
                                .Select(a => (JsonNode)(QaCache.Show(a) + QaCache.States(a)))]);
                }
                previous = now;
                if (now?["url"]?.GetValue<string>() is { } url)
                    step["url"] = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Path)
                    : url;
                foreach (var l in cdp.AppLog.Since(logMark)) log.Add((n, l.Kind, l.Text));
                if (evidence && failure is null)
                {
                    var tree = await cdp.E2e($"window.__omlE2e.tree('data-testid', {MaxTree})");
                    failure = new JsonObject
                    {
                        ["n"] = n,
                        ["error"] = step["error"]?.GetValue<string>()
                            ?? (step["soft"] as JsonArray)?.FirstOrDefault()?.GetValue<string>(),
                        ["screenshot"] = result["screenshot"]?.GetValue<string>(),
                        ["url"] = step["url"]?.GetValue<string>(),
                        ["total"] = tree.TryGetProperty("total", out var total) ? total.GetInt32() : null,
                        ["tree"] = tree.TryGetProperty("lines", out var ls)
                            ? new JsonArray([.. ls.EnumerateArray().Select(x => (JsonNode)x.GetString()!)]) : null,
                    };
                }
            }
            catch (Exception x) when (x is not QaUsage)
            {
                step["note"] = "the screen could not be read after this step: " + x.Message;
            }
            finally { browser.OperationLimitMs = 0; }
            foreach (var r in browser.Network.FailedSince(seq))
                log.Add((n, "request", $"{r.Method} {QaNetwork.Short(r.Url)} {(r.Failed ?? "HTTP " + r.Status)}"));
            logDropped = cdp.AppLog.Dropped;
        }
        else if (evidence && failure is null)
            failure = new JsonObject
            {
                ["n"] = n,
                ["error"] = step["error"]?.GetValue<string>()
                ?? (step["soft"] as JsonArray)?.FirstOrDefault()?.GetValue<string>(),
                ["screenshot"] = result["screenshot"]?.GetValue<string>()
            };
        if (result["notes"] is JsonArray notes) step["notes"] = notes.DeepClone();
        if (result["snapshots"] is JsonArray snapshots)
        {
            step["snapshots"] = snapshots.DeepClone();
            foreach (var s in snapshots.OfType<JsonObject>())
                foreach (var key in new[] { "actual", "diff" })
                    if (s[key]?.GetValue<string>() is { } f) files.Add(f);
        }
        steps.Add(step);
    }

    // The trace as Markdown. earlier: what the attempts before this one failed with (--retries); outcome: "failed",
    // "passed", "flaky".
    public string Render(string outcome, int attempt, int attempts, IReadOnlyList<string> earlier, string engine,
        IReadOnlyCollection<string> secrets)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"# Browser trace: {Path.GetFileName(script)}");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"- result: {outcome}{(attempts > 1 ? $" (attempt {attempt} of {attempts})" : "")}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- script: {script}");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"- base URL: {baseUrl?.AbsoluteUri ?? "none"}; engine: {engine}; written {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine(
            "- how to read: each step shows what it did, the element it landed on, and what appeared or vanished on the screen after it. The failing step has the screenshot and the screen as a tree. The app log is last.");
        if (engine != "cdp")
            sb.AppendLine(
                "- this run used UI Automation: no screen changes, app log or screen tree (they need the DevTools engine).");
        foreach (var line in earlier) sb.AppendLine(CultureInfo.InvariantCulture, $"- earlier attempt: {line}");
        sb.AppendLine();
        sb.AppendLine("## Steps");
        sb.AppendLine();
        foreach (var s in steps)
        {
            var ok = s["ok"]!.GetValue<bool>();
            var soft = s["soft"] as JsonArray;
            var what = s["do"]?.GetValue<string>() ?? "";
            if (what.Length > 200) what = what[..200] + $" ... [{what.Length - 200} more characters]";
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"{s["n"]}. {what} - {(s["agent"] is not null ? "waiting for the agent" : ok ? soft is { Count: > 0 } ? "ok, with soft failures" : "ok" : "FAILED")} ({s["ms"]} ms)");
            if (s["landed"] is JsonArray l && l.Count > 0)
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"   - landed on: {string.Join("; ", l.Select(x => x!.GetValue<string>()))}");
            if (s["url"] is { } url) sb.AppendLine(CultureInfo.InvariantCulture, $"   - page: {url}");
            if (s["appeared"] is JsonArray a && a.Count > 0)
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"   - appeared: {string.Join("; ", a.Select(x => x!.GetValue<string>()))}");
            if (s["vanished"] is JsonArray v && v.Count > 0)
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"   - vanished: {string.Join("; ", v.Select(x => x!.GetValue<string>()))}");
            if (s["error"] is { } err)
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"   - error: {err.GetValue<string>().Replace("\n", "\n     ")}");
            if (soft is not null) foreach (var m in soft)
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"   - soft failure: {m!.GetValue<string>().Replace("\n", "\n     ")}");
            if (s["notes"] is JsonArray notes) foreach (var m in notes)
                sb.AppendLine(CultureInfo.InvariantCulture, $"   - note: {m!.GetValue<string>()}");
            if (s["note"] is { } note) sb.AppendLine(CultureInfo.InvariantCulture, $"   - {note.GetValue<string>()}");
            if (s["snapshots"] is JsonArray snaps)
                foreach (var m in snaps.OfType<JsonObject>())
                    sb.AppendLine(
                        FormattableString.Invariant(
                            $"   - screenshot {JsonSerializer.Serialize(m["name"]?.GetValue<string>())}: {m["status"]?.GetValue<string>()}; baseline {m["baseline"]?.GetValue<string>()}")
                        + (m["actual"] is { } act ? $"; actual: {Path.GetFileName(act.GetValue<string>())}" : "")
                            + (m["diff"] is { } dif ? $"; diff: {Path.GetFileName(dif.GetValue<string>())}" : "")
                            + (m["actual"] is not null ? " (next to this file)" : ""));
        }
        if (failure is not null)
        {
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"## The failure, at step {failure["n"]}");
            sb.AppendLine();
            sb.AppendLine(failure["error"]?.GetValue<string>() ?? "");
            sb.AppendLine();
            if (failure["screenshot"] is { } shot)
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"- screenshot: {Path.GetFileName(shot.GetValue<string>())} (next to this file)");
            if (failure["url"] is { } fu)
                sb.AppendLine(CultureInfo.InvariantCulture, $"- page: {fu.GetValue<string>()}");
            if (failure["tree"] is JsonArray tree)
            {
                var total = failure["total"]?.GetValue<int>() ?? tree.Count;
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"- the screen as a tree ({tree.Count} of {total} elements with a role, name or test id; hidden ones are not listed{(total > tree.Count ? $"; the other {total - tree.Count} were left out, ask for a narrower look with oml browser page" : "")}):");
                sb.AppendLine();
                sb.AppendLine("```");
                foreach (var line in tree) sb.AppendLine(line!.GetValue<string>());
                sb.AppendLine("```");
            }
        }
        AppendLog(sb);
        return Scrub(sb.ToString(), secrets);
    }

    void AppendLog(StringBuilder sb)
    {
        sb.AppendLine();
        sb.AppendLine("## App log");
        sb.AppendLine();
        if (log.Count == 0 && logDropped == 0)
        {
            sb.AppendLine("Nothing: no console output, exception or failed request.");
            return;
        }
        bool IsLoud((int Step, string Kind, string Text) l) => Loud.Contains(l.Kind);
        var loud = log.Where(IsLoud).ToList();
        var other = log.Where(l => !IsLoud(l)).ToList();
        sb.AppendLine(
            "Console errors and warnings, exceptions, failed requests and 4xx/5xx answers, then every other console line; each with its step.");
        sb.AppendLine();
        foreach (var l in loud.Take(MaxErrors))
            sb.AppendLine(CultureInfo.InvariantCulture, $"- step {l.Step} [{l.Kind}] {l.Text.Replace("\n", " | ")}");
        if (loud.Count > MaxErrors)
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"- {loud.Count - MaxErrors} more errors and warnings were left out (the cap is {MaxErrors}); they came in steps {string.Join(", ", loud.Skip(MaxErrors).Select(l => l.Step).Distinct())}.");
        if (other.Count > 0) sb.AppendLine();
        foreach (var l in other.Take(MaxOther))
            sb.AppendLine(CultureInfo.InvariantCulture, $"- step {l.Step} [{l.Kind}] {l.Text.Replace("\n", " | ")}");
        if (other.Count > MaxOther)
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"- {other.Count - MaxOther} more console lines were left out (the cap is {MaxOther}); they came in steps {string.Join(", ", other.Skip(MaxOther).Select(l => l.Step).Distinct())}.");
        if (logDropped > 0)
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"- {logDropped} console lines after the first {QaLog.MaxLines} of the whole run were not even kept.");
    }

    // A typed secret is replaced wherever it shows. A short one (under 4 characters) only as a whole word, so the trace
    // stays readable.
    public static string Scrub(string text, IEnumerable<string> secrets)
    {
        foreach (var s in secrets.Where(s => s.Length > 0).Distinct().OrderByDescending(s => s.Length))
            text = s.Length >= 4 ? text.Replace(s, "***")
                : Regex.Replace(text, @"(?<![\p{L}\p{N}])" + Regex.Escape(s) + @"(?![\p{L}\p{N}])", "***");
        return text;
    }

    // trace.md in the folder (created). The failing step's screenshot is copied next to it when it lives elsewhere.
    public string Write(string folder, string markdown)
    {
        Directory.CreateDirectory(folder);
        if (failure?["screenshot"]?.GetValue<string>() is { } shot && File.Exists(shot)
            && !string.Equals(Path.GetDirectoryName(Path.GetFullPath(shot)), Path.GetFullPath(folder),
                StringComparison.OrdinalIgnoreCase))
            File.Copy(shot, Path.Combine(folder, Path.GetFileName(shot)), overwrite: true);
        foreach (var f in files.Distinct())
            if (File.Exists(f)
                && !string.Equals(Path.GetDirectoryName(Path.GetFullPath(f)), Path.GetFullPath(folder),
                    StringComparison.OrdinalIgnoreCase))
                File.Copy(f, Path.Combine(folder, Path.GetFileName(f)), overwrite: true);
        var file = Path.Combine(folder, "trace.md");
        File.WriteAllText(file, markdown);
        return Path.GetFullPath(file);
    }
}

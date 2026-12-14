using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Qa.Engines;

namespace OmlCli.Qa.Runner;

sealed partial class QaRunner
{
    // Returns the network sequence the step's problems count from: after a retry, the first 404 is not one.
    async Task<int> Open(JsonElement value, int seq, JsonArray notes)
    {
        var text = value.GetString() ?? throw new QaUsage("open: give a screen name or URL.");
        var url = Uri.TryCreate(text, UriKind.Absolute, out var abs)
            && abs.Scheme.StartsWith("http", StringComparison.Ordinal) ? abs
            : baseUrl is not null ? new Uri(baseUrl, text.TrimStart('/'))
            : throw new QaUsage($"open: \"{text}\" is not a full URL; give baseUrl in the file or --base-url.");
        if (baseUrl is not null && !url.Host.Equals(baseUrl.Host, StringComparison.OrdinalIgnoreCase))
            throw new QaUsage(
                $"open: {url.Host} is not the host of baseUrl ({baseUrl.Host}). A browser script stays on one environment.");
        await browser.Navigate(url.AbsoluteUri);
        // A Traditional Web screen's address ends in .aspx (Orders.aspx); a Reactive one has none. A bare screen name
        // that gets a 404 is tried once more as <name>.aspx.
        if (baseUrl is not null && BareScreen.IsMatch(text))
        {
            await browser.WaitReady(Math.Max(timeoutMs, 30_000));
            var page = url.AbsoluteUri.Split('?', '#')[0];
            if (browser.Network.FailedSince(seq)
                .Any(r => r.Status == 404
                    && string.Equals(r.Url.Split('?', '#')[0], page, StringComparison.OrdinalIgnoreCase)))
            {
                var again = browser.Network.Seq;
                await browser.Navigate(new Uri(baseUrl, text.TrimStart('/') + ".aspx").AbsoluteUri);
                notes.Add(
                    $"{text} gave 404; opened {text}.aspx (Traditional Web). Write \"{text}.aspx\" to skip the first try.");
                return again;
            }
        }
        return seq;
    }

    static readonly System.Text.RegularExpressions.Regex BareScreen = new(@"^/?[A-Za-z_][A-Za-z0-9_]*$");

    async Task Click(JsonElement value, JsonElement step)
    {
        var (target, nth) = Target(value);
        var at = await Locate(target, nth, field: false, actionable: true);
        var what = $"{target} {at.GetProperty("el")}";
        if (Destructive.IsMatch(what) && !(step.TryGetProperty("allowDestructive", out var ok) && ok.GetBoolean()))
            throw new QaFailure(
                $"click {target}: looks destructive ({at.GetProperty("el")}). Add \"allowDestructive\": true to this step if it is meant, on test data only.");
        await browser.Activate(at);
    }

    async Task Fill(JsonElement value, JsonArray notes)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new QaUsage("fill: give an object of target and text, such as {\"Input_Name\": \"Ana\"}.");
        var typed = new List<(string Target, int? Nth, string Text, bool Secret)>();
        foreach (var field in value.EnumerateObject())
        {
            NextTarget();
            var (text, secret) = Value(field.Value);
            if (secret) Secrets.Add(text);
            var (target, nth) = Target(field.Name);
            var at = await Locate(target, nth, field: true, actionable: true);
            if (at.TryGetProperty("kind", out var kind) && kind.GetString() == "select")
            {
                await Choose(target, text);
                continue;
            }
            await browser.Type(text);
            if (kind.ValueKind == JsonValueKind.String && kind.GetString() is "number" or "date" or "time") continue;
            // the field reformats
            var now = await ReadBack(text);
            if (now != text)
                throw new QaFailure(
                    $"fill {target}: the field shows {(secret ? "other text" : Quote(now))} after typing {(secret ? "the secret" : Quote(text))}. A mask, max length or script changed it.");
            typed.Add((target, nth, text, secret));
        }
        // A screen that loads its record late (a data action finishing after the form showed) puts the old value back
        // over what was typed. Once the screen settles, check every field again and type once more where it was reset.
        await browser.WaitReady(timeoutMs);
        foreach (var (target, nth, text, secret) in typed)
        {
            NextTarget();
            await Locate(target, nth, field: true, actionable: false);
            if (await ReadBack(text) == text) continue;
            notes.Add(
                $"{target} was reset by the screen after typing (its data loaded later); typed again. A user who types fast loses this text.");
            await Locate(target, nth, field: true, actionable: true);
            await browser.Type(text);
            if (await ReadBack(text) is var again && again != text)
                throw new QaFailure(
                    $"fill {target}: the screen reset the field twice; it shows {(secret ? "other text" : Quote(again))}.");
        }
    }

    // The value a field reports can trail the change for a moment (UI Automation): read it back for up to a second.
    async Task<string> ReadBack(string expected)
    {
        var now = "";
        for (var wait = Stopwatch.StartNew(); wait.ElapsedMilliseconds < 1_000; await Task.Delay(50))
            if ((now = (await browser.Helper("valueOfLast")).ToString()) == expected) break;
        return now;
    }

    async Task Select(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new QaUsage(
                "select: give an object of dropdown and option text, such as {\"Dropdown_Role\": \"Admin\"}.");
        foreach (var field in value.EnumerateObject())
        {
            NextTarget();
            var (target, nth) = Target(field.Name);
            await Locate(target, nth, field: true, actionable: true);
            await Choose(target, Value(field.Value).Text);
        }
    }

    async Task Choose(string target, string option)
    {
        var r = await browser.Helper("selectLast", option);
        if (r.TryGetProperty("error", out var error))
            throw new QaFailure(
                $"select {target}: {error.GetString()}{(r.TryGetProperty("options", out var o) ? "; options: " + string.Join(", ", o.EnumerateArray().Select(x => x.GetString())) : "")}.");
    }

    // "Enter", or {"key": "Enter", "target": <a target>}: the key goes to that element, which is focused first.
    async Task Press(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("key", out var key)
            && value.TryGetProperty("target", out var on))
        {
            var (target, nth) = Target(on);
            await Locate(target, nth, field: false, actionable: true);
            await browser.Helper("focusLast");
            await browser.Press(key.GetString() ?? throw new QaUsage("press: \"key\" is a key such as \"Enter\"."));
            return;
        }
        await browser.Press(value.ValueKind == JsonValueKind.String ? value.GetString()!
            : throw new QaUsage("press: give a key such as \"Enter\", or {\"key\": \"Enter\", \"target\": <target>}."));
    }

    // {"check": <target>} / {"uncheck": <target>}: a checkbox, radio button or switch (a native input, or a control
    // with aria-checked) is clicked once if it is not in the wanted state, and then its state is read until it shows,
    // up to the timeout: an app that commits the state after a request or a timer shows it late. A control that left
    // the page by the first read took the click (an app that swaps a picked radio for its summary, or navigates on
    // change) and counts as done; one that leaves later, or a native box that left in the old state, fails. A box drawn
    // by its label (an input with no box of its own) is clicked through the label.
    async Task Check(JsonElement value, bool want)
    {
        var verb = want ? "check" : "uncheck";
        if (browser.Mode != "cdp")
            throw new QaUsage(
                $"{verb}: needs the DevTools engine (the checked state is read from the page); this run uses UI Automation. Use click.");
        var (target, nth) = Target(value);
        var at = await Locate(target, nth, field: false, actionable: true);
        var state = await browser.Helper("stateOfLast");
        if (state.GetProperty("state").ValueKind == JsonValueKind.Null)
            throw new QaFailure(
                $"{verb} {target}: it is not a checkbox, radio button or switch (an input of those types, or an element with aria-checked).");
        if (state.GetProperty("state").GetBoolean() == want) return;
        if (!want && state.GetProperty("radio").GetBoolean())
            throw new QaFailure(
                $"uncheck {target}: a radio button cannot be cleared; check another radio button of its group.");
        await browser.Activate(at);
        var read = false;
        await Until(async () =>
        {
            var now = await browser.Helper("stateOfLast");
            if (now.GetProperty("gone").GetBoolean())
            {
                if (read)
                    return $"{verb} {target}: the control left the page after the click, before it showed the new state";
                // Gone at the first read: the click did its work. A native box says what it held when it left.
                if (now.GetProperty("native").GetBoolean() && now.GetProperty("state").ValueKind != JsonValueKind.Null
                    && now.GetProperty("state").GetBoolean() != want)
                    throw new QaFailure(
                        $"{verb} {target}: the click left the control {(want ? "unchecked" : "checked")} and it left the page.");
                return null;
            }
            read = true;
            return now.GetProperty("state").ValueKind != JsonValueKind.Null
                && now.GetProperty("state").GetBoolean() == want ? null
                : $"{verb} {target}: clicked, but its checked state did not become {want.ToString().ToLowerInvariant()}";
        });
    }

    // {"upload": {"target": <a target>, "files": ["a.pdf", ...]}}: a file input (found even when it is hidden behind a
    // styled button) takes the files; any other target is clicked, and the file chooser it opens takes them. Paths are
    // relative to the folder oml runs in. They must be files that exist; oml reads none of them, the browser reads them
    // when the page sends them. "files": [] clears the input.
    async Task Upload(JsonElement value)
    {
        if (browser.Mode != "cdp")
            throw new QaUsage(
                "upload: needs the DevTools engine (a file chooser); this run uses UI Automation. Run with --engine cdp.");
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("target", out _)
            || !value.TryGetProperty("files", out var list))
            throw new QaUsage("upload: give {\"target\": <a target>, \"files\": [\"path\", ...]}.");
        var files = (list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().Select(f => f.GetString())
            : [list.GetString()])
            .Select(f => FileAt(f ?? throw new QaUsage("upload: \"files\" is a list of paths."))).ToList();
        var (target, nth) = Target(value);
        await Locate(target, nth, field: false, actionable: false);
        if ((await browser.Helper("fileInputOfLast")).ValueKind == JsonValueKind.Object)
        {
            await browser.SetFiles(files);
            return;
        }
        if (files.Count == 0)
            throw new QaFailure($"upload {target}: it is not a file input, and there is no chooser to clear.");
        var at = await Locate(target, nth, field: false, actionable: true);
        await browser.ChooseFiles(at, files, timeoutMs);
    }

    // The full path of a file that exists (not a folder). A usage error when it does not: the script is wrong, not the
    // page.
    static string FileAt(string path)
    {
        var full = Path.GetFullPath(path);
        if (Directory.Exists(full)) throw new QaUsage($"upload: {full} is a folder; give the files themselves.");
        if (!File.Exists(full)) throw new QaUsage($"upload: no file at {full}.");
        return full;
    }

    // {"drag": {"from": <target>, "to": <target>}}: press on the first, move through two points between, release on the
    // second. The second is measured again after the press, since an app may rearrange on it.
    async Task Drag(JsonElement value)
    {
        if (browser.Mode != "cdp")
            throw new QaUsage(
                "drag: needs the DevTools engine (a pointer); this run uses UI Automation. Run with --engine cdp.");
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("from", out var from)
            || !value.TryGetProperty("to", out var to))
            throw new QaUsage("drag: give {\"from\": <target>, \"to\": <target>}.");
        var (source, sourceNth) = Target(from);
        var (drop, dropNth) = Target(to);
        var at = await Locate(source, sourceNth, field: false, actionable: true);
        await browser.Drag(at, () => Locate(drop, dropNth, field: false, actionable: true, enabled: false));
    }

    async Task Wait(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            await Task.Delay(Math.Clamp(value.GetInt32(), 0, 60_000));
            return;
        }
        var text = value.GetString() ?? throw new QaUsage("wait: give milliseconds or a text to wait for.");
        await Until(async () => (await browser.Helper("text"))
            .GetString()!.Contains(text, StringComparison.OrdinalIgnoreCase) ? null
            : $"the text {Quote(text)} did not appear");
    }

    // A person takes over for what an agent must not do: log in, an MFA code. The window comes to the front, one
    // "attention" line says what to do, and the run goes on when "until" holds (the URL contains a text, or a target
    // is visible) or the person presses Enter (only when there is a terminal). oml never sees what they type.
    async Task<string> Handoff(JsonElement value, JsonElement step)
    {
        var what = value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } w ? w : "log in";
        var until = step.TryGetProperty("until", out var u) ? u : default;
        var hasUntil = until.ValueKind == JsonValueKind.Object;
        if (until.ValueKind != JsonValueKind.Undefined && (!hasUntil || !until.EnumerateObject().Any()
            || until.EnumerateObject()
                .Any(p => p.Name is not ("url" or "visible") || p.Value.ValueKind != JsonValueKind.String)))
            throw new QaUsage(
                "handoff: \"until\" is {\"url\": \"<part of the URL after login>\"} or {\"visible\": \"<widget, text:<text> or css:<selector>>\"}.");
        var limit = !step.TryGetProperty("timeout", out var t) ? HandoffMs
            : t.TryGetInt32(out var ms) && ms > 0 ? ms
                : throw new QaUsage("handoff: \"timeout\" is a number of milliseconds.");
        var who = person ?? QaHandoff.FromConsole();
        if (!hasUntil && who.Enter is null)
            throw new QaUsage(
                "handoff: there is no terminal to press Enter in. Give \"until\" ({\"url\": \"...\"} or {\"visible\": \"...\"}) so oml sees when the person is done, and a \"timeout\" in ms.");
        if (!browser.Visible)
            throw new QaUsage(
                "handoff: nobody can see this browser. Run with --headed, or attach to your own Chrome (oml browser start --attach).");
        // The window shows anyway; the check below says if nobody can see it.
        if (browser is CdpEngine cdp) await cdp.Cdp.TrySend("Page.bringToFront");
        string url;
        try { url = await browser.Url(); } catch (Exception e) when (e is not QaUsage) { url = ""; }
        who.Attention(new JsonObject
        {
            ["attention"] = !hasUntil ? $"{what} in the browser window, then press Enter"
                : $"{what} in the browser window; oml goes on when it is done"
                    + (who.Enter is null ? "" : " (or press Enter)"),
            // No query string: a login URL can carry a one-time code or state.
            ["url"] = Uri.TryCreate(url, UriKind.Absolute, out var page) ? page.GetLeftPart(UriPartial.Path) : null,
            ["until"] = hasUntil ? JsonNode.Parse(until.GetRawText()) : null,
            ["timeoutMs"] = limit,
        }.ToJsonString());
        using var stop = new CancellationTokenSource();
        var pressed = who.Enter?.Invoke(stop.Token) ?? Task.Delay(Timeout.Infinite, stop.Token);
        var clock = Stopwatch.StartNew();
        try
        {
            string? problem = null;
            while (!pressed.IsCompletedSuccessfully)
            {
                if (hasUntil && (problem = await Holds(until)) is null) return "until";
                if (clock.ElapsedMilliseconds > limit)
                    throw new QaFailure(
                        $"handoff {what}: not done in {limit} ms ({problem ?? "Enter was not pressed"}).");
                if (pressed.IsCompleted) await Task.Delay(500);
                else await Task.WhenAny(pressed, Task.Delay(500, stop.Token));
            }
        }
        finally { stop.Cancel(); }
        if (hasUntil) await Until(() => Holds(until));   // Enter pressed: the condition must hold now too
        return "enter";
    }

    async Task<string?> Holds(JsonElement until)
    {
        try
        {
            if (until.TryGetProperty("url", out var url)
                && !(await browser.Url()).Contains(url.GetString()!, StringComparison.OrdinalIgnoreCase))
                return $"the URL does not contain {Quote(url.GetString()!)} yet";
            if (until.TryGetProperty("visible", out var v))
            {
                var at = await browser.Helper("locate", v.GetString(), null, false);
                if (!at.TryGetProperty("ambiguous", out _)
                    && !(at.TryGetProperty("found", out var f) && f.GetInt32() > 0
                        && at.GetProperty("visible").GetBoolean()))
                    return $"{v.GetString()} is not visible yet";
            }
            return null;
        }
        // A navigation (the login redirects) replaces the page while oml reads it: not yet.
        catch (Exception e) when (e is CdpException or QaFailure or InvalidOperationException or KeyNotFoundException)
        {
            return "the page is changing";
        }
    }

    // Any DevTools method on oml's page (see CdpEngine.RawRefusal for what is refused).
    async Task<JsonNode?> Raw(JsonElement value, JsonElement step)
    {
        if (browser is not CdpEngine cdp)
            throw new QaUsage("raw: needs the DevTools engine; this run uses UI Automation.");
        var method = value.ValueKind == JsonValueKind.String ? value.GetString()!
            : throw new QaUsage("raw: give a DevTools method name, such as \"Page.reload\".");
        var parameters = step.TryGetProperty("params", out var p) ? p : default;
        if (parameters.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
            throw new QaUsage("raw: \"params\" is an object.");
        return QaCommand.RawResult(await cdp.Raw(method, parameters));
    }
}

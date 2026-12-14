using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Qa.Engines;
using OmlCli.Shared.Terminal;

namespace OmlCli.Qa.Cache;

// `oml browser record <url> [--out <script.jsonc>]`: opens the app in a visible window and writes a browser script from
// what a person does there. Each click becomes a click step with the widget Name (or text: label) the page helper
// gives; text typed and options picked before it become fill and select steps (from the field values before and after);
// a click that changes the screen gets "expect screen", one that shows a feedback message gets "expect feedback". A
// password field is written as "$env:APP_PASSWORD", never its value. Ends when the window closes or on Ctrl+C.
static class QaRecorder
{
    public static async Task<int> Run(string url, QaCommand.Settings o)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !uri.Scheme.StartsWith("http", StringComparison.Ordinal))
            throw new QaUsage($"{url} is not an http(s) URL.");
        var file = Path.GetFullPath(o.Get("--out") ?? "browser-recorded.jsonc");
        if (File.Exists(file)) throw new QaUsage($"{file} exists. Give a new --out file.");
        MouseHook.PerMonitorDpi();
        var (browser, note) = await QaCommand.Engine(o, o.Int("--width", 1366), o.Int("--height", 900), headed: true);
        using var _ = browser;
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

        await browser.Navigate(uri.AbsoluteUri);
        await browser.WaitReady(30_000);
        var start = new Uri(await browser.Url());
        // baseUrl is the module's root (https://host/Module/); steps open screens relative to it.
        var module = start.AbsolutePath.Trim('/').Split('/')[0];
        var baseUrl = new Uri($"{start.Scheme}://{start.Authority}/{module}/");
        var screen = Screen(start);
        var steps = new JsonArray {
            new JsonObject { ["open"] = Relative(baseUrl, start),
                ["expect"] = new JsonObject { ["screen"] = screen } } };
        var values = await Look(browser);
        var notes = new List<string>();
        // The locator of a field inside an iframe by its key (its frame path and place), from the click that went into
        // it.
        var locators = new Dictionary<string, string>();
        // Fields the person clicked into. Only their changes are recorded: a screen that loads its record late also
        // changes fields, and those are not the person's input.
        var touched = new HashSet<string>();
        Console.Error.WriteLine(
            $"Recording {start}. Use the app in the window. Close the window, or press Ctrl+C here, to write {file}.");

        while (true)
        {
            var click = await browser.NextClick(stop.Token);
            if (click is not { } c)
            {
                // Ctrl+C with the window still open: keep what was typed after the last click.
                if (browser.Alive && stop.IsCancellationRequested)
                    try { AddChanges(steps, values, await Look(browser), touched, notes, locators); }
                    catch (Exception e) when (e is QaFailure or CdpException)
                    {
                        /* the window closed: what was recorded stands */
                    }
                break;
            }
            AddChanges(steps, values, Inputs(c.GetProperty("inputs")), touched, notes, locators);
            values = Inputs(c.GetProperty("inputs"));
            if (c.TryGetProperty("unnamed", out var unnamed))
            {
                notes.Add(
                    $"A click inside an iframe was not recorded ({unnamed.GetString()}). Add it by hand with a frame locator, such as frame:#pay >> role:button[name=\"Pay\"].");
                continue;
            }
            var key = c.GetProperty("target").GetString()!;
            // A click inside an iframe comes with the whole locator (frame path included); a page's own target is the
            // widget Name.
            var target = c.TryGetProperty("locator", out var loc) && loc.GetString() is { } named ? named : key;
            if (c.GetProperty("field").GetBoolean()) { touched.Add(key); locators[key] = target; continue; }
            // a click into a field only focuses it; its text comes as a fill
            var step = new JsonObject { ["click"] = target };
            if (target.Contains("delete", StringComparison.OrdinalIgnoreCase)
                || target.Contains("remove", StringComparison.OrdinalIgnoreCase)
                || (c.TryGetProperty("text", out var t) && t.GetString() is { } text
                    && (text.Contains("delete", StringComparison.OrdinalIgnoreCase)
                        || text.Contains("remove", StringComparison.OrdinalIgnoreCase))))
                step["allowDestructive"] = true;
            steps.Add(step);
            Console.Error.WriteLine($"  click {target}");
            try { (screen, values) = await Settled(browser, step, screen, touched); }
            catch (Exception e) when (e is QaFailure or CdpException) { } // window closed or screen did not settle
        }

        var qa = new JsonObject { ["baseUrl"] = baseUrl.AbsoluteUri, ["steps"] = steps };
        var header =
            $"// Recorded by oml browser record from {start} on {DateTime.Now:yyyy-MM-dd HH:mm}. Check the steps, add expectations, and run it with oml browser run.\n";
        await File.WriteAllTextAsync(file, header + qa.ToJsonString(JsonOutput.EscapedIndented) + "\n");
        TerminalOutput.PrintObject(new { file, steps = steps.Count, engine = browser.Mode, engineNote = note, notes });
        return 0;
    }

    // After a click: waits for the screen to settle, then adds what the click did (a new screen, a feedback message) to
    // its step as "expect". Returns the screen the browser is on now and the fields as they are.
    static async Task<(string Screen, Dictionary<string, Field> Values)> Settled(IQaEngine browser, JsonObject step,
        string screen, HashSet<string> touched)
    {
        // The click is seen when the button goes down; the app acts when it comes up. Give it that moment to
        // start its screen change, then the ready wait sees the transition (UiaPage.ScreenSettled).
        await Task.Delay(400);
        await browser.WaitReady(15_000);
        var now = Screen(new Uri(await browser.Url()));
        var expect = new JsonObject();
        if (now != screen) { expect["screen"] = screen = now; touched.Clear(); }
        var feedback = (await browser.Helper("feedback")).EnumerateArray().FirstOrDefault();
        if (feedback.ValueKind == JsonValueKind.Object)
            expect["feedback"] = feedback.GetProperty("type").GetString();
        if (expect.Count > 0) step["expect"] = expect;
        return (screen, await Look(browser));
    }

    static string Screen(Uri u)
    {
        var path = u.AbsolutePath.TrimEnd('/');
        return Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
    }

    static string Relative(Uri baseUrl, Uri u) => Uri.UnescapeDataString(baseUrl.MakeRelativeUri(u).ToString());

    sealed record Field(string Type, string Value);

    static Dictionary<string, Field> Inputs(JsonElement inputs)
    {
        var map = new Dictionary<string, Field>();
        foreach (var i in inputs.EnumerateArray())
            if (i.TryGetProperty("target", out var t) && t.GetString() is { } target)
                map[target] =
                    new Field(i.TryGetProperty("type", out var ty) ? ty.GetString() ?? "text" : "text",
                        i.TryGetProperty("value", out var v) ? v.ToString() : "");
        return map;
    }

    // Fields the person clicked into whose value changed between two looks at the screen: one fill step (texts) and
    // one select step (dropdowns). Other changed fields go to the notes (typed after Tab, or set by the screen).
    // The fields of the page and of every iframe in it as they are now.
    static async Task<Dictionary<string, Field>> Look(IQaEngine browser)
    {
        var map = Inputs((await browser.Helper("summary")).GetProperty("inputs"));
        var frames = await browser.FrameInputs();
        if (frames.Count > 0) foreach (var (k, v) in Inputs(JsonElement.Parse(frames.ToJsonString()))) map[k] = v;
        return map;
    }

    static void AddChanges(JsonArray steps, Dictionary<string, Field> before, Dictionary<string, Field> after,
        HashSet<string> touched, List<string> notes, Dictionary<string, string> locators)
    {
        var fill = new JsonObject();
        var select = new JsonObject();
        foreach (var (key, field) in after)
        {
            if (before.TryGetValue(key, out var old) && old.Value == field.Value) continue;
            if (!before.ContainsKey(key) && field.Value.Length == 0) continue;
            // A field inside an iframe is named by the locator of the click that went into it.
            var target = locators.GetValueOrDefault(key, key);
            if (!touched.Remove(key))
            {
                var note =
                    $"{target} changed without a click into it and was not recorded (the screen set it, or it was reached with Tab). Add it by hand if you typed it.";
                if (!notes.Contains(note)) notes.Add(note);
                continue;
            }
            if (field.Type == "select") select[target] = field.Value;
            else if (field.Type == "password")
            {
                fill[target] = "$env:APP_PASSWORD";
                notes.Add($"{target} is a password field: set APP_PASSWORD before you run the file.");
            }
            else fill[target] = field.Value;
        }
        if (fill.Count > 0)
        {
            steps.Add(new JsonObject { ["fill"] = fill });
            Console.Error.WriteLine($"  fill {string.Join(", ", fill.Select(f => f.Key))}");
        }
        if (select.Count > 0)
        {
            steps.Add(new JsonObject { ["select"] = select });
            Console.Error.WriteLine($"  select {string.Join(", ", select.Select(f => f.Key))}");
        }
    }
}

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Core.Commands;
using OmlCli.Shared;
using OmlCli.Shared.Studio;

namespace OmlCli.Core.StudioLink;

// Service Studio's window through UI Automation: `oml studio tabs`, `close`, `focus` and `oml publish <file> --close`.
// Service Studio's MCP server has no tool for this. The automation runs in Windows PowerShell, which is part of
// Windows, so oml needs no new dependency. A tab's label is a Text element inside the tab's bounds ("* MCP_Core
// (OUIAI)": "* " means unsaved, the part in brackets is the application). The decisions are pure (StudioTabs), so the
// self-test runs them.
static class StudioTabs
{
    internal sealed record Tab(long Window, int Index, string? Label);

    // "* MCP_API (OUIAI)" -> ("MCP_API", "OUIAI", unsaved: true).
    internal static (string module, string? app, bool unsaved) ParseLabel(string label)
    {
        var text = label.Trim();
        var unsaved = text.StartsWith("* ", StringComparison.Ordinal);
        if (unsaved) text = text[2..].Trim();
        var bracket = Regex.Match(text, @"^(.+?)\s+\(([^()]+)\)$");
        return bracket.Success ? (bracket.Groups[1].Value, bracket.Groups[2].Value, unsaved) : (text, null, unsaved);
    }

    // The one tab of a module, or why oml will not touch any tab. The match is exact: a near match is another module.
    internal static (Tab? tab, string? refusal) Pick(IReadOnlyList<Tab> tabs, string module)
    {
        var hits = tabs.Where(t => t.Label is not null && ParseLabel(t.Label).module == module).ToList();
        if (hits.Count > 1)
            return (
                null,
                $"{hits.Count} tabs are labelled '{module}': {string.Join("; ", hits.Select(t => $"tab {t.Index} \"{t.Label}\""))}. oml cannot tell them apart, so it closed nothing. Close the one you mean in Service Studio (right-click its tab, Close), then run this again.");
        if (hits.Count == 0)
            return (
                null,
                $"No tab has the label '{module}' (labels read: {string.Join(", ", tabs.Select(t => t.Label ?? "(none)"))}). oml closed nothing.");
        return ParseLabel(hits[0].Label!).unsaved
            ? (
                null,
                $"'{module}' has unsaved changes (tab {hits[0].Index} \"{hits[0].Label}\" is marked \"* \"). Closing it shows a save prompt that oml cannot answer, so oml closed nothing. Save or publish it in Service Studio first.")
            : (hits[0], null);
    }

    // After the close: the module must be gone and every other module still open.
    internal static string? CheckAfter(
        string module, IReadOnlyCollection<string> before, IReadOnlyCollection<string> after)
    {
        var lost = before.Where(n => n != module && !after.Contains(n)).ToList();
        if (lost.Count > 0)
            return $"Other modules also closed: {string.Join(", ", lost)}. Open them again in Service Studio.";
        return after.Contains(module)
            ? $"'{module}' is still open in Service Studio. Look at Service Studio: it may show a message." : null;
    }

    internal const string NoTabNext =
        "No module is open in Service Studio. Open one: oml studio open <Module>, or Open from Environment in Service Studio.";

    // Why there is nothing to read, or null: Service Studio does not run, or runs with no window oml found. A window
    // with no module tab is not an error (Service Studio starts that way): oml studio tabs answers an empty list.
    internal static string? NoWindow(int processes, int windows, int tabs) =>
        processes == 0 ? "Service Studio is not running (no ServiceStudio process). Run `oml studio start`."
        : windows == 0 && tabs == 0
            ? $"Service Studio is running ({processes} ServiceStudio process{(processes == 1 ? "" : "es")}), but no Service Studio window was found: it may still be starting, or show only a dialog or the sign-in. Look at Service Studio, then run this again."
        : null;

    // The number of Service Studio windows the scan found (with or without module tabs). An older scan without the
    // count: the windows that have tabs.
    internal static int Windows(JsonNode? scan) =>
        scan?["studioWindows"] is JsonValue v && v.TryGetValue<int>(out var n)
            ? Math.Max(n, (scan["windows"] as JsonArray)?.Count ?? 0)
        : (scan?["windows"] as JsonArray)?.Count ?? 0;

    internal static List<Tab> Read(JsonNode? scan) =>
        (scan?["windows"] as JsonArray ?? new()).SelectMany(w => (w?["tabs"] as JsonArray ?? new()).Select(t =>
            new Tab(w!["window"]!.GetValue<long>(), t!["index"]!.GetValue<int>(), t["label"]?.GetValue<string>())))
                .ToList();

    internal static (List<(int index, string? label, string module, string? app, bool unsaved)> tabs, int windows)? ReadBridgeStatus(JsonNode? status)
    {
        if (status is not JsonObject obj) return null;
        var rawTabs = obj["Tabs"] as JsonArray;
        var rawWindows = obj["Windows"] as JsonArray;
        var tabs = new List<(int, string?, string, string?, bool)>();
        if (rawTabs is not null)
        {
            for (var i = 0; i < rawTabs.Count; i++)
            {
                if (rawTabs[i] is not JsonObject t) continue;
                var module = t["Module"]?.GetValue<string>() ?? "";
                var app = t["Application"]?.GetValue<string>();
                var unsaved = t["Unsaved"] is JsonValue uv && uv.TryGetValue<bool>(out var u) && u;
                var label = t["Label"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(label))
                    label = (unsaved ? "* " : "") + module + (app is { Length: > 0 } ? $" ({app})" : "");
                else if (app is null)
                {
                    var parsed = ParseLabel(label);
                    app = parsed.app;
                    unsaved = unsaved || parsed.unsaved;
                    if (string.IsNullOrEmpty(module)) module = parsed.module;
                }
                tabs.Add((i, label, module, app, unsaved));
            }
        }
        var windows = rawWindows is null
            ? (tabs.Count > 0 ? 1 : 0)
            : rawWindows.OfType<JsonObject>().Count(w =>
                !(w["Dialog"] is JsonValue dv && dv.TryGetValue<bool>(out var isDlg) && isDlg)
                && (w["Visible"] is not JsonValue vv || !vv.TryGetValue<bool>(out var vis) || vis));
        if (windows == 0 && tabs.Count > 0) windows = 1;
        return (tabs, windows);
    }

    internal static string? ParseMacFrontBundleId(string lsappinfoOutput)
    {
        var m = Regex.Match(lsappinfoOutput, "\"CFBundleIdentifier\"\\s*=\\s*\"([^\"]+)\"");
        if (m.Success) return m.Groups[1].Value;
        m = Regex.Match(lsappinfoOutput, "bundleID=\"([^\"]+)\"");
        return m.Success ? m.Groups[1].Value : null;
    }
}

static class StudioUi
{
    static readonly string Script = ScriptText.Replace("%UI_REQUEST%", InternalEnv.UiRequest);

    const string ScriptText = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
        Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
        Add-Type 'using System; using System.Runtime.InteropServices; public static class OmlWin { [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c); [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h); [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h); [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow(); }'
        $request = $env:%UI_REQUEST% | ConvertFrom-Json
        $Root = [System.Windows.Automation.AutomationElement]::RootElement
        $Scope = [System.Windows.Automation.TreeScope]; $All = [System.Windows.Automation.Condition]::TrueCondition
        function Kind($e) { $e.Current.ControlType.ProgrammaticName }
        function Scan($w) {
            $items = @($w.FindAll($Scope::Descendants, $All))
            $tabs = @($items | Where-Object { (Kind $_) -eq 'ControlType.TabItem' -and $_.Current.Name -like '*AggregatorView' } | Sort-Object { $_.Current.BoundingRectangle.X })
            $texts = @($items | Where-Object { (Kind $_) -eq 'ControlType.Text' })
            $buttons = @($items | Where-Object { (Kind $_) -eq 'ControlType.Button' -and $_.Current.Name -like '*Shapes.Path' })
            $rows = @(); $i = 0
            foreach ($t in $tabs) {
                $r = $t.Current.BoundingRectangle
                $inside = @($texts | Where-Object { $b = $_.Current.BoundingRectangle; $b.Width -gt 0 -and $b.X -ge $r.X -and $b.Right -le ($r.Right + 1) -and $b.Y -ge ($r.Y - 1) -and $b.Bottom -le ($r.Bottom + 1) })
                $close = @($buttons | Where-Object { $b = $_.Current.BoundingRectangle; $b.X -ge $r.X -and $b.X -lt $r.Right })
                $label = $null; if ($inside.Count -eq 1) { $label = $inside[0].Current.Name }
                $rows += [pscustomobject]@{ index = $i; label = $label; element = $t; close = $close }
                $i++
            }
            return ,$rows
        }
        function Windows {
            $found = @()
            # Service Studio's main window: titled 'Service Studio' (with or without module tabs, as seen live), or its window class
            # in a ServiceStudio process, should the title ever differ.
            $ids = @(Get-Process ServiceStudio -ErrorAction SilentlyContinue | ForEach-Object Id)
            $script:studioWindows = @($Root.FindAll($Scope::Children, $All) | Where-Object { $_.Current.Name -eq 'Service Studio' -or ($_.Current.ClassName -eq 'AggregatorWindow' -and $ids -contains $_.Current.ProcessId) })
            foreach ($w in $script:studioWindows) {
                $h = [IntPtr]$w.Current.NativeWindowHandle
                $restored = $false
                $rows = Scan $w
                if ($rows.Count -gt 0 -and @($rows | Where-Object { $_.label }).Count -eq 0 -and [OmlWin]::IsIconic($h)) {
                    [void][OmlWin]::ShowWindow($h, 4); $restored = $true; Start-Sleep -Milliseconds 400; $rows = Scan $w
                }
                if ($rows.Count -gt 0) { $found += [pscustomobject]@{ window = $w; handle = [long]$h; rows = $rows; restored = $restored } }
                elseif ($restored) { [void][OmlWin]::ShowWindow($h, 7) }
            }
            return ,$found
        }
        function Done($value) { $value | ConvertTo-Json -Compress -Depth 6; exit 0 }
        function Hide($w) { if ($w.restored) { [void][OmlWin]::ShowWindow([IntPtr]$w.handle, 7) } }
        $windows = Windows
        switch ($request.action) {
            'tabs' {
                $out = @($windows | ForEach-Object { [pscustomobject]@{ window = $_.handle; tabs = @($_.rows | ForEach-Object { [pscustomobject]@{ index = $_.index; label = $_.label } }) } })
                $windows | ForEach-Object { Hide $_ }
                Done ([pscustomobject]@{ windows = $out; studioWindows = $script:studioWindows.Count })
            }
            'close' {
                $w = @($windows | Where-Object { $_.handle -eq [long]$request.window })[0]
                if (-not $w) { Done ([pscustomobject]@{ closed = $false; error = 'the Service Studio window is gone' }) }
                $hits = @($w.rows | Where-Object { $_.label -ceq $request.label })
                if ($hits.Count -ne 1) { Hide $w; Done ([pscustomobject]@{ closed = $false; error = 'the tab label changed before the close' }) }
                if ($hits[0].close.Count -ne 1) { Hide $w; Done ([pscustomobject]@{ closed = $false; error = "found $($hits[0].close.Count) close buttons on the tab" }) }
                $hits[0].close[0].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                Hide $w
                Done ([pscustomobject]@{ closed = $true })
            }
            'focus' {
                # The window with module tabs, else a Service Studio window with none open (it starts with none).
                $h = $null
                if (@($windows).Count -gt 0) { $h = [IntPtr]@($windows)[0].handle }
                elseif ($script:studioWindows.Count -gt 0) { $h = [IntPtr]$script:studioWindows[0].Current.NativeWindowHandle }
                if ($null -eq $h) { Done ([pscustomobject]@{ focused = $false }) }
                if ([OmlWin]::IsIconic($h)) { [void][OmlWin]::ShowWindow($h, 9) }
                [void][OmlWin]::SetForegroundWindow($h)
                Start-Sleep -Milliseconds 200
                Done ([pscustomobject]@{ focused = ([OmlWin]::GetForegroundWindow() -eq $h); window = [long]$h })
            }
        }
        """;

    static JsonNode Run(object request)
    {
        var shell =
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe");
        if (!File.Exists(shell))
            throw new CliError($"Windows PowerShell was not found at {shell}. Do this in Service Studio.", 2);
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(Script));
        var start =
            new ProcessStartInfo(shell)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded })
            start.ArgumentList.Add(arg);
        start.Environment[InternalEnv.UiRequest] = JsonSerializer.Serialize(request);
        using var process = Process.Start(start) ?? throw new CliError("Windows PowerShell did not start.", 2);
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(60000))
        {
            process.Kill(true);
            throw new CliError(
                "Reading Service Studio's window took more than 60 seconds. oml changed nothing it can report; check Service Studio.",
                2);
        }
        var text = output.GetAwaiter().GetResult().Trim();
        if (process.ExitCode != 0 || text.Length == 0)
            throw new CliError($"UI Automation of Service Studio failed: {error.GetAwaiter().GetResult().Trim()}", 2);
        return JsonNode.Parse(text) ?? throw new CliError("UI Automation of Service Studio returned nothing.", 2);
    }

    // Running Service Studio processes; the UI scan is asked only when one runs.
    static int StudioProcesses()
    {
        var found = Process.GetProcessesByName("ServiceStudio");
        foreach (var p in found) p.Dispose();
        return found.Length;
    }

    // The tabs scan, or why there is none: no Service Studio running, or none of its windows found (exit 2 for both).
    static (List<StudioTabs.Tab> tabs, int windows) Scan()
    {
        var processes = StudioProcesses();
        var scan = processes == 0 ? null : Run(new { action = "tabs" });
        var (tabs, windows) = (StudioTabs.Read(scan), StudioTabs.Windows(scan));
        if (StudioTabs.NoWindow(processes, windows, tabs.Count) is { } error) throw new CliError(error, 2);
        return (tabs, windows);
    }

    public static object Tabs()
    {
        if (OperatingSystem.IsMacOS()) return MacTabs();
        var (tabs, windows) = Scan();
        var list = JsonOutput.Keep(tabs.Select(t =>
        {
            var (module, app, unsaved) = t.Label is null ? ("", null, false) : StudioTabs.ParseLabel(t.Label);
            return (JsonNode?)new JsonObject
            {
                ["index"] = t.Index,
                ["label"] = t.Label,
                ["module"] = module,
                ["application"] = app,
                ["unsaved"] = unsaved
            };
        }));
        return new JsonObject
        {
            ["tabs"] = list,
            ["windows"] = windows,
            ["next"] = tabs.Count == 0 ? StudioTabs.NoTabNext : null
        };
    }

    // Exit 0 focused, 1 when Windows kept another window in front, 2 (as tabs) when Service Studio does not run or has
    // no window.
    public static int Focus()
    {
        if (OperatingSystem.IsMacOS()) return MacFocus();
        var processes = StudioProcesses();
        if (processes == 0) throw new CliError(StudioTabs.NoWindow(0, 0, 0)!, 2);
        var r = Run(new { action = "focus" });
        if (r["window"] is null) throw new CliError(StudioTabs.NoWindow(processes, 0, 0)!, 2);
        var focused = r["focused"]?.GetValue<bool>() == true;
        Cli.Emit(new
        {
            focused,
            window = r["window"]?.GetValue<long>(),
            note = focused ? null
                : "Windows may refuse to bring a window to the front from a background process. Click Service Studio's taskbar button."
        });
        return focused ? 0 : 1;
    }

    // Closes a module's tab. Throws CliError (exit 2) when oml will not touch a tab, or when the close did not do
    // exactly that.
    public static void Close(
        string module, IReadOnlyCollection<string> openBefore, Func<IReadOnlyCollection<string>> openNow)
    {
        if (OperatingSystem.IsMacOS())
        {
            MacClose(module, openBefore, openNow);
            return;
        }
        var (tabs, _) = Scan();
        if (tabs.Count == 0)
            throw new CliError(
                $"'{module}' is not open in Service Studio: its window has no module tab open. oml closed nothing.", 2);
        var (tab, refusal) = StudioTabs.Pick(tabs, module);
        if (refusal is not null) throw new CliError(refusal, 2);
        var result = Run(new { action = "close", window = tab!.Window, label = tab.Label });
        if (result["closed"]?.GetValue<bool>() != true)
            throw new CliError($"oml did not close '{module}': {result["error"]?.GetValue<string>()}.", 2);
        string? problem = null;
        for (var waited = 0; waited < 30; waited++)
        {
            Thread.Sleep(1000);
            problem = StudioTabs.CheckAfter(module, openBefore, openNow());
            if (problem is null) return;
        }
        throw new CliError(problem!, 2);
    }

    static JsonObject MacTabs()
    {
        var processes = StudioProcesses();
        if (processes == 0) throw new CliError(StudioTabs.NoWindow(0, 0, 0)!, 2);

        if (StudioBridgeRpc.TryCall("status", new JsonObject(), out var status, out _, timeoutSeconds: 10)
            && StudioTabs.ReadBridgeStatus(status) is { } bridge)
        {
            if (StudioTabs.NoWindow(processes, bridge.windows, bridge.tabs.Count) is { } error)
                throw new CliError(error, 2);
            var list = JsonOutput.Keep(bridge.tabs.Select(t => (JsonNode?)new JsonObject
            {
                ["index"] = t.index,
                ["label"] = t.label,
                ["module"] = t.module,
                ["application"] = t.app,
                ["unsaved"] = t.unsaved
            }));
            return new JsonObject
            {
                ["tabs"] = list,
                ["windows"] = bridge.windows,
                ["next"] = bridge.tabs.Count == 0 ? StudioTabs.NoTabNext : null
            };
        }

        if (Studio.TryOpenModulesQuiet() is { } openModules)
        {
            var list = JsonOutput.Keep(openModules.Select((name, i) => (JsonNode?)new JsonObject
            {
                ["index"] = i,
                ["label"] = name,
                ["module"] = name,
                ["application"] = null,
                ["unsaved"] = false
            }));
            return new JsonObject
            {
                ["tabs"] = list,
                ["windows"] = 1,
                ["note"] = "Start Service Studio with `oml studio start` for unsaved indicators and tab closing.",
                ["next"] = openModules.Count == 0 ? StudioTabs.NoTabNext : null
            };
        }

        throw new CliError(
            "Service Studio is running, but neither oml studio (`oml studio start`) nor Service Studio's MCP server is reachable to read open tabs on macOS. "
            + "Start Service Studio with `oml studio start`, or enable Edit > MCP Server > Start MCP server.",
            2);
    }

    static int MacFocus()
    {
        var found = Process.GetProcessesByName("ServiceStudio");
        long pid;
        try
        {
            if (found.Length == 0) throw new CliError(StudioTabs.NoWindow(0, 0, 0)!, 2);
            pid = found[0].Id;
        }
        finally { foreach (var p in found) p.Dispose(); }

        // Restore minimized window in-process if oml studio bridge is attached.
        _ = StudioBridgeRpc.TryCall("focusWindow", new JsonObject(), out _, out _, timeoutSeconds: 5);

        // Activate Service Studio natively via Apple Events (no Accessibility permission prompt).
        _ = RunMacTool("/usr/bin/osascript", "-e", "tell application id \"com.outsystems.servicestudio\" to activate", timeoutMs: 5000);
        Thread.Sleep(200);

        var frontAsn = RunMacTool("/usr/bin/lsappinfo", "front").Trim();
        var info = frontAsn.Length > 0 ? RunMacTool("/usr/bin/lsappinfo", "info", "-only", "bundleid", frontAsn) : "";
        var bundleId = StudioTabs.ParseMacFrontBundleId(info);
        var focused = string.Equals(bundleId, "com.outsystems.servicestudio", StringComparison.OrdinalIgnoreCase);
        Cli.Emit(new
        {
            focused,
            window = pid,
            note = focused ? null : "macOS kept another app in front. Click Service Studio in the Dock."
        });
        return focused ? 0 : 1;
    }

    static void MacClose(
        string module, IReadOnlyCollection<string> openBefore, Func<IReadOnlyCollection<string>> openNow)
    {
        var processes = StudioProcesses();
        if (processes == 0) throw new CliError(StudioTabs.NoWindow(0, 0, 0)!, 2);

        if (!StudioBridgeRpc.TryCall(
            "closeModule",
            new JsonObject { ["module"] = module, ["discardChanges"] = false },
            out _,
            out var err,
            timeoutSeconds: 45))
        {
            if (err is null)
                throw new CliError(
                    $"Closing '{module}' on macOS requires oml studio running in Service Studio. Close Service Studio and start it with 'oml studio start', or close '{module}' directly in Service Studio.",
                    2);
            throw new CliError(err, 2);
        }

        string? problem = null;
        for (var waited = 0; waited < 30; waited++)
        {
            Thread.Sleep(1000);
            problem = StudioTabs.CheckAfter(module, openBefore, openNow());
            if (problem is null) return;
        }
        throw new CliError(problem!, 2);
    }

    static string RunMacTool(string exe, params string[] args) => RunMacTool(exe, args, timeoutMs: 5000);

    static string RunMacTool(string exe, string arg1, string arg2, int timeoutMs) =>
        RunMacTool(exe, [arg1, arg2], timeoutMs);

    static string RunMacTool(string exe, string[] args, int timeoutMs)
    {
        try
        {
            var start = new ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args) start.ArgumentList.Add(a);
            using var p = Process.Start(start);
            if (p is null) return "";
            var stdout = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(true); } catch { }
                return "";
            }
            return p.ExitCode == 0 ? stdout.GetAwaiter().GetResult() : "";
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return "";
        }
    }
}

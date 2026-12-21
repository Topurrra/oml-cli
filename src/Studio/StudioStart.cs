using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using OmlCli.Shared.Studio;
using OmlCli.Shared.Terminal;

namespace OmlCli.Studio;

// `oml studio start`: starts Service Studio with oml's part inside it (studio/ in this repo). The .NET startup hook
// goes to that one Service Studio process only: DOTNET_STARTUP_HOOKS is set in this oml process just before it starts
// Service Studio, which inherits it, and oml exits right after. Never setx, never a user or machine variable, so a
// Service Studio started any other way loads nothing of oml. The add-on's files are copied first from studio\ next to
// oml.exe into the data folder (%LOCALAPPDATA%\oml-cli\studio\bin\<version>), so a running Service Studio never locks
// oml's own folder. `oml studio setup [--remove]`: adds or removes the Start-menu shortcut "Service Studio (oml)",
// which runs oml studio start.
static partial class StudioBridge
{
    internal const string ShortcutName = "Service Studio (oml)";
    const string HookFile = "ServiceStudioBridge.Hook.dll", AddinFile = "ServiceStudioBridge.dll";

    static int Problem(string error, string? next = null)
    {
        var o = new JsonObject { ["error"] = error };
        if (next is not null) o["next"] = next;
        TerminalOutput.PrintNode(o);
        return 2;
    }

    // The add-on's files as oml ships them: studio\ next to oml.exe (the release zip's bin\studio, a build's
    // output\studio).
    static string AddinSource() => Path.Combine(AppContext.BaseDirectory, "studio");

    static string ServiceStudioExe() => Path.Combine(Locations.ServiceStudio, Locations.StudioExecutable);

    static int[] RunningAt(string exe)
    {
        var found = new List<int>();
        foreach (var p in Process.GetProcessesByName("ServiceStudio"))
            using (p)
            {
                try
                {
                    if (string.Equals(
                        Path.GetFullPath(p.MainModule?.FileName ?? ""),
                        Path.GetFullPath(exe),
                        StringComparison.OrdinalIgnoreCase)) found.Add(p.Id);
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }   // a process that exits or denies its path is not one of ours
            }
        return found.ToArray();
    }

    // The version of the oml part answering on the data folder's port, or null when none answers.
    static string? RunningVersion()
    {
        try
        {
            using var client = Client.Find();
            var s = client.Call("start", "status", new JsonObject());
            return Text(s, "OmlStudio") is { Length: > 0 } v ? v : Text(s, "Bridge") is { Length: > 0 } b ? b : null;
        }
        catch (Exception e) when (e is BridgeError or System.Text.Json.JsonException or InvalidOperationException
            or FormatException)
        { return null; }
    }

    static int Start(string[] args)
    {
        if (args.Length > 0) return Problem($"oml studio start takes no options. {Usage}");
        if (StudioLaunch.StartRefusal() is { } refusal) return Problem(refusal);
        var exe = ServiceStudioExe();
        if (!File.Exists(exe))
            return Problem(
                $"Service Studio not found: no {Locations.StudioExecutable} in {Locations.ServiceStudioLooked}. Install Service Studio 11 from OutSystems in its standard folder.");
        var source = AddinSource();
        if (!File.Exists(Path.Combine(source, HookFile)) || !File.Exists(Path.Combine(source, AddinFile)))
            return Problem(
                $"oml's part for Service Studio is missing: no {HookFile} and {AddinFile} in {source}. Install oml again from its release zip (bin\\studio), or build it (dotnet build src/OmlCli.csproj).");
        var home = Client.HomeFolder();
        var running = RunningAt(exe);
        if (running.Length > 0)
        {
            var version = RunningVersion();
            if (version is not null && Stale(version) is null)
            {
                TerminalOutput.PrintNode(new JsonObject
                {
                    ["started"] = false,
                    ["running"] = true,
                    ["pid"] = running[0],
                    ["version"] = version,
                    ["serviceStudio"] = exe,
                    ["home"] = home,
                    ["note"] = "Service Studio already runs with oml studio.",
                    ["next"] = "oml studio",
                });
                return 0;
            }
            return Problem(
                $"Service Studio is running (pid {string.Join(", ", running)}) {(version is null ? "without oml studio" : $"with an older oml studio ({version})")}: oml's part loads only when Service Studio starts. "
                + "Save your work, close Service Studio, then run oml studio start again.", "oml studio start");
        }

        // The add-on's files, copied into the data folder for this version (a file Service Studio still holds is used
        // as it is).
        var bin = Path.Combine(home, "bin", OmlVersion);
        try
        {
            Directory.CreateDirectory(bin);
            foreach (var file in Directory.GetFiles(source))
            {
                var target = Path.Combine(bin, Path.GetFileName(file));
                if (File.Exists(target) && SameBytes(file, target)) continue;
                try { File.Copy(file, target, overwrite: true); }
                catch (IOException) when (File.Exists(target)) { }   // a copy already there and in use (an earlier Service Studio loaded it) stays
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Problem($"Could not copy oml's part for Service Studio into {bin}: {e.Message}");
        }

        // This process only: Service Studio inherits it, nothing else does (oml exits next).
        Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", Path.Combine(bin, HookFile));
        int? startedId;
        var inJob = false;
        // One launch at a time on this machine, and a start counts in the machine's launch record (a test's stand-in
        // too): no ServiceStudio.exe of this install runs (checked above), so this always starts a new one.
        using var slot = StudioLaunch.Begin(out var busy, fileOpen: false, program: exe);
        if (slot is null) return Problem(busy!);
        // Outside this terminal's job and console, so closing the terminal does not close Service Studio
        // (StudioLaunch.StartDetached).
        try
        {
            startedId =
                StudioLaunch.StartDetached("\"" + exe + "\"", Path.GetDirectoryName(exe)!, gui: true, out inJob);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return Problem($"Could not start {exe}: {e.Message}");
        }
        finally { Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", null); }
        StudioLaunch.LogPermitLaunch("oml studio start", startedId);   // a line in the permit log when the person's permit allowed this start
        var result = new JsonObject
        {
            ["started"] = true,
            ["pid"] = startedId,
            ["serviceStudio"] = exe,
            ["version"] = OmlVersion,
            ["addin"] = bin,
            ["home"] = home,
            ["next"] =
                "Sign in to the environment in Service Studio, then: oml studio (it reports oml studio once Service Studio has started)",
        };
        if (inJob)
            result["note"] =
                "This terminal's job object does not let a program leave it, so Service Studio started inside it: closing this terminal may close Service Studio too. Start it from the Start-menu shortcut (oml studio setup) to avoid that.";
        TerminalOutput.PrintNode(result);
        return 0;
    }

    static bool SameBytes(string a, string b)
    {
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
        using var x = File.OpenRead(a);
        using var y = File.OpenRead(b);
        return SHA256.HashData(x).AsSpan().SequenceEqual(SHA256.HashData(y));
    }

    // The per-user Start menu's Programs folder.
    static string StartMenu() => Locations.StartMenuPrograms;

    static int Setup(string[] args)
    {
        if (args is not ([] or ["--remove"])) return Problem($"oml studio setup takes --remove or nothing. {Usage}");
        if (OperatingSystem.IsMacOS()) return Problem("The Start menu shortcut is Windows-only.", "oml studio start");
        var menu = StartMenu();
        var link = Path.Combine(menu, ShortcutName + ".lnk");
        var o = new JsonObject { ["shortcut"] = link };
        if (args.Length == 1)
        {
            var existed = File.Exists(link);
            try { if (existed) File.Delete(link); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Problem($"Could not remove {link}: {e.Message}");
            }
            o["removed"] = existed;
            if (!existed) o["note"] = "There was no such shortcut.";
        }
        else
        {
            var oml =
                Environment.ProcessPath is { } p
                && Path.GetFileNameWithoutExtension(p).Equals("oml", StringComparison.OrdinalIgnoreCase) ? p
                : Path.Combine(AppContext.BaseDirectory, "oml.exe");
            var exe = ServiceStudioExe();
            try
            {
                Directory.CreateDirectory(menu);
                var shellType =
                    (OperatingSystem.IsWindows() ? Type.GetTypeFromProgID("WScript.Shell") : null)
                    ?? throw new InvalidOperationException("WScript.Shell is not available.");
                var shell = Activator.CreateInstance(shellType)!;
                var shortcut =
                    shellType.InvokeMember(
                        "CreateShortcut",
                        BindingFlags.InvokeMethod,
                        null,
                        shell,
                        [link],
                        System.Globalization.CultureInfo.InvariantCulture)!;
                var t = shortcut.GetType();
                void Set(string name, object value) =>
                    t.InvokeMember(
                        name,
                        BindingFlags.SetProperty,
                        null,
                        shortcut,
                        [value],
                        System.Globalization.CultureInfo.InvariantCulture);
                Set("TargetPath", oml);
                Set("Arguments", "studio start");
                Set("WorkingDirectory", Path.GetDirectoryName(oml)!);
                Set("WindowStyle", 7);   // minimized: oml's console only flashes while it starts Service Studio
                Set("Description", "Starts Service Studio with oml studio inside it (oml studio start).");
                if (File.Exists(exe)) Set("IconLocation", exe + ",0");
                t.InvokeMember(
                    "Save",
                    BindingFlags.InvokeMethod,
                    null,
                    shortcut,
                    null,
                    System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException
                or TargetInvocationException or IOException or UnauthorizedAccessException)
            {
                return Problem(
                    $"Could not create the shortcut {link}: {(e as TargetInvocationException)?.InnerException?.Message ?? e.Message}");
            }
            o["created"] = true;
            o["target"] = oml;
            o["arguments"] = "studio start";
            o["next"] =
                $"Close Service Studio, then start it from the Start menu: {ShortcutName} (or run oml studio start). oml studio setup --remove takes the shortcut away.";
        }
        var other = Path.Combine(menu, "Service Studio (bridge).lnk");
        if (File.Exists(other))
            o["otherShortcut"] =
                $"{other} is there too, from an earlier install of the add-on: remove it by hand when you no longer use it.";
        TerminalOutput.PrintNode(o);
        return 0;
    }
}

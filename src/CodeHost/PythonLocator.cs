using System.Diagnostics;
using System.Text.Json.Nodes;

namespace OmlCli.CodeHost;

// Finds the Python 3.9+ that runs oml code's programs: `py -3`, else python and python3 on PATH; the first that is 3.9
// or newer. The answer is the interpreter's own path (sys.executable)
// and its folder, which is what the engine's sandbox.pythonHome takes. Standalone (no oml state) so tests/CodeHostTests
// compiles it; CodeMode.FindPython and KnownPython sit on it. With none found the error is always the same one:
// PythonNotFound, exit 2, with the hint that tests/code-check.ps1 asserts.
internal static class PythonLocator
{
    internal const string InstallHint =
        "Install Python 3.9 or newer (winget install Python.Python.3.12, or python.org) so that py -3, python or python3 runs it from a terminal.";
    internal const string ErrorType = "PythonNotFound";
    internal const int ErrorExit = 2;

    internal sealed record Probed(string? Exe, string? Version, string Why);

    internal sealed record Found(string Exe, string Home);

    // The candidates in the order they are tried.
    internal static (string Exe, string[] Prefix, string Label)[] Candidates() =>
        [("py", ["-3"], "py -3"), ("python", [], "python"), ("python3", [], "python3")];

    // The interpreter, or null with `problem` naming everything that was tried. `probe` is the process call (a test
    // gives its own).
    internal static string? Find(Func<string, string[], Probed> probe, out string problem)
    {
        var tried = new List<string>();
        foreach (var (exe, prefix, label) in Candidates())
        {
            var (found, version, why) = probe(exe, prefix);
            if (found is not null) { problem = ""; return found; }
            tried.Add($"{label}: {(version is null ? why : $"Python {version}, too old")}");
        }
        problem = "oml code needs Python 3.9 or newer and found none. Tried " + string.Join("; ", tried) + ".";
        return null;
    }

    internal static string? Find(out string problem) => Find(Probe, out problem);

    // The engine's view: the interpreter and the folder that holds it (sandbox.pythonHome), or null.
    internal static Found? FindHome(Func<string, string[], Probed> probe, out string problem)
    {
        var exe = Find(probe, out problem);
        return exe is null ? null : new Found(exe, Path.GetDirectoryName(exe) ?? "");
    }

    // The answer oml code gives when there is none: {"status": "error", "error": {type, message, hint}}.
    internal static JsonObject NotFound(string problem) =>
        new()
        {
            ["status"] = "error",
            ["error"] = new JsonObject { ["type"] = ErrorType, ["message"] = problem, ["hint"] = InstallHint }
        };

    // name.exe in the folders of PATH (read from the process environment: a test redirects it), or null.
    static string? OnPath(string name)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var file = Path.Combine(dir.Trim('"'), OperatingSystem.IsWindows() ? name + ".exe" : name);
                if (File.Exists(file) && (OperatingSystem.IsWindows() ||
                    (File.GetUnixFileMode(file) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0))
                    return Path.GetFullPath(file);
            }
            catch (ArgumentException) { } // a PATH entry with characters a path cannot hold is skipped
        }
        return null;
    }

    internal static Probed Probe(string exe, string[] prefix)
    {
        if (OnPath(exe) is not { } resolved) return new(null, null, "not found on PATH");
        var start = new ProcessStartInfo(resolved)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var a in prefix) start.ArgumentList.Add(a);
        foreach (var a in new[]
        {
            "-I",
            "-c",
            "import sys; print('%d.%d.%d' % sys.version_info[:3]); print(sys.executable)"
        }) start.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(start)!;
            var output = p.StandardOutput.ReadToEndAsync();
            p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(15000)) { if (!p.HasExited) p.Kill(true); return new(null, null, "no answer in 15 s"); }
            var lines =
                output.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (p.ExitCode != 0 || lines.Length < 2 || !Version.TryParse(lines[0], out var version))
                return new(null, null, $"not a working Python (exit {p.ExitCode})");
            return version >= new Version(3, 9) && File.Exists(lines[1]) ? new(lines[1], lines[0], "")
                : new(null, lines[0], "");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new(null, null, File.Exists(exe) || !Path.IsPathRooted(exe) ? "not found" : $"{exe} does not exist");
        }
    }
}

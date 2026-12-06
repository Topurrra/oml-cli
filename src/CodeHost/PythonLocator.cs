using System.Diagnostics;
using System.Text.Json.Nodes;

namespace OmlCli.CodeHost;

// Finds the Python 3.9+ that runs oml code's programs: OML_PYTHON when it is set (and then only that), else `py -3`, else
// python and python3 on PATH; the first that is 3.9 or newer. The answer is the interpreter's own path (sys.executable)
// and its folder, which is what the engine's sandbox.pythonHome takes. Standalone (no oml state) so tests/CodeHostTests
// compiles it; CodeMode.FindPython and KnownPython sit on it. With none found the error is always the same one:
// PythonNotFound, exit 2, with the hint that tests/code-check.ps1 asserts.
internal static class PythonLocator
{
    internal const string InstallHint = "Install Python 3.9 or newer (winget install Python.Python.3.12, or python.org), or set OML_PYTHON to the full path of python.exe.";
    internal const string ErrorType = "PythonNotFound";
    internal const int ErrorExit = 2;

    internal sealed record Probed(string? Exe, string? Version, string Why);

    internal sealed record Found(string Exe, string Home);

    // The candidates in the order they are tried, for an OML_PYTHON value (null or blank: none set).
    internal static (string Exe, string[] Prefix, string Label)[] Candidates(string? chosen) =>
        string.IsNullOrWhiteSpace(chosen)
            ? [("py", ["-3"], "py -3"), ("python", [], "python"), ("python3", [], "python3")]
            : [(chosen.Trim().Trim('"'), [], "OML_PYTHON=" + chosen.Trim())];

    // The interpreter, or null with `problem` naming everything that was tried. `probe` is the process call (a test gives its own).
    internal static string? Find(string? chosen, Func<string, string[], Probed> probe, out string problem)
    {
        var tried = new List<string>();
        foreach (var (exe, prefix, label) in Candidates(chosen))
        {
            var (found, version, why) = probe(exe, prefix);
            if (found is not null) { problem = ""; return found; }
            tried.Add($"{label}: {(version is null ? why : $"Python {version}, too old")}");
        }
        problem = (string.IsNullOrWhiteSpace(chosen) ? "oml code needs Python 3.9 or newer and found none. " : "OML_PYTHON does not name Python 3.9 or newer. ")
            + "Tried " + string.Join("; ", tried) + ".";
        return null;
    }

    internal static string? Find(out string problem) => Find(Environment.GetEnvironmentVariable("OML_PYTHON"), Probe, out problem);

    // The engine's view: the interpreter and the folder that holds it (sandbox.pythonHome), or null.
    internal static Found? FindHome(string? chosen, Func<string, string[], Probed> probe, out string problem)
    {
        var exe = Find(chosen, probe, out problem);
        return exe is null ? null : new Found(exe, Path.GetDirectoryName(exe) ?? "");
    }

    // The answer oml code gives when there is none: {"status": "error", "error": {type, message, hint}}.
    internal static JsonObject NotFound(string problem) =>
        new() { ["status"] = "error", ["error"] = new JsonObject { ["type"] = ErrorType, ["message"] = problem, ["hint"] = InstallHint } };

    internal static Probed Probe(string exe, string[] prefix)
    {
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in prefix) start.ArgumentList.Add(a);
        foreach (var a in new[] { "-I", "-c", "import sys; print('%d.%d.%d' % sys.version_info[:3]); print(sys.executable)" }) start.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(start)!;
            var output = p.StandardOutput.ReadToEndAsync();
            p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(15000)) { try { p.Kill(true); } catch (InvalidOperationException) { } return new(null, null, "no answer in 15 s"); }
            var lines = output.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (p.ExitCode != 0 || lines.Length < 2 || !Version.TryParse(lines[0], out var version)) return new(null, null, $"not a working Python (exit {p.ExitCode})");
            return version >= new Version(3, 9) && File.Exists(lines[1]) ? new(lines[1], lines[0], "") : new(null, lines[0], "");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new(null, null, File.Exists(exe) || !Path.IsPathRooted(exe) ? "not found" : $"{exe} does not exist");
        }
    }
}

using OmlCodeMode.Errors;

namespace OmlCodeMode.Sandbox;

// The runner communicates only through inherited pipes. Give it no project or home directory.
internal static class MacGuest
{
    const string Profile = """
        (version 1)
        (deny default)
        (allow process-exec (literal (param "PYTHON")))
        (allow file-read-metadata)
        (allow file-read* file-map-executable (subpath "/System") (subpath "/usr/lib")
            (subpath (param "LIB")) (literal (param "PYTHON")))
        (allow file-read* (literal "/") (literal "/dev/null") (literal "/dev/urandom")
            (literal (param "RUNNER")) (literal (param "HELPER")))
        (allow sysctl-read)
        """;

    // A Python installation can have links both in bin/ and in its parent (e.g. uv).
    static string Physical(string path, int depth = 0)
    {
        if (depth > 32) throw new IOException("Too many links resolving Python.");
        var current = "/";
        foreach (var part in Path.GetFullPath(path).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (new FileInfo(current).LinkTarget is { } target)
                current = Physical(Path.GetFullPath(target, Path.GetDirectoryName(current)!), depth + 1);
        }
        return current;
    }

    internal static PlainGuestProcess Start(string exe, string[] args, string? cwd)
    {
        const string sandbox = "/usr/bin/sandbox-exec";
        if (!File.Exists(sandbox) || args is not ["-I", var script] || !Path.IsPathFullyQualified(exe))
            throw CodemodeException.ConfigError("Cannot launch an isolated macOS Python guest.", "Check sandbox-exec and Python 3.");
        var python = Physical(exe);
        var runner = Physical(script);
        var lib = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(python))!, "lib");
        return PlainGuestProcess.Start(sandbox, [
            "-D", "PYTHON=" + python, "-D", "LIB=" + lib, "-D", "RUNNER=" + runner,
            "-D", "HELPER=" + Path.Combine(Path.GetDirectoryName(runner)!, "sandbox_runner_lib.py"),
            "-p", Profile, python, "-I", "-S", "-B", runner
        ], cwd, cleanEnv: true, cleanEnvAllow: ["LANG", "LC_ALL"]);
    }
}

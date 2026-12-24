using System.Diagnostics;
using System.Text.Json;

namespace OmlCli.Cli;

/// <summary>
/// Thin launcher-only adapter for OMLean (`oml prove`).
/// Loads zero Service Studio assemblies, adds zero overhead to other commands,
/// prevents recursive invocation via OMLEAN_IN_PROVE=1, and preserves exit codes 0-5.
/// </summary>
internal static class ProveCommand
{
    private const string GuardEnv = "OMLEAN_IN_PROVE";
    private const string HelpText = """
        oml prove <module.oml> <Action> --contract <file> --bindings <file> [--cache <dir>] [--no-cache] [--out <dir>] [--keep-capture <dir>] [--omlean <path>] [--lean-bin <dir>] [--timeout <sec>] [--scale-rounding <auto|warn|fail|off>] [--json]
        oml prove <module.oml> <Action> --guard-contract <file> [--out <dir>] [--keep-capture <dir>] [--omlean <path>] [--lean-bin <dir>] [--timeout <sec>] [--scale-rounding <auto|warn|fail|off>] [--json]
        oml prove replay --result <file> --capture <dir> --contract <file> --bindings <file> [--omlean <path>] [--lean-bin <dir>] [--timeout <sec>] [--json]
        oml prove compare --base <file> --candidate <file> [--omlean <path>] [--json]

        Runs the external OMLean formal verifier (Lean 4.33.1, zero axioms, kernel replay).
        Exit codes match OMLean: 0 proved, 1 counterexample, 2 unsupported, 3 inconclusive, 4 invalid/usage, 5 tool error.
        """;

    public static int Run(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h")
        {
            Console.WriteLine(HelpText);
            return 0;
        }

        if (Environment.GetEnvironmentVariable(GuardEnv) == "1")
        {
            return EmitError(args.Contains("--json"), 4, "recursive-prove",
                "Refusing recursive 'oml prove' invocation inside OMLean.");
        }

        if (args[0] is "replay" or "compare")
        {
            var (exe, prefix, missing) = FindOmlean(ExtractOption(args, "--omlean"));
            if (missing != null || exe == null)
                return EmitError(args.Contains("--json"), 5, "omlean-missing", missing ?? "OMLean not found.");
            var forward = StripOption(args, "--omlean");
            return RunChild(exe, [.. prefix, .. forward], captureStdout: false, out _);
        }

        return RunVerifyAction(args);
    }

    private static int RunVerifyAction(string[] args)
    {
        var json = args.Contains("--json");
        if (args.Length < 2 || args[0].StartsWith('-') || args[1].StartsWith('-'))
            return EmitError(json, 4, "usage", HelpText);

        var modulePath = Path.GetFullPath(args[0]);
        var actionName = args[1];
        if (!File.Exists(modulePath))
            return EmitError(json, 4, "module-not-found", $"Module file not found: {modulePath}");

        var omleanOverride = ExtractOption(args, "--omlean");
        var keepCapture = ExtractOption(args, "--keep-capture");
        var leanBin = ExtractOption(args, "--lean-bin");
        var contract = ExtractOption(args, "--contract");
        var bindings = ExtractOption(args, "--bindings");
        var guardContract = ExtractOption(args, "--guard-contract");
        var cache = ExtractOption(args, "--cache");
        var outDir = ExtractOption(args, "--out");
        var timeout = ExtractOption(args, "--timeout");
        var scaleRounding = ExtractOption(args, "--scale-rounding");
        var noCache = args.Contains("--no-cache");

        var hasV1 = contract != null && bindings != null && guardContract == null;
        var hasGuard = guardContract != null && contract == null && bindings == null;
        if (!hasV1 && !hasGuard)
            return EmitError(json, 4, "usage", "Supply either --contract <file> --bindings <file> OR --guard-contract <file>.");

        var (exe, prefix, missing) = FindOmlean(omleanOverride);
        if (missing != null || exe == null)
            return EmitError(json, 5, "omlean-missing", missing ?? "OMLean not found.");

        var selfOml = Environment.ProcessPath;
        if (string.IsNullOrEmpty(selfOml) || !File.Exists(selfOml))
            return EmitError(json, 5, "oml-path-unknown", "Could not determine current oml executable path.");

        var ownTemp = keepCapture == null;
        var captureDir = keepCapture != null
            ? Path.GetFullPath(keepCapture)
            : Path.Combine(Path.GetTempPath(), "oml-prove-" + Guid.NewGuid().ToString("N"));

        try
        {
            var capArgs = new List<string>(prefix)
            {
                "capture", "--module", modulePath, "--action", actionName,
                "--oml", selfOml, "--out", captureDir, "--json"
            };
            var capExit = RunChild(exe, capArgs, captureStdout: true, out var capStdout);
            if (capExit != 0)
            {
                if (!string.IsNullOrWhiteSpace(capStdout)) Console.WriteLine(capStdout.TrimEnd());
                return capExit;
            }

            var verArgs = new List<string>(prefix) { "verify", "--capture", captureDir };
            if (hasGuard)
            {
                verArgs.Add("--guard-contract");
                verArgs.Add(Path.GetFullPath(guardContract!));
            }
            else
            {
                verArgs.Add("--contract");
                verArgs.Add(Path.GetFullPath(contract!));
                verArgs.Add("--bindings");
                verArgs.Add(Path.GetFullPath(bindings!));
                if (cache != null) { verArgs.Add("--cache"); verArgs.Add(Path.GetFullPath(cache)); }
                if (noCache) verArgs.Add("--no-cache");
            }
            if (outDir != null) { verArgs.Add("--out"); verArgs.Add(Path.GetFullPath(outDir)); }
            if (leanBin != null) { verArgs.Add("--lean-bin"); verArgs.Add(Path.GetFullPath(leanBin)); }
            if (timeout != null) { verArgs.Add("--timeout"); verArgs.Add(timeout); }
            if (scaleRounding != null) { verArgs.Add("--scale-rounding"); verArgs.Add(scaleRounding); }
            if (json) verArgs.Add("--json");

            return RunChild(exe, verArgs, captureStdout: false, out _);
        }
        finally
        {
            if (ownTemp && Directory.Exists(captureDir))
            {
                try { Directory.Delete(captureDir, recursive: true); } catch { }
            }
        }
    }

    private static (string? Exe, string[] Prefix, string? Error) FindOmlean(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            var explicitPath = Path.GetFullPath(overridePath);
            if (!File.Exists(explicitPath))
                return (null, [], $"OMLean executable not found at explicit path: {explicitPath}");
            return explicitPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? (FindDotnet(), [explicitPath], null)
                : (explicitPath, [], null);
        }

        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable("OMLEAN_BIN") is { Length: > 0 } envBin)
            candidates.Add(Path.GetFullPath(envBin));

        var exeName = OperatingSystem.IsWindows() ? "omlean.exe" : "omlean";
        if (Environment.GetEnvironmentVariable("PATH") is { Length: > 0 } pathEnv)
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var p = Path.Combine(dir.Trim('"'), exeName);
                if (File.Exists(p)) candidates.Add(p);
            }
        }

        // Check sibling OMLean build relative to oml-cli installation/repo root.
        var cur = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var i = 0; i < 7 && !string.IsNullOrEmpty(cur); i++)
        {
            var siblingDll = Path.Combine(cur, "OMLean", "src", "Omlean.Cli", "bin", "Release", "net10.0", "omlean.dll");
            if (File.Exists(siblingDll)) candidates.Add(siblingDll);
            cur = Path.GetDirectoryName(cur);
        }

        foreach (var c in candidates)
        {
            if (!File.Exists(c)) continue;
            if (c.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                return (FindDotnet(), [c], null);
            return (c, [], null);
        }

        return (null, [], "OMLean executable not found. Install OMLean, pass --omlean <path>, or set OMLEAN_BIN.");
    }

    private static string FindDotnet()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Path.Combine(home, ".dotnet", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        return File.Exists(local) ? local : "dotnet";
    }

    private static int RunChild(string exe, List<string> args, bool captureStdout, out string stdout)
    {
        stdout = "";
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = captureStdout,
            RedirectStandardError = false,
            CreateNoWindow = true,
        };
        psi.Environment[GuardEnv] = "1";
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi);
        if (proc == null) return 5;
        if (captureStdout)
            stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        return proc.ExitCode;
    }

    private static string? ExtractOption(string[] args, string flag)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] == flag) return args[i + 1];
        return null;
    }

    private static string[] StripOption(string[] args, string flag)
    {
        var list = new List<string>(args.Length);
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == flag && i + 1 < args.Length) { i++; continue; }
            list.Add(args[i]);
        }
        return list.ToArray();
    }

    private static int EmitError(bool json, int code, string reason, string message)
    {
        if (json)
            Console.WriteLine(JsonSerializer.Serialize(new { format = "oml-prove-1", status = code == 5 ? "tool-error" : "invalid", reason, message }));
        else
            Console.Error.WriteLine($"[{reason}] {message}");
        return code;
    }
}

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
        oml prove <module.oml> <Action> --math-contract <file> [--out <dir>] [--keep-capture <dir>] [--omlean <path>] [--lean-bin <dir>] [--timeout <sec>] [--scale-rounding <auto|warn|fail|off>] [--json]
        oml prove <module.oml> <Action> --nested-contract <file> [--out <dir>] [--keep-capture <dir>] [--omlean <path>] [--lean-bin <dir>] [--timeout <sec>] [--scale-rounding <auto|warn|fail|off>] [--json]
        oml prove diff <before.oml> <after.oml> <Action> [--scale <n>] [--rounding <half-away|floor>] [--domains <file>] [--out <dir>] [--omlean <path>] [--lean-bin <dir>] [--timeout <sec>] [--json]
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

        if (args[0] == "diff")
            return RunDiff(args[1..]);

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

    private static int RunDiff(string[] args)
    {
        var json = args.Contains("--json");
        if (args.Length < 3 || args[0].StartsWith('-') || args[1].StartsWith('-') || args[2].StartsWith('-'))
            return EmitError(json, 4, "usage",
                "Expected: oml prove diff <before.oml> <after.oml> <Action> [--scale <n>] [--rounding <half-away|floor>] [--domains <file>] [--out <dir>] [--omlean <path>] [--lean-bin <dir>] [--timeout <sec>] [--json]");

        var beforePath = Path.GetFullPath(args[0]);
        var afterPath = Path.GetFullPath(args[1]);
        var actionName = args[2];
        if (!File.Exists(beforePath))
            return EmitError(json, 4, "module-not-found", $"Before module file not found: {beforePath}");
        if (!File.Exists(afterPath))
            return EmitError(json, 4, "module-not-found", $"After module file not found: {afterPath}");

        var cfgOmlean = ProjectConfigValue(Path.GetDirectoryName(beforePath), "prove.omleanPath");
        var cfgRounding = ProjectConfigValue(Path.GetDirectoryName(beforePath), "prove.rounding");

        var (exe, prefix, missing) = FindOmlean(ExtractOption(args, "--omlean") ?? NullIfEmpty(cfgOmlean));
        if (missing != null || exe == null)
            return EmitError(json, 5, "omlean-missing", missing ?? "OMLean not found.");

        var selfOml = Environment.ProcessPath;
        if (string.IsNullOrEmpty(selfOml) || !File.Exists(selfOml))
            return EmitError(json, 5, "oml-path-unknown", "Could not determine current oml executable path.");

        var scale = ExtractOption(args, "--scale");
        var rounding = ExtractOption(args, "--rounding") ?? NullIfEmpty(cfgRounding);
        var domains = ExtractOption(args, "--domains");
        var outDir = ExtractOption(args, "--out");
        var leanBin = ExtractOption(args, "--lean-bin");
        var timeout = ExtractOption(args, "--timeout");
        if (scale != null && (!int.TryParse(scale, out var sc) || sc < 0 || sc > 12))
            return EmitError(json, 4, "usage", "Expected --scale integer between 0 and 12.");
        if (rounding != null && rounding is not ("half-away" or "floor"))
            return EmitError(json, 4, "usage", "Expected --rounding to be 'half-away' or 'floor'.");
        if (timeout != null && (!int.TryParse(timeout, out var ts) || ts < 1 || ts > 600))
            return EmitError(json, 4, "usage", "Expected --timeout integer between 1 and 600.");
        if (domains != null && !File.Exists(Path.GetFullPath(domains)))
            return EmitError(json, 4, "domains-not-found", $"Domains file not found: {domains}");

        var beforeDir = Path.Combine(Path.GetTempPath(), "oml-diff-before-" + Guid.NewGuid().ToString("N"));
        var afterDir = Path.Combine(Path.GetTempPath(), "oml-diff-after-" + Guid.NewGuid().ToString("N"));
        try
        {
            var bExit = RunChild(exe, [.. prefix, "capture", "--module", beforePath, "--action", actionName, "--oml", selfOml, "--out", beforeDir, "--json"], true, out var bOut);
            if (bExit != 0)
            {
                if (!string.IsNullOrWhiteSpace(bOut)) Console.WriteLine(bOut.TrimEnd());
                return bExit;
            }
            var aExit = RunChild(exe, [.. prefix, "capture", "--module", afterPath, "--action", actionName, "--oml", selfOml, "--out", afterDir, "--json"], true, out var aOut);
            if (aExit != 0)
            {
                if (!string.IsNullOrWhiteSpace(aOut)) Console.WriteLine(aOut.TrimEnd());
                return aExit;
            }

            var diffArgs = new List<string>(prefix)
            {
                "diff", "--before", beforeDir, "--after", afterDir, "--action", actionName
            };
            if (scale != null) { diffArgs.Add("--scale"); diffArgs.Add(scale); }
            if (rounding != null) { diffArgs.Add("--rounding"); diffArgs.Add(rounding); }
            if (domains != null) { diffArgs.Add("--domains"); diffArgs.Add(Path.GetFullPath(domains)); }
            if (outDir != null) { diffArgs.Add("--out"); diffArgs.Add(Path.GetFullPath(outDir)); }
            if (leanBin != null) { diffArgs.Add("--lean-bin"); diffArgs.Add(Path.GetFullPath(leanBin)); }
            if (timeout != null) { diffArgs.Add("--timeout"); diffArgs.Add(timeout); }
            if (json) diffArgs.Add("--json");

            return RunChild(exe, diffArgs, captureStdout: false, out _);
        }
        finally
        {
            if (Directory.Exists(beforeDir)) { try { Directory.Delete(beforeDir, recursive: true); } catch { } }
            if (Directory.Exists(afterDir)) { try { Directory.Delete(afterDir, recursive: true); } catch { } }
        }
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

        var cfgOmlean = ProjectConfigValue(Path.GetDirectoryName(modulePath), "prove.omleanPath");
        var cfgScaleRounding = ProjectConfigValue(Path.GetDirectoryName(modulePath), "prove.scaleRounding");
        var omleanOverride = ExtractOption(args, "--omlean") ?? NullIfEmpty(cfgOmlean);
        var keepCapture = ExtractOption(args, "--keep-capture");
        var leanBin = ExtractOption(args, "--lean-bin");
        var contract = ExtractOption(args, "--contract");
        var bindings = ExtractOption(args, "--bindings");
        var guardContract = ExtractOption(args, "--guard-contract");
        var mathContract = ExtractOption(args, "--math-contract");
        var nestedContract = ExtractOption(args, "--nested-contract");
        var cache = ExtractOption(args, "--cache");
        var outDir = ExtractOption(args, "--out");
        var timeout = ExtractOption(args, "--timeout");
        var scaleRounding = ExtractOption(args, "--scale-rounding") ?? NullIfEmpty(cfgScaleRounding);
        var noCache = args.Contains("--no-cache");

        var hasV1 = contract != null && bindings != null && guardContract == null && mathContract == null && nestedContract == null;
        var hasGuard = guardContract != null && contract == null && bindings == null && mathContract == null && nestedContract == null;
        var hasMath = mathContract != null && contract == null && bindings == null && guardContract == null && nestedContract == null;
        var hasNested = nestedContract != null && contract == null && bindings == null && guardContract == null && mathContract == null;
        if (!hasV1 && !hasGuard && !hasMath && !hasNested)
            return EmitError(json, 4, "usage", "Supply --contract <file> --bindings <file>, OR --guard-contract <file>, OR --math-contract <file>, OR --nested-contract <file>.");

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
        var calleeTempDirs = new List<string>();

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
            else if (hasMath)
            {
                verArgs.Add("--math-contract");
                verArgs.Add(Path.GetFullPath(mathContract!));
            }
            else if (hasNested)
            {
                var nestedFull = Path.GetFullPath(nestedContract!);
                if (!File.Exists(nestedFull))
                    return EmitError(json, 4, "contract-not-found", $"Nested contract file not found: {nestedFull}");
                var calleeNames = ReadNestedCalleeActions(nestedFull, out var parseErr);
                if (parseErr != null)
                    return EmitError(json, 4, "invalid-nested-contract", parseErr);

                verArgs.Add("--nested-contract");
                verArgs.Add(nestedFull);
                foreach (var calleeName in calleeNames)
                {
                    var calleeDir = keepCapture != null
                        ? Path.Combine(captureDir + "-callees", SanitizeName(calleeName))
                        : Path.Combine(Path.GetTempPath(), "oml-prove-callee-" + Guid.NewGuid().ToString("N"));
                    if (ownTemp) calleeTempDirs.Add(calleeDir);
                    var cCapArgs = new List<string>(prefix)
                    {
                        "capture", "--module", modulePath, "--action", calleeName,
                        "--oml", selfOml, "--out", calleeDir, "--json"
                    };
                    var cExit = RunChild(exe, cCapArgs, captureStdout: true, out var cStdout);
                    if (cExit != 0)
                    {
                        if (!string.IsNullOrWhiteSpace(cStdout)) Console.WriteLine(cStdout.TrimEnd());
                        return cExit;
                    }
                    verArgs.Add("--callee-capture");
                    verArgs.Add($"{calleeName}={calleeDir}");
                }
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
            foreach (var cDir in calleeTempDirs)
            {
                if (Directory.Exists(cDir))
                {
                    try { Directory.Delete(cDir, recursive: true); } catch { }
                }
            }
        }
    }

    private static List<string> ReadNestedCalleeActions(string path, out string? error)
    {
        error = null;
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var fi = new FileInfo(path);
            if (fi.Length > 1024 * 1024)
            {
                error = "Nested contract file exceeds 1 MB limit.";
                return names;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(path),
                new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "Nested contract must be a JSON object.";
                return names;
            }
            if (!doc.RootElement.TryGetProperty("callees", out var callees) || callees.ValueKind != JsonValueKind.Array)
            {
                error = "Nested contract must contain a 'callees' array.";
                return names;
            }
            foreach (var item in callees.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("action", out var actProp)
                    || actProp.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(actProp.GetString()))
                {
                    error = "Each callee entry in 'callees' must have a non-empty string 'action'.";
                    return names;
                }
                var action = actProp.GetString()!.Trim();
                if (seen.Add(action)) names.Add(action);
            }
            return names;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return names;
        }
    }

    private static string SanitizeName(string name)
    {
        var chars = name.Where(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-').ToArray();
        var cleaned = new string(chars).Trim('-', '_');
        if (cleaned.Length == 0 || cleaned is "." or "..")
        {
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name));
            return "callee_" + Convert.ToHexString(hash)[..12].ToLowerInvariant();
        }
        return cleaned;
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
            RedirectStandardOutput = true,
            RedirectStandardError = false,
            CreateNoWindow = true,
        };
        psi.Environment[GuardEnv] = "1";
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi);
        if (proc == null) return 5;
        const int maxChars = 16 * 1024 * 1024;
        var sb = new System.Text.StringBuilder();
        var buf = new char[8192];
        int n;
        while ((n = proc.StandardOutput.Read(buf, 0, buf.Length)) > 0)
        {
            if (sb.Length + n > maxChars)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return 5;
            }
            sb.Append(buf, 0, n);
        }
        proc.WaitForExit();
        var text = sb.ToString();
        if (captureStdout)
            stdout = text;
        else if (text.Length > 0)
            Console.Out.Write(text);
        return proc.ExitCode;
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string? ProjectConfigValue(string? startDir, string key)
    {
        try
        {
            var dir = string.IsNullOrWhiteSpace(startDir) ? Environment.CurrentDirectory : startDir;
            var root = OmlCli.Project.ProjectConfig.RootOf(dir) ?? OmlCli.Project.ProjectConfig.RootOf(Environment.CurrentDirectory);
            if (root == null) return null;
            var cfg = OmlCli.Project.ProjectConfig.Load(root);
            return cfg.IsSet(key) ? cfg.Get(key) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractOption(string[] args, string flag)
    {
        string? value = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] != flag) continue;
            if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)) return null;
            if (value != null) return null;
            value = args[i + 1];
            i++;
        }
        return value;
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

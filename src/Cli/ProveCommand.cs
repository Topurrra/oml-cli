using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OmlCli.Cli;

/// <summary>
/// Thin launcher-only adapter for OMLean (`oml prove`).
/// Loads zero Service Studio assemblies, adds zero overhead to other commands,
/// prevents recursive invocation via OMLEAN_IN_PROVE=1, preserves exit codes 0-5,
/// and provides a content-addressed capture + result cache safe for concurrent runs.
/// </summary>
internal static class ProveCommand
{
    private const string GuardEnv = "OMLEAN_IN_PROVE";
    private const string HelpText = """
        oml prove <module.oml> <Action> --contract <file> --bindings <file> [--cache <dir>] [--no-cache] [--out <dir>] [--keep-capture <dir>] [--omlean <path>] [--lean-bin <dir>] [--timeout <sec>] [--scale-rounding <auto|warn|fail|off>] [--json]
        oml prove <module.oml> <Action> --guard-contract <file> [--cache <dir>] [--no-cache] [--out <dir>] [--keep-capture <dir>] [--omlean <path>] [--lean-bin <dir>] [--timeout <sec>] [--scale-rounding <auto|warn|fail|off>] [--json]
        oml prove <module.oml> <Action> --math-contract <file> [--cache <dir>] [--no-cache] [--out <dir>] [--keep-capture <dir>] [--omlean <path>] [--lean-bin <dir>] [--timeout <sec>] [--scale-rounding <auto|warn|fail|off>] [--json]
        oml prove <module.oml> <Action> --nested-contract <file> [--cache <dir>] [--no-cache] [--out <dir>] [--keep-capture <dir>] [--omlean <path>] [--lean-bin <dir>] [--timeout <sec>] [--scale-rounding <auto|warn|fail|off>] [--json]
        oml prove diff <before.oml> <after.oml> <Action> [--scale <n>] [--rounding <half-away|floor>] [--domains <file>] [--cache <dir>] [--no-cache] [--out <dir>] [--omlean <path>] [--lean-bin <dir>] [--timeout <sec>] [--json]
        oml prove replay --result <file> --capture <dir> --contract <file> --bindings <file> [--omlean <path>] [--lean-bin <dir>] [--timeout <sec>] [--json]
        oml prove compare --base <file> --candidate <file> [--omlean <path>] [--json]

        Runs the external OMLean formal verifier (Lean 4.33.1, zero axioms, kernel replay).
        Exit codes match OMLean: 0 proved, 1 counterexample, 2 unsupported, 3 inconclusive, 4 invalid/usage, 5 tool error.
        """;

    private sealed record CachedProveResult(int ExitCode, string Stdout);

    public static int Run(string[] args)
    {
        var (code, stdout, stderr) = RunDirect(args);
        if (stdout.Length > 0) Console.Out.Write(stdout);
        if (stderr.Length > 0) Console.Error.Write(stderr);
        return code;
    }

    internal static (int Code, string Stdout, string Stderr) RunDirect(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h")
            return (0, HelpText + Environment.NewLine, "");

        if (Environment.GetEnvironmentVariable(GuardEnv) == "1")
            return FormatError(args.Contains("--json"), 4, "recursive-prove",
                "Refusing recursive 'oml prove' invocation inside OMLean.");

        if (args[0] == "diff")
            return RunDiff(args[1..]);

        if (args[0] is "replay" or "compare")
        {
            var (exe, prefix, missing) = FindOmlean(ExtractOption(args, "--omlean"));
            if (missing != null || exe == null)
                return FormatError(args.Contains("--json"), 5, "omlean-missing", missing ?? "OMLean not found.");
            var forward = StripOption(args, "--omlean");
            var code = RunChild(exe, [.. prefix, .. forward], out var stdout, out var stderr);
            return (code, stdout, stderr);
        }

        return RunVerifyAction(args);
    }

    private static (int Code, string Stdout, string Stderr) RunDiff(string[] args)
    {
        var json = args.Contains("--json");
        if (args.Length < 3 || args[0].StartsWith('-') || args[1].StartsWith('-') || args[2].StartsWith('-'))
            return FormatError(json, 4, "usage",
                "Expected: oml prove diff <before.oml> <after.oml> <Action> [--scale <n>] [--rounding <half-away|floor>] [--domains <file>] [--cache <dir>] [--no-cache] [--out <dir>] [--omlean <path>] [--lean-bin <dir>] [--timeout <sec>] [--json]");

        var beforePath = Path.GetFullPath(args[0]);
        var afterPath = Path.GetFullPath(args[1]);
        var actionName = args[2];
        if (!File.Exists(beforePath))
            return FormatError(json, 4, "module-not-found", $"Before module file not found: {beforePath}");
        if (!File.Exists(afterPath))
            return FormatError(json, 4, "module-not-found", $"After module file not found: {afterPath}");

        var cfgOmlean = ProjectConfigValue(Path.GetDirectoryName(beforePath), "prove.omleanPath");
        var cfgRounding = ProjectConfigValue(Path.GetDirectoryName(beforePath), "prove.rounding");

        var (exe, prefix, missing) = FindOmlean(ExtractOption(args, "--omlean") ?? NullIfEmpty(cfgOmlean));
        if (missing != null || exe == null)
            return FormatError(json, 5, "omlean-missing", missing ?? "OMLean not found.");

        var selfOml = Environment.ProcessPath;
        if (string.IsNullOrEmpty(selfOml) || !File.Exists(selfOml))
            return FormatError(json, 5, "oml-path-unknown", "Could not determine current oml executable path.");

        var scale = ExtractOption(args, "--scale");
        var rounding = ExtractOption(args, "--rounding") ?? NullIfEmpty(cfgRounding);
        var domains = ExtractOption(args, "--domains");
        var outDir = ExtractOption(args, "--out");
        var leanBin = ExtractOption(args, "--lean-bin");
        var timeout = ExtractOption(args, "--timeout");
        var cacheOpt = ExtractOption(args, "--cache");
        var noCache = args.Contains("--no-cache");
        if (scale != null && (!int.TryParse(scale, out var sc) || sc < 0 || sc > 12))
            return FormatError(json, 4, "usage", "Expected --scale integer between 0 and 12.");
        if (rounding != null && rounding is not ("half-away" or "floor"))
            return FormatError(json, 4, "usage", "Expected --rounding to be 'half-away' or 'floor'.");
        if (timeout != null && (!int.TryParse(timeout, out var ts) || ts < 1 || ts > 600))
            return FormatError(json, 4, "usage", "Expected --timeout integer between 1 and 600.");
        if (domains != null && !File.Exists(Path.GetFullPath(domains)))
            return FormatError(json, 4, "domains-not-found", $"Domains file not found: {domains}");

        var cacheRoot = noCache ? null : ResolveCacheRoot(cacheOpt);
        var toolDigest = cacheRoot != null ? ComputeToolDigest(exe, prefix, selfOml) : "";
        var beforeSha = cacheRoot != null ? HashFile(beforePath) : "";
        var afterSha = cacheRoot != null ? HashFile(afterPath) : "";
        var domainsSha = cacheRoot != null && domains != null ? HashFile(Path.GetFullPath(domains)) : "";

        string? resultCacheKey = null;
        if (cacheRoot != null && outDir == null)
        {
            resultCacheKey = HashStrings("oml-prove-diff-1", beforeSha, afterSha, actionName,
                scale ?? "2", rounding ?? "half-away", domainsSha, toolDigest, json ? "json" : "text");
            if (TryReadResultCache(cacheRoot, resultCacheKey, out var cached))
                return (cached.ExitCode, cached.Stdout, "");
        }

        string? beforeTemp = null, afterTemp = null;
        try
        {
            var (bExit, bDir, bOut, bErr) = ObtainCapture(exe, prefix, selfOml, beforePath, beforeSha, actionName, cacheRoot, toolDigest, null, out var bOwned);
            if (bOwned) beforeTemp = bDir;
            if (bExit != 0)
                return (bExit, bOut, bErr);

            var (aExit, aDir, aOut, aErr) = ObtainCapture(exe, prefix, selfOml, afterPath, afterSha, actionName, cacheRoot, toolDigest, null, out var aOwned);
            if (aOwned) afterTemp = aDir;
            if (aExit != 0)
                return (aExit, aOut, aErr);

            var diffArgs = new List<string>(prefix)
            {
                "diff", "--before", bDir, "--after", aDir, "--action", actionName
            };
            if (scale != null) { diffArgs.Add("--scale"); diffArgs.Add(scale); }
            if (rounding != null) { diffArgs.Add("--rounding"); diffArgs.Add(rounding); }
            if (domains != null) { diffArgs.Add("--domains"); diffArgs.Add(Path.GetFullPath(domains)); }
            if (outDir != null) { diffArgs.Add("--out"); diffArgs.Add(Path.GetFullPath(outDir)); }
            if (leanBin != null) { diffArgs.Add("--lean-bin"); diffArgs.Add(Path.GetFullPath(leanBin)); }
            if (timeout != null) { diffArgs.Add("--timeout"); diffArgs.Add(timeout); }
            if (json) diffArgs.Add("--json");

            var code = RunChild(exe, diffArgs, out var stdout, out var stderr);
            if (cacheRoot != null && resultCacheKey != null && code is 0 or 1 or 2)
                TryWriteResultCache(cacheRoot, resultCacheKey, code, stdout);
            return (code, stdout, stderr);
        }
        finally
        {
            if (beforeTemp != null && Directory.Exists(beforeTemp)) { try { Directory.Delete(beforeTemp, recursive: true); } catch { } }
            if (afterTemp != null && Directory.Exists(afterTemp)) { try { Directory.Delete(afterTemp, recursive: true); } catch { } }
        }
    }

    private static (int Code, string Stdout, string Stderr) RunVerifyAction(string[] args)
    {
        var json = args.Contains("--json");
        if (args.Length < 2 || args[0].StartsWith('-') || args[1].StartsWith('-'))
            return FormatError(json, 4, "usage", HelpText);

        var modulePath = Path.GetFullPath(args[0]);
        var actionName = args[1];
        if (!File.Exists(modulePath))
            return FormatError(json, 4, "module-not-found", $"Module file not found: {modulePath}");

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
            return FormatError(json, 4, "usage", "Supply --contract <file> --bindings <file>, OR --guard-contract <file>, OR --math-contract <file>, OR --nested-contract <file>.");

        var (exe, prefix, missing) = FindOmlean(omleanOverride);
        if (missing != null || exe == null)
            return FormatError(json, 5, "omlean-missing", missing ?? "OMLean not found.");

        var selfOml = Environment.ProcessPath;
        if (string.IsNullOrEmpty(selfOml) || !File.Exists(selfOml))
            return FormatError(json, 5, "oml-path-unknown", "Could not determine current oml executable path.");

        var profile = hasGuard ? "guard" : hasMath ? "math" : hasNested ? "nested" : "v1";
        var contractPath = Path.GetFullPath(hasGuard ? guardContract! : hasMath ? mathContract! : hasNested ? nestedContract! : contract!);
        var bindingsPath = hasV1 ? Path.GetFullPath(bindings!) : null;
        if (!File.Exists(contractPath))
            return FormatError(json, 4, "contract-not-found", $"Contract file not found: {contractPath}");
        if (bindingsPath != null && !File.Exists(bindingsPath))
            return FormatError(json, 4, "bindings-not-found", $"Bindings file not found: {bindingsPath}");

        var cacheRoot = noCache ? null : ResolveCacheRoot(cache);
        var toolDigest = cacheRoot != null ? ComputeToolDigest(exe, prefix, selfOml) : "";
        var moduleSha = cacheRoot != null ? HashFile(modulePath) : "";
        var contractSha = cacheRoot != null ? HashFile(contractPath) : "";
        var bindingsSha = cacheRoot != null && bindingsPath != null ? HashFile(bindingsPath) : "";

        string? resultCacheKey = null;
        if (cacheRoot != null && outDir == null && keepCapture == null)
        {
            resultCacheKey = HashStrings("oml-prove-res-1", moduleSha, actionName, profile,
                contractSha, bindingsSha, scaleRounding ?? "auto", toolDigest, json ? "json" : "text");
            if (TryReadResultCache(cacheRoot, resultCacheKey, out var cached))
                return (cached.ExitCode, cached.Stdout, "");
        }

        string? ownTempCapture = null;
        var calleeTempDirs = new List<string>();

        try
        {
            var (capExit, captureDir, capStdout, capStderr) = ObtainCapture(
                exe, prefix, selfOml, modulePath, moduleSha, actionName,
                keepCapture == null ? cacheRoot : null, toolDigest,
                keepCapture != null ? Path.GetFullPath(keepCapture) : null, out var capOwned);
            if (capOwned) ownTempCapture = captureDir;
            if (capExit != 0)
                return (capExit, capStdout, capStderr);

            var verArgs = new List<string>(prefix) { "verify", "--capture", captureDir };
            if (hasGuard)
            {
                verArgs.Add("--guard-contract");
                verArgs.Add(contractPath);
            }
            else if (hasMath)
            {
                verArgs.Add("--math-contract");
                verArgs.Add(contractPath);
            }
            else if (hasNested)
            {
                var calleeNames = ReadNestedCalleeActions(contractPath, out var parseErr);
                if (parseErr != null)
                    return FormatError(json, 4, "invalid-nested-contract", parseErr);

                verArgs.Add("--nested-contract");
                verArgs.Add(contractPath);
                foreach (var calleeName in calleeNames)
                {
                    var explicitCalleeDir = keepCapture != null
                        ? Path.Combine(captureDir + "-callees", SanitizeName(calleeName))
                        : null;
                    var (cExit, calleeDir, cStdout, cStderr) = ObtainCapture(
                        exe, prefix, selfOml, modulePath, moduleSha, calleeName,
                        keepCapture == null ? cacheRoot : null, toolDigest, explicitCalleeDir, out var cOwned);
                    if (cOwned) calleeTempDirs.Add(calleeDir);
                    if (cExit != 0)
                        return (cExit, cStdout, cStderr);
                    verArgs.Add("--callee-capture");
                    verArgs.Add($"{calleeName}={calleeDir}");
                }
            }
            else
            {
                verArgs.Add("--contract");
                verArgs.Add(contractPath);
                verArgs.Add("--bindings");
                verArgs.Add(bindingsPath!);
                if (cache != null) { verArgs.Add("--cache"); verArgs.Add(Path.GetFullPath(cache)); }
                if (noCache) verArgs.Add("--no-cache");
            }
            if (outDir != null) { verArgs.Add("--out"); verArgs.Add(Path.GetFullPath(outDir)); }
            if (leanBin != null) { verArgs.Add("--lean-bin"); verArgs.Add(Path.GetFullPath(leanBin)); }
            if (timeout != null) { verArgs.Add("--timeout"); verArgs.Add(timeout); }
            if (scaleRounding != null) { verArgs.Add("--scale-rounding"); verArgs.Add(scaleRounding); }
            if (json) verArgs.Add("--json");

            var code = RunChild(exe, verArgs, out var stdout, out var stderr);
            if (cacheRoot != null && resultCacheKey != null && code is 0 or 1 or 2)
                TryWriteResultCache(cacheRoot, resultCacheKey, code, stdout);
            return (code, stdout, stderr);
        }
        finally
        {
            if (ownTempCapture != null && Directory.Exists(ownTempCapture))
            {
                try { Directory.Delete(ownTempCapture, recursive: true); } catch { }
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

    private static (int ExitCode, string Dir, string Stdout, string Stderr) ObtainCapture(
        string exe, string[] prefix, string selfOml,
        string modulePath, string moduleSha, string actionName,
        string? cacheRoot, string toolDigest, string? explicitDir, out bool ownedTemp)
    {
        ownedTemp = false;
        if (explicitDir == null && cacheRoot != null)
        {
            var capKey = HashStrings("oml-prove-cap-1", moduleSha, actionName, toolDigest);
            var cachedDir = Path.Combine(cacheRoot, "captures", capKey);
            if (File.Exists(Path.Combine(cachedDir, "manifest.json")))
                return (0, cachedDir, "", "");

            var tempDir = Path.Combine(Path.GetTempPath(), "oml-prove-cap-" + Guid.NewGuid().ToString("N"));
            var capArgs = new List<string>(prefix)
            {
                "capture", "--module", modulePath, "--action", actionName,
                "--oml", selfOml, "--out", tempDir, "--json"
            };
            var rc = RunChild(exe, capArgs, out var stdout, out var stderr);
            if (rc != 0)
            {
                ownedTemp = true;
                return (rc, tempDir, stdout, stderr);
            }

            try
            {
                Directory.CreateDirectory(Path.Combine(cacheRoot, "captures"));
                if (!Directory.Exists(cachedDir))
                {
                    Directory.Move(tempDir, cachedDir);
                    return (0, cachedDir, stdout, stderr);
                }
                // Another concurrent worker already populated this exact content-addressed capture.
                try { Directory.Delete(tempDir, recursive: true); } catch { }
                return (0, cachedDir, stdout, stderr);
            }
            catch
            {
                if (File.Exists(Path.Combine(cachedDir, "manifest.json")))
                {
                    try { Directory.Delete(tempDir, recursive: true); } catch { }
                    return (0, cachedDir, stdout, stderr);
                }
                ownedTemp = true;
                return (0, tempDir, stdout, stderr);
            }
        }

        var dir = explicitDir ?? Path.Combine(Path.GetTempPath(), "oml-prove-" + Guid.NewGuid().ToString("N"));
        ownedTemp = explicitDir == null;
        var args = new List<string>(prefix)
        {
            "capture", "--module", modulePath, "--action", actionName,
            "--oml", selfOml, "--out", dir, "--json"
        };
        var code = RunChild(exe, args, out var outText, out var errText);
        return (code, dir, outText, errText);
    }

    private static string ResolveCacheRoot(string? explicitCache)
    {
        if (!string.IsNullOrWhiteSpace(explicitCache))
            return Path.GetFullPath(explicitCache);
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localApp))
            localApp = Path.GetTempPath();
        return Path.Combine(localApp, "oml-cli", "prove-cache");
    }

    private static bool TryReadResultCache(string cacheRoot, string key, out CachedProveResult result)
    {
        result = new CachedProveResult(0, "");
        try
        {
            var path = Path.Combine(cacheRoot, "results", key + ".json");
            if (!File.Exists(path)) return false;
            var parsed = JsonSerializer.Deserialize<CachedProveResult>(File.ReadAllBytes(path));
            if (parsed == null || parsed.ExitCode is not (0 or 1 or 2) || string.IsNullOrEmpty(parsed.Stdout))
                return false;
            result = parsed;
            return true;
        }
        catch { return false; }
    }

    private static void TryWriteResultCache(string cacheRoot, string key, int exitCode, string stdout)
    {
        if (string.IsNullOrEmpty(stdout)) return;
        try
        {
            var dir = Path.Combine(cacheRoot, "results");
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, key + ".json");
            var tmp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new CachedProveResult(exitCode, stdout));
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, target, overwrite: true);
        }
        catch { /* cache write is best-effort */ }
    }

    private static string ComputeToolDigest(string exe, string[] prefix, string selfOml)
    {
        using var sha = SHA256.Create();
        void AddFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                var info = new FileInfo(path);
                var header = Encoding.UTF8.GetBytes($"{Path.GetFileName(path)}:{info.Length}:{info.LastWriteTimeUtc.Ticks}\0");
                sha.TransformBlock(header, 0, header.Length, null, 0);
            }
            catch { }
        }
        AddFile(selfOml);
        var omlBase = Path.GetDirectoryName(selfOml) ?? "";
        AddFile(Path.Combine(omlBase, "oml.dll"));
        AddFile(Path.Combine(omlBase, "OmlCli.Core.dll"));

        var omleanPath = prefix.Length > 0 ? prefix[0] : exe;
        AddFile(omleanPath);
        var omleanDir = Path.GetDirectoryName(omleanPath) ?? "";
        AddFile(Path.Combine(omleanDir, "omlean.dll"));
        AddFile(Path.Combine(omleanDir, "Omlean.Core.dll"));

        // Include Audit.lean fingerprint when located in a sibling/ancestor lean folder.
        var cur = omleanDir;
        for (var i = 0; i < 6 && !string.IsNullOrEmpty(cur); i++)
        {
            var audit = Path.Combine(cur, "lean", "OMLean", "Audit.lean");
            if (File.Exists(audit)) { AddFile(audit); break; }
            cur = Path.GetDirectoryName(cur) ?? "";
        }

        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    private static string HashFile(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static string HashStrings(params string[] parts)
    {
        var raw = string.Join("\0", parts);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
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

    private static int RunChild(string exe, List<string> args, out string stdout, out string stderr)
    {
        stdout = "";
        stderr = "";
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.Environment[GuardEnv] = "1";
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi);
        if (proc == null) return 5;
        const int maxChars = 16 * 1024 * 1024;
        static string ReadAllBounded(StreamReader reader, Process p)
        {
            var sb = new StringBuilder();
            var buf = new char[8192];
            int n;
            while ((n = reader.Read(buf, 0, buf.Length)) > 0)
            {
                if (sb.Length + n > maxChars)
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                    throw new InvalidOperationException("Process output limit exceeded.");
                }
                sb.Append(buf, 0, n);
            }
            return sb.ToString();
        }
        var outTask = Task.Run(() => ReadAllBounded(proc.StandardOutput, proc));
        var errTask = Task.Run(() => ReadAllBounded(proc.StandardError, proc));
        try
        {
            Task.WaitAll(outTask, errTask);
            proc.WaitForExit();
            stdout = outTask.Result;
            stderr = errTask.Result;
            return proc.ExitCode;
        }
        catch
        {
            return 5;
        }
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

    private static (int Code, string Stdout, string Stderr) FormatError(bool json, int code, string reason, string message)
    {
        if (json)
            return (code, JsonSerializer.Serialize(new { format = "oml-prove-1", status = code == 5 ? "tool-error" : "invalid", reason, message }) + Environment.NewLine, "");
        return (code, "", $"[{reason}] {message}" + Environment.NewLine);
    }
}

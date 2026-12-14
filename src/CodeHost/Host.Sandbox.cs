using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCodeMode.Sandbox;

namespace OmlCli.CodeHost;

internal sealed partial class Host
{
    public const string EngineSandbox = "OmlCodeMode NDJSON v1";

    // oml's guest helper (codemode/engine/oml_guest.py): runs the program in the engine's guest the way oml programs
    // run.
    internal GuestHelper OmlGuest() => guest ??= new GuestHelper("_oml", ReadShipped(Codemode, "oml_guest.py"));

    // The guest's helper modules for a pass: oml's own first, then the project's (helpers.<name>) as the execution
    // started with them (the record keeps their sources, so a resumed pass loads the same ones).
    internal IReadOnlyList<GuestHelper> GuestHelpers(JsonObject start) => HelperList(HelpersOf(start));

    List<GuestHelper> HelperList(JsonObject sources)
    {
        var list = new List<GuestHelper> { OmlGuest() };
        foreach (var (name, source) in sources.OrderBy(p => p.Key, StringComparer.Ordinal))
            if (PyJson.Str(source) is { } text) list.Add(new GuestHelper(name, text));
        return list;
    }

    static string ReadShipped(string codemode, string name)
    {
        var path = Path.Combine(codemode, "engine", name);
        try { return File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw ShippedMissing(path, e.Message);
        }
    }

    static HostError ShippedMissing(string path, string why) =>
        new(
            "ConfigError",
            $"oml's sandbox file {path.Replace('\\', '/')} cannot be read: {why}",
            "Reinstall oml: codemode/engine/ ships with it.",
            2);

    // The engine's executor and its runner. A pass command starts it before anything else (Sandbox.Start in TryRun, on
    // another thread while the host is built), so the guest's start-up overlaps building the host, reading the program
    // and starting the oml MCP server. One warm process (WarmSandboxPool) serves this one command and is not replaced:
    // a replacement process made "1 + 1" take 159.7 ms instead of 153.5 (medians of 15). The helpers are not preloaded:
    // the run frame reaches the guest before its Python has started, so a preload only adds the engine lib's compile to
    // the start (interleaved medians of 15: 159.7 ms preloaded, 156.0 without; one oml call 215.6 and 211.7).
    // The guest is a plain child process (isolation off: it may write files and start processes) running `python -I`
    // with a clean environment and an empty scratch folder of its own as its working folder, deleted afterwards, and no
    // memory cap. The engine's own time limit is above oml's (limits.timeout_s, in Gateway).
    ISandboxExecutor Executor()
    {
        if (executor is not null) return executor;
        sandbox ??= Sandbox.Start(pythonExe, Codemode, Config);
        var started = sandbox.GetAwaiter().GetResult();
        scratch = started.Scratch;
        guest ??= started.Guest;
        if (started.Error is not null) throw started.Error;
        return executor = started.Pool!;
    }

    Task<Sandbox>? sandbox;
    string? scratch;

    sealed record Sandbox(ISandboxExecutor? Pool, string? Scratch, GuestHelper? Guest, HostError? Error)
    {
        // Everything the guest needs that does not wait on the host: the runner on disk, the config's time limit, oml's
        // helper.
        public static Task<Sandbox> Start(string python, string codemode, JsonObject config) => Task.Run(() =>
        {
            try
            {
                var runner = Path.Combine(codemode, "engine", "sandbox_runner.py");
                if (!File.Exists(runner)) throw ShippedMissing(runner, "it does not exist");
                var guest = new GuestHelper("_oml", ReadShipped(codemode, "oml_guest.py"));
                var timeoutS = Number(config["limits"]?["timeout_s"]) ?? Number(DefaultLimits["timeout_s"]) ?? 60;
                var timeout = (int)Math.Clamp(timeoutS * 1000 + 60_000, 200, int.MaxValue);
                var scratch = NewScratch();
                var pool =
                    new WarmSandboxPool(
                        python,
                        ["-I", runner],
                        scratch,
                        1,
                        timeout,
                        Isolation,
                        cleanEnv: true,
                        replenish: false,
                        cleanEnvAllow: GuestEnv);
                return new Sandbox(pool, scratch, guest, null);
            }
            catch (HostError e) { return new Sandbox(null, null, null, e); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return new Sandbox(
                    null,
                    null,
                    null,
                    new HostError(
                        "ExecutorStartFailed",
                        "could not make the sandbox's scratch folder: " + e.Message,
                        "Check that the temp folder (TEMP) exists and can be written.",
                        1));
            }
        });
    }

    // The guest's environment: only these names (the engine replaces its own list by this one; SYSTEMROOT is always
    // kept).
    static readonly string[] GuestEnv =
        ["PATH", "SYSTEMROOT", "SYSTEMDRIVE", "WINDIR", "TEMP", "TMP", "TMPDIR", "LANG", "LC_ALL"];

    static readonly GuestIsolationOptions Isolation = new(Mode: GuestIsolationLevel.Off, MemoryLimitMb: 0);

    static string NewScratch() =>
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codemode-sbx-" + Guid.NewGuid().ToString("N")[..8]))
            .FullName;

    // One process per check, for the doctor.
    SubprocessSandboxExecutor NewExecutor(string python)
    {
        var runner = Path.Combine(Codemode, "engine", "sandbox_runner.py");
        var timeout = (int)Math.Clamp(Limit("timeout_s") * 1000 + 60_000, 200, int.MaxValue);
        scratch ??= NewScratch();
        return new SubprocessSandboxExecutor(
            python, ["-I", runner], scratch, timeout, Isolation, cleanEnv: true, cleanEnvAllow: GuestEnv);
    }

    // The helper modules (config "helpers"), kept under their hash in <home>/helpers as the Python host keeps them.
    string? KeepHelpers()
    {
        var sources = CurrentHelpers();
        if (sources.Count == 0) return null;
        var text = PyJson.Canonical(sources);
        var digest = PyJson.Sha256Hex(text);
        var path = Path.Combine(Home, "helpers", digest + ".json");
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = $"{path}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, text, Encoding.ASCII);
            try { File.Move(temp, path, overwrite: true); } catch (IOException) { File.Delete(temp); }
        }
        return digest;
    }

    JsonObject? loadedHelpers;

    // The helper modules as they are on disk now: name.py becomes helpers.name; _private.py is skipped.
    public JsonObject CurrentHelpers()
    {
        if (loadedHelpers is not null) return loadedHelpers;
        var folder = PyJson.Str(Config["helpers"]);
        if (string.IsNullOrEmpty(folder)) return loadedHelpers = new JsonObject();
        if (!Directory.Exists(folder))
            throw new HostError(
                "ConfigError",
                $"the helpers folder {folder} does not exist",
                "Create it and put .py files in it, or remove \"helpers\" from the config.",
                2);
        var sources = new JsonObject();
        foreach (var file in Directory.GetFiles(folder, "*.py").Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.StartsWith('_')) continue;
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z0-9_]+$"))
                throw new HostError(
                    "ConfigError",
                    $"the helper file {Path.GetFileName(file)} cannot be used: its name must be lowercase letters, digits and underscores",
                    null,
                    2);
            sources[name] = Decode(File.ReadAllBytes(file));
        }
        return loadedHelpers = sources;
    }

    public JsonObject HelpersOf(JsonObject start)
    {
        if (PyJson.Str(start["helpers_sha256"]) is not { Length: > 0 } digest) return new JsonObject();
        try
        {
            return PyJson.Parse(
                File.ReadAllText(Path.Combine(Home, "helpers", digest + ".json"), Encoding.ASCII)) as JsonObject
                    ?? new JsonObject();
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            throw new HostError(
                "StateError",
                $"the helper modules execution {PyJson.Str(start["id"])} started with are no longer in the data folder",
                "Run the program again; it will use the helpers as they are now.",
                2);
        }
    }
}

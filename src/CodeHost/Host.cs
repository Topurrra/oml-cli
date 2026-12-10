using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;
using OmlCodeMode.Policy;
using OmlCodeMode.Runtime;
using OmlCodeMode.Sandbox;

namespace OmlCli.CodeHost;

// oml code's host in this process: `oml code run`, `get`, `approve`, `reject`, `cancel`, `wait`, `show`, `executions`
// and `verify` run on OmlCodeMode (the user's C# runtime: approvals, the hash-chained execution log, the parallel batch
// with one outcome per call, the execution id) with the same arguments, JSON fields, exit codes, records and hints as
// the Python host (codemode_runtime 0.5.0 with oml_code.py). Programs run in the engine's sandbox: its executor
// (WarmSandboxPool: one process per command, started before the host is built, not replaced after the run) and its
// runner (codemode/engine/sandbox_runner.py and sandbox_runner_lib.py, NDJSON v1, as vendored), on the engine's guest
// API: tool calls (call, call_batch), repeat/grep/head/tail, summarize/shape/pick/table/diff, typed --arg text and its notes
// (args + the run context), helper modules. oml's guest helper (codemode/engine/oml_guest.py, about half the 0.5.0
// library's size; the library itself no longer goes into the guest) keeps what the engine's guest
// does differently and what oml's records depend on: how a program runs (top-level return anywhere, the value of a
// trailing if/with/try, SystemExit as an outcome, no special `result` variable), state across programs, steps, search,
// describe, catalog, run(snippet), tools.ns.tool, the helpers object, and the outcome with oml's hints, so programs,
// records, JSON fields and hints are as before. The guest process is what the 0.5.0 runner's was on main: a plain child
// process (no job isolation: it may write files and start processes), `python -I`, an empty scratch folder as its
// working folder, and a clean environment: exactly the names main's had (PATH, SYSTEMROOT, SYSTEMDRIVE, WINDIR, TEMP,
// TMP, TMPDIR, LANG, LC_ALL; sandbox.cleanEnvAllow). A record says which sandbox ran it (start.sandbox); a paused execution of the older sandbox is not
// approved or rejected here (run it again), while show and verify still read it.
//
// Not taken from the engine (it does it differently, or refuses it):
//   - The engine's step/state ($step.get/$step.put, a per-run dict) and session: oml's state is the session dict under
//     the name `state`, and oml's step is one recorded step with no calls inside; both keep oml's record format so a
//     record replays and verifies on either host. The engine's result repr, notes and failed-program variables need a
//     run context (a compile of the engine's report code on every run, 0.76 ms measured) and differ in detail (the
//     engine computes every result's repr, adds reprs of variables, and its trailing-block rules are its own); oml's
//     helper does those as the 0.5.0 runner did. The engine's preload of helper modules (sandbox.preloadHelpers) is not
//     used: it measured slower for a one-shot command (Executor). The engine's search/describe/describe_many/
//     catalog/snippet/skills read its own catalog and write no record; oml's are requests to oml's catalog.
//   - sandbox.envPassthrough (refused): a config with executor.env_passthrough goes to the Python host.
//   - approval.requireTerminal false (refused): oml decides require_terminal, standing and the TTL itself (Approve).
//   - McpStdioConnector: oml keeps McpConnector (its result shapes, inherit_env and masking match the Python host's).
//
// Taken from OmlCodeMode 397ca6d (the policy table in tests/CodeHostTests, the replay and timing checks in code-check):
//   - PolicyEngine decides every call (OmlPolicy builds it from the config; PyPolicy is gone).
//   - The runtime times each call out (ToolTimeoutsMs, resolved per tool by TimeoutLimits) and records a timed-out or
//     failed call as call_failed, which a resumed pass replays as the same failure without calling again. A
//     connector's failure is a ToolFailureException; McpConnector's own timer and its failure-as-a-value are gone.
//
// Kept here, not taken from it:
//   - McpConnector, not McpStdioConnector (397ca6d has schemas, a lazy start, notifications/cancelled, a grace period and
//     protocol negotiation now; see the header of McpConnector.cs for what is still missing: deep replies, inherit_env
//     globs, secret masking, unwrapping, startup and concurrency limits).
//   - The pass number from oml's record, which the abort paths write too: the runtime's PassNumber agrees with it now
//     (one "pass" entry per resume), but a pass killed between the runtime's entry and oml's would leave a gap.
//
// Everything else stays on the Python host (oml_code.py): serve, daemon (retired: code.daemon has no effect, the Python
// host is always told it is off), doctor, config, prompt, instructions, search, describe, init, demo, snippet, agent,
// bench, prune; run with --interactive, --detach, --check, --reuse or --daemon; executions while a listed one says
// running (the Python host settles it); "last"
// for a named agent; a config with a connector other than mcp-stdio, an executor command, compact_results or anything
// this host does not know; and get, approve, reject, cancel, wait and verify of an execution the Python host recorded
// (show reads both). The hidden option --host python (CodeMode.Run) sends every command there. TryRun returns null for all of those.
internal sealed partial class Host : IDisposable
{
    public const string Version = "OmlCodeMode f52b9a1";
    const string NoProgramHint = "Write the program to a file with your editor or file tool and pass it with -f FILE. A short one can be the argument; - reads it from stdin.";
    static readonly JsonObject DefaultLimits = new()
    {
        ["timeout_s"] = 60,
        ["call_timeout_s"] = 30,
        ["startup_timeout_s"] = 20,
        ["max_calls"] = 200,
        ["max_value_bytes"] = 1_000_000,
        ["max_result_chars"] = 24_000,
        ["max_log_chars"] = 8_000,
        ["max_state_bytes"] = 1_000_000,
        ["catalog_cache_s"] = 300,
        ["max_guidance_chars"] = 4000,
    };

    public string Home { get; }
    public string EngineHome { get; }
    public string Codemode { get; }
    public JsonObject Config { get; }
    public JsonObject Limits { get; } = (JsonObject)DefaultLimits.DeepClone();
    public OmlPolicy Policy { get; }
    public Dictionary<string, McpConnector> Connectors { get; } = new(StringComparer.Ordinal);
    public Catalog Catalog { get; }
    public double ApprovalTtl { get; } = 86400;
    public string Standing { get; } = "all";
    public bool RequireTerminal { get; } = true;
    public string Agent { get; private set; } = "anonymous";
    readonly List<(string Pattern, double Seconds)> _callTimeouts = [];
    readonly string _python;
    ISandboxExecutor? _executor;
    GuestHelper? _guest;

    Host(string home, string codemode, string python, JsonObject config)
    {
        Home = home;
        EngineHome = Path.Combine(home, "host");
        Codemode = codemode;
        _python = python;
        Config = config;
        if (config["limits"] is JsonObject limits)
            foreach (var (k, v) in limits)
            {
                if (k == "call_timeouts")
                {
                    foreach (var (p, s) in v as JsonObject ?? throw Unsupported())
                        _callTimeouts.Add((p, s is JsonValue sv && sv.TryGetValue<double>(out var sec) ? sec : throw Unsupported()));
                    continue;
                }
                if (!DefaultLimits.ContainsKey(k) || v is not JsonValue n || !n.TryGetValue<double>(out _)) throw Unsupported();
                Limits[k] = v.DeepClone();
            }
        Policy = OmlPolicy.From(config["policy"] as JsonObject);
        if (config["approval"] is JsonObject approval)
            foreach (var (k, v) in approval)
                switch (k)
                {
                    case "require_terminal" when v is JsonValue b && b.TryGetValue<bool>(out var on): RequireTerminal = on; break;
                    case "ttl_s" when v is JsonValue t && t.TryGetValue<double>(out var ttl): ApprovalTtl = ttl; break;
                    case "standing" when PyJson.Str(v) is "off" or "same-tool" or "all": Standing = PyJson.Str(v)!; break;
                    default: throw Unsupported();
                }
        if (config["executor"] is JsonObject executor)
            foreach (var (k, v) in executor)
                switch (k)
                {
                    case "warm_pool_size": break;
                    // The engine's sandbox starts with a clean environment and passes nothing through: the Python host runs it.
                    case "env_passthrough" when v is JsonArray { Count: 0 }: break;
                    case "command" when v is null: break;
                    default: throw Unsupported(); // a container or jail command: the Python host runs it
                }
        if (config["compact_results"] is JsonValue compact && compact.TryGetValue<bool>(out var c) && c) throw Unsupported();
        foreach (var key in config.Select(p => p.Key))
            if (key is not ("connectors" or "policy" or "approval" or "limits" or "executor" or "helpers" or "retention" or "work_dir" or "guidance" or "llm" or "agent" or "compact_results"))
                throw Unsupported();
        foreach (var (name, spec) in config["connectors"] as JsonObject ?? [])
        {
            if (spec is not JsonObject s || PyJson.Str(s["type"]) != "mcp-stdio") throw Unsupported();
            var connector = new McpConnector(name, s, Limit("startup_timeout_s"));
            Connectors[name] = connector;
        }
        if (PyJson.Str(config["agent"]) is { Length: > 0 } agent) Agent = agent;
        Catalog = new Catalog(this);
    }

    sealed class UnsupportedConfig : Exception;
    static UnsupportedConfig Unsupported() => new();

    public double Limit(string key) => Number(Limits[key]) ?? 0;

    // A JSON number, whether parsed or built here (a JsonValue built from an int does not convert to double).
    static double? Number(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.Number
        && double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    public double CallTimeout(string connector, string path)
    {
        foreach (var (pattern, seconds) in _callTimeouts) if (OmlPolicy.Glob(path, pattern)) return seconds;
        var spec = Config["connectors"]?[connector] as JsonObject;
        return spec?["call_timeout_s"] is JsonValue v && v.TryGetValue<double>(out var s) && s > 0 ? s : Limit("call_timeout_s");
    }


    // procutil.stdin_is_terminal: a console handle, not merely a character device (NUL is one).
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll")] static extern bool GetConsoleMode(IntPtr handle, out uint mode);

    static bool StdinIsTerminal()
    {
        if (!OperatingSystem.IsWindows()) return !Console.IsInputRedirected;
        try { return GetConsoleMode(GetStdHandle(-10), out _); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    public void Dispose()
    {
        if (_executor is null && _sandbox is not null) Stop(_sandbox); // started for a pass that never ran
        else (_executor as IDisposable)?.Dispose();
        foreach (var c in Connectors.Values) c.Dispose();
        DeleteScratch(_scratch);
    }

    static void Stop(Task<Sandbox> sandbox)
    {
        var started = sandbox.GetAwaiter().GetResult();
        (started.Pool as IDisposable)?.Dispose();
        DeleteScratch(started.Scratch);
    }

    // The guest had the folder as its working folder: a guest that is still exiting may hold it for a moment.
    static void DeleteScratch(string? scratch)
    {
        for (var i = 0; scratch is not null && i < 40; i++)
        {
            try { Directory.Delete(scratch, recursive: true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(5); }
        }
    }
}

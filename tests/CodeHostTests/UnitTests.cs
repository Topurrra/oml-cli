// CodeHostTests.exe --unit checks config translation, Python discovery and text budgets without oml.exe.
// The comparison of the ported subcommands against the Python host runs on real projects: tests/code/compare-*.ps1.
using System.Text.Json.Nodes;
using OmlCli.CodeHost;
using OmlCodeMode.Models;
using OmlCodeMode.Sandbox;

internal static class UnitTests
{
    static int _n;
    static readonly List<string> Failures = [];

    static void Check(bool ok, string what)
    {
        _n++;
        if (!ok) Failures.Add(what);
    }

    static void Same(string? actual, string? expected, string what) => Check(actual == expected, $"{what}: got {actual ?? "null"}, expected {expected ?? "null"}");

    static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    static readonly ConfigTranslator.Context Ctx = new("C:/proj", "C:/proj/.oml/codemode", "C:/Python313/python.exe", "C:/oml/codemode/runner.py");

    public static int Run()
    {
        Translator();
        Warnings();
        Merge();
        Locator();
        Truncation();
        ProtocolLogs();
        Console.WriteLine($"unit tests: {_n} checks, {Failures.Count} failed");
        foreach (var f in Failures) Console.WriteLine("FAIL " + f);
        return Failures.Count == 0 ? 0 : 1;
    }

    class LogSink : IHostGateway
    {
        public string Text { get; private set; } = "";
        public void Log(string message) => Text += message;
        public string ExecutionId => "test";
        public int PassNumber => 1;
        public Task<string> CallToolAsync(string toolPath, string argsJson, CancellationToken ct = default) =>
            Task.FromResult("[1,null]");
        public Task<BatchCallOutcome[]> CallBatchAsync(IReadOnlyList<(string ToolPath, string ArgsJson)> calls,
            CancellationToken ct = default) => throw new NotSupportedException();
        public IReadOnlyList<ToolDescriptor> SearchTools(string query, string? ns, int limit) => [];
        public ToolDescriptor? DescribeTool(string target) => null;
    }

    sealed class CallbackOnly : LogSink, IHostGateway
    {
        public bool CaptureLogs => false;
    }

    static void ProtocolLogs()
    {
        const string input = """
            {"op":"log","text":"Ω"}
            {"op":"call","id":1,"tool":"sample"}
            {"op":"log","text":"😀"}

            """;
        foreach (var done in new[] { "", """{"op":"done","result":null}""" })
            foreach (var sink in new LogSink[] { new LogSink(), new CallbackOnly() })
            {
                using var reader = new StringReader(input + done);
                using var writer = new StringWriter();
                var result = SubprocessSandboxExecutor.RunProtocolLoopAsync(reader, writer, sink).GetAwaiter().GetResult();
                Check(result.Completed == (done.Length > 0), "protocol completion");
                Same(sink.Text, "Ω😀", "log callbacks");
                Same(result.Logs, sink is CallbackOnly ? "" : sink.Text, "subprocess result logs");
                Same(writer.ToString().Trim(), """{"id":1,"ok":true,"result":[1,null]}""", "protocol reply");
            }
    }

    static void Truncation()
    {
        static void Case(string input, long budget, bool both, string expected, int dropped)
        {
            var actual = PyJson.TruncateText(input, budget, both);
            Check(actual.Dropped == dropped, $"dropped count at {budget}: got {actual.Dropped}, expected {dropped}");
            Same(actual.Text, expected, $"preview at {budget}");
            var saved = PyJson.Dumps(new JsonObject { ["logs"] = actual.Text });
            Same((string?)PyJson.Parse(saved)!["logs"], expected, $"saved logs at {budget}");
        }

        const string emoji = "\U0001F600";
        var shortLog = string.Concat(Enumerable.Repeat(emoji, 40));
        Case(shortLog, 60, true, shortLog, 0);
        Case($"A{emoji}B", 3, true, $"A{emoji}B", 0);
        Case($"A{emoji}abc{emoji}12345", 8, true, $"A{emoji}\n[... 3 chars dropped ...]\n{emoji}12345", 3);
        Case($"A{emoji}BC", 2, false, $"A{emoji}\n[... 2 chars dropped ...]\n", 2);
        Case($"A{emoji}", 1, true, $"\n[... 1 chars dropped ...]\n{emoji}", 1);
        Case(emoji, 0, true, "\n[... 1 chars dropped ...]\n", 1);
        Case("0123456789", 4, true, "0\n[... 6 chars dropped ...]\n789", 6);
    }

    static JsonObject Old() => Obj("""
    {
      "connectors": {"oml": {"type": "mcp-stdio", "command": ["C:/oml/oml.exe", "mcp"], "cwd": "C:/proj", "env": {"OML_EXE": "${OML_EXE}"}, "secrets": ["OML_TOKEN"],
                              "startup_timeout_s": 60, "max_concurrency": 4},
                     "kz": {"type": "mcp-stdio", "command": ["kanzo", "mcp"], "cwd": "C:/proj/tools", "call_timeout_s": 12.5}},
      "policy": {"mode": "enforce", "default": "ask", "allow": ["oml.read"], "ask": ["oml.gated"], "deny": [{"tool": "oml.gated", "args": {"args.0": "publish"}}]},
      "limits": {"timeout_s": 1800, "call_timeout_s": 300, "call_timeouts": {"oml.gated": 1800}, "startup_timeout_s": 60, "max_value_bytes": 100, "max_result_chars": 7, "max_log_chars": 8, "max_guidance_chars": 9},
      "approval": {"require_terminal": true, "ttl_s": 86400, "standing": "off"},
      "executor": {"warm_pool_size": 3},
      "helpers": "C:/oml/codemode/oml_helpers",
      "work_dir": ".oml/code"
    }
    """);

    static void Translator()
    {
        var unmapped = new List<string>();
        var e = ConfigTranslator.Translate(Old(), Ctx, unmapped);
        Check(e["version"]!.GetValue<int>() == 1, "version 1");
        var connectors = (JsonArray)e["connectors"]!;
        Check(connectors.Count == 2, "two connectors");
        var oml = (JsonObject)connectors[0]!;
        Same((string?)oml["namespace"], "oml", "namespace");
        Same((string?)oml["type"], "mcp_stdio", "type mcp_stdio");
        Same((string?)oml["command"], "C:/oml/oml.exe", "command is the program");
        Check(oml["args"]!.ToJsonString() == "[\"mcp\"]", "args are the rest of the command");
        Same((string?)oml["workingDir"], "{repoRoot}", "cwd at the root is {repoRoot}");
        Check(oml["startupTimeoutMs"]!.GetValue<long>() == 60000, "startup in ms");
        Check(oml["maxConcurrency"]!.GetValue<int>() == 4, "maxConcurrency");
        Check(oml["secrets"]!.ToJsonString() == "[\"OML_TOKEN\"]", "secrets kept");
        var kz = (JsonObject)connectors[1]!;
        Same((string?)kz["workingDir"], "{repoRoot}/tools", "cwd under the root");
        Check(kz["callTimeoutMs"]!.GetValue<long>() == 12500, "a fractional call timeout in ms");
        Check(kz["startupTimeoutMs"]!.GetValue<long>() == 60000, "limits.startup_timeout_s becomes each connector's own");
        var rules = (JsonArray)e["policy"]!["rules"]!;
        Same((string?)e["policy"]!["defaultAction"], "ask", "defaultAction");
        Check(rules.Count == 3, "three rules");
        Same((string?)rules[0]!["action"], "deny", "deny rules come first");
        Check(rules[0]!["args"]!["args.0"]!.GetValue<string>() == "publish", "a rule with args keeps them");
        Same((string?)rules[1]!["action"], "ask", "then ask");
        Same((string?)rules[2]!["action"], "allow", "then allow");
        Same((string?)rules[2]!["name"], "oml.read", "a rule is named by its glob");
        var limits = (JsonObject)e["limits"]!;
        Check(limits["timeoutMs"]!.GetValue<long>() == 1800000, "timeout_s to timeoutMs");
        Check(limits["callTimeoutMs"]!.GetValue<long>() == 300000, "call_timeout_s to callTimeoutMs");
        Check(limits["toolTimeoutsMs"]!["oml.gated"]!.GetValue<long>() == 1800000, "call_timeouts to toolTimeoutsMs");
        Check(limits["maxValueBytes"]!.GetValue<int>() == 100 && limits["maxResultChars"]!.GetValue<int>() == 7 && limits["maxLogChars"]!.GetValue<int>() == 8, "size limits");
        Check(limits["maxGuidanceChars"] is null, "max_guidance_chars has no engine key");
        Check(unmapped.Any(u => u.StartsWith("limits.max_guidance_chars")), "and is listed as unmapped");
        Same((string?)e["sandbox"]!["type"], "subprocess", "sandbox type");
        Same((string?)e["sandbox"]!["executable"], "C:/Python313/python.exe", "sandbox executable");
        Check(e["sandbox"]!["arguments"]!.ToJsonString() == "[\"C:/oml/codemode/runner.py\"]", "sandbox arguments");
        Check(e["sandbox"]!["poolSize"]!.GetValue<int>() == 3, "warm_pool_size to poolSize");
        Check(e["approval"]!["requireTerminal"]!.GetValue<bool>() && e["approval"]!["ttlMs"]!.GetValue<long>() == 86400000 && (string?)e["approval"]!["standing"] == "off", "approval");
        Same((string?)e["helpers"], "C:/oml/codemode/oml_helpers", "helpers outside the project stay absolute");
        Same((string?)e["workDir"], ".oml/code", "work_dir to workDir");

        // An engine-format file is taken as it is.
        var engine = Obj("""{"version": 1, "connectors": []}""");
        Check(ConfigTranslator.IsEngineFormat(engine) && ConfigTranslator.Translate(engine, Ctx, []).ToJsonString() == engine.ToJsonString(), "version means the engine's format");
        Check(!ConfigTranslator.IsEngineFormat(Old()), "no version means the old format");

        // Refusals.
        Throws(() => ConfigTranslator.Translate(Obj("""{"bogus": 1}"""), Ctx, []), "an unknown top key is refused", "bogus");
        Throws(() => ConfigTranslator.Translate(Obj("""{"limits": {"nope": 1}}"""), Ctx, []), "an unknown limit is refused", "limits.nope");
        Throws(() => ConfigTranslator.Translate(Obj("""{"connectors": {"x": {"type": "http"}}}"""), Ctx, []), "another connector type is refused", "http");
        Throws(() => ConfigTranslator.Translate(Obj("""{"connectors": {"x": {"type": "mcp-stdio", "wat": 1}}}"""), Ctx, []), "an unknown connector key is refused", "wat");
        var u2 = new List<string>();
        ConfigTranslator.Translate(Obj("""{"executor": {"command": ["jail"]}, "policy": {"mode": "off"}}"""), Ctx, u2);
        Check(u2.Count == 2, "executor.command and policy.mode off cannot be mapped: " + string.Join("; ", u2));
        Same(ConfigTranslator.Place("D:/elsewhere/x", Ctx), "D:/elsewhere/x", "a folder outside everything stays as it is");
    }

    static void Throws(Action act, string what, string mentions)
    {
        try { act(); Check(false, what + ": no exception"); }
        catch (ConfigTranslateException e) { Check(e.Message.Contains(mentions), $"{what}: message '{e.Message}' lacks '{mentions}'"); }
    }

    static void Warnings()
    {
        var w = ConfigTranslator.OldKeyWarnings(Obj("""{"limits": {"timeout_s": 5, "max_calls": 3}, "policy": {"default": "ask"}, "work_dir": "x", "connectors": {"a": {"cwd": "/"}}}"""));
        Check(w.Count == 6, $"one warning per old key (6): {w.Count}");
        Check(w.Any(x => x.Contains("'limits.timeout_s'") && x.Contains("limits.timeoutMs")), "the warning names the old and the new key");
        Check(w.Any(x => x.Contains("'connectors.a.cwd'") && x.Contains("workingDir")), "connector keys are named with their connector");
        Check(ConfigTranslator.OldKeyWarnings(Obj("""{"version": 1, "limits": {"timeoutMs": 5}}""")).Count == 0, "an engine-format file warns of nothing");
    }

    static void Merge()
    {
        var defaults = ConfigTranslator.Translate(Old(), Ctx, []);
        var project = Obj("""
        {"version": 1,
         "connectors": [{"namespace": "kz", "workingDir": "elsewhere"}, {"namespace": "new", "type": "mcp_stdio", "command": "x"}, {"namespace": "oml", "remove": true}],
         "policy": {"defaultAction": "deny", "rules": [{"match": "kz.*", "action": "allow", "name": "kz.*"}, {"match": "oml.read", "action": "allow", "name": "oml.read"}]},
         "limits": {"timeoutMs": 10},
         "approval": {"requireTerminal": false, "ttlMs": 999999999999, "standing": "all"}}
        """);
        var m = ConfigTranslator.MergeEngine(defaults, project);
        var names = ((JsonArray)m["connectors"]!).Select(c => (string?)c!["namespace"]).ToList();
        Check(names.SequenceEqual(["kz", "new"]), "connectors merge by namespace; remove drops one: " + string.Join(",", names));
        Same((string?)((JsonArray)m["connectors"]!)[0]!["workingDir"], "elsewhere", "a connector merges key by key, the project wins");
        Check(((JsonArray)m["connectors"]!)[0]!["command"] is not null, "and keeps the keys it did not set");
        Check(((JsonArray)m["policy"]!["rules"]!).Count == 4, "rules are added, a duplicate is not");
        Same((string?)m["policy"]!["defaultAction"], "deny", "defaultAction is replaced");
        Check(m["limits"]!["timeoutMs"]!.GetValue<int>() == 10 && m["limits"]!["callTimeoutMs"] is not null, "limits win key by key");
        Check(m["approval"]!["requireTerminal"]!.GetValue<bool>(), "approval: requireTerminal cannot be turned off");
        Check(m["approval"]!["ttlMs"]!.GetValue<long>() == 86400000, "approval: the ttl cannot be longer");
        Same((string?)m["approval"]!["standing"], "off", "approval: standing cannot be wider");
        Throws(() => ConfigTranslator.MergeEngine(defaults, Obj("""{"version": 1, "mystery": 1}""")), "an unknown key in an engine-format file is refused", "mystery");
    }

    static ConfigTranslator.Context Unused => Ctx;

    static void Locator()
    {
        var tried = new List<string>();
        PythonLocator.Probed Fake(string exe, string[] prefix)
        {
            tried.Add(string.Join(' ', prefix.Prepend(exe)));
            return exe switch
            {
                "py" => new(null, null, "not found"),
                "python" => new(null, "3.8.10", ""),
                "python3" => new("C:/Python312/python.exe", "3.12.1", ""),
                "C:/mine/python.exe" => new("C:/mine/python.exe", "3.13.0", ""),
                _ => new(null, null, "not found"),
            };
        }

        var found = PythonLocator.Find(Fake, out var problem);
        Same(found, "C:/Python312/python.exe", "py -3, python, python3 in that order; too old is skipped");
        Check(tried.SequenceEqual(["py -3", "python", "python3"]), "tried: " + string.Join("|", tried));
        Check(PythonLocator.FindHome(Fake, out _) is { Home: var home } && home.Replace('\\', '/') == "C:/Python312", "the home is the interpreter's folder"); // Windows gives C:\Python312
        Same(PythonLocator.Find((_, _) => new(null, null, "not found"), out problem), null, "none found");
        Check(problem.StartsWith("oml code needs Python 3.9 or newer and found none. Tried py -3: not found; python: not found; python3: not found."), "message lists what was tried: " + problem);
        var error = PythonLocator.NotFound(problem);
        Same((string?)error["error"]!["type"], "PythonNotFound", "error type");
        Check(((string?)error["error"]!["hint"])!.StartsWith("Install Python 3.9") && PythonLocator.ErrorExit == 2, "hint and exit 2");
    }
}

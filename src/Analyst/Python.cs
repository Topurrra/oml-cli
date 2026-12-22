using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.CodeHost;
using OmlCodeMode.Models;
using OmlCodeMode.Sandbox;

namespace OmlCli;

// Only the query API is exposed. No developer host, project connectors, approvals or external helpers.
sealed class Python : IHostGateway
{
    public string ExecutionId { get; } = Guid.NewGuid().ToString("N");
    public int PassNumber => 1;
    int calls;
    public IReadOnlyList<GuestHelper> Helpers { get; } = [new GuestHelper("oml", """
        def read(*args):
            words = args[0] if len(args) == 1 and isinstance(args[0], (list, tuple)) else args
            answer = call("oml.read", {"args": list(words)})
            if answer["code"]:
                raise ValueError(answer["error"] or answer["output"])
            return answer["value"]

        def many(commands):
            return [read(command) for command in commands]
        """)];

    internal static int Setup()
    {
        if (!OperatingSystem.IsWindows())
            throw new ArgumentException("setup-python installs the Windows embedded runtime. On macOS install Python 3.9+ on PATH.");
        var installed = PythonSetup.InstallAsync().GetAwaiter().GetResult();
        Console.WriteLine(JsonSerializer.Serialize(installed));
        return 0;
    }

    internal static int Run(string[] args)
    {
        var root = Workspace.Root;
        string exe;
        GuestIsolationOptions? isolation = null;
        if (OperatingSystem.IsWindows())
        {
            // AppContainer grants its SID read access to the Python tree. Never grant it
            // access to an arbitrary installation discovered on the user's PATH.
            var home = PythonSetup.FindHome(null) ?? throw new ArgumentException(
                "Run oml code setup-python to install the isolated Windows runtime, or use oml code batch.");
            exe = Path.Combine(home, "python.exe");
            isolation = new GuestIsolationOptions(Mode: GuestIsolationLevel.AppContainer, PythonHome: home);
        }
        else if (OperatingSystem.IsMacOS())
            exe = PythonLocator.Find(out var error) ?? throw new ArgumentException(error);
        else throw new ArgumentException("Analyst Python requires macOS or Windows. Use oml code batch here.");
        var runner = Path.Combine(AppContext.BaseDirectory, "engine", "sandbox_runner.py");
        var code = args switch
        {
            [] or ["-"] => Console.In.ReadToEnd(),
            ["-f", var file] => File.ReadAllText(file),
            _ => throw new ArgumentException("oml code run [- | -f program.py]")
        };
        var executor = new SubprocessSandboxExecutor(exe, ["-I", runner], root, timeoutMs: 60000, isolation: isolation, cleanEnv: true);
        var result = executor.ExecuteAsync(code, new Python()).GetAwaiter().GetResult();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            status = result.Completed ? "completed" : "error",
            result = result.ResultJson == null ? null : JsonNode.Parse(result.ResultJson),
            error = result.Error?.Message, logs = result.Logs, isolation = result.Isolation
        }));
        return result.Completed ? 0 : 2;
    }

    public Task<string> CallToolAsync(string toolPath, string argsJson, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (toolPath != "oml.read" || ++calls > 32) throw new ArgumentException("Only 32 local oml.read calls are allowed.");
        var args = JsonNode.Parse(argsJson)!["args"]!.Deserialize<string[]>()!;
        var (code, output, error) = Agent.ExecuteQuery(args);
        JsonNode? value;
        try { value = JsonNode.Parse(output); }
        catch (JsonException) { value = output; }
        return Task.FromResult(JsonSerializer.Serialize(new { code, value, error, output = code == 0 ? null : output }));
    }

    public async Task<BatchCallOutcome[]> CallBatchAsync(IReadOnlyList<(string ToolPath, string ArgsJson)> batch,
        CancellationToken ct = default)
    {
        var answers = new List<BatchCallOutcome>();
        foreach (var (path, json) in batch)
            answers.Add(new BatchCallOutcome(true, await CallToolAsync(path, json, ct)));
        return answers.ToArray();
    }

    public IReadOnlyList<ToolDescriptor> SearchTools(string query, string? ns = null, int limit = 20) => [];
    public ToolDescriptor? DescribeTool(string target) => null;
    public void Log(string message) { }
}

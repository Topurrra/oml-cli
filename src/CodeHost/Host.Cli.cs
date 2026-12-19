using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.CodeHost;

internal sealed partial class Host
{
    sealed class Options
    {
        public string Command = "";
        public bool Json;
        public string? Agent, Code, File, Id, By, Reason;
        public string Session = "default";
        public List<(string Kind, string Text)> Args = [];
        public string? ArgsJson, ArgsFile;
        public List<string> Select = [];
        public bool Full, Stale, SameTool, AllRemaining;
        public int Limit = 20;
    }

    // The arguments as the Python host's argparse reads them, or null when this host does not take the command.
    static Options? Parse(string[] args)
    {
        var o = new Options();
        var positional = new List<string>();
        var untilDone = false;
        double? timeout = null, every = null;
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string? inline = null;
            if (a.StartsWith("--", StringComparison.Ordinal) && a.IndexOf('=') is > 2 and var eq)
            {
                inline = a[(eq + 1)..];
                a = a[..eq];
            }
            string Value()
            {
                if (inline is not null) return inline;
                if (i + 1 >= args.Length)
                    throw new HostError("UsageError", $"argument {a}: expected one argument", null, 2);
                return args[++i];
            }
            switch (a)
            {
                case "--json": o.Json = true; break;
                case "--config" or "--home": Value(); break; // oml gives both; this host takes them from oml
                case "--agent": o.Agent = Value(); break;
                case "-f" or "--file": o.File = Value(); break;
                case "--session": o.Session = Value(); break;
                case "--arg": o.Args.Add(("arg", Value())); break;
                case "--arg-text": o.Args.Add(("text", Value())); break;
                case "--arg-json": o.Args.Add(("json", Value())); break;
                case "--args-json": o.ArgsJson = Value(); break;
                case "--args-file": o.ArgsFile = Value(); break;
                case "--select": o.Select.Add(Value()); break;
                case "--full": o.Full = true; break;
                case "--by": o.By = Value(); break;
                case "--reason": o.Reason = Value(); break;
                case "--stale": o.Stale = true; break;
                case "--same-tool": o.SameTool = true; break;
                case "--all-remaining": o.AllRemaining = true; break;
                case "--until-done":
                    if (inline is not null) return null;
                    untilDone = true;
                    break;
                case "--timeout": timeout = double.Parse(Value(), NumberStyles.Float, CultureInfo.InvariantCulture); break;
                case "--every": every = double.Parse(Value(), NumberStyles.Float, CultureInfo.InvariantCulture); break;
                case "--limit": o.Limit = int.Parse(Value(), CultureInfo.InvariantCulture); break;
                case "-": positional.Add(a); break;
                default:
                    // --interactive, --detach, --check, --reuse, --daemon, --help, ...
                    if (a.StartsWith('-')) return null;
                    positional.Add(a);
                    break;
            }
        }
        if (positional.Count == 0) return null;
        o.Command = positional[0];
        var rest = positional.Skip(1).ToList();
        var allowed = o.Command switch
        {
            "run" => new[]
            {
                "--json",
                "--config",
                "--home",
                "--agent",
                "-f",
                "--file",
                "--session",
                "--arg",
                "--arg-text",
                "--arg-json",
                "--args-json",
                "--args-file",
                "--select"
            },
            "get" => ["--json", "--config", "--home", "--agent", "--full", "--select"],
            "approve" => [
                "--json", "--config", "--home", "--agent", "--by", "--stale", "--same-tool", "--all-remaining"],
            "reject" => ["--json", "--config", "--home", "--agent", "--by", "--reason"],
            "cancel" => ["--json", "--config", "--home", "--agent", "--by"],
            "wait" => ["--json", "--config", "--home", "--agent", "--timeout", "--until-done", "--every", "--select"],
            "show" or "verify" => ["--json", "--config", "--home", "--agent"],
            "executions" => ["--json", "--config", "--home", "--agent", "--limit"],
            _ => null,
        };
        if (allowed is null) return null;
        foreach (var a in args.Where(x => x.StartsWith('-') && x != "-")
            .Select(x => x.Contains('=') && x.StartsWith("--", StringComparison.Ordinal) ? x[..x.IndexOf('=')] : x))
            if (!allowed.Contains(a)) return null;
        if (o.Command == "run") { if (rest.Count > 1) return null; o.Code = rest.FirstOrDefault(); }
        else if (o.Command == "executions") { if (rest.Count != 0) return null; }
        else { if (rest.Count != 1) return null; o.Id = rest[0]; }
        if (o.SameTool && o.AllRemaining) return null;
        if (untilDone && (timeout is not null || every <= 0)) return null;
        return o;
    }

    // Runs `oml code <args>` here, or returns NotHandled for the Python host.
    public static int? TryRun(string[] args, string home, string configPath, string codemode, Func<string?> python)
    {
        if (PortedWord(args) is { } word) return RunPorted(word, args, home, configPath, codemode, python);
        Options? o;
        try { o = Parse(args); }
        catch (Exception e) when (e is HostError or FormatException) { return NotHandled; } // argparse says what's wrong
        if (o is null) return NotHandled;
        string? id = null;
        if (o.Command is not ("run" or "executions"))
        {
            id = ResolveId(home, o.Id!);
            if (id is null) return NotHandled; // the Python host says what is wrong
            // show reads any record; the others act through the runtime's log, which only this host's executions have.
            if (o.Command != "show" && !File.Exists(Path.Combine(home, "host", "executions", id + ".jsonl")))
                return NotHandled;
        }
        // A listed execution that says "running" may have lost its process; the Python host settles that (runtime.py
        // _settled).
        if (o.Command == "executions" && Listed(home, o.Limit).Any(r => r.Status == "running")) return NotHandled;
        JsonObject config;
        try { config = PyJson.Parse(File.ReadAllText(configPath)) as JsonObject ?? new JsonObject(); }
        catch (Exception e) when (e is IOException or JsonException) { return NotHandled; }
        var exe = o.Command is "run" or "approve" or "verify" ? python() : ""; // only a pass starts a sandbox
        if (exe is null) return NotHandled; // no Python: the Python host's path says so (PythonNotFound)
        Host host;
        // A pass starts its sandbox first, while the host is built: the guest's start-up is most of a short run.
        var sandbox = exe.Length > 0 ? Sandbox.Start(exe, codemode, config) : null;
        try { host = new Host(home, codemode, exe, config); }
        // the Python host runs it (a policy it refuses: it says why)
        catch (Exception e) when (e is UnsupportedConfig or HostError)
        {
            if (sandbox is not null) Stop(sandbox);
            return NotHandled;
        }
        host.sandbox = sandbox;
        using (host)
        {
            host.Agent = o.Agent ?? Environment.GetEnvironmentVariable("CODEMODE_AGENT") ?? host.Agent;
            // "last" of a named agent is that agent's last execution (records.py resolve_id): the Python host finds it.
            if (o.Id == "last" && host.Agent != "anonymous") return NotHandled;
            using var cancel = new CancellationTokenSource();
            ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; cancel.Cancel(); };
            Console.CancelKeyPress += stop;
            try
            {
                return o.Command switch
                {
                    "run" => host.Run(o, cancel.Token),
                    "get" => host.Get(id!, o),
                    "wait" => host.Wait(id!, o),
                    "approve" => host.Approve(id!, o, cancel.Token),
                    "reject" => host.Reject(id!, o, "reject"),
                    "show" => host.Show(id!, o),
                    "executions" => host.Executions(o),
                    "verify" => host.Verify(id!, o, cancel.Token),
                    _ => host.Reject(id!, o, "cancel"),
                };
            }
            catch (HostError e) { return Error(e, o.Json); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return 130; }
            finally { Console.CancelKeyPress -= stop; }
        }
    }

    static int Error(HostError e, bool json)
    {
        if (json) Out(PyJson.Dumps(new JsonObject { ["status"] = "error", ["error"] = e.ToJson() }));
        else
        {
            Err("error: " + e.Message);
            if (!string.IsNullOrEmpty(e.Hint)) Err("hint: " + e.Hint);
        }
        return e.Exit;
    }

    // Python's text streams: every \n is the platform's line end (\r\n on Windows), as the Python host printed it.
    static void Out(string text) => Write(Console.Out, text);
    static void Err(string text) => Write(Console.Error, text);

    static void Write(TextWriter stream, string text)
    {
        stream.Write((text + "\n").Replace("\n", Environment.NewLine));
        stream.Flush();
    }
}

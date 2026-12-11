using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Cli;
using OmlCli.Project;
using OmlCli.Shared.Search;
using OmlCli.Shared.Studio;
using OmlCli.Shared.Terminal;
using OmlCli.Warm;

namespace OmlCli.Mcp;

internal static partial class McpServer
{
    static JsonObject InProcess(string[] args)
    {
        var watch = Stopwatch.StartNew();
        var (output, error) = (new StringWriter(), new StringWriter());
        var (previousOut, previousError) = (Console.Out, Console.Error);
        var filtered = Filter(args);
        var code = 2;
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            if (Abandoned() is { } stopped)
                TerminalOutput.PrintObject(new { error = stopped });
            else if (filtered.Contains("--timings") && Program.TimingsRefused.Contains(filtered[0]))
                TerminalOutput.PrintObject(new { error = Program.TimingsRefusal(filtered[0]) });
            else
            {
                JsonOutput.Pretty = args.Contains("--pretty");
                ProjectConfig.ApplyEnvironment(filtered);   // this server's folder may hold another project's configuration than the last call saw
                code =
                    ReadStore.Serve(filtered, Locations.ServiceStudio) ?? WarmPool.Run(args, filtered, fromMcp: true)
                    ?? Program.Dispatch(args, filtered);
            }
        }
        catch (Exception e)   // broad on purpose: any failure of a command becomes its JSON error, never a crash of the server
        {
            while (e is TargetInvocationException { InnerException: { } inner }) e = inner;
            // Outside Program.Dispatch's guard (the warm pool, the stop check): oml's own failure, the same rule as
            // that guard.
            var path = CliUsage.PathProblem(e);
            Console.Out.WriteLine(
                JsonOutput.Serialize(
                    new
                    {
                        error = e.Message,
                        hint = path
                        ? "Check the path and the arguments of the command (oml <command> --help)."
                        : "This is a bug in oml. Report the command and this message."
                    }));
            code = path ? 2 : CrashGuard.ExitCode;
        }
        finally
        {
            JsonOutput.Pretty = false;
            TerminalOutput.InRun = true;
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
        var (stdout, stderr) = (output.ToString(), error.ToString());
        UsageLog.Record(filtered, code, watch.ElapsedMilliseconds, Encoding.UTF8.GetByteCount(stdout), stdout, stderr);
        return Envelope(code, stdout, stderr);
    }

    static string[] Filter(string[] args) =>
        TerminalOutput.StripJson(args.Where(a => a is not ("--pretty" or "--human" or "--ask" or "--debug")).ToArray());

    // After a self-test past its limit, the late self-test may still hold the model and write to Console.Out.
    static string? Abandoned() => Program.LoadedCore?.SelfTestAbandoned;

    static JsonObject Child(string[] args, bool approved)
    {
        try
        {
            var info = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var a in args) info.ArgumentList.Add(a);
            // The child prints JSON whatever output.format says: its output is read by this server.
            info.ArgumentList.Add("--json");
            // A gated call runs only after the person's approval: that is the one call that may open Service Studio
            // (StudioLaunch).
            if (approved) info.Environment[InternalEnv.GatedApproved] = StudioLaunch.IssueApproval();
            else info.Environment.Remove(InternalEnv.GatedApproved);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start oml.");
            process.StandardInput.Close();   // nothing to read: a command that waits for stdin ends at once
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            return Envelope(process.ExitCode, stdout.Result, stderr.Result);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return Envelope(
                2, JsonOutput.Serialize(new { error = $"Could not run oml in a child process: {e.Message}" }), "");
        }
    }

    static JsonObject Envelope(int code, string stdout, string stderr)
    {
        var text = stdout.Trim();
        JsonNode? output;
        try { output = text.Length == 0 ? JsonValue.Create("") : JsonNode.Parse(text, null, Deep); }
        catch (JsonException) { output = JsonValue.Create(text); }
        var err = stderr.Trim();
        return new JsonObject { ["exit"] = code, ["output"] = output, ["stderr"] = err };
    }

    // --select: the answer's output reduced to the path (SelectPath); an error answer stays whole, and a path that fits
    // nothing, or a command that printed text, becomes exit 2 with the fix.
    // --out <file>: then the (selected) answer is saved and the output is the summary (OutFile).
    static JsonObject Reduced(JsonObject envelope, string? path, OutRequest? request)
    {
        var output = envelope["output"];
        if (output is JsonObject { } o && o["error"] is not null) return envelope;
        var code = envelope["exit"]?.GetValue<int>() ?? 2;
        if (code != 0 && output is not (JsonObject or JsonArray)) return envelope;   // a failure that printed text keeps its own message
        // oml mcp's envelope holds a command's text output as a string: no JSON to select from ("text: " never parses
        // as JSON).
        var plainText =
            output is JsonValue v && v.TryGetValue<string>(out var plain) ? (plain.Length > 0 ? "text: " + plain : "")
            : null;
        int newCode;
        string text;
        if (path is not null)
            (newCode, text) = output is null ? SelectPath.Apply(path, code, "")
                : plainText is not null ? SelectPath.Apply(path, code, plainText)
                : SelectPath.Apply(path, code, output.ToJsonString());
        else (newCode, text) = (code, output is null ? "" : plainText ?? JsonOutput.Write(output));
        if (request is not null) (newCode, text) = OutFile.Finish(request, newCode, text);
        envelope["exit"] = newCode;
        envelope["output"] = JsonNode.Parse(text, null, Deep);
        return envelope;
    }

    // An answer over mcp.maxAnswerKb is saved whole to .oml/out and the answer is the summary (OutFile.Save). Not for
    // an error, text, or a call that carries its own --select or --out (the caller asked for the part or the file). 0:
    // never.
    static JsonObject SavedWhole(JsonObject envelope, string[] command)
    {
        var output = envelope["output"];
        if (output is not (JsonObject or JsonArray) || output is JsonObject { } o && o["error"] is not null)
            return envelope;
        if (NoSave) return envelope;   // oml code's server: the program holds the whole answer
        var limit = ProjectConfig.Load(ProjectConfig.StartedIn).Get("mcp.maxAnswerKb");
        if (!long.TryParse(limit, System.Globalization.CultureInfo.InvariantCulture, out var kb) || kb <= 0)
            return envelope;
        var text = JsonOutput.Write(output);
        if (text.Length <= kb * 1024 && Encoding.UTF8.GetByteCount(text) <= kb * 1024) return envelope;
        var root = ProjectConfig.RootOf(ProjectConfig.StartedIn) ?? Environment.CurrentDirectory;
        var folder = Path.Combine(root, ".oml", "out");
        var name = new string(command[0].Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').ToArray());
        var path =
            Path.Combine(
                folder,
                $"{(name.Length > 0 ? name : "answer")}-{DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..6]}.json");
        try
        {
            Directory.CreateDirectory(folder);
            var size = (Encoding.UTF8.GetByteCount(text) + 1023) / 1024;
            var summary =
                OutFile.Save(
                    path,
                    true,
                    text,
                    output,
                    command,
                    $"the answer is {size} KB, over mcp.maxAnswerKb; it is whole in the file");
            DeleteOld(folder, path);
            envelope["output"] = JsonNode.Parse(summary, null, Deep);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            // Nothing is lost when the file cannot be written: the answer goes whole, as before.
            envelope["stderr"] =
                ((envelope["stderr"]?.GetValue<string>() ?? "")
                + $" mcp.maxAnswerKb: could not save the answer to {path} ({e.Message}); it is whole here.").Trim();
        }
        return envelope;
    }

    // Saved answers older than 7 days go when a new one is written (only then: reading costs nothing).
    static void DeleteOld(string folder, string keep)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
                if (file != keep && File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-7)) File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // best-effort cleanup: an old file stays for the next write
    }
}

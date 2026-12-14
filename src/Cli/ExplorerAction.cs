using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using OmlCli.Shared.Studio;
using OmlCli.Shared.Terminal;
using Result = OmlCli.Cli.InProcessCommand.Result;

namespace OmlCli.Cli;

// `oml menu explorer run <action> <path>`: what an Explorer entry of Setup calls on a click. It runs the normal oml
// command in this process (InProcessCommand, as the dashboard does), then shows the result in Explorer. Failures go
// to setup.log and to a message box.
[SupportedOSPlatform("windows")]
static class ExplorerAction
{
    sealed record Outcome(bool Ok, string? Output, string? OpenKind, string? OpenPath, string? Message);

    public static int Run(string[] args)
    {
        var ui = !args.Contains("--no-ui");
        var rest = args.Where(a => a != "--no-ui").ToArray();
        // From a terminal (a console shared with it) the JSON is printed as well; from Explorer the own console is
        // closed.
        var print = !ui || !HideOwnConsole();
        var action = rest.FirstOrDefault() ?? "";
        var input = rest.Length == 2 ? rest[1] : "";
        Outcome outcome;
        try
        {
            if (rest.Length != 2) outcome = new(false, null, null, null, $"Usage: {Setup.Usage}");
            else if (string.IsNullOrWhiteSpace(input))
                outcome = new(false, null, null, null, "No file or folder was given.");
            else
            {
                // A drive root comes as "D:\" and the command line turns \" into a quote: D:" means D:\ (a quote is
                // never in a path).
                input = Path.GetFullPath(input.EndsWith('"') ? input[..^1] + "\\" : input);
                outcome = Act(action, input);
            }
        }
        catch (Exception e) // the top of a click in Explorer: every failure must reach the person, never a closed window
        {
            outcome = new(false, null, null, null, (e.InnerException ?? e).Message);
        }
        if (ui && outcome.OpenKind is not null && Open(outcome.OpenKind, outcome.OpenPath!) is { } problem)
            outcome = outcome with
            {
                Ok = false,
                Message = outcome.Message is null ? problem : outcome.Message + "\n" + problem
            };
        Log($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {action} \"{input}\" {(outcome.Ok ? "ok" : "FAILED")}"
            + (outcome.Output is null ? "" : $" -> {outcome.Output}")
                + (outcome.Message is null ? "" : " : " + outcome.Message.Replace("\n", " | ")));
        if (print)
        {
            TerminalOutput.PrintObject(new
            {
                action,
                input,
                ok = outcome.Ok,
                output = outcome.Output,
                open = outcome.OpenKind is null ? null : new { kind = outcome.OpenKind, path = outcome.OpenPath },
                message = outcome.Message,
                log = LogFile,
            });
        }
        if (ui && outcome.Message is { } message)
            _ =
                MessageBoxW(
                    IntPtr.Zero,
                    outcome.Ok ? message : $"{message}\n\nLog: {LogFile}",
                    "oml",
                    outcome.Ok ? 0x40u | 0x10000u : 0x10u | 0x10000u);
        return outcome.Ok ? 0 : 1;
    }

    static Outcome Act(string action, string input)
    {
        var folder = Path.GetDirectoryName(input) ?? input;
        var name = Path.GetFileNameWithoutExtension(input);
        switch (action)
        {
            case "font":
            {
                NeedFile(input, Setup.Fonts);
                var output = Free(Path.Combine(folder, name + ".woff2"));
                return Done(InProcessCommand.Execute(["font", "woff2", input, output]), output, "select");
            }
            case "image":
            {
                NeedFile(input, Setup.Images);
                var to = ImageFormat(input);
                var output = Free(Path.Combine(folder, $"{name}.optimized.{to}"));
                return Done(
                    InProcessCommand.Execute(["image", input, "--to", to, "--out", output]), output, "select");
            }
            case "ico":
            {
                NeedFile(input, Setup.Images);
                var output = Free(Path.Combine(folder, name + ".ico"));
                return Done(
                    InProcessCommand.Execute(["image", input, "--to", "ico", "--out", output]), output, "select");
            }
            case "trace":
            {
                NeedFile(input, Setup.Rasters);
                var output = Free(Path.Combine(folder, name + ".svg"));
                var r = InProcessCommand.Execute(["image", input, "--to", "svg", "--out", output]);
                // A photo still gets its SVG, with the advice to keep it as a raster image.
                var note = ((r.Output as JsonObject)?["details"] as JsonObject)?["note"]?.GetValue<string>();
                var done = Done(r, output, "select");
                return done.Ok && note is not null ? done with { Message = note } : done;
            }
            case "openapi":
            {
                NeedFile(input, [".oml"]);
                var r = InProcessCommand.Execute(["openapi", input, "--out", folder]);
                var first =
                    ((r.Output as JsonObject)?["files"] as JsonArray)?.OfType<JsonObject>()
                        .Select(f => f["file"]?.GetValue<string>()).FirstOrDefault(f => f is not null);
                return Done(r, first, "select");
            }
            case "dashboard":
                NeedFile(input, [".oml"]);
                return new(true, null, "dashboard", input, null);
            case "fonts":
                NeedFolder(input);
                return Batch(
                    input,
                    Setup.Fonts,
                    "woff2",
                    "fonts",
                    (i, o) => ["font", "woff2", i, o],
                    i => Path.GetFileNameWithoutExtension(i) + ".woff2");
            case "images":
                NeedFolder(input);
                return Batch(
                    input,
                    Setup.Images,
                    "optimized",
                    "images",
                    (i, o) => ["image", i, "--to", ImageFormat(i), "--out", o],
                    i => Path.GetFileNameWithoutExtension(i) + "." + ImageFormat(i));
            case "architecture":
            {
                NeedFolder(input);
                if (Path.GetPathRoot(input) is { } driveRoot
                    && Path.TrimEndingDirectorySeparator(driveRoot) == Path.TrimEndingDirectorySeparator(input))
                    return new(
                        false,
                        null,
                        null,
                        null,
                        $"{input} is a whole drive. Right-click the folder that holds your .oap or .oml files instead.");
                if (ScanProblem(input) is { } problem) return problem;
                var output = Free(Path.Combine(input, "architecture.html"));
                return Done(
                    InProcessCommand.Execute(["architecture", "--in", input, "--out", output]), output, "file");
            }
            default:
                return new(false, null, null, null, $"Unknown action '{action}'. Usage: {Setup.Usage}");
        }
    }

    // The architecture command reads every subfolder. Check first, with limits, so a click on a huge folder does not
    // work for minutes without a window.
    const int ScanMaxDepth = 8, ScanMaxEntries = 50_000;

    static Outcome? ScanProblem(string folder)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        var baseDepth = Path.TrimEndingDirectorySeparator(folder).Count(c => c == Path.DirectorySeparatorChar);
        var (entries, modules) = (0, 0);
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder, "*", options))
        {
            if (++entries > ScanMaxEntries
                || entry.Count(c => c == Path.DirectorySeparatorChar) - baseDepth > ScanMaxDepth)
                return new(
                    false,
                    null,
                    null,
                    null,
                    $"{folder} is too big for this entry (more than {ScanMaxEntries} files and folders, or more than {ScanMaxDepth} folder levels). " +
                    "Right-click a smaller folder, or run: oml architecture --in <folder>");
            if (Path.GetExtension(entry).ToLowerInvariant() is ".oml" or ".oap") modules++;
        }
        return modules > 0 ? null
            : new(true, null, null, null, $"No .oml or .oap files in {folder} or its subfolders.");
    }

    // WebP for raster images (smaller than PNG and JPEG, and every current browser shows it); an SVG stays an optimized
    // SVG.
    static string ImageFormat(string input) =>
        Path.GetExtension(input).Equals(".svg", StringComparison.OrdinalIgnoreCase) ? "svg" : "webp";

    static void NeedFile(string input, string[] types)
    {
        if (!File.Exists(input)) throw new FileNotFoundException($"File not found: {input}");
        if (!types.Contains(Path.GetExtension(input).ToLowerInvariant()))
            throw new ArgumentException(
                $"This entry works on {string.Join(", ", types)} files, not on {Path.GetFileName(input)}.");
    }

    static void NeedFolder(string input)
    {
        if (!Directory.Exists(input)) throw new DirectoryNotFoundException($"Folder not found: {input}");
    }

    static string? Error(Result r) =>
        r.Code == 0 ? null : (r.Output as JsonObject)?["error"]?.ToString()
            ?? (r.Stderr.Length > 0 ? r.Stderr : $"{r.Cli} ended with exit code {r.Code}.");

    static Outcome Done(Result r, string? output, string openKind) =>
        Error(r) is { } error ? new(false, null, null, null, error)
        : output is null || !File.Exists(output) ? new(false, null, null, null, $"{r.Cli} made no file.")
        : new(true, output, openKind, output, null);

    // Every matching file in the folder (not its subfolders) into a new subfolder; a file that fails does not stop the
    // others.
    static Outcome Batch(
        string folder,
        string[] types,
        string subfolder,
        string what,
        Func<string, string, string[]> command,
        Func<string, string> outputName)
    {
        var inputs =
            Directory.GetFiles(folder).Where(f => types.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (inputs.Length == 0)
            return new(true, null, null, null, $"No {what} ({string.Join(", ", types)}) in {folder}.");
        var target = Free(Path.Combine(folder, subfolder));
        var errors = new List<string>();
        foreach (var input in inputs)
        {
            var output = Free(Path.Combine(target, outputName(input))); // a.png and a.jpg both become a.webp: the second gets "a (2).webp"
            if (Error(InProcessCommand.Execute(command(input, output))) is { } error)
                errors.Add($"{Path.GetFileName(input)}: {error}");
        }
        var made = Directory.Exists(target);
        return errors.Count == 0
            ? new(true, target, "folder", target, null)
            : new(false, made ? target : null, made ? "folder" : null, made ? target : null,
                $"{errors.Count} of {inputs.Length} {what} failed:\n" + string.Join("\n", errors));
    }

    // A name that does not exist yet: name.ext, then "name (2).ext", ... Outputs never replace a file.
    internal static string Free(string path)
    {
        var (folder, name, ext) =
            (Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path), Path.GetExtension(path));
        for (var n = 2; File.Exists(path) || Directory.Exists(path); n++)
            path = Path.Combine(folder, $"{name} ({n}){ext}");
        return path;
    }

    // Shows the result: the new file selected in Explorer, the new folder, or the page. Returns a problem, or null.
    static string? Open(string kind, string path)
    {
        try
        {
            // Explorer opens a .oml file in Service Studio: that happens only through StudioLaunch (a person, one at a
            // time).
            if (kind != "select" && kind != "dashboard" && StudioLaunch.IsOmlFile(path))
                return StudioLaunch.FileRefusal(path) ?? "Open the file in Service Studio yourself.";
            if (kind == "select")
            {
                var select = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                select.ArgumentList.Add("/select," + path);
                Process.Start(select)?.Dispose();
            }
            else if (kind == "dashboard")
            {
                // The dashboard needs its own window (closing it stops the dashboard); start it minimized.
                var start = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Minimized
                };
                foreach (var arg in new[] { "dashboard", "--module", path }) start.ArgumentList.Add(arg); // each one quoted by .NET
                using var p = Process.Start(start);
                if (p is not null && p.WaitForExit(5000) && p.ExitCode != 0)
                    return $"oml dashboard stopped at once (exit code {p.ExitCode}). Run 'oml dashboard' in a terminal to see why.";
            }
            else
            {
                // a folder opens; a file opens in its default app
                var open = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                open.ArgumentList.Add(path);
                Process.Start(open)?.Dispose();
            }
            return null;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            return $"Could not open {path}: {e.Message}";
        }
    }

    // The log is %LOCALAPPDATA%\oml-cli\setup.log.
    static string LogFile => Locations.SetupLog;

    static void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
            File.AppendAllText(LogFile, line + Environment.NewLine);
            // Keep the last 1000 lines once the file passes 256 KB.
            if (new FileInfo(LogFile).Length > 256 * 1024)
                File.WriteAllLines(LogFile, File.ReadAllLines(LogFile).TakeLast(1000));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // the message box still shows the result
    }

    // Started from Explorer, oml.exe gets a new console window of its own. Detach from it so it closes at once; a
    // console shared with a terminal (more than one process on it) is left alone.
    static bool HideOwnConsole()
    {
        var ids = new uint[2];
        if (GetConsoleProcessList(ids, 2) != 1) return false;
        FreeConsole();
        Console.SetOut(TextWriter.Null);
        Console.SetError(TextWriter.Null);
        return true;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint GetConsoleProcessList(
        uint[] processList, uint count);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool FreeConsole();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int MessageBoxW(
        IntPtr window, string text, string caption, uint type);
}

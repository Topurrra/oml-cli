namespace OmlCli.Shared.Terminal;

// Runs a command in this process with what it prints collected: an oml batch step, an oml mcp call, a dashboard click,
// a launcher command that reads another command's answer. Commands print through the process-wide Console and read
// process-wide switches, so everything a command may change on its way is put back afterwards, also when it throws:
// Console.Out and Console.Error, TerminalOutput.InRun, JsonOutput.Pretty and, when a folder is given, the current
// folder. While it runs, InRun is on: collected output is machine JSON, never the human view.
internal static class ConsoleCapture
{
    internal readonly record struct Captured<T>(T Value, string Stdout, string Stderr);

    // error false: stderr is not collected and goes where it went before. folder: the command runs there.
    internal static Captured<T> Run<T>(Func<T> run, bool error = true, string? folder = null)
    {
        var (output, errors) = (new StringWriter(), new StringWriter());
        var (previousOut, previousError) = (Console.Out, Console.Error);
        var (previousRun, previousPretty) = (TerminalOutput.InRun, JsonOutput.Pretty);
        var previousFolder = folder is null ? null : Environment.CurrentDirectory;
        Console.SetOut(output);
        if (error) Console.SetError(errors);
        TerminalOutput.InRun = true;
        try
        {
            if (folder is not null) Directory.SetCurrentDirectory(folder);
            var value = run();
            return new Captured<T>(value, output.ToString(), errors.ToString());
        }
        finally
        {
            if (previousFolder is not null) Directory.SetCurrentDirectory(previousFolder);
            JsonOutput.Pretty = previousPretty;
            TerminalOutput.InRun = previousRun;
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }
}

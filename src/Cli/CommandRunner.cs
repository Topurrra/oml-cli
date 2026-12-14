using OmlCli.Shared.Terminal;
namespace OmlCli.Cli;

// What the environment did to a command (a locked file, an API that did not answer), reported with exit code 1 and the
// system's own message after the prefix.
readonly record struct CommandFailure(Func<Exception, bool> Matches, string Prefix, string? Hint = null)
{
    public static CommandFailure Files(string prefix, string? hint = null) =>
        new(e => e is IOException or UnauthorizedAccessException, prefix, hint);
}

static class CommandRunner
{
    // Runs a command body. A CommandException ends it with its exit code and {"error","hint"}; an environment failure
    // the command names ends it with exit 1; anything else goes on to the caller.
    public static int Run(Func<int> body, CommandFailure? environment = null)
    {
        try { return body(); }
        catch (CommandException e)
        {
            TerminalOutput.PrintObject(new { error = e.Message, hint = e.Hint });
            return e.Code;
        }
        catch (Exception e) when (environment is { } failure && failure.Matches(e))
        {
            TerminalOutput.PrintObject(new { error = failure.Prefix + e.Message, hint = failure.Hint });
            return 1;
        }
    }
}

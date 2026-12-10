using OmlCli.Shared.Terminal;
namespace OmlCli.Plugin;

// `oml plugin export`: oml as a plugin for GitHub Copilot and Claude Code (PluginExport).
static class PluginCommand
{
    public static int Run(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help" || args.Contains("--help") || args.Contains("-h"))
        {
            Console.WriteLine(CliUsage.For("plugin"));
            return args.Length == 0 ? 2 : 0;
        }
        if (args[0] == "export") return PluginExport.Run(args[1..]);
        TerminalOutput.PrintObject(new { error = $"Unknown plugin command '{args[0]}'. {PluginExport.Usage}" });
        return 2;
    }
}

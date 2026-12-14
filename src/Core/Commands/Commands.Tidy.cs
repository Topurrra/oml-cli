using System.Text.Json;
using OmlCli.Core.Specs;
using OmlCli.Shared;

namespace OmlCli.Core.Commands;

// `oml tidy <module.oml> [<staged.oml>] [--flows <pattern>[,<pattern>...]]`: apply with the spec {"tidyFlows":
// [patterns]}. The same code path as apply (report, exit codes, staged and in-place rules); only the spec is made here,
// in a temp file that is always deleted, because apply reads its spec from a file.
public static partial class Cli
{
    static int? CmdTidy(List<string> args)
    {
        if (args.Count < 2) return null;
        var positional = new List<string>();
        var patterns = new List<string>();
        for (var i = 1; i < args.Count; i++)
        {
            if (args[i] == "--flows" && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                patterns.AddRange(
                    args[++i].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
            else if (args[i].StartsWith("--", StringComparison.Ordinal) || args[i] == "-h") return null;   // an unknown option, or --flows without a value: the usage line, exit 2
            else positional.Add(args[i]);
        }
        if (positional.Count is < 1 or > 2) return null;
        if (patterns.Count == 0) patterns.Add("*");
        var spec = Path.Combine(Path.GetTempPath(), $"oml-tidy-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(spec, JsonSerializer.Serialize(new { tidyFlows = patterns }));
            return Apply.Run(positional[0], [spec], positional.Count == 2 ? positional[1] : null, null, null);
        }
        catch (CliError e) when (e.Kind == CliErrorKind.InPlaceRefused)
        {
            throw new CliError(
                e.Message.Replace("<spec.json> ", "").Replace("oml apply <module.oml>", "oml tidy <module.oml>")
                    .Replace("oml apply changes", "oml tidy changes"),
                e.ExitCode);
        }
        finally { BestEffort.DeleteFile(spec); }
    }
}

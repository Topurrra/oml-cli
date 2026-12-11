using System.Globalization;

namespace OmlCli.Shared.Terminal;

// Questions for a person, for commands run without an argument they need (oml create, hooks install, config set,
// team-rules add, studio open), only when the person asks for them: the global --ask (it asks also with redirected
// input, so a test answers through a pipe). oml never guesses from the console or the environment whether a person or
// an agent runs it: an agent's shell may be a real console, and a question there would wait for ever. Without --ask a
// command gets the usage and the command line to run.
internal static class Prompt
{
    // Agent session and CI variables. Only the gates use them (ProjectConfig.PersonAtTerminal), next to a typed answer;
    // QWEN_CODE (Qwen Code) and GEMINI_CLI (Gemini CLI) are set in the environment of the shell commands those agents
    // run.
    internal static readonly string[] AgentVariables =
        [
            "CLAUDE_SESSION_ID",
            "CLAUDE_CODE_SESSION_ID",
            "CODEX_SESSION_ID",
            "CLAUDECODE",
            "QWEN_CODE",
            "GEMINI_CLI",
            "CI",
            "GITHUB_ACTIONS"];

    // Set by --ask.
    internal static bool Asked;

    internal static bool Person() => Asked;

    // The global --ask flag, taken out of the arguments before the command sees them.
    internal static string[] TakeAsk(string[] args)
    {
        if (!args.Contains("--ask")) return args;
        Asked = true;
        return args.Where(a => a != "--ask").ToArray();
    }

    // An agent session or CI variable is set (an agent's shell, a script in CI).
    internal static bool AgentSession() =>
        AgentVariables.Any(v => Environment.GetEnvironmentVariable(v) is { Length: > 0 });

    // One line of text; Enter keeps `keep`. Null when the input ended (the person stopped).
    internal static string? Ask(string question, string keep = "")
    {
        Console.Write(TerminalColors.Paint("? ", TerminalColors.Cyan) + TerminalColors.BoldText(question)
            + (keep.Length > 0 ? TerminalColors.Paint($" [{keep}]", TerminalColors.Dim) : "") + " ");
        var line = Console.ReadLine();
        return line is null ? null : line.Trim().Length == 0 ? keep : line.Trim().Trim('"');
    }

    // One of `options` by number or by its text, any case; null when the input ended.
    internal static string? Choose(
        string question, IReadOnlyList<(string Value, string About)> options, string? keep = null)
    {
        for (var i = 0; i < options.Count; i++)
            Console.WriteLine(
                $"  {TerminalColors.Paint((i + 1).ToString(CultureInfo.InvariantCulture), TerminalColors.Cyan)} {options[i].Value}{(options[i].About.Length > 0 ? TerminalColors.Paint("  " + options[i].About, TerminalColors.Dim) : "")}");
        while (true)
        {
            var answer = Ask(question, keep ?? "");
            if (answer is null) return null;
            if (int.TryParse(answer, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= options.Count)
                return options[n - 1].Value;
            if (options.FirstOrDefault(
                o => o.Value.Equals(answer, StringComparison.OrdinalIgnoreCase)) is { Value: not null } hit)
                    return hit.Value;
            Console.WriteLine(
                TerminalColors.Paint($"  Type a number from 1 to {options.Count}.", TerminalColors.Yellow));
        }
    }

    // The command line that stands for the answers, so the person learns it.
    internal static void Same(string command) =>
        Console.WriteLine(TerminalColors.Paint("  The same as: ", TerminalColors.Dim) + command);
}

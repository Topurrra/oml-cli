using OmlCli.Shared.Terminal;

namespace OmlCli.Project;

internal static class CreateWizard
{
    internal static void Start(string description) =>
        Console.WriteLine(TerminalColors.Paint("oml create", TerminalColors.Bold + TerminalColors.Cyan)
            + " — " + description + ". Enter keeps the value in [brackets]. Ctrl+C stops.");

    internal static string? Line(string question, string keep)
    {
        Console.Write(TerminalColors.Paint("? ", TerminalColors.Cyan) + TerminalColors.BoldText(question)
            + (keep.Length > 0 ? TerminalColors.Paint($" [{keep}]", TerminalColors.Dim) : "") + " ");
        var line = Console.ReadLine()?.Trim();
        return line == "" ? keep : line?.Trim('"');
    }

    internal static string? Agent()
    {
        Console.WriteLine("  1 Claude Code   2 GitHub Copilot (VS Code, app, CLI)   3 Codex   4 Gemini CLI");
        Console.WriteLine("  5 Cursor        6 All agents                          7 Qwen    0 None");
        string[] names = ["none", "claude", "copilot", "codex", "gemini", "cursor", "all", "qwen"];
        while (Line("Which agent should oml set up?", "0") is { } pick)
        {
            if (int.TryParse(pick, out var n) && n >= 0 && n < names.Length) return names[n];
            if (names.Contains(pick.ToLowerInvariant())) return pick.ToLowerInvariant();
            Console.WriteLine(TerminalColors.Paint("  Type a number from 0 to 7.", TerminalColors.Yellow));
        }
        return null;
    }

    internal static bool? Confirm(string question, string keep)
    {
        while (Line(question + " (y/n)", keep) is { } answer)
        {
            switch (answer.ToLowerInvariant())
            {
                case "y" or "yes": return true;
                case "n" or "no": return false;
            }
            Console.WriteLine(TerminalColors.Paint("  Type y or n.", TerminalColors.Yellow));
        }
        return null;
    }

    internal static readonly (string Agent, string Path)[] Instructions =
    [
        ("codex", "AGENTS.md"), ("claude", "CLAUDE.md"), ("gemini", "GEMINI.md"),
        ("qwen", "QWEN.md"), ("cursor", ".cursor/rules/oml.mdc"), ("copilot", ".github/copilot-instructions.md")
    ];
}

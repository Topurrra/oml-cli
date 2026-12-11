using System.Globalization;
using System.Text.Json.Nodes;

namespace OmlCli.Shared.Terminal;

// Decides between JSON (the machine output) and the human terminal view, and owns the shared state.
// Every command prints JSON by default, in a console too: an agent's shell is often a real console (Copilot in VS Code,
// Cursor, Qwen Code), and no guess from environment variables can tell every agent from a person. A person asks for
// the terminal view with --human (or output.format human in the project configuration for every command); the menu
// turns it on for what it runs. `--json` forces JSON over output.format human; inside `oml batch` it is always JSON.
internal static class TerminalOutput
{
    // True while a step of `oml batch`, a dashboard call or another captured run is executing: always JSON there.
    public static bool InRun;

    // The command being run, when known: the renderer uses it for tailored views (validate, apply, check, ...).
    public static string? Command;

    // Set by --json. ForceHuman: --human or the menu.
    internal static bool ForceJson;
    internal static bool? ForceHuman;

    public static bool HumanMode()
    {
        if (JsonOutput.Pretty) return false; // --pretty asks for JSON, exactly as today
        if (ForceJson) return false;
        if (InRun) return false;
        if (ForceHuman == true) return true;
        return InternalEnv.Get(InternalEnv.Output) == "human";   // output.format of the project configuration
    }

    // The global --human flag: the terminal view for a person. Taken out of the arguments before the command sees them.
    public static string[] TakeHuman(string[] args)
    {
        if (!args.Contains("--human")) return args;
        ForceHuman = true;
        return args.Where(a => a != "--human").ToArray();
    }

    // The global --debug flag: failures print their full stack and details to stderr (for a bug report). Taken out of
    // the arguments before the command sees them; Core takes it again from the arguments it is given.
    internal static bool Debug;

    public static string[] TakeDebug(string[] args)
    {
        if (!args.Contains("--debug")) return args;
        Debug = true;
        return args.Where(a => a != "--debug").ToArray();
    }

    // Hidden test option --selftest-limit <seconds> (1-3600): the time a self-test may take, taken out of the arguments
    // (0 when absent or not a number, and then the argument stays). Never documented.
    public static string[] TakeSelfTestLimit(string[] args, out int seconds)
    {
        seconds = 0;
        var i = Array.IndexOf(args, "--selftest-limit");
        if (i < 0 || i + 1 >= args.Length || !int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out seconds)
            || seconds is < 1 or > 3600) { seconds = 0; return args; }
        return args.Where((_, k) => k != i && k != i + 1).ToArray();
    }

    // Hidden test option --test-refuse-load <text>: a module whose file name contains the text is refused the way
    // Service Studio refuses a protected one (Model.RefuseForTest). Taken out of the arguments; null when absent. Never
    // documented.
    public static string[] TakeTestRefuseLoad(string[] args, out string? text)
    {
        text = null;
        var i = Array.IndexOf(args, "--test-refuse-load");
        if (i < 0 || i + 1 >= args.Length || args[i + 1].Length == 0) return args;
        text = args[i + 1];
        return args.Where((_, k) => k != i && k != i + 1).ToArray();
    }

    // A warm worker, before each command: the state a fresh oml process starts with.
    public static void Reset(string? command)
    {
        (InRun, ForceJson, ForceHuman, Command, Debug) = (false, false, null, command, false);
    }

    // The text to write to stdout: the exact JSON, or its human rendering (JSON fallback on any render error).
    public static string Render(string json)
    {
        if (!HumanMode()) return json;
        try { return TerminalRender.Human(json); }
        catch { return json; } // broad on purpose: any renderer fault must leave the exact JSON on stdout
    }

    public static void PrintObject(object value) => Console.WriteLine(Render(JsonOutput.Serialize(value)));
    public static void PrintNode(JsonNode node) => Console.WriteLine(Render(JsonOutput.Write(node)));
    public static void PrintText(string json) => Console.WriteLine(Render(json));

    // Machine output no matter what: the `oml batch` envelope and debug dumps keep their JSON shape.
    public static void PrintNodeRaw(JsonNode node) => Console.WriteLine(JsonOutput.Write(node));

    // `oml --help` / `oml <command> --help`: grouped by area in the human view, the exact text otherwise.
    public static void PrintHelp(string usage, string? command)
    {
        if (!HumanMode()) { Console.WriteLine(usage); return; }
        Console.WriteLine(TerminalRender.Help(usage, command));
    }

    // Whether `--json` in these arguments is the global force-JSON flag. `check` and `architecture` take `--json`
    // <file> as their own report path; only a standalone `--json` there is the flag.
    public static bool ForceJsonFlag(string[] args)
    {
        var cmd = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal)) ?? "";
        var takesValue = cmd is "check" or "architecture";
        for (var i = 0; i < args.Length; i++)
            if (args[i] == "--json"
                && (!takesValue || i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)))
                    return true;
        return false;
    }

    // Arguments without the force-JSON `--json` (kept for check/architecture when it has a value).
    public static string[] StripJson(string[] args)
    {
        var cmd = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal)) ?? "";
        var takesValue = cmd is "check" or "architecture";
        return args.Where(
            (a, i) =>
                a != "--json"
                || (takesValue && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)))
                    .ToArray();
    }
}

// Progress on stderr for slow commands, only when a person watches a console: an agent's or script's redirected output
// stays clean. `oml doc library fetch` already prints its own bar; the commands that use this one do the same.
internal static class TerminalProgress
{
    public static bool Active => !TerminalOutput.InRun && !ConsoleFacts.ErrorRedirected;

    public static void Message(string text)
    {
        if (Active) Console.Error.WriteLine(text);
    }

    // "Label: 3/12 ..." redrawn on each Advance, a line end on Dispose. No output when not active.
    internal sealed class Step(string label, int total = 0) : IDisposable
    {
        readonly string label = label;
        readonly int total = total;
        int done;
        readonly bool shown = Active;
        bool first = true;

        public void Advance()
        {
            if (!shown) return;
            done++;
            if (first) { first = false; Console.Error.Write(label); }
            Console.Error.Write(total > 0 ? $"\r{label}: {done}/{total} " : "\r" + label + ": " + done + " ");
        }

        public void Dispose()
        {
            if (shown) Console.Error.WriteLine();
        }
    }
}

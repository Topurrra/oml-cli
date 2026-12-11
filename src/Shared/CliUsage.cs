namespace OmlCli.Shared;

// The usage text. No model types: the launcher also compiles this file, so `oml <command> --help` works for the
// commands it runs itself (font, doctor, menu explorer, image, dashboard), even when Service Studio cannot load.
static partial class CliUsage
{
    // The exit code of an exception nothing handled, as the usage text names it (Program.Guard, an oml batch step, oml
    // mcp, oml app): 2 when it is a path or argument the person fixes, 4 (oml crashed) for anything else. A path
    // problem is an IOException (file and folder not found, path too long, in use), UnauthorizedAccessException, or an
    // ArgumentException of exactly that type (Path and File throw it for a bad path). Its subclasses
    // ArgumentNullException and ArgumentOutOfRangeException are oml's own null and index bugs: 4, never "check the
    // path".
    public static bool PathProblem(Exception e) =>
        e is IOException or UnauthorizedAccessException || e.GetType() == typeof(ArgumentException);

    // Old command names that still work, hidden: they are never in help, search or docs (one "Old names" note in
    // skill/reference/commands.md lists them). Normalize turns one into its new name once, at the start of argument
    // handling (the launcher, Cli.Run and the steps of `oml batch`), so everything after it sees the new name only.
    static readonly Dictionary<string, string> Aliases = new()
    {
        ["census"] = "stats",
        ["meta"] = "header",
        ["expr"] = "expression",
        ["api"] = "model-types",
        ["widgets"] = "widget-types",
        ["setup"] = "explorer-menu",
        ["run"] = "batch",
        ["evolve"] = "learn",
        ["library"] = "outsystems-docs",
        ["warn"] = "explain-warning",
        ["dif"] = "show-change",
        ["qa"] = "browser",
    };

    // The new name of a command word, or the word itself.
    public static string NewName(string command) => Aliases.TryGetValue(command, out var name) ? name : command;

    // The arguments with an old command name replaced: `test scaffold` -> `test bdd`; also the
    // command asked about in `oml help <command>`. A merged command's new form becomes the command that runs it
    // (`inspect a.oml --stats` -> `stats a.oml`); with --help it asks for the new form's lines (`help "inspect
    // --stats"`). A copy; the input is not changed.
    public static string[] Normalize(string[] args)
    {
        if (args.Length == 0) return args;
        var copy = (string[])args.Clone();
        var at = copy[0] == "help" && copy.Length > 1 ? 1 : 0;
        copy[at] = NewName(copy[at]);
        if (copy[0] == "test" && copy.Length > 1 && copy[1] == "scaffold") copy[1] = "bdd";
        return at == 0 ? HtmlOut(Merge(copy)) : copy;
    }

    // Options agents guess: the same thing under another name, and the closest real option.

    // Flags every command takes: the launcher and Cli.Run read them before the command sees its arguments.
    static readonly string[] GlobalOptions =
        ["--json", "--human", "--pretty", "--timings", "--ask", "--debug", "--help", "-h", "--no-profile", "--select"];

    // Words agents use for an option the command names otherwise; the first one the command has is offered.
    static readonly Dictionary<string, string[]> Synonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["--html"] = ["--out"],
        ["--out"] = ["--html"],
        ["--output"] = ["--out", "--html"],
        ["-o"] = ["--out", "--html"],
        ["--file"] = ["--out", "--html"],
        ["--report"] = ["--out", "--html"],
        ["--to"] = ["--out"],
        ["--save"] = ["--out"],
        ["--module"] = ["--in", "--module"],
        ["--modules"] = ["--in", "--module"],
        ["--oml"] = ["--in", "--module"],
        ["--folder"] = ["--dir", "--in"],
        ["--directory"] = ["--dir", "--in"],
        ["--path"] = ["--in", "--dir"],
        ["--dir"] = ["--in"],
        ["--in"] = ["--dir"],
        ["--project"] = ["--dir"],
        ["--query"] = ["--text"],
        ["--search"] = ["--text"],
        ["--limit"] = ["--top"],
        // A count of items (query --limit, find --text --top), never --max-chars, a cap in characters.
        ["--max"] = ["--limit", "--top"],
        ["--count"] = ["--limit", "--top"],
        ["-n"] = ["--limit", "--top"],
        ["--severity"] = ["--fail-on"],
        ["--element"] = ["--only"],
        ["--recurse"] = ["--recursive"],
        ["-r"] = ["--recursive"],
    };

    // Options a parser takes that its usage lines leave out (another name, or a rare switch): never unknown.
    static readonly Dictionary<string, string[]> Unlisted = new(StringComparer.Ordinal)
    {
        ["find"] = ["--module"],
        ["describe"] = ["--check", "--all"],
    };

    // Words for the module where a command takes it as its first argument (describe, tree, flow, inspect, query).
    static readonly string[] ModuleWords = ["--module", "--modules", "--oml"];

    // The usage lines of a command that fit these arguments: the subcommand's lines when the second word is one.
    static List<string> LinesFor(string[] args)
    {
        if (args.Length == 0) return [];
        var lines = Lines(Text, args[0]);
        if (lines.Count == 0) lines = Lines(MergedText, args[0]);
        if (args.Length > 1 && !args[1].StartsWith('-'))
        {
            if (lines.Where(
                l =>
                    l.StartsWith($"oml {args[0]} {args[1]} ", StringComparison.Ordinal)
                    || l == $"oml {args[0]} {args[1]}").ToList() is { Count: > 0 } sub) return sub;
            if (Alternative(lines, args[0], args[1]) is { } one) return [one];
        }
        return lines;
    }

    // Several subcommands on one line (`oml map brief [--module <Name>] | overview | uses <element> | ... | list
    // [--project <name>] (...)`): the one asked for, with the options that close the line (they are for each of them).
    // map uses then has --project only, never brief's --module nor map build's --in.
    static string? Alternative(List<string> lines, string command, string sub)
    {
        var head = $"oml {command} ";
        foreach (var line in lines.Where(l => l.StartsWith(head, StringComparison.Ordinal)))
        {
            var body = line[head.Length..];
            if (body.IndexOf("   (", StringComparison.Ordinal) is var comment and >= 0) body = body[..comment];
            var parts = body.Split(" | ");
            if (parts.Length < 2) continue;
            var at = Array.FindIndex(parts, p => p == sub || p.StartsWith(sub + " ", StringComparison.Ordinal));
            if (at < 0) continue;
            var shared =
                at == parts.Length - 1 ? ""
                : string.Concat(
                    System.Text.RegularExpressions.Regex.Matches(parts[^1], @"\[--[^\]]*\]")
                        .Select(m => " " + m.Value));
            return head + parts[at] + shared;
        }
        return null;
    }

    static List<string> OptionsIn(IEnumerable<string> lines) =>
        lines.SelectMany(
            l => System.Text.RegularExpressions.Regex.Matches(l, @"(?<![\w-])--[a-z][a-z0-9-]*").Select(m => m.Value))
                .Distinct().ToList();

    // The options the usage lines of a command name (with a subcommand given, that subcommand's lines only).
    public static List<string> OptionsOf(string[] args) => OptionsIn(LinesFor(args));

    // Does a usage line of this form (command first) name the option? Three words (`test data module`) pick their own
    // lines. A command with no usage line (a maintainer command) counts as naming it, so nothing takes the option from
    // it.
    public static bool Names(string[] args, string option)
    {
        var lines = LinesFor(args);
        if (lines.Count == 0) return true;
        var words = args.TakeWhile(a => !a.StartsWith('-')).Take(3).ToArray();
        if (words.Length == 3
            && lines.Where(
                l =>
                    l.StartsWith("oml " + string.Join(' ', words) + " ", StringComparison.Ordinal)
                    || l == "oml " + string.Join(' ', words)).ToList() is { Count: > 0 } deep) lines = deep;
        return OptionsIn(lines).Contains(option);
    }

    // Every option any usage line of the command names: what is not unknown (a subcommand may take another's option).
    static List<string> KnownOptions(string[] args) =>
        OptionsOf(args)
            .Union(
                OptionsIn(Lines(Text, args.FirstOrDefault() ?? ""))
                    .Concat(OptionsIn(Lines(MergedText, args.FirstOrDefault() ?? ""))))
        .Concat(Unlisted.GetValueOrDefault(args.FirstOrDefault() ?? "", [])).Distinct().ToList();

    // --html where the command writes its HTML page with --out (check, architecture, review, server check, afk report),
    // or --out <file.html> where it writes it with --html (map impact): the same thing, so it is accepted as written.
    // Only when the fitting usage lines have the one and not the other, and the arguments do not have both.
    static string[] HtmlOut(string[] args)
    {
        var (from, to) =
            args.Contains("--html") ? ("--html", "--out") : args.Contains("--out") ? ("--out", "--html") : (null, null);
        if (from is null || args.Contains(to!) || args.Length < 2) return args;
        var lines = LinesFor(args);
        // Lines that hold every other option given: `check --init-rules --out <oml-rules.json>` is not the HTML report.
        var given =
            args.Where(a => a.StartsWith("--", StringComparison.Ordinal) && a != from && !GlobalOptions.Contains(a))
                .ToList();
        if (lines.Where(l => given.All(o => OptionsIn([l]).Contains(o))).ToList() is { Count: > 0 } fitting)
            lines = fitting;
        bool Html(string option) =>
            lines.Any(
                l =>
                    System.Text.RegularExpressions.Regex.IsMatch(
                        l, System.Text.RegularExpressions.Regex.Escape(option) + @" <[^>]*\.html>"));
        if (OptionsIn(lines).Contains(from) || !Html(to!)) return args;
        var at = Array.IndexOf(args, from);
        // --out given where --html is meant: only a value that is an .html file (map mock's --out is a folder).
        if (from == "--out"
            && !(at + 1 < args.Length && args[at + 1].EndsWith(".html", StringComparison.OrdinalIgnoreCase)))
            return args;
        var copy = (string[])args.Clone();
        copy[at] = to!;
        return copy;
    }

    // oml studio's verbs: those of oml's part inside Service Studio (run by StudioBridge) and those of Service Studio's
    // own server (tabs, focus, open, close: run here in Core). One list for both, so the unknown-verb answers agree.
    public static readonly string[] StudioVerbs =
        [
            "start",
            "setup",
            "permit",
            "status",
            "apps",
            "modules",
            "versions",
            "consumers",
            "uses",
            "search",
            "deps",
            "layout",
            "api",
            "changes",
            "check",
            "pull"];
    public static readonly string[] StudioCoreVerbs = ["tabs", "focus", "open", "close"];

    // The real option closest to one a command does not have: a known synonym it has first, then the nearest spelling.
    public static string? ClosestOption(string[] args, string option) => ClosestIn(OptionsOf(args), option);

    // The same among the options a parser knows itself (image, font, afk, learn, memory, upskill).
    public static string? ClosestIn(IEnumerable<string> known, string option)
    {
        // Never the option itself: it was refused, so offering it back would send the agent round in circles.
        var options = known.Distinct().Where(o => o != option).ToList();
        if (Synonyms.TryGetValue(option, out var same)
            && same.FirstOrDefault(s => s != option && options.Contains(s)) is { } synonym) return synonym;
        var typed = option.TrimStart('-').ToLowerInvariant();
        if (typed.Length == 0) return null;
        return options.Select(o => (o, word: o.TrimStart('-')))
            .Select(
                x =>
                    (
                        x.o,
                        d: Distance(typed, x.word),
                        prefix: typed.Length >= 3
                            && (x.word.StartsWith(typed, StringComparison.Ordinal)
                            || typed.StartsWith(x.word, StringComparison.Ordinal))))
            .Where(x => x.d <= Math.Max(1, typed.Length / 3) || x.prefix).OrderBy(x => x.d)
                .ThenBy(x => x.o, StringComparer.Ordinal).Select(x => x.o).FirstOrDefault();
    }

    // The first argument that looks like an option and is not one of the command's (nor a global flag), or null.
    // A value after an option of the command is skipped (find --text "--x" searches for --x).
    public static string? UnknownOptionIn(string[] args)
    {
        if (args.Length == 0) return null;
        var lines = LinesFor(args);
        if (lines.Count == 0) return null;   // a command with no usage line: nothing to compare with
        var options = KnownOptions(args);
        for (var i = 1; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith('-') || a.Length < 2
                || double.TryParse(
                    a,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out _)) continue;
            if (GlobalOptions.Contains(a)) continue;
            if (options.Contains(a))
            {
                if (i + 1 < args.Length
                    && (TakesValue(lines, a) || !args[i + 1].StartsWith("--", StringComparison.Ordinal)))
                    i++;
                continue;
            }
            return a;
        }
        return null;
    }

    static bool TakesValue(IEnumerable<string> lines, string option) =>
        lines.Where(l => OptionsIn([l]).Contains(option)).Any(
            l => System.Text.RegularExpressions.Regex.IsMatch(
                l, System.Text.RegularExpressions.Regex.Escape(option) + @" (?:<|\[<|[A-Za-z0-9""])"));

    // The answer to an option a command does not have: the closest real one and the usage lines that hold it, whole.
    // command: how the command is named in the message (args[0], or "doc read").
    // form: the usage lines of the form the parser reads (find's name form, not find --text), when one command has
    // several.
    public static string UnknownOption(
        string[] args, string option, string? command = null, Func<string, bool>? form = null)
    {
        command ??= args.FirstOrDefault() ?? "";
        var all = LinesFor(args);
        var lines = form is null ? all : all.Where(form).ToList() is { Count: > 0 } fitting ? fitting : all;
        var options = OptionsIn(lines);
        string Usage(IEnumerable<string> shown) =>
            string.Join(Environment.NewLine, shown) is { Length: > 0 } u ? " Usage: " + u : "";
        // The module as an option where it is the first argument: the call in the right order (describe --in is not
        // it).
        if (ModuleWords.Contains(option) && !options.Contains(option) && lines.Count > 0
            && lines.All(l => l.StartsWith($"oml {command} <module.oml>", StringComparison.Ordinal)))
        {
            var at = Array.IndexOf(args, option);
            var value =
                at >= 0 && at + 1 < args.Length && !args[at + 1].StartsWith("--", StringComparison.Ordinal)
                ? args[at + 1] : null;
            var words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            var rest =
                args.Select((a, i) => (a, i))
                    .Where(x => x.i >= words && x.i != at && !(value is not null && x.i == at + 1))
                    .Select(x => QuoteArg(x.a));
            var call =
                value is null ? "" : $": oml {command} {QuoteArg(value)}{string.Concat(rest.Select(r => " " + r))}";
            return $"oml {command} takes the module as its first argument, not {option}{call}.{Usage(lines)}";
        }
        // An option this form has with a value (or takes unlisted), refused all the same and nothing after it: the
        // value is missing.
        var at2 = Array.IndexOf(args, option);
        var bare = at2 < 0 || at2 + 1 >= args.Length || args[at2 + 1].StartsWith("--", StringComparison.Ordinal);
        var holding2 = lines.Where(l => OptionsIn([l]).Contains(option)).ToList();
        var takesValue = Unlisted.GetValueOrDefault(args.FirstOrDefault() ?? "", []).Contains(option)
            || TakesValue(holding2, option);
        if (bare && takesValue)
            return $"{option} for oml {command} needs a value after it.{Usage(holding2.Count > 0 ? holding2 : lines)}";
        // An option of the command refused here (find --top is for find --text, doctor --show goes with --selftest):
        // the lines that hold it, never the option itself as the fix.
        if (options.Contains(option) || OptionsIn(all).Contains(option))
            return $"Unknown option {option} for oml {command} here: it goes with another form.{Usage(all.Where(l => OptionsIn([l]).Contains(option)))}";
        var closest = ClosestIn(options, option);
        if (closest is not null
            && lines.Where(l => OptionsIn([l]).Contains(closest)).ToList() is { Count: > 0 } holding) lines = holding;
        if (closest is null && options.Count == 0)
            return $"Unknown option {option}: oml {command} takes no option.{Usage(lines)}";
        return closest is not null
            ? $"Unknown option {option} for oml {command}. Did you mean {closest}?{Usage(lines)}"
            : $"Unknown option {option} for oml {command}. Its options: {string.Join(", ", options)}.{Usage(lines)}";
    }

    static string QuoteArg(string s) => s.Contains(' ') ? "\"" + s + "\"" : s;

    // The usage-line answer for a command the launcher runs: "map impact", "doc read", "watch".
    public static string UnknownOption(string command, string option) =>
        UnknownOption(command.Split(' ', StringSplitOptions.RemoveEmptyEntries), option, command);

    // " Did you mean --x?" for a message that keeps its own wording (an unknown or incomplete option), or "".
    public static string DidYouMean(string command, string option) =>
        !OptionsOf(command.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Contains(option)
            && ClosestOption(command.Split(' ', StringSplitOptions.RemoveEmptyEntries), option) is { } closest
            ? $" Did you mean {closest}?" : "";

    // The answer for a parser that knows its options: the closest one, else all of them, whole.
    public static string UnknownOptionAmong(IEnumerable<string> known, string option)
    {
        var options = known.Distinct().Order(StringComparer.Ordinal).ToList();
        return ClosestIn(options, option) is { } closest
            ? $"Unknown option {option}. Did you mean {closest}?"
            : $"Unknown option {option}. Its options: {string.Join(", ", options)}.";
    }

    // Edit distance for close names: insertions, deletions, changes and two neighbours swapped (agnet for agent) count
    // 1.
    public static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
            {
                d[i, j] =
                    Math.Min(
                        Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                    d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
            }
        return d[a.Length, b.Length];
    }

    static string[] Merge(string[] a)
    {
        foreach (var (form, runs) in Merged)
        {
            var words = form.Split(' ');
            if (a[0] != words[0] || a.Length < 2) continue;
            var rest = a.Skip(1).ToList();
            var fits = true;
            foreach (var word in words.Skip(1))
            {
                if (word.StartsWith("--", StringComparison.Ordinal) ? !rest.Remove(word) : rest.Count == 0
                    || rest[0] != word) { fits = false; break; }
                if (!word.StartsWith("--", StringComparison.Ordinal)) rest.RemoveAt(0);
            }
            // `oml doc warning` alone is the warnings topic (prefix of `warnings`), as before; an id or option follows
            // the new form.
            if (!fits || form == "doc warning" && rest.Count == 0) continue;
            if (rest.Contains("--help") || rest.Contains("-h")) return ["help", form];
            return [.. runs.Split(' '), .. rest];
        }
        return a;
    }

    // The help request: no arguments, or help, --help or -h first. Such a request prints Overview, or Text with --all.
    public static bool IsHelp(string[] args) => args.Length == 0 || args[0] is "help" or "--help" or "-h";
    // `oml <command> ... --help` or `-h` anywhere: the usage of the command, nothing run (Core's Cli.Run, the
    // launcher's Help entries).
    public static bool AsksHelp(IEnumerable<string> args) => args.Contains("--help") || args.Contains("-h");
    // `oml help <command>` is the same as `oml <command> --help`, and `oml help map impact` (or "map impact") the same
    // as `oml map impact --help`: only that subcommand's lines.
    public static string HelpText(string[] args) =>
        args.Contains("--all") ? Text
        : args.Length > 1 && args[0] == "help" && !args[1].StartsWith('-')
            ? ForLine(For(args[1]), [.. args[1].Split(' ', StringSplitOptions.RemoveEmptyEntries), .. args.Skip(2)])
        : Overview;

    // `oml <command> --help`: only that command's usage lines; the whole usage when the command has none. A merged
    // command's old name gets its old lines; a new form ("inspect --stats", "doc library") the lines that hold all its
    // words.
    public static string For(string? command)
    {
        if (command is null or "help" or "--help" or "-h") return Text;
        var lines = Lines(Text, command);
        if (lines.Count == 0) lines = Lines(MergedText, command);
        return lines.Count > 0 ? string.Join(Environment.NewLine, lines) : Text;
    }

    // `oml <command> <subcommand> ... --help`: only the lines of that subcommand (`oml map impact --help` prints the
    // `oml map impact` line) when the usage has lines for it; otherwise the usage of the command whole, as bare
    // `oml <command> --help` prints it. args: the command line, command first.
    public static string ForLine(string usage, IReadOnlyList<string> args)
    {
        if (args.Count < 2 || args[1].Length == 0 || args[1][0] is < 'a' or > 'z'
            || !args[1].All(c => c is (>= 'a' and <= 'z') or '-')) return usage;
        var head = "oml " + args[0] + " " + args[1];
        var lines =
            usage.Split('\n').Select(l => l.TrimEnd('\r'))
                .Where(l => l == head || l.StartsWith(head + " ", StringComparison.Ordinal)).ToList();
        return lines.Count > 0 ? string.Join(Environment.NewLine, lines) : usage;
    }

    static List<string> Lines(string text, string command)
    {
        var words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return text.Split('\n').Select(l => l.TrimEnd('\r'))
            .Where(l => l == "oml " + command || l.StartsWith("oml " + command + " ", StringComparison.Ordinal)
            || words.Length > 1 && l.StartsWith("oml " + words[0] + " ", StringComparison.Ordinal)
                && words.Skip(1).All(UsageWords(l).Contains)).ToList();
    }

    // The words of a usage line before its description in parentheses.
    static List<string> UsageWords(string line) =>
        line[4..].Split(' ', StringSplitOptions.RemoveEmptyEntries).TakeWhile(w => !w.StartsWith('(')).ToList();

    // The new form a usage line of Text shows ("inspect --stats" for `oml inspect <module.oml> --stats`), or null.
    public static string? FormOf(string line)
    {
        if (!line.StartsWith("oml ", StringComparison.Ordinal)) return null;
        var words = UsageWords(line);
        foreach (var (form, _) in Merged)
        {
            var parts = form.Split(' ');
            if (words.Count > 0 && words[0] == parts[0]
                && parts.Skip(1)
                    .All(
                        p =>
                            p.StartsWith("--", StringComparison.Ordinal) ? words.Contains(p) : words.Count > 1
                            && words[1] == p)) return form;
        }
        return null;
    }

    // A command name as an older usage log wrote it ("lt status", "test scaffold", "census"): the new name.
    public static string NewLogName(string cmd)
    {
        if (cmd == "test scaffold") return "test bdd";
        var space = cmd.IndexOf(' ');
        return space < 0 ? NewName(cmd) : NewName(cmd[..space]) + cmd[space..];
    }
}

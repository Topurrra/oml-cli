
namespace OmlCli.Shared;

// A command refused or failed in a way the reader can fix: the message, the exit code and an optional next step.
// CommandRunner.Run prints it as {"error", "hint"}.
class CommandException(string message, int code = 2, string? hint = null) : Exception(message)
{
    public int Code { get; } = code;
    public string? Hint { get; } = hint;
}

// The words, valued options and switches of one command line, read by OptionReader.Read.
sealed class ParsedOptions
{
    public List<string> Words { get; } = [];
    internal List<KeyValuePair<string, string>> Values { get; } = [];
    internal HashSet<string> Switches { get; } = new(StringComparer.Ordinal);

    // The last value given for an option, or null.
    public string? Get(string name)
    {
        for (var i = Values.Count - 1; i >= 0; i--)
            if (Values[i].Key == name) return Values[i].Value;
        return null;
    }

    // Every value given for the options, in the order they were typed.
    public List<string> All(params string[] names) =>
        [.. Values.Where(v => names.Contains(v.Key)).Select(v => v.Value)];

    public bool Has(string name) => Switches.Contains(name);

    // The words as one text.
    public string Text => string.Join(' ', Words).Trim();
}

// The one reader for a command that knows its options: a valued option takes the next argument, a switch takes none, an
// unknown --option is refused, anything else is a word. Commands whose options depend on the position keep their own
// loop.
static class OptionReader
{
    // hint: what the reader is told to run after a refusal. unknown: the message for an unknown option; by default the
    // closest of the command's own options, else all of them.
    // incompleteIsUnknown: a valued option with no value after it is reported as an unknown option (with `unknown`'s
    // message) instead of "needs a value".
    // strict: a value may not look like an option (--x), and an option given twice is refused.
    // refuse: makes the exception for a refusal; by default a CommandException with exit code 2 and `hint`.
    public static ParsedOptions Read(
        string[] args, string[] valueOptions, string[] switches, string hint, Func<string, string>? unknown = null,
        bool incompleteIsUnknown = false, bool strict = false, Func<string, Exception>? refuse = null)
    {
        Exception Refusal(string message) => refuse?.Invoke(message) ?? new CommandException(message, 2, hint);
        string Unknown(string option) =>
            unknown?.Invoke(option) ?? CliUsage.UnknownOptionAmong([.. valueOptions, .. switches], option);

        var parsed = new ParsedOptions();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (switches.Contains(a))
            {
                if (!parsed.Switches.Add(a) && strict) throw Refusal($"Repeated {a}.");
            }
            else if (valueOptions.Contains(a))
            {
                var missing = i + 1 >= args.Length || strict && args[i + 1].StartsWith("--", StringComparison.Ordinal);
                if (missing) throw Refusal(incompleteIsUnknown ? Unknown(a) : $"{a} needs a value.");
                if (strict && parsed.Get(a) is not null) throw Refusal($"Repeated {a}.");
                parsed.Values.Add(new(a, args[++i]));
            }
            else if (a.StartsWith("--", StringComparison.Ordinal)) throw Refusal(Unknown(a));
            else parsed.Words.Add(a);
        }
        return parsed;
    }
}

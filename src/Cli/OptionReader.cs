namespace OmlCli.Cli;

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
    public static ParsedOptions Read(
        string[] args, string[] valueOptions, string[] switches, string hint, Func<string, string>? unknown = null)
    {
        var parsed = new ParsedOptions();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (switches.Contains(a)) parsed.Switches.Add(a);
            else if (valueOptions.Contains(a))
            {
                if (i + 1 >= args.Length) throw new CommandException($"{a} needs a value.", 2, hint);
                parsed.Values.Add(new(a, args[++i]));
            }
            else if (a.StartsWith("--", StringComparison.Ordinal))
                throw new CommandException(
                    unknown?.Invoke(a) ?? CliUsage.UnknownOptionAmong([.. valueOptions, .. switches], a), 2, hint);
            else parsed.Words.Add(a);
        }
        return parsed;
    }
}

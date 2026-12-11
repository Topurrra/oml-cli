using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OmlCli.CodeHost;

// The part of argparse these commands use: --name value, --name=value, flags and positionals, exact option names only.
// Anything else (an abbreviation, -h, --, an option without its value, a value that starts with a dash) is null, and
// the Python host's argparse says what is wrong.
internal sealed class ProjectArgs
{
    public List<string> Positional { get; } = [];
    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Flags { get; } = new(StringComparer.Ordinal);

    public static ProjectArgs? Parse(List<string> rest, string[] valued, string[] flags, string[]? numeric = null)
    {
        var a = new ProjectArgs();
        for (var i = 0; i < rest.Count; i++)
        {
            var token = rest[i];
            if (token == "-" || !token.StartsWith('-')) { a.Positional.Add(token); continue; }
            if (!token.StartsWith("--", StringComparison.Ordinal) || token == "--") return null;
            string? inline = null;
            var name = token;
            if (token.IndexOf('=') is > 2 and var eq) { inline = token[(eq + 1)..]; name = token[..eq]; }
            if (flags.Contains(name))
            {
                if (inline is not null) return null;
                a.Flags.Add(name);
            }
            else if (valued.Contains(name))
            {
                if (inline is null)
                {
                    if (i + 1 >= rest.Count) return null;
                    inline = rest[++i];
                    // A value that starts with a dash is another option to argparse, except a negative number where the
                    // option is a number.
                    if (inline.StartsWith('-') && inline.Length > 1
                        && !(numeric?.Contains(name) == true && Regex.IsMatch(inline, @"^-[0-9]+$|^-[0-9]*\.[0-9]+$")))
                        return null;
                }
                a.Values[name] = inline;
            }
            else return null;
        }
        return a;
    }

    // repr() of a str, for the printable ASCII this host is sure of; null for anything else.
    public static string? PyRepr(string text)
    {
        foreach (var c in text) if (c < ' ' || c > '~') return null;
        var quote = text.Contains('\'') && !text.Contains('"') ? '"' : '\'';
        var sb = new StringBuilder().Append(quote);
        foreach (var c in text)
        {
            if (c == '\\' || c == quote) sb.Append('\\');
            sb.Append(c);
        }
        return sb.Append(quote).ToString();
    }

    // "%.1f": correctly rounded, a tie to the even digit (.NET rounds a tie away from zero).
    public static string Fixed1(double x)
    {
        var quarters = x * 4;
        if (quarters == Math.Floor(quarters) && ((long)quarters & 1) == 1)
            return (Math.Round(x * 10, MidpointRounding.ToEven) / 10).ToString("F1", CultureInfo.InvariantCulture);
        return x.ToString("F1", CultureInfo.InvariantCulture);
    }
}

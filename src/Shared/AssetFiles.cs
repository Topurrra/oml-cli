using System.Globalization;

namespace OmlCli.Shared;

// What the image and font commands (ImageAssets, FontAssets) take from Shared: their options in the strict form (a
// repeated option or a value that looks like an option is refused, as an ArgumentException), the size ratio, and the
// output-file calls, which are OutputFile's.
static class AssetFiles
{
    internal sealed record Options(List<string> Paths, Dictionary<string, string> Values, HashSet<string> Flags)
    {
        public string? Get(string key) => Values.GetValueOrDefault(key);
        public bool Has(string key) => Flags.Contains(key);
        public int Number(string key, int fallback, int min, int max)
        {
            if (Get(key) is not { } text) return fallback;
            if (!int.TryParse(text, CultureInfo.InvariantCulture, out var n) || n < min || n > max)
                throw new ArgumentException($"{key} must be between {min} and {max}.");
            return n;
        }
    }

    internal static Options Parse(string[] args, string[] values, params string[] flags)
    {
        var read = OptionReader.Read(args, values, flags, "", strict: true, refuse: message => new ArgumentException(message));
        return new(
            read.Words,
            values.Where(v => read.Get(v) is not null).ToDictionary(v => v, v => read.Get(v)!, StringComparer.Ordinal),
            new(flags.Where(read.Has), StringComparer.Ordinal));
    }

    internal static string Output(string input, string? output, string extension) =>
        OutputFile.PathFor(input, output, extension);

    internal static void CheckOutput(string output, IEnumerable<string> inputs, bool force) =>
        OutputFile.Check(output, inputs, force);

    internal static void Write(string output, byte[] data, bool force) => OutputFile.Write(output, data, force);

    internal static double Ratio(long output, long input) => Math.Round((double)output / Math.Max(1, input), 4);
}

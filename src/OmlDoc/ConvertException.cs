namespace OmlDoc;

/// Why a conversion could not produce a useful result. Message text replicates
/// the Rust ConvertError Display verbatim so ERROR: snapshots match.
public sealed class ConvertException : Exception
{
    public string Code { get; }
    public IReadOnlyList<uint>? Pages { get; init; }
    public uint PageCount { get; init; }
    public string? Part { get; init; }
    public string? Detail { get; init; }
    public string? Limit { get; init; }

    /// True when recovery must not swallow this error (fixed safety limits).
    public bool IsFatal => Code == "resourceLimit";

    private ConvertException(string code, string message) : base(message) => Code = code;

    public static ConvertException Unsupported(string what) =>
        new("unsupported", $"unsupported input: {what}");

    public static ConvertException NeedsOcr(IReadOnlyList<uint> pages, uint pageCount)
    {
        string message;
        if (pages.Count == 1)
        {
            message = $"page {pages[0]} of {pageCount} needs OCR";
        }
        else if ((uint)pages.Count >= pageCount)
        {
            message = $"all {pageCount} pages need OCR";
        }
        else
        {
            message = $"pages {PageRanges(pages)} of {pageCount} need OCR";
        }
        return new("needsOcr", message) { Pages = pages, PageCount = pageCount };
    }

    public static ConvertException Malformed(string detail) =>
        new("malformed", $"malformed document: {detail}") { Detail = detail };

    public static ConvertException MalformedPart(string part, string detail) =>
        new("malformed", $"malformed document ({part}): {detail}") { Part = part, Detail = detail };

    public static ConvertException Encrypted() =>
        new("encrypted", "document is encrypted");

    public static ConvertException ResourceLimit(string limit, string detail) =>
        new("resourceLimit", $"resource limit exceeded ({limit}): {detail}") { Limit = limit, Detail = detail };

    public static ConvertException MissingPart(string part) =>
        new("missingPart", $"missing required part: {part}") { Part = part };

    public static ConvertException Io(string message) =>
        new("io", $"io error: {message}");

    /// "2, 5-7, 12" from ascending page numbers.
    private static string PageRanges(IReadOnlyList<uint> pages)
    {
        var ranges = new List<string>();
        int i = 0;
        while (i < pages.Count)
        {
            uint start = pages[i];
            uint end = start;
            i++;
            while (i < pages.Count && pages[i] == end + 1) { end++; i++; }
            ranges.Add(
                end > start ? $"{start}-{end}" : start.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        return string.Join(", ", ranges);
    }
}

namespace OmlMemory.Extraction;

/// <summary>Which end of the time line a query prefers.</summary>
public enum RecencyPreference
{
    None = 0,
    Newest = 1,
    Oldest = 2,
}

/// <summary>
/// What a recall question says about time, read without an LLM: a window of days ("in 2023", "last week",
/// "before March 3", "since 2021", "3 weeks ago") and/or a preference for the newest or oldest record ("latest",
/// "most recent", "currently", "first time", "originally"). "How long ago" and event references with no date
/// ("after the trip") are not windows: they change nothing.
/// </summary>
public sealed class TimeIntent
{
    private TimeIntent(DateOnly? min, DateOnly? max, RecencyPreference recency, IReadOnlyList<DateSpan> days)
    {
        Min = min;
        Max = max;
        Recency = recency;
        Days = days;
    }

    /// <summary>First day of the window (inclusive), or null when open at the start.</summary>
    public DateOnly? Min { get; }

    /// <summary>Last day of the window (inclusive), or null when open at the end.</summary>
    public DateOnly? Max { get; }

    public RecencyPreference Recency { get; }

    /// <summary>
    /// The single days the question names (at most a week of them), as index date keys can match them.
    /// </summary>
    public IReadOnlyList<DateSpan> Days { get; }

    public bool HasWindow => Min is not null || Max is not null;

    public bool Contains(DateOnly day) => (Min is null || day >= Min) && (Max is null || day <= Max);

    public bool Overlaps(DateSpan span) => (Min is null || span.End >= Min) && (Max is null || span.Start <= Max);

    private static readonly string[] NewestWords =
    [
        "latest", "most recent", "most recently", "newest", "last time", "recently", "current", "currently",
        "these days", "at the moment",
        "nowadays", "up to date", "right now", "as of now",
    ];

    private static readonly string[] OldestWords =
    [
        "first time", "earliest", "originally", "at first", "initially", "oldest", "very first", "to begin with",
        "in the beginning",
        "first",
    ];

    private static readonly string[] BeforeWords = ["before", "until", "till", "prior"];

    private static readonly string[] AfterWords = ["after", "since", "following"];

    /// <summary>
    /// The time intent of a query, or null when it has none. Relative dates resolve against <paramref name="today"/>.
    /// </summary>
    public static TimeIntent? Parse(string query, DateOnly today)
    {
        if (query.Length == 0) return null;
        var lower = " " + query.ToLowerInvariant().Replace('?', ' ').Replace(',', ' ').Replace('.', ' ') + " ";

        var newest = ContainsAny(lower, PaddedNewest) || lower.Contains(" now ", StringComparison.Ordinal);
        var oldest = ContainsAny(lower, PaddedOldest);
        var recency = newest == oldest ? RecencyPreference.None
            : newest ? RecencyPreference.Newest
            : RecencyPreference.Oldest;

        // Most questions carry no date at all: skip the date scan unless a digit or a date word is there.
        if (!HasDateTrigger(lower))
        {
            return recency == RecencyPreference.None ? null : new TimeIntent(null, null, recency, []);
        }

        DateOnly? min = null;
        DateOnly? max = null;
        var days = new List<DateSpan>();
        var tolerance =
            lower.Contains(" year ago ", StringComparison.Ordinal) ||
            lower.Contains(" years ago ", StringComparison.Ordinal) ? 60
            : lower.Contains(" month ago ", StringComparison.Ordinal) ||
              lower.Contains(" months ago ", StringComparison.Ordinal) ? 14
            : lower.Contains(" week ago ", StringComparison.Ordinal) ||
              lower.Contains(" weeks ago ", StringComparison.Ordinal) ? 3
            : 1;

        foreach (var m in TextExtractor.Mentions(query, today))
        {
            var s = m.Span;
            DateOnly lo, hi;
            if (Array.IndexOf(BeforeWords, m.Before) >= 0)
            {
                lo = DateOnly.MinValue;
                hi = m.Before == "until" || m.Before == "till" ? s.End : s.Start.AddDays(-1);
            }
            else if (Array.IndexOf(AfterWords, m.Before) >= 0)
            {
                lo = m.Before == "since" ? s.Start : s.End.AddDays(1);
                hi = DateOnly.MaxValue;
            }
            else
            {
                lo = s.IsDay ? s.Start.AddDays(-tolerance) : s.Start;
                hi = s.IsDay ? s.End.AddDays(tolerance) : s.End;
                if (s.IsDay && days.Count < 7) days.Add(s);
            }

            // Several expressions: the window that covers all of them.
            min = min is null || lo < min ? lo : min;
            max = max is null || hi > max ? hi : max;
        }

        if (min == DateOnly.MinValue) min = null;
        if (max == DateOnly.MaxValue) max = null;
        if (min is null && max is null && recency == RecencyPreference.None) return null;
        return new TimeIntent(min, max, recency, days);
    }

    // " word " and " word'" forms, built once.
    private static readonly string[] PaddedNewest = Pad(NewestWords);

    private static readonly string[] PaddedOldest = Pad(OldestWords);

    private static string[] Pad(string[] words)
    {
        var padded = new string[words.Length * 2];
        for (var i = 0; i < words.Length; i++)
        {
            padded[2 * i] = " " + words[i] + " ";
            padded[2 * i + 1] = " " + words[i] + "'";
        }

        return padded;
    }

    private static readonly string[] DateTriggers =
    [
        " ago ", " last ", " this ", " next ", " past ", " yesterday", " today", " tomorrow", " tonight", " in a ",
        " in an ", " in one ",
        " january", " february", " march", " april", " may ", " june", " july", " august", " september", " sept",
        " october", " november", " december",
        " jan ", " feb ", " mar ", " apr ", " jun ", " jul ", " aug ", " sep ", " oct ", " nov ", " dec ",
        " monday", " tuesday", " wednesday", " thursday", " friday", " saturday", " sunday", " tues", " thurs",
    ];

    private static bool HasDateTrigger(string lower)
    {
        foreach (var c in lower)
        {
            if (c is >= '0' and <= '9') return true;
        }

        return ContainsAny(lower, DateTriggers);
    }

    private static bool ContainsAny(string lower, string[] padded)
    {
        foreach (var w in padded)
        {
            if (lower.Contains(w, StringComparison.Ordinal)) return true;
        }

        return false;
    }
}

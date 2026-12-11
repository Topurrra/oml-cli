using System.Globalization;
using System.Text;

namespace OmlMemory.Extraction;

public static partial class TextExtractor
{
    private static readonly string[] MonthNames =
        ["january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november",
         "december"];

    private static readonly string[] DayNames =
        ["sunday", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday"];

    private static bool IsDateWord(string s)
    {
        var l = s.ToLowerInvariant();
        return MonthIndex(l) > 0 || WeekdayIndex(l) >= 0;
    }

    /// <summary>1-12 for a month name or its 3-letter / "sept" abbreviation, else 0.</summary>
    private static int MonthIndex(string lower)
    {
        if (lower.Length is < 3 or > 9 ||
            lower[0] is not ('j' or 'f' or 'm' or 'a' or 's' or 'o' or 'n' or 'd')) return 0;
        for (var m = 0; m < 12; m++)
        {
            var name = MonthNames[m];
            if (lower == name ||
                (lower.Length >= 3 && lower.Length < name.Length && name.StartsWith(lower, StringComparison.Ordinal) &&
                 (lower.Length == 3 || lower == "sept"))) return m + 1;
        }

        return 0;
    }

    private static int WeekdayIndex(string lower)
    {
        for (var d = 0; d < 7; d++)
        {
            if (lower == DayNames[d]) return d;
        }

        return lower switch { "tues" => 2, "thurs" => 4, _ => -1 };
    }

    private static int NumberWord(string lower) => lower switch
    {
        "a" or "an" or "one" => 1,
        "two" => 2,
        "three" => 3,
        "four" => 4,
        "five" => 5,
        "six" => 6,
        "seven" => 7,
        "eight" => 8,
        "nine" => 9,
        "ten" => 10,
        "eleven" => 11,
        "twelve" => 12,
        _ => int.TryParse(lower, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && lower.Length <= 3
            ? n
            : -1,
    };

    private static int ParseDay(string lower)
    {
        var s = lower;
        if (s.Length > 2 && (s.EndsWith("st", StringComparison.Ordinal) || s.EndsWith("nd", StringComparison.Ordinal) ||
                             s.EndsWith("rd", StringComparison.Ordinal) || s.EndsWith("th", StringComparison.Ordinal)))
        {
            s = s[..^2];
        }

        return s.Length <= 2 && int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var d) &&
               d is >= 1 and <= 31
            ? d
            : -1;
    }

    private static int ParseYear(string s) =>
        s.Length == 4 && int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var y) &&
        y is >= 1900 and <= 2100
            ? y
            : -1;

    private static DateOnly? Make(int y, int m, int d)
    {
        if (y is < 1 or > 9999 || m is < 1 or > 12 || d < 1 || d > DateTime.DaysInMonth(y, m)) return null;
        return new DateOnly(y, m, d);
    }

    private static DateOnly MondayOf(DateOnly d) => d.AddDays(-(((int)d.DayOfWeek + 6) % 7));

    private static DateSpan Month(int y, int m) =>
        new(new DateOnly(y, m, 1), new DateOnly(y, m, DateTime.DaysInMonth(y, m)));

    /// <summary>
    /// The year-resolved day for a month/day with no year: the most recent such day on or before the reference
    /// (past-biased).
    /// </summary>
    private static DateOnly? ResolveYearless(int m, int d, DateOnly reference)
    {
        var cand = Make(reference.Year, m, d);
        if (cand is null) return null;
        return cand.Value > reference.AddDays(30) ? Make(reference.Year - 1, m, d) : cand;
    }

    private static DateSpan MonthYearless(int m, DateOnly reference)
    {
        var y = reference.Year;
        if (new DateOnly(y, m, 1) > reference.AddDays(31)) y--;
        return Month(y, m);
    }

    /// <summary>
    /// Dates a text mentions, as day spans, in order of appearance (distinct). Relative dates are resolved against
    /// <paramref name="reference"/>, the day the text was written.
    /// </summary>
    public static List<DateSpan> Dates(string text, DateOnly reference) =>
        Mentions(text, reference).ConvertAll(static m => m.Span);

    /// <summary>
    /// A date found in a text and the lower-case word just before the expression ("before", "since", "in", ...).
    /// </summary>
    public readonly record struct DateMention(DateSpan Span, string Before);

    /// <summary>
    /// <see cref="Dates"/> with the word that precedes each expression (what a query's "before X" / "after X" needs).
    /// </summary>
    public static List<DateMention> Mentions(string text, DateOnly reference)
    {
        var result = new List<DateMention>();
        var words = Scan(text);
        var start = 0;

        void Add(DateSpan s)
        {
            foreach (var m in result)
            {
                if (m.Span == s) return;
            }

            if (result.Count < 24) result.Add(new DateMention(s, start > 0 ? words[start - 1].Lower : ""));
        }

        string L(int i) => i >= 0 && i < words.Count ? words[i].Lower : "";

        for (var i = 0; i < words.Count; i++)
        {
            var w = words[i].Lower;
            var prev = L(i - 1);
            start = i;
            if (w.Length == 0) continue;

            // 2023-05-20, 2023/05/20 (a time or weekday may follow).
            if (w.Length >= 10 && (w[4] == '-' || w[4] == '/') && w[7] == w[4] &&
                int.TryParse(w.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var iy) &&
                int.TryParse(w.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var im) &&
                int.TryParse(w.AsSpan(8, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                Make(iy, im, id) is { } iso)
            {
                Add(new DateSpan(iso, iso));
                continue;
            }

            var month = MonthIndex(w);
            if (month > 0 && (w != "may" || IsCapitalisedWord(words[i].Core)))
            {
                var d1 = ParseDay(L(i + 1));
                var d0 = ParseDay(prev);
                var yNext = ParseYear(L(i + 1));
                if (d1 > 0)
                {
                    // "March 3", "March 3rd, 2023"
                    var y = ParseYear(L(i + 2));
                    var day = y > 0 ? Make(y, month, d1) : ResolveYearless(month, d1, reference);
                    if (day is { } dd) { Add(new DateSpan(dd, dd)); i += y > 0 ? 2 : 1; continue; }
                }
                else if (d0 > 0 && i > 0 && !words[i - 1].EndsClause)
                {
                    // "3 March", "3rd of March 2023" is not handled beyond "3 March (2023)".
                    var y = ParseYear(L(i + 1));
                    var day = y > 0 ? Make(y, month, d0) : ResolveYearless(month, d0, reference);
                    start = i - 1;
                    if (day is { } dd) { Add(new DateSpan(dd, dd)); if (y > 0) i++; continue; }
                }
                else if (yNext > 0)
                {
                    Add(Month(yNext, month));
                    i++;
                    continue;
                }
                else if (prev is "in" or "during" or "since" or "last" or "next" or "this" or "of" or "early" or
                             "late" or "mid" or "until" or "by" or "from"
                         or "before" or "after" or "till" or "to" or "around" or "between")
                {
                    var span = prev == "last" ? MonthYearless(month, reference.AddMonths(-1))
                        : prev == "next" ? NextMonth(month, reference)
                        : MonthYearless(month, reference);
                    Add(span);
                    continue;
                }

                continue;
            }

            switch (w)
            {
                case "today" or "tonight":
                    Add(Day(reference));
                    continue;
                case "yesterday":
                    Add(Day(reference.AddDays(-1)));
                    continue;
                case "tomorrow":
                    Add(Day(reference.AddDays(1)));
                    continue;
            }

            if (w == "night" && prev == "last") { Add(Day(reference.AddDays(-1))); continue; }

            // "3 weeks ago", "a month ago", "two days ago"
            if (w is "ago" && i >= 2)
            {
                var unit = L(i - 1);
                var n = NumberWord(L(i - 2));
                if (n >= 0 && TryUnit(unit, out var kind))
                {
                    start = i - 2;
                    Add(Day(Shift(reference, kind, -n)));
                    continue;
                }
            }

            // "in 3 weeks", "in a month"
            if (w is "in" && i + 2 < words.Count)
            {
                var n = NumberWord(L(i + 1));
                if (n >= 0 && TryUnit(L(i + 2), out var kind) && (kind != 'd' || n < 1000))
                {
                    Add(Day(Shift(reference, kind, n)));
                    i += 2;
                    continue;
                }
            }

            // "last|this|next" + weekday / week / month / year / weekend
            if (w is "last" or "this" or "next" or "past")
            {
                var n1 = L(i + 1);
                var dir = w == "last" || w == "past" ? -1 : w == "next" ? 1 : 0;
                var wd = WeekdayIndex(n1);
                if (wd >= 0 && w != "past")
                {
                    Add(Day(WeekdayRelative(reference, wd, dir)));
                    i++;
                    continue;
                }

                if (w != "past" && n1 is "week")
                {
                    var mon = MondayOf(reference).AddDays(7 * dir);
                    Add(new DateSpan(mon, mon.AddDays(6)));
                    i++;
                    continue;
                }

                if (w != "past" && n1 is "month")
                {
                    var m = reference.AddMonths(dir);
                    Add(Month(m.Year, m.Month));
                    i++;
                    continue;
                }

                if (w != "past" && n1 is "year")
                {
                    var y = reference.Year + dir;
                    Add(new DateSpan(new DateOnly(y, 1, 1), new DateOnly(y, 12, 31)));
                    i++;
                    continue;
                }

                if (w != "past" && n1 is "weekend")
                {
                    var sat = MondayOf(reference).AddDays(5 + 7 * dir);
                    Add(new DateSpan(sat, sat.AddDays(1)));
                    i++;
                    continue;
                }

                continue;
            }

            // "on Tuesday": the most recent one on or before the reference day.
            if (prev == "on" && WeekdayIndex(w) is var wd2 and >= 0)
            {
                start = i - 1;
                Add(Day(WeekdayRelative(reference, wd2, -2)));
                continue;
            }

            // A bare year after a preposition: "in 2023", "since 2021".
            if (ParseYear(w) is var yr and > 0 && prev is "in" or "since" or "during" or "until" or "by" or "from" or
                "of" or "year" or "before" or "after" or "through")
            {
                Add(new DateSpan(new DateOnly(yr, 1, 1), new DateOnly(yr, 12, 31)));
            }
        }

        return result;
    }

    private static DateSpan Day(DateOnly d) => new(d, d);

    private static DateSpan NextMonth(int month, DateOnly reference)
    {
        var y = reference.Year;
        if (month <= reference.Month) y++;
        return Month(y, month);
    }

    private static bool TryUnit(string w, out char kind)
    {
        kind = w switch
        {
            "day" or "days" => 'd',
            "week" or "weeks" => 'w',
            "month" or "months" => 'm',
            "year" or "years" => 'y',
            _ => '\0'
        };
        return kind != '\0';
    }

    private static DateOnly Shift(DateOnly d, char kind, int n) => kind switch
    {
        'd' => d.AddDays(n),
        'w' => d.AddDays(7 * n),
        'm' => d.AddMonths(n),
        _ => d.AddYears(n),
    };

    /// <summary>
    /// dir -1 = last (strictly before), 1 = next (strictly after), 0 = this (in the current Monday-Sunday week),
    /// -2 = on or before.
    /// </summary>
    private static DateOnly WeekdayRelative(DateOnly reference, int weekday, int dir)
    {
        var diff = weekday - (int)reference.DayOfWeek;
        switch (dir)
        {
            case -1:
                if (diff >= 0) diff -= 7;
                return reference.AddDays(diff);
            case 1:
                if (diff <= 0) diff += 7;
                return reference.AddDays(diff);
            case -2:
                if (diff > 0) diff -= 7;
                return reference.AddDays(diff);
            default:
                return MondayOf(reference).AddDays((weekday + 6) % 7);
        }
    }

    private static bool IsCapitalisedWord(string s) => s.Length > 0 && char.IsUpper(s[0]);

    /// <summary>
    /// Index tokens for a set of dates, letters and digits only so every tokenizer keeps them whole:
    /// <c>d20230514</c> for a single day, <c>m202305</c> for its month and <c>y2023</c> for its year (a longer span
    /// gets the month and year of its start, plus the year only when it is a year).
    /// </summary>
    public static string DateKeys(IEnumerable<DateSpan> spans)
    {
        var sb = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Put(string k)
        {
            if (seen.Add(k))
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(k);
            }
        }

        foreach (var s in spans)
        {
            if (s.IsDay) Put("d" + s.Start.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
            if (s.End.DayNumber - s.Start.DayNumber <= 31)
                Put("m" + s.Start.ToString("yyyyMM", CultureInfo.InvariantCulture));
            Put("y" + s.Start.Year.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    /// <summary>The reference day of a record: its ISO timestamp (UTC date), or null when it does not parse.</summary>
    public static DateOnly? ReferenceDay(string timestampUtc) =>
        DateTimeOffset.TryParse(timestampUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)
            ? DateOnly.FromDateTime(dto.UtcDateTime)
            : null;
}

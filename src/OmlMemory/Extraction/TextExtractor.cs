using System.Globalization;
using System.Text;

namespace OmlMemory.Extraction;

/// <summary>A span of calendar days a text refers to (one day: <see cref="Start"/> equals <see cref="End"/>).</summary>
public readonly record struct DateSpan(DateOnly Start, DateOnly End)
{
    public bool IsDay => Start == End;
}

/// <summary>
/// Deterministic, LLM-free extraction from one record's text: atomic facts (sentence groups), entities (capitalised spans,
/// quoted names, code identifiers, e-mail addresses and URL hosts) and dates (absolute ones, and relative ones such as
/// "yesterday", "last Tuesday", "3 weeks ago", "in March" resolved against a reference day). Pure functions, hand-scanned
/// (no Regex: its first use costs milliseconds), so the result depends only on the text and the reference day.
/// Nothing here is stored: it is derived again when a search index is built, so old stores need no migration.
/// </summary>
public static class TextExtractor
{
    /// <summary>Bump when the extraction output changes; part of the search index stamp so an old index is rebuilt once.</summary>
    public const int Version = 1;

    private const int MaxEntities = 32;

    // ---------------------------------------------------------------- facts

    /// <summary>
    /// Splits a text into atomic facts: sentences, with very short ones merged into their neighbour and very long
    /// ones cut at a word boundary. Every fact is a verbatim slice (trimmed) of the source.
    /// </summary>
    public static List<string> SplitFacts(string text, int minChars = 48, int maxChars = 360)
    {
        var facts = new List<string>();
        var sb = new StringBuilder();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var end = false;
            if (c == '\n')
            {
                end = true;
            }
            else if (c is '.' or '!' or '?')
            {
                // A sentence ends at terminal punctuation followed by whitespace or the end ("3.5" and "e.g.x" do not end one).
                var next = i + 1 < text.Length ? text[i + 1] : ' ';
                end = char.IsWhiteSpace(next) && !(c == '.' && i > 0 && char.IsDigit(text[i - 1]) && i + 1 < text.Length && char.IsDigit(next));
            }

            if (end || i == text.Length - 1)
            {
                var seg = text.AsSpan(start, i - start + 1).Trim();
                start = i + 1;
                if (seg.Length == 0) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(seg);
                if (sb.Length >= minChars)
                {
                    Flush(facts, sb, maxChars);
                }
            }
        }

        if (sb.Length > 0) Flush(facts, sb, maxChars);
        return facts;
    }

    private static void Flush(List<string> facts, StringBuilder sb, int maxChars)
    {
        var s = sb.ToString();
        sb.Clear();
        while (s.Length > maxChars)
        {
            var cut = s.LastIndexOf(' ', maxChars);
            if (cut < maxChars / 2) cut = maxChars;
            facts.Add(s[..cut].Trim());
            s = s[cut..].Trim();
        }

        if (s.Length > 0) facts.Add(s);
    }

    // ------------------------------------------------------------- entities

    /// <summary>Entity strings in order of first appearance (at most 32, case-insensitively distinct).</summary>
    public static List<string> Entities(string text)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string e)
        {
            if (e.Length < 2 || e.Length > 80 || found.Count >= MaxEntities) return;
            if (seen.Add(e)) found.Add(e);
        }

        var words = Scan(text);
        for (var i = 0; i < words.Count && found.Count < MaxEntities; i++)
        {
            var w = words[i];
            var core = w.Core;
            if (core.Length == 0) continue;

            // E-mail address and URL host.
            var at = core.IndexOf('@');
            if (at > 0 && at < core.Length - 3 && core.IndexOf('.', at) > at + 1 && IsMailChars(core))
            {
                Add(core.ToLowerInvariant());
                continue;
            }

            if (core.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || core.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || core.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            {
                var host = core[(core.IndexOf("//", StringComparison.Ordinal) is var p and >= 0 ? p + 2 : 0)..];
                var cut = host.IndexOfAny(['/', '?', '#']);
                if (cut >= 0) host = host[..cut];
                var at2 = host.LastIndexOf('@'); // never keep user info
                if (at2 >= 0) host = host[(at2 + 1)..];
                var port = host.IndexOf(':');
                if (port >= 0) host = host[..port];
                if (host.Contains('.')) Add(host.ToLowerInvariant());
                continue;
            }

            // `code` span.
            if (w.Backticked)
            {
                Add(core.Trim('`'));
                continue;
            }

            if (IsCodeIdentifier(core))
            {
                Add(core);
                continue;
            }

            // Capitalised span: consecutive capitalised words ("Mobile Sync", "New York City").
            if (IsCapitalised(core) && !IsDateWord(core) && !CommonCapitalised.Contains(core))
            {
                var j = i;
                while (j + 1 < words.Count && !words[j].EndsClause && IsCapitalised(words[j + 1].Core) && !IsDateWord(words[j + 1].Core) &&
                       !CommonCapitalised.Contains(words[j + 1].Core) && !IsCodeIdentifier(words[j + 1].Core))
                {
                    j++;
                }

                var span = j == i ? core : string.Join(' ', words.Skip(i).Take(j - i + 1).Select(static x => x.Core));
                var drop = j == i && w.SentenceStart && !HasInnerShape(core) && !IsAllCaps(core);
                if (!drop && span.Length >= 2) Add(span);
                i = j;
                continue;
            }
        }

        // Quoted names ("Project Atlas" in double or curly quotes): short, no sentence-like punctuation.
        for (var i = 0; i < text.Length && found.Count < MaxEntities; i++)
        {
            var open = text[i];
            var close = open switch { '"' => '"', '“' => '”', _ => '\0' };
            if (close == '\0') continue;
            var end = text.IndexOf(close, i + 1);
            if (end < 0) break;
            var q = text.AsSpan(i + 1, end - i - 1).Trim();
            if (q.Length is >= 2 and <= 60 && q.Count(' ') <= 5 && q.IndexOfAny(['\n', '.', '?', '!']) < 0)
            {
                Add(q.ToString());
            }

            i = end;
        }

        return found;
    }

    private static bool IsMailChars(string s)
    {
        foreach (var c in s)
        {
            if (!(char.IsLetterOrDigit(c) || c is '@' or '.' or '_' or '-' or '+')) return false;
        }

        return true;
    }

    private static bool IsCodeIdentifier(string s)
    {
        if (s.Length < 3 || s.Length > 64 || !(char.IsLetter(s[0]) || s[0] == '_')) return false;
        var lower = false;
        var innerUpper = false;
        var underscore = false;
        var dot = false;
        var digit = false;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsLower(c)) lower = true;
            else if (char.IsUpper(c)) { if (i > 0 && (lower || char.IsLower(s[i - 1]))) innerUpper = true; }
            else if (c == '_') underscore = true;
            else if (c == '.') dot = true;
            else if (char.IsDigit(c)) digit = true;
            else if (c != '-') return false;
        }

        if (dot)
        {
            // Namespace.Type or file.ext style: letters on both sides of at least one dot, not a number or a sentence tail.
            return !digit && s.IndexOf('.') is var d && d > 0 && d < s.Length - 1 && char.IsLetter(s[d + 1]) && s.IndexOf("..", StringComparison.Ordinal) < 0 && (innerUpper || s.Count(static c => c == '.') >= 2 || char.IsUpper(s[0]) || KnownExtension(s));
        }

        return innerUpper || (underscore && lower && s.Trim('_').Length >= 3);
    }

    private static bool KnownExtension(string s)
    {
        var ext = s[(s.LastIndexOf('.') + 1)..].ToLowerInvariant();
        return ext is "cs" or "py" or "js" or "ts" or "json" or "md" or "txt" or "yml" or "yaml" or "xml" or "csv" or "sql" or "sh" or "exe" or "dll" or "log" or "toml" or "csproj" or "slnx";
    }

    private static bool IsCapitalised(string s) => s.Length >= 2 && char.IsUpper(s[0]) && (char.IsLetter(s[1]) || char.IsDigit(s[1])) && s.All(static c => char.IsLetterOrDigit(c) || c is '-' or '\'');

    private static bool IsAllCaps(string s) => s.Length >= 2 && s.All(static c => char.IsUpper(c) || char.IsDigit(c));

    private static bool HasInnerShape(string s) => s.Skip(1).Any(static c => char.IsUpper(c) || char.IsDigit(c));

    private static readonly HashSet<string> CommonCapitalised = new(StringComparer.Ordinal)
    {
        "The", "A", "An", "I", "I'm", "I've", "I'll", "I'd", "It", "It's", "He", "She", "We", "They", "You", "My", "Me", "Our", "Your",
        "His", "Her", "Their", "This", "That", "These", "Those", "There", "Here", "What", "When", "Where", "Who", "Why", "How", "Which",
        "And", "But", "Or", "So", "If", "As", "At", "In", "On", "Of", "For", "To", "By", "With", "From", "Yes", "No", "Not", "Ok", "OK",
        "Okay", "Thanks", "Thank", "Please", "Sure", "Hi", "Hello", "Hey", "Also", "Just", "Can", "Could", "Would", "Should", "Do",
        "Does", "Did", "Is", "Are", "Was", "Were", "Be", "Have", "Has", "Had", "Let", "Let's", "Well", "Now", "Then", "Maybe", "Great",
        "Good", "Sorry", "Oh", "Wow", "Assistant", "User", "Some", "Any", "All", "One", "Two", "Many", "Most", "Each", "Every", "After",
        "Before", "Since", "Because", "While", "Although", "Though", "Once", "Today", "Yesterday", "Tomorrow", "Last", "Next", "First",
    };

    // ---------------------------------------------------------------- dates

    private static readonly string[] MonthNames =
        ["january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december"];

    private static readonly string[] DayNames = ["sunday", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday"];

    private static bool IsDateWord(string s)
    {
        var l = s.ToLowerInvariant();
        return MonthIndex(l) > 0 || WeekdayIndex(l) >= 0;
    }

    /// <summary>1-12 for a month name or its 3-letter / "sept" abbreviation, else 0.</summary>
    private static int MonthIndex(string lower)
    {
        if (lower.Length is < 3 or > 9 || lower[0] is not ('j' or 'f' or 'm' or 'a' or 's' or 'o' or 'n' or 'd')) return 0;
        for (var m = 0; m < 12; m++)
        {
            var name = MonthNames[m];
            if (lower == name || (lower.Length >= 3 && lower.Length < name.Length && name.StartsWith(lower, StringComparison.Ordinal) && (lower.Length == 3 || lower == "sept"))) return m + 1;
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
        _ => int.TryParse(lower, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && lower.Length <= 3 ? n : -1,
    };

    private static int ParseDay(string lower)
    {
        var s = lower;
        if (s.Length > 2 && (s.EndsWith("st", StringComparison.Ordinal) || s.EndsWith("nd", StringComparison.Ordinal) || s.EndsWith("rd", StringComparison.Ordinal) || s.EndsWith("th", StringComparison.Ordinal)))
        {
            s = s[..^2];
        }

        return s.Length <= 2 && int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var d) && d is >= 1 and <= 31 ? d : -1;
    }

    private static int ParseYear(string s) =>
        s.Length == 4 && int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var y) && y is >= 1900 and <= 2100 ? y : -1;

    private static DateOnly? Make(int y, int m, int d)
    {
        if (y is < 1 or > 9999 || m is < 1 or > 12 || d < 1 || d > DateTime.DaysInMonth(y, m)) return null;
        return new DateOnly(y, m, d);
    }

    private static DateOnly MondayOf(DateOnly d) => d.AddDays(-(((int)d.DayOfWeek + 6) % 7));

    private static DateSpan Month(int y, int m) => new(new DateOnly(y, m, 1), new DateOnly(y, m, DateTime.DaysInMonth(y, m)));

    /// <summary>The year-resolved day for a month/day with no year: the most recent such day on or before the reference (past-biased).</summary>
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

    /// <summary>A date found in a text and the lower-case word just before the expression ("before", "since", "in", ...).</summary>
    public readonly record struct DateMention(DateSpan Span, string Before);

    /// <summary><see cref="Dates"/> with the word that precedes each expression (what a query's "before X" / "after X" needs).</summary>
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
                else if (prev is "in" or "during" or "since" or "last" or "next" or "this" or "of" or "early" or "late" or "mid" or "until" or "by" or "from"
                         or "before" or "after" or "till" or "to" or "around" or "between")
                {
                    var span = prev == "last" ? MonthYearless(month, reference.AddMonths(-1)) : prev == "next" ? NextMonth(month, reference) : MonthYearless(month, reference);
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
            if (ParseYear(w) is var yr and > 0 && prev is "in" or "since" or "during" or "until" or "by" or "from" or "of" or "year" or "before" or "after" or "through")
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
        kind = w switch { "day" or "days" => 'd', "week" or "weeks" => 'w', "month" or "months" => 'm', "year" or "years" => 'y', _ => '\0' };
        return kind != '\0';
    }

    private static DateOnly Shift(DateOnly d, char kind, int n) => kind switch
    {
        'd' => d.AddDays(n),
        'w' => d.AddDays(7 * n),
        'm' => d.AddMonths(n),
        _ => d.AddYears(n),
    };

    /// <summary>dir -1 = last (strictly before), 1 = next (strictly after), 0 = this (in the current Monday-Sunday week), -2 = on or before.</summary>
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
    /// <c>d20230514</c> for a single day, <c>m202305</c> for its month and <c>y2023</c> for its year (a longer span gets the
    /// month and year of its start, plus the year only when it is a year).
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
            if (s.End.DayNumber - s.Start.DayNumber <= 31) Put("m" + s.Start.ToString("yyyyMM", CultureInfo.InvariantCulture));
            Put("y" + s.Start.Year.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    /// <summary>The reference day of a record: its ISO timestamp (UTC date), or null when it does not parse.</summary>
    public static DateOnly? ReferenceDay(string timestampUtc) =>
        DateTimeOffset.TryParse(timestampUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)
            ? DateOnly.FromDateTime(dto.UtcDateTime)
            : null;

    // ------------------------------------------------------------- scanning

    private readonly record struct Word(string Core, string Lower, bool SentenceStart, bool EndsClause, bool Backticked);

    /// <summary>Whitespace-separated words with surrounding punctuation trimmed off, flagged for sentence start and clause end.</summary>
    private static List<Word> Scan(string text)
    {
        var words = new List<Word>(text.Length / 5 + 4);
        // A text repeats a small vocabulary: each distinct raw word is analysed once and looked up as a span afterwards.
        var cache = new Dictionary<string, (string Core, string Lower, bool EndsClause, bool EndsSentence, bool Backticked)>(256, StringComparer.Ordinal);
        var lookup = cache.GetAlternateLookup<ReadOnlySpan<char>>();
        var i = 0;
        var sentenceStart = true;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                if (text[i] == '\n') sentenceStart = true;
                i++;
            }

            var s = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
            if (i == s) break;
            var span = text.AsSpan(s, i - s);
            if (!lookup.TryGetValue(span, out var e))
            {
                var raw = span.ToString();
                var core = span.Trim("\"'`()[]{}<>,;:!?*_“”‘’").ToString();
                var endsPunct = raw[^1] is '.' or '!' or '?' or ',' or ';' or ':' or ')' or '"' or '”';
                // A trailing '.' ends the word's core unless it is part of an identifier or abbreviation.
                if (core.Length > 0 && core[^1] == '.')
                {
                    core = core.TrimEnd('.').AsSpan().Trim("\"'`()[]{}<>,;:!?*_“”‘’").ToString();
                }

                e = (core, core.ToLowerInvariant(), endsPunct, raw[^1] is '.' or '!' or '?', raw.Length > 2 && raw[0] == '`' && raw[^1] == '`');
                cache[raw] = e;
            }

            words.Add(new Word(e.Core, e.Lower, sentenceStart, e.EndsClause, e.Backticked));
            sentenceStart = e.EndsSentence;
        }

        return words;
    }

    // --------------------------------------------------------- index fields

    /// <summary>
    /// The extra text added to a record's search keys: entities and date tokens. Empty when nothing was found.
    /// </summary>
    public static string IndexKeys(string text, DateOnly? reference, bool entities = true)
    {
        var sb = new StringBuilder();
        foreach (var e in entities ? Entities(text) : [])
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(e);
        }

        var dates = Dates(text, reference ?? DateOnly.FromDateTime(DateTime.UtcNow));
        var keys = DateKeys(dates);
        if (keys.Length > 0)
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(keys);
        }

        return sb.ToString();
    }
}

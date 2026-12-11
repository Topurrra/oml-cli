using System.Globalization;
using System.Text;

namespace OmlMemory.Extraction;

/// <summary>A span of calendar days a text refers to (one day: <see cref="Start"/> equals <see cref="End"/>).</summary>
public readonly record struct DateSpan(DateOnly Start, DateOnly End)
{
    public bool IsDay => Start == End;
}

/// <summary>
/// Deterministic, LLM-free extraction from one record's text: atomic facts (sentence groups), entities (capitalised
/// spans, quoted names, code identifiers, e-mail addresses and URL hosts) and dates (absolute ones, and relative ones
/// such as "yesterday", "last Tuesday", "3 weeks ago", "in March" resolved against a reference day). Pure functions,
/// hand-scanned (no Regex: its first use costs milliseconds), so the result depends only on the text and the reference
/// day.
/// Nothing here is stored: it is derived again when a search index is built, so old stores need no migration.
/// </summary>
public static partial class TextExtractor
{
    /// <summary>
    /// Bump when the extraction output changes; part of the search index stamp so an old index is rebuilt once.
    /// </summary>
    public const int Version = 1;

    private const int MaxEntities = 32;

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
                // A sentence ends at terminal punctuation followed by whitespace or the end ("3.5" and "e.g.x" do not
                // end one).
                var next = i + 1 < text.Length ? text[i + 1] : ' ';
                end = char.IsWhiteSpace(next) &&
                      !(c == '.' && i > 0 && char.IsDigit(text[i - 1]) && i + 1 < text.Length && char.IsDigit(next));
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

            if (core.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                core.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                core.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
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
                while (j + 1 < words.Count && !words[j].EndsClause && IsCapitalised(words[j + 1].Core) &&
                       !IsDateWord(words[j + 1].Core) &&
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
            // Namespace.Type or file.ext style: letters on both sides of at least one dot, not a number or a sentence
            // tail.
            return !digit && s.IndexOf('.') is var d && d > 0 && d < s.Length - 1 && char.IsLetter(s[d + 1]) &&
                   s.IndexOf("..", StringComparison.Ordinal) < 0 &&
                   (innerUpper || s.Count(static c => c == '.') >= 2 || char.IsUpper(s[0]) || KnownExtension(s));
        }

        return innerUpper || (underscore && lower && s.Trim('_').Length >= 3);
    }

    private static bool KnownExtension(string s)
    {
        var ext = s[(s.LastIndexOf('.') + 1)..].ToLowerInvariant();
        return ext is "cs" or "py" or "js" or "ts" or "json" or "md" or "txt" or "yml" or "yaml" or "xml" or "csv" or
            "sql" or "sh" or "exe" or "dll" or "log" or "toml" or "csproj" or "slnx";
    }

    private static bool IsCapitalised(string s) =>
        s.Length >= 2 && char.IsUpper(s[0]) && (char.IsLetter(s[1]) || char.IsDigit(s[1])) &&
        s.All(static c => char.IsLetterOrDigit(c) || c is '-' or '\'');

    private static bool IsAllCaps(string s) => s.Length >= 2 && s.All(static c => char.IsUpper(c) || char.IsDigit(c));

    private static bool HasInnerShape(string s) => s.Skip(1).Any(static c => char.IsUpper(c) || char.IsDigit(c));

    private static readonly HashSet<string> CommonCapitalised = new(StringComparer.Ordinal)
    {
        "The", "A", "An", "I", "I'm", "I've", "I'll", "I'd", "It", "It's", "He", "She", "We", "They", "You", "My", "Me",
        "Our", "Your",
        "His", "Her", "Their", "This", "That", "These", "Those", "There", "Here", "What", "When", "Where", "Who", "Why",
        "How", "Which",
        "And", "But", "Or", "So", "If", "As", "At", "In", "On", "Of", "For", "To", "By", "With", "From", "Yes", "No",
        "Not", "Ok", "OK",
        "Okay", "Thanks", "Thank", "Please", "Sure", "Hi", "Hello", "Hey", "Also", "Just", "Can", "Could", "Would",
        "Should", "Do",
        "Does", "Did", "Is", "Are", "Was", "Were", "Be", "Have", "Has", "Had", "Let", "Let's", "Well", "Now", "Then",
        "Maybe", "Great",
        "Good", "Sorry", "Oh", "Wow", "Assistant", "User", "Some", "Any", "All", "One", "Two", "Many", "Most", "Each",
        "Every", "After",
        "Before", "Since", "Because", "While", "Although", "Though", "Once", "Today", "Yesterday", "Tomorrow", "Last",
        "Next", "First",
    };

    private readonly record struct Word(
        string Core, string Lower, bool SentenceStart, bool EndsClause, bool Backticked);

    /// <summary>
    /// Whitespace-separated words with surrounding punctuation trimmed off, flagged for sentence start and clause end.
    /// </summary>
    private static List<Word> Scan(string text)
    {
        var words = new List<Word>(text.Length / 5 + 4);
        // A text repeats a small vocabulary: each distinct raw word is analysed once and looked up as a span
        // afterwards.
        var cache = new Dictionary<string,
            (string Core, string Lower, bool EndsClause, bool EndsSentence, bool Backticked)>(
            256, StringComparer.Ordinal);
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

                e = (core, core.ToLowerInvariant(), endsPunct, raw[^1] is '.' or '!' or '?',
                    raw.Length > 2 && raw[0] == '`' && raw[^1] == '`');
                cache[raw] = e;
            }

            words.Add(new Word(e.Core, e.Lower, sentenceStart, e.EndsClause, e.Backticked));
            sentenceStart = e.EndsSentence;
        }

        return words;
    }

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

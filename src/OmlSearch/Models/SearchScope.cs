using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;
namespace OmlSearch.Models;

/// <summary>How a <see cref="MetadataFilter"/> compares a metadata value.</summary>
public enum MetadataOp
{
    /// <summary>Equal: numbers and dates by value when both sides parse, otherwise text, ignoring case.</summary>
    Eq = 0,
    Gt = 1,
    Ge = 2,
    Lt = 3,
    Le = 4,

    /// <summary>Inclusive range <c>from..to</c>; either end may be empty (open).</summary>
    Range = 5,
}

/// <summary>
/// A filter on one metadata key of <see cref="SearchDocument.Metadata"/> (or the built-in kind, tag, id), applied
/// before scoring. Build one with <see cref="TryParse"/> from text like <c>lang=ka</c>, <c>year&gt;=2020</c>,
/// <c>price=10..20</c>, <c>published=2024-01-01..2024-12-31</c>, <c>status!=draft</c>.
/// </summary>
public sealed record MetadataFilter(
    string Field,
    MetadataOp Op,
    string Value,
    string? Upper = null,
    bool Negated = false)
{
    /// <summary>
    /// Parses one filter. Never throws: on bad input returns false and sets <paramref name="error"/> to a message that
    /// says what to write instead.
    /// </summary>
    public static bool TryParse(string? spec, out MetadataFilter filter, out string error)
    {
        filter = null!;
        error = "";
        if (string.IsNullOrWhiteSpace(spec))
        {
            error = "Empty filter. Write key=value, key>=n, key<=n, key>n, key<n, key=from..to or key!=value.";
            return false;
        }

        spec = spec.Trim();
        var opAt = spec.AsSpan().IndexOfAny("=<>!");
        if (opAt <= 0)
        {
            error = $"Filter '{spec}' has no key or no operator. Write key=value, key>=n, key<=n, key>n, key<n, " +
                "key=from..to or key!=value.";
            return false;
        }

        var key = spec[..opAt].Trim().ToLowerInvariant();
        foreach (var c in key)
        {
            if (!(char.IsLetterOrDigit(c) || c is '_' or '.' or '-'))
            {
                error = $"Filter key '{key}' may only contain letters, digits, '_', '.' and '-'.";
                return false;
            }
        }

        MetadataOp op;
        var negated = false;
        int valueAt;
        var rest = spec.AsSpan(opAt);
        if (rest.StartsWith(">=")) { op = MetadataOp.Ge; valueAt = opAt + 2; }
        else if (rest.StartsWith("<=")) { op = MetadataOp.Le; valueAt = opAt + 2; }
        else if (rest.StartsWith("!=")) { op = MetadataOp.Eq; negated = true; valueAt = opAt + 2; }
        else if (rest.StartsWith("==")) { op = MetadataOp.Eq; valueAt = opAt + 2; }
        else if (rest[0] == '>') { op = MetadataOp.Gt; valueAt = opAt + 1; }
        else if (rest[0] == '<') { op = MetadataOp.Lt; valueAt = opAt + 1; }
        else if (rest[0] == '=') { op = MetadataOp.Eq; valueAt = opAt + 1; }
        else
        {
            error = $"Filter '{spec}' has an unknown operator. Use =, !=, >, >=, <, <= or key=from..to.";
            return false;
        }

        var value = spec[valueAt..].Trim();
        string? upper = null;
        if (op == MetadataOp.Eq && !negated)
        {
            var dots = value.IndexOf("..", StringComparison.Ordinal);
            if (dots >= 0)
            {
                op = MetadataOp.Range;
                upper = value[(dots + 2)..].Trim();
                value = value[..dots].Trim();
                if (value.Length == 0 && upper.Length == 0)
                {
                    error = $"Range filter '{spec}' needs at least one end: key=from..to, key=from.. or key=..to.";
                    return false;
                }
            }
        }

        if (op != MetadataOp.Range && value.Length == 0)
        {
            error = $"Filter '{spec}' has no value after the operator.";
            return false;
        }

        if (op is MetadataOp.Gt or MetadataOp.Ge or MetadataOp.Lt or MetadataOp.Le or MetadataOp.Range)
        {
            foreach (var end in new[] { value, upper ?? "" })
            {
                if (end.Length > 0 && !TryNumber(end, out _) && !TryDate(end, out _))
                {
                    error = $"Filter '{spec}': '{end}' is not a number or an ISO date (2024-12-31), which range " +
                        "filters need.";
                    return false;
                }
            }
        }

        filter = new MetadataFilter(key, op, value, upper, negated);
        return true;
    }

    /// <summary>Does <paramref name="doc"/> satisfy this filter? A missing key never matches (so <c>!=</c> keeps
    /// such documents).</summary>
    public bool Matches(SearchDocument doc)
    {
        string? v = Field switch
        {
            "kind" => doc.Kind,
            "id" => doc.Id,
            _ => LookupMetadata(doc),
        };

        if (Field == "tag")
        {
            var any = doc.Tags.Any(t => Compare(t));
            return Negated ? !any : any;
        }

        var match = v is not null && Compare(v);
        return Negated ? !match : match;
    }

    private string? LookupMetadata(SearchDocument doc)
    {
        if (doc.Metadata.TryGetValue(Field, out var direct))
        {
            return direct;
        }

        foreach (var (k, val) in doc.Metadata)
        {
            if (string.Equals(k, Field, StringComparison.OrdinalIgnoreCase))
            {
                return val;
            }
        }

        return null;
    }

    /// <summary>Compares one stored value to this filter (ignores <see cref="Negated"/>).</summary>
    public bool Compare(string stored)
    {
        if (Op == MetadataOp.Eq)
        {
            if (TryNumber(stored, out var a) && TryNumber(Value, out var b)) return a == b;
            if (TryDate(stored, out var da) && TryDate(Value, out var db)) return da == db;
            return string.Equals(stored, Value, StringComparison.OrdinalIgnoreCase);
        }

        var upper = Upper ?? "";
        if (TryNumber(stored, out var n))
        {
            double lo = 0, hi = 0;
            var okLo = Value.Length == 0 || TryNumber(Value, out lo);
            var okHi = upper.Length == 0 || TryNumber(upper, out hi);
            return okLo && okHi && Range(n, Value.Length == 0 ? null : lo, upper.Length == 0 ? null : hi);
        }

        if (TryDate(stored, out var t))
        {
            long lo = 0, hi = 0;
            var okLo = Value.Length == 0 || TryDate(Value, out lo);
            var okHi = upper.Length == 0 || TryDate(upper, out hi);
            return okLo && okHi && Range(t, Value.Length == 0 ? null : lo, upper.Length == 0 ? null : hi);
        }

        return false;
    }

    private bool Range(double x, double? lo, double? hi) => Op switch
    {
        MetadataOp.Gt => lo is { } l && x > l,
        MetadataOp.Ge => lo is { } l && x >= l,
        MetadataOp.Lt => lo is { } l && x < l,
        MetadataOp.Le => lo is { } l && x <= l,
        _ => (lo is not { } l || x >= l) && (hi is not { } h || x <= h),
    };

    private bool Range(long x, long? lo, long? hi) => Op switch
    {
        MetadataOp.Gt => lo is { } l && x > l,
        MetadataOp.Ge => lo is { } l && x >= l,
        MetadataOp.Lt => lo is { } l && x < l,
        MetadataOp.Le => lo is { } l && x <= l,
        _ => (lo is not { } l || x >= l) && (hi is not { } h || x <= h),
    };

    internal static bool TryNumber(string s, out double d)
    {
        d = 0;
        return s.Length > 0
               && (char.IsDigit(s[0]) || s[0] is '-' or '+' or '.')
               && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)
               && double.IsFinite(d);
    }

    /// <summary>
    /// ISO 8601 dates and date-times: <c>yyyy-M-d</c>, optionally followed by <c>T</c> or a space and
    /// <c>HH:mm[:ss]</c>, then <c>Z</c> or <c>+hh:mm</c> (no zone means UTC). Hand-written (no culture data) to keep
    /// the native binary small.
    /// </summary>
    internal static bool TryDate(string s, out long ticks)
    {
        ticks = 0;
        var t = s.AsSpan();
        if (t.Length < 8 || !char.IsAsciiDigit(t[0]))
        {
            return false;
        }

        var d1 = t.IndexOf('-');
        if (d1 != 4)
        {
            return false;
        }

        var rest = t[5..];
        var d2 = rest.IndexOf('-');
        if (d2 < 1 || d2 > 2)
        {
            return false;
        }

        if (!TryInt(t[..4], out var year) || !TryInt(rest[..d2], out var month))
        {
            return false;
        }

        rest = rest[(d2 + 1)..];
        var dayLen = 0;
        while (dayLen < rest.Length && dayLen < 2 && char.IsAsciiDigit(rest[dayLen]))
        {
            dayLen++;
        }

        if (dayLen == 0 || !TryInt(rest[..dayLen], out var day) || year < 1 || month is < 1 or > 12 || day < 1
            || day > DateTime.DaysInMonth(year, month))
        {
            return false;
        }

        rest = rest[dayLen..];
        int hour = 0, minute = 0, second = 0;
        long offsetMinutes = 0;
        if (rest.Length > 0)
        {
            if (rest[0] is not ('T' or ' ') || rest.Length < 6 || rest[3] != ':'
                || !TryInt(rest[1..3], out hour) || !TryInt(rest[4..6], out minute))
            {
                return false;
            }

            rest = rest[6..];
            if (rest.Length >= 3 && rest[0] == ':' && TryInt(rest[1..3], out second))
            {
                rest = rest[3..];
            }

            if (rest.Length == 1 && rest[0] == 'Z')
            {
                rest = default;
            }
            else if (rest.Length == 6 && rest[0] is '+' or '-' && rest[3] == ':'
                     && TryInt(rest[1..3], out var oh) && TryInt(rest[4..6], out var om))
            {
                offsetMinutes = (oh * 60 + om) * (rest[0] == '-' ? -1 : 1);
                rest = default;
            }

            if (rest.Length != 0 || hour > 23 || minute > 59 || second > 59)
            {
                return false;
            }
        }

        ticks = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc).Ticks
            - offsetMinutes * TimeSpan.TicksPerMinute;
        return true;
    }

    private static bool TryInt(ReadOnlySpan<char> s, out int value)
    {
        value = 0;
        if (s.Length == 0 || s.Length > 4)
        {
            return false;
        }

        foreach (var c in s)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }

            value = value * 10 + (c - '0');
        }

        return true;
    }
}

/// <summary>
/// Per-query scope beyond the query text: metadata filters (applied before scoring) and facets (counts per value over
/// the full match set).
/// </summary>
public sealed record SearchScope
{
    /// <summary>All filters must match.</summary>
    public IReadOnlyList<MetadataFilter> Filters { get; init; } = [];

    /// <summary>
    /// A boolean filter (<c>AND</c>, <c>OR</c>, <c>NOT</c>, <c>IN [..]</c>, <c>EXISTS(field)</c>; see <see
    /// cref="FilterExpression"/>)
    /// applied before scoring, in addition to <see cref="Filters"/>. When the index stores a metadata column index
    /// (<see cref="SearchOptions.IndexMetadata"/>) it is turned into a document bitset first; otherwise each candidate
    /// document is tested. The hits are the same either way. Null (default): none.
    /// </summary>
    public FilterExpression? Where { get; init; }

    /// <summary>Fields to count: a metadata key, or the built-ins <c>kind</c> and <c>tag</c>.</summary>
    public IReadOnlyList<string> Facets { get; init; } = [];

    /// <summary>At most this many values are returned per facet (the most frequent first); the rest are counted in
    /// DistinctValues.</summary>
    public int MaxFacetValues { get; init; } = 20;

    /// <summary>
    /// Optional filter on the document id alone, applied before scoring like <see cref="Filters"/>. Only the id is
    /// read (the stored document is not decoded), so it is much cheaper than a document callback that only looks at
    /// <see cref="SearchDocument.Id"/>, and gives the same hits. Null (default): no id filter.
    /// </summary>
    public Func<string, bool>? IdFilter { get; init; }

    /// <summary>
    /// Optional promise about <see cref="IdFilter"/>: searches whose scopes carry equal keys
    /// (<see cref="object.Equals(object)"/>) have filters that accept exactly the same ids. The engine then
    /// remembers, per segment, the answer for each document it has asked about and reuses it in later searches with
    /// an equal key, so a repeated search reads one bit instead of decoding the id and calling the filter. Use a new
    /// key whenever the accepted set may change (for example a counter bumped on every write). Results are the same
    /// as without a key. Null (default): the filter is called every time.
    /// </summary>
    public object? IdFilterKey { get; init; }

    /// <summary>
    /// Pagination: skip this many hits of the final ranked list (after sorting and grouping), then return the next
    /// <c>top</c>. Default 0. Negative values are rejected with <see cref="ArgumentOutOfRangeException"/>. The engine
    /// ranks <c>Offset + top</c> hits to do this, so very deep pages cost more.
    /// </summary>
    public int Offset { get; init; }

    /// <summary>
    /// Keep at most <see cref="GroupLimit"/> hits per value of this field (a metadata key, or <c>kind</c>, <c>id</c>,
    /// <c>title</c>, <c>parent</c>), best-ranked first: RAG chunk de-duplication such as <c>GroupBy = "source"</c>. A
    /// document without a value is never merged with another. Null (default): no grouping.
    /// </summary>
    public string? GroupBy { get; init; }

    /// <summary>Hits kept per <see cref="GroupBy"/> value. Default 1; must be at least 1.</summary>
    public int GroupLimit { get; init; } = 1;

    /// <summary>
    /// Order the matches by these keys instead of by relevance alone (see <see cref="SortField"/>); relevance then
    /// document
    /// id break ties. Sorting needs every match, so the engine scores all of them: use it with filters or a selective
    /// query. Empty (default): relevance order.
    /// </summary>
    public IReadOnlyList<SortField> SortBy { get; init; } = [];

    /// <summary>
    /// Makes pages of a hybrid (BM25 + vectors) search consistent: hybrid fusion normalizes scores over a candidate
    /// pool whose
    /// size follows the number of hits asked for, so ranks 1-10 of a top-10 search can differ at the margin from ranks
    /// 1-10 of a top-20
    /// search, and page 2 (Offset 10) would not continue page 1. With this on, every page is cut from the ranking of
    /// one
    /// fixed pool: the smallest power of two that is at least 64 and at least <c>Offset + top</c> (so pages within the
    /// first 64 ranks, then within the
    /// first 128, and so on, all slice one ranking). Opt-in (default false) because it ranks page 1 with a wider pool
    /// than a plain
    /// <c>Search(query, top)</c> does. Lexical-only searches do not drift and are unaffected in results.
    /// </summary>
    public bool StablePaging { get; init; }

    /// <summary>True when the result list needs the post-processing of <see cref="Offset"/>, <see cref="GroupBy"/>,
    /// <see cref="SortBy"/> or <see cref="StablePaging"/>.</summary>
    internal bool NeedsPostProcessing => Offset != 0 || GroupBy is not null || SortBy.Count > 0 || StablePaging;
}

/// <summary>One facet value and the number of matching documents that have it.</summary>
public sealed record FacetValue(string Value, int Count);

/// <summary>Counts for one facet field over the full match set, most frequent value first (ties: value
/// order).</summary>
/// <param name="Field">The field.</param>
/// <param name="Values">The top values, at most <see cref="SearchScope.MaxFacetValues"/>.</param>
/// <param name="DistinctValues">How many different values exist in the match set (may exceed
/// <c>Values.Count</c>).</param>
/// <param name="DocsWithoutValue">Matching documents that have no value for the field.</param>
public sealed record FacetResult(
    string Field,
    IReadOnlyList<FacetValue> Values,
    int DistinctValues,
    int DocsWithoutValue);

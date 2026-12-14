using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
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

/// <summary>
/// A boolean filter over document metadata (and the built-ins kind, id, tag): <c>AND</c>, <c>OR</c>, <c>NOT</c>,
/// parentheses, <c>field IN [a, b, c]</c> and <c>EXISTS(field)</c>, with the same comparisons as <see
/// cref="MetadataFilter"/>
/// (<c>= != &gt; &gt;= &lt; &lt;= a..b</c>; numbers and ISO dates compare by value). Build one with <see
/// cref="TryParse"/> or from
/// the nodes below, and give it to <see cref="SearchScope.Where"/>. <c>NOT</c> binds tighter than <c>AND</c>, which
/// binds
/// tighter than <c>OR</c>. A missing value never satisfies a comparison (so <c>NOT lang=ka</c> keeps documents without
/// lang).
/// Example: <c>year&gt;=2020 AND (lang IN [en, ka] OR NOT status=draft) AND EXISTS(source)</c>.
/// </summary>
public abstract class FilterExpression
{
    /// <summary>Does <paramref name="doc"/> satisfy the expression?</summary>
    public abstract bool Matches(SearchDocument doc);

    /// <summary>A canonical text form (parses back to an equal expression); also the cache key an index uses for the
    /// filter's result.</summary>
    public abstract override string ToString();

    internal abstract void CollectFields(ISet<string> fields);

    /// <summary>The fields (lower-case) the expression reads.</summary>
    internal IReadOnlyCollection<string> Fields()
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        CollectFields(set);
        return set;
    }

    /// <summary>Longest filter text <see cref="TryParse"/> accepts.</summary>
    public const int MaxTextLength = 8192;

    /// <summary>Deepest nesting (parentheses and NOT) <see cref="TryParse"/> accepts.</summary>
    public const int MaxDepth = 64;

    /// <summary>
    /// Parses a filter expression. Never throws: on bad input returns false and sets <paramref name="error"/> to a
    /// message
    /// that says what to write instead.
    /// </summary>
    public static bool TryParse(string? text, out FilterExpression expression, out string error)
    {
        expression = null!;
        error = "";
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Empty filter expression. Write for example: year>=2020 AND (lang IN [en, ka] OR NOT " +
                "status=draft) AND EXISTS(source).";
            return false;
        }

        if (text.Length > MaxTextLength)
        {
            error = $"The filter expression has {text.Length} characters; the limit is {MaxTextLength}.";
            return false;
        }

        var parser = new Parser(Tokenize(text, out var tokError));
        if (tokError is not null)
        {
            error = tokError;
            return false;
        }

        var result = parser.ParseAll(out var parseError);
        if (result is null)
        {
            error = parseError!;
            return false;
        }

        expression = result;
        return true;
    }

    /// <summary>Both expressions must match.</summary>
    public static FilterExpression All(params FilterExpression[] parts) => parts.Length == 1 ? parts[0]
        : new AndExpression(parts);

    /// <summary>At least one expression must match.</summary>
    public static FilterExpression Any(params FilterExpression[] parts) => parts.Length == 1 ? parts[0]
        : new OrExpression(parts);

    // ---- tokens -----------------------------------------------------------------------------------------------

    private enum Tok { Word, Quoted, Open, Close, LBracket, RBracket, Comma, Op, End }

    private readonly record struct Token(Tok Kind, string Text, int At);

    private static List<Token> Tokenize(string s, out string? error)
    {
        error = null;
        var list = new List<Token>();
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            switch (c)
            {
                case '(': list.Add(new Token(Tok.Open, "(", i++)); continue;
                case ')': list.Add(new Token(Tok.Close, ")", i++)); continue;
                case '[': list.Add(new Token(Tok.LBracket, "[", i++)); continue;
                case ']': list.Add(new Token(Tok.RBracket, "]", i++)); continue;
                case ',': list.Add(new Token(Tok.Comma, ",", i++)); continue;
                case '"':
                {
                    var close = s.IndexOf('"', i + 1);
                    if (close < 0)
                    {
                        error = $"Unclosed quote at position {i + 1}.";
                        return list;
                    }

                    list.Add(new Token(Tok.Quoted, s[(i + 1)..close], i));
                    i = close + 1;
                    continue;
                }
            }

            if (c is '=' or '<' or '>' or '!')
            {
                var start = i;
                while (i < s.Length && s[i] is '=' or '<' or '>' or '!') i++;
                list.Add(new Token(Tok.Op, s[start..i], start));
                continue;
            }

            var w = i;
            while (i < s.Length && !char.IsWhiteSpace(s[i])
                && s[i] is not ('(' or ')' or '[' or ']' or ',' or '"' or '=' or '<' or '>' or '!')) i++;
            list.Add(new Token(Tok.Word, s[w..i], w));
        }

        list.Add(new Token(Tok.End, "", s.Length));
        return list;
    }

    private sealed class Parser(List<Token> tokens)
    {
        private int _p;
        private int _depth;

        private Token Cur => tokens[_p];

        private static bool IsKeyword(Token t, string kw) => t.Kind == Tok.Word
            && t.Text.Equals(kw, StringComparison.OrdinalIgnoreCase);

        public FilterExpression? ParseAll(out string? error)
        {
            error = null;
            try
            {
                var e = ParseOr();
                if (Cur.Kind != Tok.End)
                {
                    throw new FormatException(
                        $"Unexpected '{Cur.Text}' at position {Cur.At + 1}; expected AND, OR or the end of the " +
                            "filter.");
                }

                return e;
            }
            catch (FormatException ex)
            {
                error = ex.Message;
                return null;
            }
        }

        private FilterExpression ParseOr()
        {
            var parts = new List<FilterExpression> { ParseAnd() };
            while (IsKeyword(Cur, "OR"))
            {
                _p++;
                parts.Add(ParseAnd());
            }

            return parts.Count == 1 ? parts[0] : new OrExpression(parts.ToArray());
        }

        private FilterExpression ParseAnd()
        {
            var parts = new List<FilterExpression> { ParseUnary() };
            while (IsKeyword(Cur, "AND"))
            {
                _p++;
                parts.Add(ParseUnary());
            }

            return parts.Count == 1 ? parts[0] : new AndExpression(parts.ToArray());
        }

        private FilterExpression ParseUnary()
        {
            if (++_depth > MaxDepth)
            {
                throw new FormatException($"The filter is nested deeper than {MaxDepth} levels.");
            }

            try
            {
                if (IsKeyword(Cur, "NOT"))
                {
                    _p++;
                    return new NotExpression(ParseUnary());
                }

                if (Cur.Kind == Tok.Open)
                {
                    _p++;
                    var inner = ParseOr();
                    if (Cur.Kind != Tok.Close)
                    {
                        throw new FormatException($"Missing ')' before position {Cur.At + 1}.");
                    }

                    _p++;
                    return inner;
                }

                if (IsKeyword(Cur, "EXISTS"))
                {
                    _p++;
                    if (Cur.Kind != Tok.Open) throw new FormatException(
                        $"EXISTS needs a field in parentheses: EXISTS(field) (position {Cur.At + 1}).");
                    _p++;
                    var f = Field();
                    if (Cur.Kind != Tok.Close) throw new FormatException(
                        $"Missing ')' after EXISTS({f}) at position {Cur.At + 1}.");
                    _p++;
                    return new ExistsExpression(f);
                }

                return ParseLeaf();
            }
            finally
            {
                _depth--;
            }
        }

        private string Field()
        {
            var t = Cur;
            if (t.Kind != Tok.Word)
            {
                throw new FormatException(t.Kind == Tok.End
                    ? "The filter ends where a field name was expected."
                    : $"Expected a field name at position {t.At + 1}, found '{t.Text}'.");
            }

            _p++;
            var name = t.Text.ToLowerInvariant();
            foreach (var c in name)
            {
                if (!(char.IsLetterOrDigit(c) || c is '_' or '.' or '-'))
                {
                    throw new FormatException($"Field '{name}' may only contain letters, digits, '_', '.' and '-'.");
                }
            }

            return name;
        }

        private string Value()
        {
            var t = Cur;
            if (t.Kind is Tok.Word or Tok.Quoted)
            {
                _p++;
                return t.Text;
            }

            throw new FormatException(t.Kind == Tok.End
                ? "The filter ends where a value was expected."
                : $"Expected a value at position {t.At + 1}, found '{t.Text}'.");
        }

        private FilterExpression ParseLeaf()
        {
            var field = Field();
            if (IsKeyword(Cur, "IN"))
            {
                _p++;
                if (Cur.Kind != Tok.LBracket) throw new FormatException(
                    $"IN needs a list in brackets: {field} IN [a, b] (position {Cur.At + 1}).");
                _p++;
                var values = new List<string>();
                while (true)
                {
                    values.Add(Value());
                    if (Cur.Kind == Tok.Comma) { _p++; continue; }
                    if (Cur.Kind == Tok.RBracket) { _p++; break; }
                    throw new FormatException(
                        $"Expected ',' or ']' at position {Cur.At + 1} in the IN list of {field}.");
                }

                var leaves = new List<MetadataFilter>(values.Count);
                foreach (var v in values)
                {
                    if (!MetadataFilter.TryParse(field + "=" + v.Replace("..", ".\u200b."), out var mf, out var err))
                    {
                        throw new FormatException(err);
                    }

                    leaves.Add(mf with { Value = v });
                }

                return new InExpression(field, leaves);
            }

            if (Cur.Kind != Tok.Op)
            {
                throw new FormatException(
                    $"Expected a comparison (=, !=, >, >=, <, <=), IN or an operator after '{field}' at position " +
                        $"{Cur.At + 1}.");
            }

            var op = Cur.Text;
            _p++;
            var value = Value();
            var quoted = tokens[_p - 1].Kind == Tok.Quoted;
            // A quoted value is taken literally (no range, no operator characters re-read).
            var spec = quoted ? field + op + value.Replace("..", ".\u200b.") : field + op + value;
            if (!MetadataFilter.TryParse(spec, out var leaf, out var error))
            {
                throw new FormatException(error);
            }

            if (quoted)
            {
                leaf = leaf with { Value = value };
            }

            return new LeafExpression(leaf);
        }
    }

    // ---- nodes ------------------------------------------------------------------------------------------------

    /// <summary>One comparison, with the semantics of <see cref="MetadataFilter.Matches"/>.</summary>
    public sealed class LeafExpression(MetadataFilter filter) : FilterExpression
    {
        public MetadataFilter Filter { get; } = filter ?? throw new ArgumentNullException(nameof(filter));

        public override bool Matches(SearchDocument doc) => Filter.Matches(doc);

        internal override void CollectFields(ISet<string> fields) => fields.Add(Filter.Field.ToLowerInvariant());

        public override string ToString() => Render(Filter);

        internal static string Render(MetadataFilter f)
        {
            var op = f.Op switch
            {
                MetadataOp.Gt => ">",
                MetadataOp.Ge => ">=",
                MetadataOp.Lt => "<",
                MetadataOp.Le => "<=",
                _ => f.Negated ? "!=" : "=",
            };
            var value = f.Op == MetadataOp.Range ? Quote(f.Value) + ".." + Quote(f.Upper ?? "") : Quote(f.Value);
            return f.Field + op + value;
        }

        internal static string Quote(string v)
        {
            if (v.Length == 0) return "";
            foreach (var c in v)
            {
                if (char.IsWhiteSpace(c) || c is '(' or ')' or '[' or ']' or ',' or '"' or '=' or '<' or '>' or '!')
                {
                    return "\"" + v + "\"";
                }
            }

            return v;
        }
    }

    /// <summary><c>field IN [a, b, c]</c>: equal to any listed value.</summary>
    public sealed class InExpression : FilterExpression
    {
        public InExpression(string field, IReadOnlyList<MetadataFilter> equalTo)
        {
            Field = (field ?? throw new ArgumentNullException(nameof(field))).ToLowerInvariant();
            Values = equalTo ?? throw new ArgumentNullException(nameof(equalTo));
        }

        public string Field { get; }

        /// <summary>One equality filter per listed value.</summary>
        public IReadOnlyList<MetadataFilter> Values { get; }

        public override bool Matches(SearchDocument doc)
        {
            foreach (var v in Values)
            {
                if (v.Matches(doc)) return true;
            }

            return false;
        }

        internal override void CollectFields(ISet<string> fields) => fields.Add(Field);

        public override string ToString() =>
            Field + " IN [" + string.Join(", ", Values.Select(static v => LeafExpression.Quote(v.Value))) + "]";
    }

    /// <summary><c>EXISTS(field)</c>: the document has a value for the field.</summary>
    public sealed class ExistsExpression : FilterExpression
    {
        public ExistsExpression(string field) => Field = (field ?? throw new ArgumentNullException(nameof(field)))
            .ToLowerInvariant();

        public string Field { get; }

        public override bool Matches(SearchDocument doc)
        {
            switch (Field)
            {
                case "kind": return doc.Kind is { Length: > 0 };
                case "id": return doc.Id.Length > 0;
                case "tag": return doc.Tags.Length > 0;
            }

            if (doc.Metadata.ContainsKey(Field)) return true;
            foreach (var k in doc.Metadata.Keys)
            {
                if (string.Equals(k, Field, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        internal override void CollectFields(ISet<string> fields) => fields.Add(Field);

        public override string ToString() => "EXISTS(" + Field + ")";
    }

    /// <summary>All parts must match.</summary>
    public sealed class AndExpression(IReadOnlyList<FilterExpression> parts) : FilterExpression
    {
        public IReadOnlyList<FilterExpression> Parts { get; } = parts ?? throw new ArgumentNullException(nameof(parts));

        public override bool Matches(SearchDocument doc)
        {
            foreach (var p in Parts)
            {
                if (!p.Matches(doc)) return false;
            }

            return true;
        }

        internal override void CollectFields(ISet<string> fields)
        {
            foreach (var p in Parts) p.CollectFields(fields);
        }

        public override string ToString() =>
            string.Join(" AND ", Parts.Select(static p => p is OrExpression ? "(" + p + ")" : p.ToString()));
    }

    /// <summary>At least one part must match.</summary>
    public sealed class OrExpression(IReadOnlyList<FilterExpression> parts) : FilterExpression
    {
        public IReadOnlyList<FilterExpression> Parts { get; } = parts ?? throw new ArgumentNullException(nameof(parts));

        public override bool Matches(SearchDocument doc)
        {
            foreach (var p in Parts)
            {
                if (p.Matches(doc)) return true;
            }

            return false;
        }

        internal override void CollectFields(ISet<string> fields)
        {
            foreach (var p in Parts) p.CollectFields(fields);
        }

        public override string ToString() => string.Join(" OR ", Parts.Select(static p => p.ToString()));
    }

    /// <summary>The inner expression must not match.</summary>
    public sealed class NotExpression(FilterExpression inner) : FilterExpression
    {
        public FilterExpression Inner { get; } = inner ?? throw new ArgumentNullException(nameof(inner));

        public override bool Matches(SearchDocument doc) => !Inner.Matches(doc);

        internal override void CollectFields(ISet<string> fields) => Inner.CollectFields(fields);

        public override string ToString() =>
            "NOT " + (Inner is AndExpression or OrExpression ? "(" + Inner + ")" : Inner.ToString());
    }
}

using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OmlMemory.Contradiction;
using OmlMemory.Extraction;
using OmlMemory.Models;
using OmlMemory.Storage;
using OmlSearch.Index;
using OmlSearch.Models;
using OmlSearch.Semantic;
using OmlSearch.Text;
namespace OmlMemory.Engine;

public sealed partial class OmlMemoryEngine
{
    /// <summary>Best candidates the subject check reads.</summary>
    internal const int SubjectCheckHits = 10;

    /// <summary>Best candidates the answer-type boost reads.</summary>
    internal const int AnswerTypeHits = 20;

    private bool SubjectCheckActive => _options.SubjectCheck
        ?? (_liveBySeq.Count > 0 && (long)_episodeLiveCount * 2 > _liveBySeq.Count);

    /// <summary>
    /// How the best chat turns of a recall relate to the one speaker the question names. <see cref="Mismatch"/>: the
    /// top
    /// turn is another speaker's, and that speaker's best turn covers more of the question's content words than the
    /// named speaker's best turn, so the store most likely holds the event under someone else's name.
    /// </summary>
    internal readonly record struct SubjectMatch(bool OneNamed, double CovSame, double CovOther, bool TopIsOther)
    {
        public bool Mismatch => OneNamed && TopIsOther && CovOther > CovSame;
    }

    /// <summary>
    /// <paramref name="ranked"/>: the best candidates in order. <paramref name="pool"/>: the records whose "Name:"
    /// prefixes
    /// tell which speakers the store has (at least two are needed). Questions that name no speaker, or both, get the
    /// empty match.
    /// </summary>
    internal static SubjectMatch MatchSubject(
        string query, IReadOnlyList<MemoryRecord> ranked, IEnumerable<MemoryRecord> pool, AnalyzerMode mode)
    {
        if (ranked.Count == 0) return default;
        var speakers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in pool)
        {
            if (ChatSpeaker(r.Text) is { } sp) speakers.Add(sp);
        }

        if (speakers.Count < 2) return default;
        string? named = null;
        foreach (var n in QueryNames(query))
        {
            if (!speakers.Contains(n)) continue;
            if (named is not null) return default;
            named = n;
        }

        if (named is null) return default;
        var content = ContentTerms(query, mode);
        foreach (var t in TextAnalyzer.Terms(named, true, mode)) content.Remove(t);
        if (content.Count == 0) return default;

        double covSame = 0, covOther = 0;
        var topIsOther = false;
        for (var i = 0; i < Math.Min(ranked.Count, SubjectCheckHits); i++)
        {
            var text = ranked[i].Text;
            var sp = ChatSpeaker(text);
            var body = sp is null ? text : text[(text.IndexOf(':') + 1)..];
            var bodyTerms = ContentTerms(body, mode);
            var cov = content.Count(bodyTerms.Contains) / (double)content.Count;
            var same = string.Equals(sp, named, StringComparison.Ordinal);
            if (i == 0) topIsOther = sp is not null && !same;
            if (same) covSame = Math.Max(covSame, cov);
            else covOther = Math.Max(covOther, cov);
        }

        return new SubjectMatch(true, covSame, covOther, topIsOther);
    }

    private static HashSet<string> ContentTerms(string text, AnalyzerMode mode)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in TextAnalyzer.Terms(text, true, mode))
        {
            if (!TextAnalyzer.IsStopWord(t)) set.Add(t);
        }

        return set;
    }

    private bool SubjectMismatch(string query, IReadOnlyList<MemoryRecord> ranked, IEnumerable<MemoryRecord> pool) =>
        SubjectCheckActive && MatchSubject(query, ranked, pool, Mode).Mismatch;

    private static readonly Regex NameSeekingQuestion = new(
        @"^\s*(who|where|which|what\s+(\w+\s+){0,2}?(books?|authors?|movies?|films?|shows?|songs?|bands?|artists?|games?|cities|city|countries|country|places?|names?|states?|brands?|teams?|series|novels?|restaurants?|parks?|languages?|instruments?|pets?|breeds?|events?|companies|company|schools?))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// <see cref="MemoryOptions.AnswerTypeBoost"/>: a question that asks for a name (who, where, which, "what books
    /// ...")
    /// lifts the best candidates whose text names something the question does not: a capitalised span, a quoted title
    /// or
    /// another entity (<see cref="TextExtractor.Entities"/>), other than a speaker or a name already in the question.
    /// </summary>
    private void ApplyAnswerType(List<(MemoryRecord Record, double Score, string Snippet)> scored, string query)
    {
        var boost = _options.AnswerTypeBoost;
        if (boost <= 0 || scored.Count == 0 || !NameSeekingQuestion.IsMatch(query)) return;
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in scored)
        {
            if (ChatSpeaker(s.Record.Text) is { } sp) known.Add(sp);
        }

        foreach (var e in TextExtractor.Entities(query)) known.Add(e);
        var order = new int[scored.Count];
        for (var i = 0; i < order.Length; i++) order[i] = i;
        Array.Sort(order, (a, b) => scored[b].Score.CompareTo(scored[a].Score));
        for (var k = 0; k < Math.Min(AnswerTypeHits, order.Length); k++)
        {
            var i = order[k];
            var text = scored[i].Record.Text;
            var body = ChatSpeaker(text) is null ? text : text[(text.IndexOf(':') + 1)..];
            foreach (var e in TextExtractor.Entities(body))
            {
                if (known.Contains(e)) continue;
                scored[i] = (scored[i].Record, scored[i].Score * (1 + boost), scored[i].Snippet);
                break;
            }
        }
    }
}

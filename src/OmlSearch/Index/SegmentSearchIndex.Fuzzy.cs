using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;
namespace OmlSearch.Index;

public sealed partial class SegmentSearchIndex
{
    /// <summary>
    /// For every token of the query that no source of the store has (global document count 0) and that may be typo
    /// corrected, adds this segment's candidate corrections to <paramref name="dest"/> (raw token to term to edit
    /// distance). The store picks the best three over all segments, so a split store corrects as one segment would.
    /// </summary>
    internal void GatherTypoCandidates(
        string query, GlobalSearchStats stats, Dictionary<string, Dictionary<string, int>> dest, Dictionary<string,
        string>? termOf = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_options.Typos || string.IsNullOrWhiteSpace(query)) return;
        var span = _buffer.Span;
        var parsed = QueryMemo.Parse(query, _options.ParseOperators);
        foreach (var (raw, term) in QueryMemo.Tokens(parsed.PositiveText, _options.Normalize, Mode)
                     .DistinctBy(static t => t.Term)
                     .Take(64))
        {
            if (stats.GlobalDf.GetValueOrDefault(term) > 0 || raw.Length < 4 || raw.Length > 24 ||
                !raw.All(char.IsLetter) || _domain.SynonymsOf(term).Length != 0)
            {
                continue;
            }

            var all = new Dictionary<string, int>(StringComparer.Ordinal);
            _ = SymSpellCorrections(span, raw, all).ToList();
            if (all.Count == 0) continue;
            lock (dest)
            {
                if (!dest.TryGetValue(raw, out var merged))
                    dest[raw] = merged = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var (t, d) in all) merged[t] = d;
                if (termOf is not null) termOf[raw] = term;
            }
        }
    }

    internal void CollectQueryTerms(string query, HashSet<string> dest)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(query)) return;
        var span = _buffer.Span;
        var parsed = QueryMemo.Parse(query, _options.ParseOperators);
        // No local typo corrections here: a word another source has needs none, and for a word no source has the store
        // picks corrections over all sources (GatherTypoCandidates) and sets their counts itself. Their counts were
        // never
        // read from this set, so leaving them out changes no result, and a typo table built on first use is not built
        // for
        // a word that only this source lacks.
        var (own, weights, _, conceptAdditions) = ExpandQuery(span, parsed, globalStats: null, localTypos: false);
        foreach (var (term, matches) in own)
        {
            dest.Add(term);
            foreach (var m in matches) dest.Add(m);
            if (_options.Synonyms)
            {
                foreach (var s in _domain.SynonymsOf(term)) dest.Add(s);
            }
        }

        foreach (var w in weights.Keys)
        {
            dest.Add(w);
            if (_options.Synonyms)
            {
                foreach (var s in _domain.SynonymsOf(w)) dest.Add(s);
            }
        }

        foreach (var c in conceptAdditions) dest.Add(c);
    }

    private (
        List<(string Term, string[] Matches)> Own,
        Dictionary<string, double> Weights,
        List<string> PositivePrimaryTerms,
        List<string> ConceptAdditions) ExpandQuery(
        ReadOnlySpan<byte> span,
        ParsedQuery parsed,
        GlobalSearchStats? globalStats,
        bool localTypos = true)
    {
        var weights = new Dictionary<string, double>(StringComparer.Ordinal);
        var own = new List<(string Term, string[] Matches)>();
        var positivePrimary = new List<string>();
        var conceptAdditions = new List<string>();

        void AddWeight(string t, double w)
        {
            if (w > weights.GetValueOrDefault(t))
            {
                weights[t] = w;
            }
        }

        foreach (var (raw, term) in QueryMemo.Tokens(parsed.PositiveText, _options.Normalize, Mode)
                     .DistinctBy(static t => t.Term)
                     .Take(64))
        {
            var termExists = LookupTermId(span, term) >= 0 ||
                             (globalStats is not null && globalStats.GlobalDf.GetValueOrDefault(term) > 0);
            var typo = _options.Typos
                       && localTypos
                       && !termExists
                       && raw.Length >= 4
                       && raw.Length <= 24
                       && raw.All(char.IsLetter)
                       && _domain.SynonymsOf(term).Length == 0;

            string[] matches = typo
                ? [
                    term,
                    .. (globalStats?.TypoPicks is { } picks && picks.TryGetValue(raw, out var global)
                        ? global
                        : SymSpellCorrections(span, raw))
                ]
                : [term];
            own.Add((term, matches));
            positivePrimary.Add(term);

            AddWeight(term, 1.0);
            for (var i = 1; i < matches.Length; i++)
            {
                AddWeight(matches[i], _options.TypoWeight);
            }
        }

        foreach (var prefix in parsed.PrefixTerms)
        {
            var lowerPrefix = prefix.ToLowerInvariant();
            foreach (var (term, _) in ExpandVocabPrefix(span, lowerPrefix, 24))
            {
                AddWeight(term, 0.9);
            }
        }

        // Search-as-you-type: the last word also matches the words that start with it (PrefixLastToken).
        if (LastPrefixToken(parsed) is { } typing)
        {
            var starts = ExpandVocabPrefix(span, typing, 24);
            foreach (var (term, _) in starts)
            {
                AddWeight(term, 0.9);
            }

            if (starts.Count == 0 && _options.Typos && typing.Length >= 3)
            {
                // Nothing starts with it: one wrong or extra letter, so try the prefix minus each letter (best-known
                // words first).
                var near = new Dictionary<string, int>(StringComparer.Ordinal);
                for (var i = 0; i < typing.Length; i++)
                {
                    var variant = typing.Remove(i, 1);
                    if (variant.Length < 2)
                    {
                        continue;
                    }

                    foreach (var (term, df) in ExpandVocabPrefix(span, variant, 24))
                    {
                        near[term] = Math.Max(near.GetValueOrDefault(term), df);
                    }
                }

                foreach (var term in near.OrderByDescending(static kv => kv.Value)
                    .ThenBy(static kv => kv.Key, StringComparer.Ordinal).Take(24).Select(static kv => kv.Key))
                {
                    AddWeight(term, _options.TypoWeight);
                }
            }
        }

        if (_options.Synonyms)
        {
            foreach (var (t, w) in weights.ToList())
            {
                bool needSyn;
                if (globalStats is not null)
                {
                    var gdf = globalStats.GlobalDf.GetValueOrDefault(t);
                    var gidf = gdf <= 0
                        ? _options.SynonymMinIdf
                        : Math.Log(1.0 + Math.Max(0.0, globalStats.TotalDocs - gdf + 0.5) / (gdf + 0.5));
                    needSyn = gdf <= 0 || gidf >= _options.SynonymMinIdf;
                }
                else
                {
                    var tid = LookupTermId(span, t);
                    needSyn = tid < 0 || ComputeIdf(span, tid) >= _options.SynonymMinIdf;
                }

                if (needSyn)
                {
                    foreach (var s in _domain.SynonymsOf(t))
                    {
                        AddWeight(s, w * _options.SynonymWeight);
                    }
                }
            }
        }

        if (_options.ConceptWeight > 0 && _domain.Concepts.Count > 0)
        {
            var have = own.Select(static o => o.Term).ToHashSet(StringComparer.Ordinal);
            foreach (var (when, add) in _domain.Concepts)
            {
                if (when.Length >= _options.ConceptMinWords && when.All(have.Contains))
                {
                    foreach (var t in add)
                    {
                        AddWeight(t, _options.ConceptWeight);
                        if (!conceptAdditions.Contains(t, StringComparer.Ordinal))
                        {
                            conceptAdditions.Add(t);
                        }
                    }
                }
            }
        }

        return (own, weights, positivePrimary, conceptAdditions);
    }

    private List<(string Term, int Df)> ExpandVocabPrefix(ReadOnlySpan<byte> span, string lowerPrefix, int limit)
    {
        if (_header.VocabCount == 0) return [];

        // A long prefix (more than 85 chars can need over 256 bytes) is encoded into a heap buffer: the stack buffer
        // used to be capped at 256 bytes, too small for it.
        var maxBytes = Encoding.UTF8.GetMaxByteCount(lowerPrefix.Length);
        Span<byte> prefixUtf8 = maxBytes <= 256 ? stackalloc byte[256] : new byte[maxBytes];
        var pLen = Encoding.UTF8.GetBytes(lowerPrefix, prefixUtf8);
        var pSlice = prefixUtf8[..pLen];

        int lo = 0, hi = _header.VocabCount - 1, start = _header.VocabCount;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var w = GetVocabUtf8(span, mid, out _, out _);
            if (w.SequenceCompareTo(pSlice) >= 0)
            {
                start = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        var terms = new Dictionary<int, int>();
        for (var i = start; i < _header.VocabCount; i++)
        {
            var w = GetVocabUtf8(span, i, out var tid, out _);
            if (!w.StartsWith(pSlice)) break;
            if (tid >= 0)
            {
                var df = ReadTermMeta(span, tid).Df;
                terms.TryAdd(tid, df);
            }

            if (terms.Count >= limit * 2) break;
        }

        var orderedTerms = terms
            .OrderByDescending(static p => p.Value)
            .ThenBy(static p => p.Key)
            .Take(limit);
        var result = new List<(string Term, int Df)>(limit);
        foreach (var p in orderedTerms)
        {
            result.Add((GetTermString(span, p.Key), p.Value));
        }

        return result;
    }
}

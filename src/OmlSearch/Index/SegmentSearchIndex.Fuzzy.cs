using System.Buffers.Binary;
using System.Text;
using OmlSearch.Query;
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
        string query, GlobalSearchStats stats, Dictionary<string, Dictionary<string, int>> dest)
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
            }
        }
    }

    internal void CollectQueryTerms(string query, HashSet<string> dest)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(query)) return;
        var span = _buffer.Span;
        var parsed = QueryMemo.Parse(query, _options.ParseOperators);
        var (own, weights, _, conceptAdditions) = ExpandQuery(span, parsed, globalStats: null);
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
        GlobalSearchStats? globalStats)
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

    /// <param name="all">When given, receives every candidate within edit distance (term, distance) before the best
    /// three are picked.</param>
    private IEnumerable<string> SymSpellCorrections(
        ReadOnlySpan<byte> span, string raw, Dictionary<string, int>? all = null)
    {
        if (_header.VocabCount == 0)
        {
            return [];
        }

        SymTable? lazy = null;
        if (_header.SymBucketCount == 0)
        {
            // Written without a table (BuildSymSpellTable false): typo tolerance is off unless the host asked for the
            // table to be built in memory on first use.
            if (!_header.NoSymTable || !_options.LazySymSpell)
            {
                return [];
            }

            lazy = GetLazySymTable(span);
            if (lazy.BucketCount == 0)
            {
                return [];
            }
        }

        // The delete-neighborhood probe is O(len^2); the SymSpell vocab only stores words up to
        // 22 chars, so longer tokens can never match within edit distance two and must be skipped.
        if (raw.Length > 24)
        {
            return [];
        }

        var max = raw.Length >= 8 ? 2 : 1;
        var seenVocab = new HashSet<int>();

        var rawSpan = raw.AsSpan();
        ProbeSymHash(span, Varint.Fnv1a64(rawSpan), seenVocab, rawSpan, -1, -1, lazy);
        for (var i = 0; i < rawSpan.Length; i++)
        {
            ProbeSymHash(span, Varint.Fnv1a64WithSkip(rawSpan, i), seenVocab, rawSpan, i, -1, lazy);
            if (max >= 2)
            {
                for (var j = i + 1; j < rawSpan.Length; j++)
                {
                    ProbeSymHash(span, Varint.Fnv1a64WithSkip(rawSpan, i, j), seenVocab, rawSpan, i, j, lazy);
                }
            }
        }

        if (seenVocab.Count == 0)
        {
            return [];
        }

        var candidates = new Dictionary<string, (int Dist, int Df)>(StringComparer.Ordinal);
        Span<char> charBuf = stackalloc char[128];

        foreach (var vid in seenVocab)
        {
            var vocabUtf8 = GetVocabUtf8(span, vid, out var tid, out _);
            if (tid < 0 || vocabUtf8.Length == 0 || vocabUtf8.Length > 128) continue;

            var charLen = Encoding.UTF8.GetChars(vocabUtf8, charBuf);
            var wordSpan = charBuf[..charLen];
            if (wordSpan.Length < 3 || Math.Abs(wordSpan.Length - rawSpan.Length) > max) continue;

            var d = FastEditDistance.OsaDistance(wordSpan, rawSpan, max);
            if (d > max) continue;

            var term = GetTermString(span, tid);
            var df = ReadTermMeta(span, tid).Df;
            if (!candidates.TryGetValue(term, out var prev) || d < prev.Dist)
            {
                candidates[term] = (d, df);
            }
        }

        if (all is not null)
        {
            foreach (var (t, v) in candidates) all[t] = v.Dist;
        }

        return candidates
            .OrderBy(static c => c.Value.Dist)
            .ThenByDescending(static c => c.Value.Df)
            .ThenBy(static c => c.Key, StringComparer.Ordinal)
            .Take(3)
            .Select(static c => c.Key);
    }

    /// <summary>
    /// The SymSpell table of a segment written without one, built from its vocabulary on first use by the same code
    /// the builder runs, so the table is byte-identical to a stored one. Thread-safe; built once.
    /// </summary>
    private SymTable GetLazySymTable(ReadOnlySpan<byte> span)
    {
        var t = Volatile.Read(ref _lazySym);
        if (t is not null) return t;
        lock (_lazySymLock)
        {
            if (_lazySym is { } done) return done;

            string? sidecar = null;
            ulong sidecarKey = 0;
            if (_options.PersistLazySymSpell && _path is not null)
            {
                var vi = _header.Section(SegmentSection.VocabIndex);
                var vb = _header.Section(SegmentSection.VocabBytes);
                sidecar = SymSidecar.PathFor(_path);
                sidecarKey = SymSidecar.KeyOf(
                    span.Slice((int)vi.Offset, (int)vi.Length),
                    span.Slice((int)vb.Offset, (int)vb.Length),
                    _buffer.Length);
                if (SymSidecar.TryLoad(sidecar, sidecarKey) is { } cached)
                {
                    Volatile.Write(ref _lazySym, cached);
                    return cached;
                }
            }

            var n = _header.VocabCount;
            var words = new string[n];
            var counts = new int[n];
            var eligible = new List<int>(n);
            for (var vid = 0; vid < n; vid++)
            {
                var utf8 = GetVocabUtf8(span, vid, out var tid, out var count);
                words[vid] = Encoding.UTF8.GetString(utf8);
                counts[vid] = count;
                if (SymTableBuilder.IsEligible(tid, words[vid])) eligible.Add(vid);
            }

            var built = SymTableBuilder.Build(words, counts, eligible, null);
            if (sidecar is not null && built.BucketCount > 0)
            {
                SymSidecar.TrySave(sidecar, sidecarKey, built);
            }

            Volatile.Write(ref _lazySym, built);
            return built;
        }
    }

    private void ProbeSymHash(
        ReadOnlySpan<byte> span, ulong h, HashSet<int> seenVocab, ReadOnlySpan<char> raw, int skip1, int skip2,
        SymTable? lazy)
    {
        if (_header.Version >= 3)
        {
            ProbeSymHashV3(span, h, seenVocab, raw, skip1, skip2, lazy);
            return;
        }

        var bucketIdx = BinarySearchSymBucket(span, h);
        if (bucketIdx < 0) return;

        var bucketSec = _header.Section(SegmentSection.SymBuckets);
        var bOff = (int)bucketSec.Offset + bucketIdx * 16;
        var poolOffset = BinaryPrimitives.ReadInt32LittleEndian(span[(bOff + 8)..]);
        var poolCount = BinaryPrimitives.ReadInt32LittleEndian(span[(bOff + 12)..]);

        var poolSec = _header.Section(SegmentSection.SymPool);
        var basePool = (int)poolSec.Offset + poolOffset * 4;
        for (var i = 0; i < poolCount; i++)
        {
            var vid = BinaryPrimitives.ReadInt32LittleEndian(span[(basePool + i * 4)..]);
            seenVocab.Add(vid);
        }
    }

    private List<(string Term, int Df)> ExpandVocabPrefix(ReadOnlySpan<byte> span, string lowerPrefix, int limit)
    {
        if (_header.VocabCount == 0) return [];

        Span<byte> prefixUtf8 = stackalloc byte[Math.Min(256, Encoding.UTF8.GetMaxByteCount(lowerPrefix.Length))];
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

    /// <summary>
    /// v3 compact table lookup. Every bucket whose stored D + 16 hash bits equal the probe's is visited, and a vid is
    /// accepted only when the probe (raw minus skip1/skip2) is a delete variant the builder would have hashed for
    /// that word: the word itself, or one deletion (word length 4+), or two deletions (length 6+). That is exactly
    /// the membership the full 64-bit v2 bucket encoded, so the candidate set is unchanged.
    /// </summary>
    private void ProbeSymHashV3(
        ReadOnlySpan<byte> span, ulong h, HashSet<int> seenVocab, ReadOnlySpan<char> raw, int skip1, int skip2,
        SymTable? lazy)
    {
        // Either the stored sections of the file, or the table built in memory for a segment written without one.
        int n, dirBits;
        ReadOnlySpan<byte> tbl, pool;
        if (lazy is null)
        {
            n = _header.SymBucketCount;
            dirBits = _header.SymDirBits;
            var bucketSec = _header.Section(SegmentSection.SymBuckets);
            var poolSec0 = _header.Section(SegmentSection.SymPool);
            tbl = span.Slice((int)bucketSec.Offset, (int)bucketSec.Length);
            pool = span.Slice((int)poolSec0.Offset, (int)poolSec0.Length);
        }
        else
        {
            n = lazy.BucketCount;
            dirBits = lazy.DirBits;
            tbl = lazy.Buckets;
            pool = lazy.Pool.Span;
        }

        if (n == 0) return;

        var dirLen = (1 << dirBits) + 1;
        var valsOff = dirLen * 4;
        var keysOff = valsOff + n * 4;
        var prefix = SymLayout.Prefix(h, dirBits);
        var lo = BinaryPrimitives.ReadInt32LittleEndian(tbl[(prefix * 4)..]);
        var hi = BinaryPrimitives.ReadInt32LittleEndian(tbl[((prefix + 1) * 4)..]);
        if (lo < 0 || hi > n || lo >= hi) return;

        var key = SymLayout.Key(h, dirBits);
        int a = lo, b = hi;
        while (a < b)
        {
            var mid = a + ((b - a) >> 1);
            if (BinaryPrimitives.ReadUInt16LittleEndian(tbl[(keysOff + mid * 2)..]) < key) a = mid + 1;
            else b = mid;
        }

        var poolInts = pool.Length / 4;
        Span<char> wordBuf = stackalloc char[128];
        for (var i = a; i < hi && BinaryPrimitives.ReadUInt16LittleEndian(tbl[(keysOff + i * 2)..]) == key; i++)
        {
            var val = BinaryPrimitives.ReadUInt32LittleEndian(tbl[(valsOff + i * 4)..]);
            if ((val & SymLayout.PoolFlag) == 0)
            {
                AcceptIfVariant(span, (int)val, seenVocab, raw, skip1, skip2, wordBuf);
                continue;
            }

            var off = (int)(val & ~SymLayout.PoolFlag);
            if (off >= poolInts) continue;
            var cnt = BinaryPrimitives.ReadInt32LittleEndian(pool[(off * 4)..]);
            if (cnt < 0 || cnt > poolInts - off - 1) continue;
            for (var k = 0; k < cnt; k++)
            {
                var vid = BinaryPrimitives.ReadInt32LittleEndian(pool[((off + 1 + k) * 4)..]);
                AcceptIfVariant(span, vid, seenVocab, raw, skip1, skip2, wordBuf);
            }
        }
    }

    private void AcceptIfVariant(
        ReadOnlySpan<byte> span, int vid, HashSet<int> seenVocab, ReadOnlySpan<char> raw, int skip1, int skip2,
        Span<char> wordBuf)
    {
        if ((uint)vid >= (uint)_header.VocabCount || seenVocab.Contains(vid)) return;
        var utf8 = GetVocabUtf8(span, vid, out _, out _);
        if (utf8.Length == 0 || utf8.Length > wordBuf.Length) return;
        var word = wordBuf[..Encoding.UTF8.GetChars(utf8, wordBuf)];
        if (IsDeleteVariant(word, raw, skip1, skip2))
        {
            seenVocab.Add(vid);
        }
    }

    /// <summary>True when raw minus the skipped positions equals word minus 0, 1 (len 4+) or 2 (len 6+)
    /// characters.</summary>
    internal static bool IsDeleteVariant(ReadOnlySpan<char> word, ReadOnlySpan<char> raw, int skip1, int skip2)
    {
        var probeLen = raw.Length - (skip1 >= 0 ? 1 : 0) - (skip2 >= 0 ? 1 : 0);
        var dels = word.Length - probeLen;
        if (dels < 0 || dels > 2 || (dels == 1 && word.Length < 4) || (dels == 2 && word.Length < 6)) return false;

        // Subsequence check of the probe within word, allowing exactly `dels` skipped word characters.
        var wi = 0;
        var skipped = 0;
        for (var ri = 0; ri < raw.Length; ri++)
        {
            if (ri == skip1 || ri == skip2) continue;
            var c = raw[ri];
            while (wi < word.Length && word[wi] != c)
            {
                if (++skipped > dels) return false;
                wi++;
            }

            if (wi == word.Length) return false;
            wi++;
        }

        return true;
    }

    private int BinarySearchSymBucket(ReadOnlySpan<byte> span, ulong hash)
    {
        var baseOff = (int)_header.Section(SegmentSection.SymBuckets).Offset;
        int lo = 0, hi = _header.SymBucketCount - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var h = BinaryPrimitives.ReadUInt64LittleEndian(span[(baseOff + mid * 16)..]);
            if (h == hash) return mid;
            if (h < hash) lo = mid + 1;
            else hi = mid - 1;
        }

        return -1;
    }
}

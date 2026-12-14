using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Index;
using OmlSearch.Models;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Text;
namespace OmlSearch.Storage;

/// <summary>
/// Format v7 section: one dictionary-coded column per metadata key (plus the built-in kind), so a filter, facet or sort
/// reads one small integer per document instead of decoding its stored blob. Layout (little-endian, offsets from the
/// start
/// of the section): header { magic 'OMLC', int32 columnCount, int32 docCount, int32 complete }, then columnCount
/// directory
/// entries of 32 bytes { keyOff, keyLen, dictCount, dictOff, codesOff, codeWidth (1, 2 or 4), 0, 0 } sorted by key
/// (ordinal),
/// then the key bytes, dictionaries (dictCount entries of { strOff, strLen } plus the UTF-8 strings, values sorted
/// ordinal)
/// and the codes (docCount values of codeWidth bytes: 0 = no value, otherwise the 1-based dictionary index).
/// <c>complete</c> is 1 when every metadata key of the segment has a column (the writer keeps at most
/// <see cref="MetaColumnsBuilder.MaxColumns"/>); then a key without a column is known to be missing from every
/// document.
/// </summary>
internal static class MetaColumnsBuilder
{
    public const uint Magic = 0x434C4D4F; // "OMLC"
    public const int MaxColumns = 1024;
    public const int HeaderBytes = 16;
    public const int EntryBytes = 32;

    /// <summary>Metadata keys named like a built-in are shadowed by it in filters and never get a column.</summary>
    internal static bool IsBuiltIn(string key) => key is "kind" or "id" or "tag";

    public static byte[] Build(IReadOnlyList<SearchDocument> docs)
    {
        var n = docs.Count;
        var columns = new SortedDictionary<string, string?[]>(StringComparer.Ordinal);
        var complete = true;
        var kinds = new string?[n];
        for (var i = 0; i < n; i++)
        {
            var d = docs[i];
            kinds[i] = d.Kind ?? "";
            foreach (var kv in d.Metadata)
            {
                var key = kv.Key.ToLowerInvariant();
                if (IsBuiltIn(key))
                {
                    continue;
                }

                if (!columns.TryGetValue(key, out var col))
                {
                    if (columns.Count >= MaxColumns - 1)
                    {
                        complete = false;
                        continue;
                    }

                    columns[key] = col = new string?[n];
                }

                // The stored blob keeps the first pair of a key (after lower-casing); so do the columns.
                col[i] ??= kv.Value ?? "";
            }
        }

        columns["kind"] = kinds;
        var keys = columns.Keys.ToArray();
        var dirEnd = HeaderBytes + keys.Length * EntryBytes;
        var body = new MemoryStream();
        var dir = new byte[dirEnd];
        BinaryPrimitives.WriteUInt32LittleEndian(dir, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(dir.AsSpan(4), keys.Length);
        BinaryPrimitives.WriteInt32LittleEndian(dir.AsSpan(8), n);
        BinaryPrimitives.WriteInt32LittleEndian(dir.AsSpan(12), complete ? 1 : 0);
        for (var c = 0; c < keys.Length; c++)
        {
            var values = columns[keys[c]];
            var entry = dir.AsSpan(HeaderBytes + c * EntryBytes);
            var keyBytes = Encoding.UTF8.GetBytes(keys[c]);
            var keyOff = dirEnd + (int)body.Length;
            body.Write(keyBytes);

            var distinct = values.Where(static v => v is not null).Select(static v => v!)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var index = new Dictionary<string, int>(distinct.Length, StringComparer.Ordinal);
            for (var i = 0; i < distinct.Length; i++)
            {
                index[distinct[i]] = i + 1;
            }

            var dictOff = dirEnd + (int)body.Length;
            var strBase = dictOff + distinct.Length * 8;
            var table = new byte[distinct.Length * 8];
            var strings = new MemoryStream();
            for (var i = 0; i < distinct.Length; i++)
            {
                var sb = Encoding.UTF8.GetBytes(distinct[i]);
                BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(i * 8), strBase + (int)strings.Length);
                BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(i * 8 + 4), sb.Length);
                strings.Write(sb);
            }

            body.Write(table);
            strings.Position = 0;
            strings.CopyTo(body);

            var width = distinct.Length < 256 ? 1 : distinct.Length < 65536 ? 2 : 4;
            var codesOff = dirEnd + (int)body.Length;
            var codes = new byte[(long)n * width];
            for (var i = 0; i < n; i++)
            {
                var code = values[i] is { } v ? index[v] : 0;
                switch (width)
                {
                    case 1: codes[i] = (byte)code; break;
                    case 2: BinaryPrimitives.WriteUInt16LittleEndian(codes.AsSpan(i * 2), (ushort)code); break;
                    default: BinaryPrimitives.WriteInt32LittleEndian(codes.AsSpan(i * 4), code); break;
                }
            }

            body.Write(codes);
            BinaryPrimitives.WriteInt32LittleEndian(entry, keyOff);
            BinaryPrimitives.WriteInt32LittleEndian(entry[4..], keyBytes.Length);
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..], distinct.Length);
            BinaryPrimitives.WriteInt32LittleEndian(entry[12..], dictOff);
            BinaryPrimitives.WriteInt32LittleEndian(entry[16..], codesOff);
            BinaryPrimitives.WriteInt32LittleEndian(entry[20..], width);
        }

        var total = (long)dirEnd + body.Length;
        if (total > int.MaxValue)
        {
            throw new InvalidOperationException(
                "The metadata column index would be larger than 2 GB; index fewer or shorter metadata values.");
        }

        var result = new byte[total];
        dir.CopyTo(result, 0);
        body.Position = 0;
        body.Read(result, dirEnd, (int)body.Length);
        return result;
    }
}

/// <summary>Reader of the v7 metadata columns of one segment (the directory is checked when opened, the values when a
/// column is first used).</summary>
internal sealed class MetaColumns
{
    private readonly long _base;
    private readonly int _docCount;
    private readonly long _length;
    private readonly string[] _keys;
    private readonly int[] _dictCount;
    private readonly int[] _dictOff;
    private readonly int[] _codesOff;
    private readonly int[] _width;
    private readonly ColumnView?[] _views;

    private MetaColumns(long sectionBase, long length, int docCount, bool complete, string[] keys, int[] dictCount,
        int[] dictOff, int[] codesOff, int[] width)
    {
        _base = sectionBase;
        _length = length;
        _docCount = docCount;
        Complete = complete;
        _keys = keys;
        _dictCount = dictCount;
        _dictOff = dictOff;
        _codesOff = codesOff;
        _width = width;
        _views = new ColumnView?[keys.Length];
    }

    /// <summary>True when a key without a column is missing from every document.</summary>
    public bool Complete { get; }

    public int ColumnCount => _keys.Length;

    private static InvalidDataException Bad(string what) => new("Corrupted OML2 metadata column index: " + what + ".");

    public static MetaColumns Open(ReadOnlySpan<byte> file, SectionSlice slice, int docCount)
    {
        if (slice.Length < MetaColumnsBuilder.HeaderBytes)
        {
            throw Bad("section is shorter than its header");
        }

        var s = file.Slice((int)slice.Offset, (int)slice.Length);
        if (BinaryPrimitives.ReadUInt32LittleEndian(s) != MetaColumnsBuilder.Magic)
        {
            throw Bad("bad magic");
        }

        var count = BinaryPrimitives.ReadInt32LittleEndian(s[4..]);
        if (BinaryPrimitives.ReadInt32LittleEndian(s[8..]) != docCount)
        {
            throw Bad("document count differs from the header");
        }

        var complete = BinaryPrimitives.ReadInt32LittleEndian(s[12..]) != 0;
        if (count < 0 || count > MetaColumnsBuilder.MaxColumns
            || (long)MetaColumnsBuilder.HeaderBytes + (long)count * MetaColumnsBuilder.EntryBytes > s.Length)
        {
            throw Bad("column directory out of bounds");
        }

        var keys = new string[count];
        var dictCount = new int[count];
        var dictOff = new int[count];
        var codesOff = new int[count];
        var width = new int[count];
        for (var c = 0; c < count; c++)
        {
            var e = s[(MetaColumnsBuilder.HeaderBytes + c * MetaColumnsBuilder.EntryBytes)..];
            var keyOff = BinaryPrimitives.ReadInt32LittleEndian(e);
            var keyLen = BinaryPrimitives.ReadInt32LittleEndian(e[4..]);
            dictCount[c] = BinaryPrimitives.ReadInt32LittleEndian(e[8..]);
            dictOff[c] = BinaryPrimitives.ReadInt32LittleEndian(e[12..]);
            codesOff[c] = BinaryPrimitives.ReadInt32LittleEndian(e[16..]);
            width[c] = BinaryPrimitives.ReadInt32LittleEndian(e[20..]);
            if (keyOff < 0 || keyLen < 0 || keyLen > 4096 || (long)keyOff + keyLen > s.Length)
            {
                throw Bad("key out of bounds");
            }

            if (width[c] is not (1 or 2 or 4) || dictCount[c] < 0 || dictCount[c] > docCount || dictOff[c] < 0
                || codesOff[c] < 0
                || (long)dictOff[c] + (long)dictCount[c] * 8 > s.Length
                || (long)codesOff[c] + (long)docCount * width[c] > s.Length
                || (width[c] == 1 && dictCount[c] > 255) || (width[c] == 2 && dictCount[c] > 65535))
            {
                throw Bad("column out of bounds");
            }

            keys[c] = Encoding.UTF8.GetString(s.Slice(keyOff, keyLen));
            if (c > 0 && string.CompareOrdinal(keys[c - 1], keys[c]) >= 0)
            {
                throw Bad("keys are not sorted");
            }
        }

        return new MetaColumns(
            slice.Offset, slice.Length, docCount, complete, keys, dictCount, dictOff, codesOff, width);
    }

    /// <summary>The column of a lower-case key, or -1.</summary>
    public int Find(string field) => Array.BinarySearch(_keys, field, StringComparer.Ordinal) is var i && i >= 0 ? i
        : -1;

    public string KeyOf(int column) => _keys[column];

    /// <summary>The dictionary of a column: index 0 is null (no value), then the distinct values in ordinal
    /// order.</summary>
    public string?[] Values(ReadOnlySpan<byte> file, int column) => View(file, column).Values;

    private ColumnView View(ReadOnlySpan<byte> file, int column)
    {
        var v = Volatile.Read(ref _views[column]);
        if (v is not null)
        {
            return v;
        }

        var s = file.Slice((int)_base, (int)_length);
        var n = _dictCount[column];
        var values = new string?[n + 1];
        for (var i = 0; i < n; i++)
        {
            var at = _dictOff[column] + i * 8;
            var off = BinaryPrimitives.ReadInt32LittleEndian(s[at..]);
            var len = BinaryPrimitives.ReadInt32LittleEndian(s[(at + 4)..]);
            if (off < 0 || len < 0 || (long)off + len > s.Length)
            {
                throw Bad("a value is out of bounds");
            }

            values[i + 1] = Encoding.UTF8.GetString(s.Slice(off, len));
        }

        // Every code must name a dictionary entry (checked once, so lookups can trust them).
        var w = _width[column];
        var codes = s.Slice(_codesOff[column], _docCount * w);
        for (var d = 0; d < _docCount; d++)
        {
            if (ReadCode(codes, d, w) > n)
            {
                throw Bad("a document code is outside its dictionary");
            }
        }

        v = new ColumnView(values);
        Volatile.Write(ref _views[column], v);
        return v;
    }

    private static int ReadCode(ReadOnlySpan<byte> codes, int doc, int width) => width switch
    {
        1 => codes[doc],
        2 => BinaryPrimitives.ReadUInt16LittleEndian(codes[(doc * 2)..]),
        _ => BinaryPrimitives.ReadInt32LittleEndian(codes[(doc * 4)..]),
    };

    /// <summary>The 0-based dictionary code of a document: 0 = no value.</summary>
    public int Code(ReadOnlySpan<byte> file, int column, int doc)
    {
        _ = View(file, column);
        var w = _width[column];
        return ReadCode(file.Slice((int)_base + _codesOff[column], _docCount * w), doc, w);
    }

    public string? Value(ReadOnlySpan<byte> file, int column, int doc) => View(file, column)
        .Values[Code(file, column, doc)];

    /// <summary>Documents of a column as a bit set of the dictionary entries <paramref name="accept"/> marks (index 0:
    /// no value).</summary>
    public ulong[] BitsWhere(ReadOnlySpan<byte> file, int column, bool[] accept)
    {
        _ = View(file, column);
        var w = _width[column];
        var codes = file.Slice((int)_base + _codesOff[column], _docCount * w);
        var bits = new ulong[(_docCount + 63) >> 6];
        for (var d = 0; d < _docCount; d++)
        {
            if (accept[ReadCode(codes, d, w)])
            {
                bits[d >> 6] |= 1UL << (d & 63);
            }
        }

        return bits;
    }

    /// <summary>A bit set of every document (or none).</summary>
    public ulong[] ConstantBits(bool all)
    {
        var bits = new ulong[(_docCount + 63) >> 6];
        if (all)
        {
            Array.Fill(bits, ulong.MaxValue);
            TrimTail(bits);
        }

        return bits;
    }

    /// <summary>Clears the bits past the last document.</summary>
    public void TrimTail(ulong[] bits)
    {
        var rem = _docCount & 63;
        if (rem != 0 && bits.Length > 0)
        {
            bits[^1] &= (1UL << rem) - 1;
        }
    }

    /// <summary>
    /// Sort rank of every dictionary entry of a column (index 0, no value: -1): entries that compare equal as typed
    /// values
    /// (numbers, then dates, then text) share a rank. Computed once per column.
    /// </summary>
    public int[] Ranks(ReadOnlySpan<byte> file, int column)
    {
        var view = View(file, column);
        if (view.Rank is { } cached)
        {
            return cached;
        }

        var values = view.Values;
        var keys = new SortKey[values.Length];
        var order = new int[values.Length - 1];
        for (var i = 1; i < values.Length; i++)
        {
            keys[i] = SortKeys.Make(values[i]);
            order[i - 1] = i;
        }

        Array.Sort(order, (x, y) =>
        {
            var c = SortKeys.Compare(keys[x], keys[y]);
            return c != 0 ? c : x.CompareTo(y);
        });
        var rank = new int[values.Length];
        rank[0] = -1;
        var r = 0;
        for (var i = 0; i < order.Length; i++)
        {
            if (i > 0 && SortKeys.Compare(keys[order[i - 1]], keys[order[i]]) != 0)
            {
                r++;
            }

            rank[order[i]] = r;
        }

        view.Rank = rank;
        return rank;
    }

    /// <summary>The 0-based dictionary codes of every document of a column (0 = no value).</summary>
    public int[] Codes(ReadOnlySpan<byte> file, int column)
    {
        _ = View(file, column);
        var w = _width[column];
        var codes = file.Slice((int)_base + _codesOff[column], _docCount * w);
        var result = new int[_docCount];
        for (var d = 0; d < _docCount; d++)
        {
            result[d] = ReadCode(codes, d, w);
        }

        return result;
    }

    private sealed class ColumnView(string?[] values)
    {
        public string?[] Values { get; } = values;

        public int[]? Rank { get; set; }
    }

    // ---- filter evaluation --------------------------------------------------------------------------------------

    /// <summary>
    /// The documents satisfying <paramref name="expression"/> as a bit set, or null when some part cannot be answered
    /// from
    /// the columns (the id and tag built-ins, or a key the writer left without a column): the caller then tests
    /// documents.
    /// </summary>
    public ulong[]? TryEvaluate(ReadOnlySpan<byte> file, FilterExpression expression) => Eval(file, expression);

    /// <summary>True when the columns can answer a filter on this field.</summary>
    public bool CanHandle(string field)
    {
        var f = field.ToLowerInvariant();
        return f switch
        {
            "id" or "tag" => false,
            _ => Find(f) >= 0 || Complete,
        };
    }

    /// <summary>One metadata filter as a bit set (null when <see cref="CanHandle"/> is false).</summary>
    public ulong[]? EvaluateFilter(ReadOnlySpan<byte> file, MetadataFilter filter)
    {
        var field = filter.Field.ToLowerInvariant();
        if (!CanHandle(field))
        {
            return null;
        }

        var col = Find(field);
        if (col < 0)
        {
            // No document has the key: every comparison fails, so only a negated filter keeps documents.
            return ConstantBits(filter.Negated);
        }

        var values = Values(file, col);
        var accept = new bool[values.Length];
        for (var i = 1; i < values.Length; i++)
        {
            var match = filter.Compare(values[i]!);
            accept[i] = filter.Negated ? !match : match;
        }

        accept[0] = filter.Negated; // no value: the comparison fails
        return BitsWhere(file, col, accept);
    }

    private ulong[]? Eval(ReadOnlySpan<byte> file, FilterExpression e)
    {
        switch (e)
        {
            case FilterExpression.LeafExpression leaf:
                return EvaluateFilter(file, leaf.Filter);
            case FilterExpression.InExpression inx:
            {
                ulong[]? acc = null;
                foreach (var v in inx.Values)
                {
                    var b = EvaluateFilter(file, v);
                    if (b is null) return null;
                    acc = acc is null ? b : Or(acc, b);
                }

                return acc ?? ConstantBits(false);
            }

            case FilterExpression.ExistsExpression ex:
            {
                if (!CanHandle(ex.Field)) return null;
                var col = Find(ex.Field);
                if (col < 0) return ConstantBits(false);
                var values = Values(file, col);
                var accept = new bool[values.Length];
                for (var i = 1; i < values.Length; i++)
                {
                    // A metadata key counts when present (even with an empty value); the kind only when it has text.
                    accept[i] = ex.Field != "kind" || values[i]!.Length > 0;
                }

                return BitsWhere(file, col, accept);
            }

            case FilterExpression.AndExpression and:
            {
                ulong[]? acc = null;
                foreach (var p in and.Parts)
                {
                    var b = Eval(file, p);
                    if (b is null) return null;
                    acc = acc is null ? b : And(acc, b);
                }

                return acc ?? ConstantBits(true);
            }

            case FilterExpression.OrExpression or:
            {
                ulong[]? acc = null;
                foreach (var p in or.Parts)
                {
                    var b = Eval(file, p);
                    if (b is null) return null;
                    acc = acc is null ? b : Or(acc, b);
                }

                return acc ?? ConstantBits(false);
            }

            case FilterExpression.NotExpression not:
            {
                var b = Eval(file, not.Inner);
                if (b is null) return null;
                var r = new ulong[b.Length];
                for (var i = 0; i < r.Length; i++) r[i] = ~b[i];
                TrimTail(r);
                return r;
            }

            default:
                return null;
        }
    }

    public static ulong[] And(ulong[] a, ulong[] b)
    {
        var r = new ulong[a.Length];
        for (var i = 0; i < r.Length; i++) r[i] = a[i] & b[i];
        return r;
    }

    private static ulong[] Or(ulong[] a, ulong[] b)
    {
        var r = new ulong[a.Length];
        for (var i = 0; i < r.Length; i++) r[i] = a[i] | b[i];
        return r;
    }
}

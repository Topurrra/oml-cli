using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace OmlSearch.Storage;

/// <summary>
/// Fixed-width bit packing of 128 unsigned 32-bit values (the bitpacked posting blocks of format v5).
/// Layout for width <c>b</c> (0..32): <c>16 * b</c> bytes = <c>4 * b</c> little-endian uint32 words, four interleaved
/// lanes. Value <c>j</c> belongs to lane <c>j % 4</c> as that lane's value <c>i = j / 4</c>, stored LSB first at bits
/// <c>[i * b, i * b + b)</c> of the lane's bit stream; lane word <c>w</c> is file word <c>4 * w + lane</c>. Four lanes
/// side by side let one 128-bit vector unpack four values per step; the scalar path gives the same values.
/// </summary>
internal static class BitPack
{
    public const int Count = 128;

    /// <summary>Bytes of one packed group of 128 values of width <paramref name="bits"/>.</summary>
    public static int PackedBytes(int bits) => 16 * bits;

    /// <summary>Smallest width that holds every value (0 when all are 0).</summary>
    public static int BitsNeeded(ReadOnlySpan<uint> values)
    {
        uint or = 0;
        foreach (var v in values) or |= v;
        return 32 - System.Numerics.BitOperations.LeadingZeroCount(or);
    }

    /// <summary>
    /// Packs exactly 128 values, each below 2^<paramref name="bits"/>, into <c>16 * bits</c> bytes of
    /// <paramref name="dest"/>.
    /// </summary>
    public static void Pack(ReadOnlySpan<uint> values, int bits, Span<byte> dest)
    {
        if (values.Length != Count) throw new ArgumentException("BitPack packs exactly 128 values.", nameof(values));
        if ((uint)bits > 32) throw new ArgumentOutOfRangeException(nameof(bits));
        var bytes = PackedBytes(bits);
        dest[..bytes].Clear();
        if (bits == 0) return;
        for (var lane = 0; lane < 4; lane++)
        {
            for (var i = 0; i < 32; i++)
            {
                var v = (ulong)values[(i * 4) + lane];
                var bit = i * bits;
                var w = bit >> 5;
                var s = bit & 31;
                var lo = (uint)(v << s);
                Or(dest, (4 * w) + lane, lo);
                if (s + bits > 32)
                {
                    Or(dest, (4 * (w + 1)) + lane, (uint)(v >> (32 - s)));
                }
            }
        }

        static void Or(Span<byte> d, int word, uint x)
        {
            var at = d.Slice(word * 4, 4);
            BinaryPrimitives.WriteUInt32LittleEndian(at, BinaryPrimitives.ReadUInt32LittleEndian(at) | x);
        }
    }

    /// <summary>
    /// Unpacks 128 values of width <paramref name="bits"/> (0..32) from <c>16 * bits</c> bytes at
    /// <paramref name="src"/>. The caller checks that those bytes lie inside the buffer and that
    /// <paramref name="dst"/> holds 128 values.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe void Unpack(byte* src, int bits, uint* dst)
    {
        if (Vector128.IsHardwareAccelerated && !ForceScalar)
        {
            UnpackVector(src, bits, dst);
        }
        else
        {
            UnpackScalar(src, bits, dst);
        }
    }

    /// <summary>Tests: unpack without vectors (the fallback for hardware without 128-bit SIMD).</summary>
    internal static bool ForceScalar { get; set; }

    /// <summary>
    /// Unpacks 128 document-id deltas of width <paramref name="bits"/> and turns them into ids in place:
    /// <c>id[i] = id[i - 1] + delta[i] + 1</c> with <c>id[-1] = -1</c>. Returns the last id, computed without overflow
    /// (a long), so the caller can check it against the block's stored last id; the ids rise strictly, so a correct
    /// last id below the document count proves every id in range.
    /// </summary>
    public static unsafe long UnpackIds(byte* src, int bits, int* dst)
    {
        // With widths up to 24 the largest last id is -1 + 128 * 2^24 = 2^31 - 1: the int sums cannot overflow.
        if (bits <= 24 && System.Runtime.Intrinsics.X86.Sse2.IsSupported && !ForceScalar)
        {
            return UnpackIdsSse2(src, bits, dst);
        }

        return UnpackIdsScalar(src, bits, dst);
    }

    internal static unsafe long UnpackIdsScalar(byte* src, int bits, int* dst)
    {
        if (Vector128.IsHardwareAccelerated && !ForceScalar)
        {
            UnpackVector(src, bits, (uint*)dst);
        }
        else
        {
            UnpackScalar(src, bits, (uint*)dst);
        }

        long acc = -1;
        for (var i = 0; i < Count; i++)
        {
            acc += (uint)dst[i] + 1L;
            dst[i] = (int)acc;
        }

        return acc;
    }

    /// <summary>Unpack and prefix sum in one pass, four ids per step (x86 SSE2; widths 0..24).</summary>
    internal static unsafe long UnpackIdsSse2(byte* src, int bits, int* dst)
    {
        var mask = Vector128.Create(bits == 0 ? 0u : (1u << bits) - 1).AsInt32();
        var words = (uint*)src;
        var carry = Vector128.Create(-1);
        var bit = 0;
        for (var i = 0; i < 32; i++, bit += bits)
        {
            Vector128<int> x;
            if (bits == 0)
            {
                x = Vector128<int>.One;
            }
            else
            {
                var w = bit >> 5;
                var s = bit & 31;
                var v = Vector128.ShiftRightLogical(Load(words + (4 * w)), s);
                if (s + bits > 32)
                {
                    v |= Vector128.ShiftLeft(Load(words + (4 * (w + 1))), 32 - s);
                }

                x = (v.AsInt32() & mask) + Vector128<int>.One;
            }

            // Prefix sum of the four lanes, then the running total of the previous group.
            x += System.Runtime.Intrinsics.X86.Sse2.ShiftLeftLogical128BitLane(x, 4);
            x += System.Runtime.Intrinsics.X86.Sse2.ShiftLeftLogical128BitLane(x, 8);
            x += carry;
            x.Store(dst + (4 * i));
            carry = System.Runtime.Intrinsics.X86.Sse2.Shuffle(x, 0xFF);
        }

        return carry.ToScalar();
    }

    internal static unsafe void UnpackVector(byte* src, int bits, uint* dst)
    {
        if (bits == 0)
        {
            new Span<uint>(dst, Count).Clear();
            return;
        }

        if (bits == 32)
        {
            Buffer.MemoryCopy(src, dst, Count * 4, Count * 4);
            if (!BitConverter.IsLittleEndian)
            {
                var span = new Span<uint>(dst, Count);
                BinaryPrimitives.ReverseEndianness(span, span);
            }

            return;
        }

        var mask = Vector128.Create((1u << bits) - 1);
        var words = (uint*)src;
        var bit = 0;
        for (var i = 0; i < 32; i++, bit += bits)
        {
            var w = bit >> 5;
            var s = bit & 31;
            var v = Vector128.ShiftRightLogical(Load(words + (4 * w)), s);
            if (s + bits > 32)
            {
                v |= Vector128.ShiftLeft(Load(words + (4 * (w + 1))), 32 - s);
            }

            (v & mask).Store(dst + (4 * i));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe Vector128<uint> Load(uint* p)
    {
        var v = Vector128.Load(p);
        return BitConverter.IsLittleEndian ? v : Vector128.Create(
            BinaryPrimitives.ReverseEndianness(v.GetElement(0)),
            BinaryPrimitives.ReverseEndianness(v.GetElement(1)),
            BinaryPrimitives.ReverseEndianness(v.GetElement(2)),
            BinaryPrimitives.ReverseEndianness(v.GetElement(3)));
    }

    internal static unsafe void UnpackScalar(byte* src, int bits, uint* dst)
    {
        if (bits == 0)
        {
            new Span<uint>(dst, Count).Clear();
            return;
        }

        var mask = bits == 32 ? uint.MaxValue : (1u << bits) - 1;
        for (var lane = 0; lane < 4; lane++)
        {
            var bit = 0;
            for (var i = 0; i < 32; i++, bit += bits)
            {
                var w = bit >> 5;
                var s = bit & 31;
                var v = ReadWord(src, (4 * w) + lane) >> s;
                if (s + bits > 32)
                {
                    v |= ReadWord(src, (4 * (w + 1)) + lane) << (32 - s);
                }

                dst[(4 * i) + lane] = v & mask;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe uint ReadWord(byte* src, int word) =>
        BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(src + (word * 4), 4));
}

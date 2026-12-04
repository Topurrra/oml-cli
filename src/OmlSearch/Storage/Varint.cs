using System.Buffers;
using System.Runtime.CompilerServices;

namespace OmlSearch.Storage;

/// <summary>
/// Compact base-128 varint encoding/decoding and allocation-free FNV-1a hashing.
/// </summary>
internal static class Varint
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int WriteUInt32(Span<byte> dest, uint value)
    {
        var i = 0;
        while (value >= 0x80u)
        {
            dest[i++] = (byte)((value & 0x7Fu) | 0x80u);
            value >>= 7;
        }

        dest[i++] = (byte)value;
        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteUInt32(IBufferWriter<byte> writer, uint value)
    {
        var span = writer.GetSpan(5);
        var n = WriteUInt32(span, value);
        writer.Advance(n);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> buf = stackalloc byte[5];
        var n = WriteUInt32(buf, value);
        stream.Write(buf[..n]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ReadUInt32(ReadOnlySpan<byte> data, ref int offset)
    {
        uint result = 0;
        var shift = 0;
        while (true)
        {
            var b = data[offset++];
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Fnv1a64(ReadOnlySpan<char> chars)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var h = offsetBasis;
        for (var i = 0; i < chars.Length; i++)
        {
            var ch = chars[i];
            h ^= (byte)(ch & 0xFF);
            h *= prime;
            if (ch > 0xFF)
            {
                h ^= (byte)(ch >> 8);
                h *= prime;
            }
        }

        return h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Fnv1a64WithSkip(ReadOnlySpan<char> chars, int skipIndex1, int skipIndex2 = -1)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var h = offsetBasis;
        for (var i = 0; i < chars.Length; i++)
        {
            if (i == skipIndex1 || i == skipIndex2)
            {
                continue;
            }

            var ch = chars[i];
            h ^= (byte)(ch & 0xFF);
            h *= prime;
            if (ch > 0xFF)
            {
                h ^= (byte)(ch >> 8);
                h *= prime;
            }
        }

        return h;
    }
}

using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OmlMemory.Models;

namespace OmlMemory.Storage;

public sealed partial class MemoryWalStore
{
    private static void ReadAtExactly(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        Span<byte> destination,
        long offset)
    {
        while (!destination.IsEmpty)
        {
            var n = RandomAccess.Read(handle, destination, offset);
            if (n <= 0) throw new EndOfStreamException();
            destination = destination[n..];
            offset += n;
        }
    }

    internal bool VerifyFrameAt(
        long frameOffset,
        long expectedEndOffset,
        int expectedLastSeq,
        ReadOnlySpan<byte> expectedPrevHash,
        ReadOnlySpan<byte> expectedHash,
        out int framesRead)
    {
        framesRead = 0;
        if (frameOffset < 0)
        {
            if (!File.Exists(WalPath))
            {
                return false;
            }

            Span<byte> zeroHash = stackalloc byte[HashBytes];
            zeroHash.Clear();
            return expectedEndOffset == HeaderBytes
                && expectedLastSeq < 0
                && CurrentLength >= HeaderBytes
                && expectedHash.Length == HashBytes
                && expectedHash.SequenceEqual(zeroHash);
        }

        if (frameOffset < HeaderBytes || expectedPrevHash.Length != HashBytes || expectedHash.Length != HashBytes)
        {
            return false;
        }

        try
        {
            // A missing file throws here and is reported as "not verified", as File.Exists did before.
            using var fs = File.OpenHandle(
                WalPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                FileOptions.RandomAccess);
            if (expectedEndOffset > RandomAccess.GetLength(fs) || frameOffset + 4 > expectedEndOffset)
            {
                return false;
            }

            Span<byte> lenBuf = stackalloc byte[4];
            ReadAtExactly(fs, lenBuf, frameOffset);
            var payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
            var frameLenLong = 4L + payloadLen + HashBytes + 4L;
            if (payloadLen == 0 || payloadLen > 16 * 1024 * 1024 || frameOffset + frameLenLong != expectedEndOffset)
            {
                return false;
            }

            var rest = new byte[payloadLen + HashBytes + 4];
            ReadAtExactly(fs, rest, frameOffset + 4);
            framesRead = 1;

            var payloadSpan = rest.AsSpan(0, (int)payloadLen);
            var storedHash = rest.AsSpan((int)payloadLen, HashBytes);
            var trailerLen = BinaryPrimitives.ReadUInt32LittleEndian(rest.AsSpan((int)payloadLen + HashBytes, 4));
            if (trailerLen != payloadLen || !storedHash.SequenceEqual(expectedHash))
            {
                return false;
            }

            // SHA256(prevHash || payload)[..16], the same chain hash as ComputeChainHash, in one one-shot call.
            var chained = new byte[HashBytes + payloadSpan.Length];
            expectedPrevHash.CopyTo(chained);
            payloadSpan.CopyTo(chained.AsSpan(HashBytes));
            Span<byte> full = stackalloc byte[32];
            SHA256.HashData(chained, full);
            if (!full[..HashBytes].SequenceEqual(storedHash))
            {
                return false;
            }

            if (expectedLastSeq >= 0)
            {
                var rec = DecodePayload(payloadSpan);
                if (rec.Seq != expectedLastSeq)
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            // Broad on purpose: any decode or read failure means the last frame is not valid, and the caller treats
            // that as a torn tail.
            return false;
        }
    }

    public (long Bytes, string SavedTo)? RepairTail()
    {
        if (!File.Exists(WalPath)) return null;

        var buf = File.ReadAllBytes(WalPath);
        if (buf.Length < HeaderBytes || !buf.AsSpan(0, 8).SequenceEqual(Magic))
        {
            return null;
        }

        var pos = HeaderBytes;
        while (pos + 4 <= buf.Length)
        {
            var payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos, 4));
            var frameLenLong = 4L + payloadLen + HashBytes + 4L;
            if (payloadLen == 0 || payloadLen > 16 * 1024 * 1024 || pos + frameLenLong > buf.Length)
            {
                break;
            }

            var trailerLen = BinaryPrimitives.ReadUInt32LittleEndian(
                buf.AsSpan(pos + 4 + (int)payloadLen + HashBytes, 4));
            if (trailerLen != payloadLen)
            {
                break;
            }

            pos += (int)frameLenLong;
        }

        var extra = buf.Length - pos;
        if (extra <= 0) return null;

        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        var saved = WalPath + ".torn-" + stamp;
        for (var n = 2; File.Exists(saved); n++) saved = WalPath + ".torn-" + stamp + "-" + n;
        File.WriteAllBytes(saved, buf.AsSpan(pos).ToArray());

        using var f = new FileStream(
            WalPath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete);
        f.SetLength(pos);
        f.Flush(true);
        return (extra, saved);
    }

    public string[] TornFiles() => Directory.Exists(MemoryDir)
        ? Directory.GetFiles(MemoryDir, "memory.wal.torn-*")
            .Select(Path.GetFileName)
            .OfType<string>()
            .Order(StringComparer.Ordinal)
            .ToArray()
        : [];
}

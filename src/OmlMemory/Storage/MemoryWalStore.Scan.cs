using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using OmlMemory.Models;
namespace OmlMemory.Storage;

public sealed partial class MemoryWalStore
{
    public (List<MemoryRecord> Records, List<(int Seq, string Reason)> Problems, int Total, long TailBytes,
        byte[] LastHash) Scan()
    {
        var d = ScanDetailed();
        return (d.Records, d.Problems, d.Total, d.TailBytes, d.LastHash);
    }

    internal (List<MemoryRecord> Records, List<(int Seq, string Reason)> Problems, int Total, long TailBytes,
        byte[] LastHash, long LastFrameOffset, byte[] PrevOfLastHash, int FramesRead) ScanDetailed()
    {
        var records = new List<MemoryRecord>();
        var problems = new List<(int Seq, string Reason)>();
        var prevHash = new byte[HashBytes];
        var prevOfLastHash = new byte[HashBytes];
        long lastFrameOffset = -1;
        var framesRead = 0;

        if (!File.Exists(WalPath))
        {
            return (records, problems, 0, 0, prevHash, lastFrameOffset, prevOfLastHash, framesRead);
        }

        var buf = File.ReadAllBytes(WalPath);
        if (buf.Length < HeaderBytes || !buf.AsSpan(0, 8).SequenceEqual(Magic))
        {
            problems.Add((0, "unreadable WAL header"));
            return (records, problems, 0, buf.Length, prevHash, lastFrameOffset, prevOfLastHash, framesRead);
        }

        var ver = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8, 4));
        if (ver != FormatVersion)
        {
            problems.Add((0, $"unsupported WAL version {ver}"));
            return (
                records, problems, 0, buf.Length - HeaderBytes, prevHash, lastFrameOffset, prevOfLastHash, framesRead);
        }

        var pos = HeaderBytes;
        var expectedSeq = 0;

        while (NextFrame(buf, ref pos, ref expectedSeq, 0, problems, out var payloadLen, out var resynced))
        {
            var frameLenLong = 4L + payloadLen + HashBytes + 4L;
            var payloadSpan = buf.AsSpan(pos + 4, (int)payloadLen);
            var storedHash = buf.AsSpan(pos + 4 + (int)payloadLen, HashBytes);

            lastFrameOffset = pos;
            prevOfLastHash = (byte[])prevHash.Clone();
            framesRead++;

            var computedHash = ComputeChainHash(prevHash, payloadSpan);
            MemoryRecord? record;
            try
            {
                record = DecodePayload(payloadSpan);
                record.Hash = ToHex(storedHash);
            }
            catch (Exception ex)
            {
                problems.Add((expectedSeq, "unreadable WAL frame: " + ex.Message));
                prevHash = storedHash.ToArray();
                pos += (int)frameLenLong;
                expectedSeq++;
                continue;
            }

            if (record.Seq != expectedSeq)
            {
                problems.Add((
                    expectedSeq,
                    $"the record number is {record.Seq}, but this is place {expectedSeq} (reordered or removed)"));
            }
            else if (!resynced && !computedHash.AsSpan().SequenceEqual(storedHash))
            {
                problems.Add((expectedSeq, "the WAL hash does not match (tampered or corrupted externally)"));
            }
            else if (record.Supersedes >= expectedSeq)
            {
                problems.Add((expectedSeq, "it replaces a record that does not come before it"));
            }
            else
            {
                records.Add(record);
            }

            prevHash = storedHash.ToArray();
            pos += (int)frameLenLong;
            expectedSeq++;
        }

        long tailBytes = buf.Length - pos;
        return (records, problems, expectedSeq, tailBytes, prevHash, lastFrameOffset, prevOfLastHash, framesRead);
    }

    public (List<MemoryRecord> Records, List<(int Seq, string Reason)> Problems, int EndSeq, long TailBytes,
        byte[] LastHash, long ValidEndOffset) ScanFrom(
        long startOffset,
        int startSeq,
        ReadOnlySpan<byte> startPrevHash)
    {
        var d = ScanFromDetailed(startOffset, startSeq, startPrevHash);
        return (d.Records, d.Problems, d.EndSeq, d.TailBytes, d.LastHash, d.ValidEndOffset);
    }

    internal (List<MemoryRecord> Records, List<(int Seq, string Reason)> Problems, int EndSeq, long TailBytes,
        byte[] LastHash, long ValidEndOffset, long LastFrameOffset, byte[] PrevOfLastHash, int FramesRead)
        ScanFromDetailed(
        long startOffset,
        int startSeq,
        ReadOnlySpan<byte> startPrevHash)
    {
        var records = new List<MemoryRecord>();
        var problems = new List<(int Seq, string Reason)>();
        var prevHash = startPrevHash.Length == HashBytes ? startPrevHash.ToArray() : new byte[HashBytes];
        var prevOfLastHash = new byte[HashBytes];
        long lastFrameOffset = -1;
        var framesRead = 0;

        if (!File.Exists(WalPath))
        {
            return (records, problems, startSeq, 0, prevHash, 0, lastFrameOffset, prevOfLastHash, framesRead);
        }

        using var fs = new FileStream(WalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var totalLen = fs.Length;
        if (startOffset < HeaderBytes || startOffset > totalLen)
        {
            return ScanFullForTailCompat();
        }

        var rem = (int)(totalLen - startOffset);
        if (rem == 0)
        {
            return (records, problems, startSeq, 0, prevHash, startOffset, lastFrameOffset, prevOfLastHash, framesRead);
        }

        fs.Seek(startOffset, SeekOrigin.Begin);
        var buf = new byte[rem];
        fs.ReadExactly(buf);

        var pos = 0;
        var expectedSeq = startSeq;
        while (NextFrame(buf, ref pos, ref expectedSeq, startOffset, problems, out var payloadLen, out var resynced))
        {
            var frameLenLong = 4L + payloadLen + HashBytes + 4L;
            var payloadSpan = buf.AsSpan(pos + 4, (int)payloadLen);
            var storedHash = buf.AsSpan(pos + 4 + (int)payloadLen, HashBytes);

            lastFrameOffset = startOffset + pos;
            prevOfLastHash = (byte[])prevHash.Clone();
            framesRead++;

            var computedHash = ComputeChainHash(prevHash, payloadSpan);
            MemoryRecord? record;
            try
            {
                record = DecodePayload(payloadSpan);
                record.Hash = ToHex(storedHash);
            }
            catch (Exception ex)
            {
                problems.Add((expectedSeq, "unreadable WAL frame: " + ex.Message));
                prevHash = storedHash.ToArray();
                pos += (int)frameLenLong;
                expectedSeq++;
                continue;
            }

            if (record.Seq != expectedSeq)
            {
                problems.Add((
                    expectedSeq,
                    $"the record number is {record.Seq}, but this is place {expectedSeq} (reordered or removed)"));
            }
            else if (!resynced && !computedHash.AsSpan().SequenceEqual(storedHash))
            {
                problems.Add((expectedSeq, "the WAL hash does not match (tampered or corrupted externally)"));
            }
            else if (record.Supersedes >= expectedSeq)
            {
                problems.Add((expectedSeq, "it replaces a record that does not come before it"));
            }
            else
            {
                records.Add(record);
            }

            prevHash = storedHash.ToArray();
            pos += (int)frameLenLong;
            expectedSeq++;
        }

        long tailBytes = buf.Length - pos;
        return (
            records, problems, expectedSeq, tailBytes, prevHash, startOffset + pos, lastFrameOffset, prevOfLastHash,
            framesRead);

        (List<MemoryRecord>, List<(int Seq, string Reason)>, int, long, byte[], long, long, byte[], int)
            ScanFullForTailCompat()
        {
            var full = ScanDetailed();
            return (
                full.Records, full.Problems, full.Total, full.TailBytes, full.LastHash, totalLen - full.TailBytes,
                full.LastFrameOffset, full.PrevOfLastHash, full.FramesRead);
        }
    }

    private const uint MaxPayloadBytes = 16 * 1024 * 1024;

    // Smallest frame that can hold a record: length, the 4-byte record number, hash, trailer.
    private const int MinFrameBytes = 4 + 4 + HashBytes + 4;

    /// <summary>True when a whole frame (length in range, inside the buffer, trailer equal to the length) starts at
    /// <paramref name="pos"/>.</summary>
    private static bool FrameFits(ReadOnlySpan<byte> buf, int pos, out uint payloadLen)
    {
        payloadLen = 0;
        if (pos + 4 > buf.Length) return false;
        payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(pos, 4));
        if (payloadLen == 0 || payloadLen > MaxPayloadBytes
            || pos + 4L + payloadLen + HashBytes + 4L > buf.Length) return false;
        return BinaryPrimitives.ReadUInt32LittleEndian(
            buf.Slice(pos + 4 + (int)payloadLen + HashBytes, 4)) == payloadLen;
    }

    /// <summary>
    /// Moves to the next frame. Past a damaged length it searches forward for the next frame whose record decodes and
    /// whose number is plausible, and reports the skipped records, so one bad length no longer hides the rest of the
    /// log.
    /// </summary>
    private static bool NextFrame(ReadOnlySpan<byte> buf, ref int pos, ref int expectedSeq, long baseOffset,
        List<(int Seq, string Reason)>? problems, out uint payloadLen, out bool resynced)
    {
        resynced = false;
        if (FrameFits(buf, pos, out payloadLen)) return true;

        for (var p = pos + 1; p + MinFrameBytes <= buf.Length; p++)
        {
            if (!FrameFits(buf, p, out payloadLen)) continue;
            int seq;
            try
            {
                seq = DecodePayload(buf.Slice(p + 4, (int)payloadLen)).Seq;
            }
            catch (Exception ex) when (
                ex is EndOfStreamException or InvalidDataException or FormatException or OverflowException)
            {
                continue;
            }

            if (seq < expectedSeq || seq - expectedSeq > (p - pos) / MinFrameBytes + 1) continue;

            if (problems is not null)
            {
                var where = $"a damaged WAL frame at byte {baseOffset + pos} ({p - pos} bytes skipped)";
                if (seq == expectedSeq) problems.Add((seq, where + " comes before it"));
                for (var lost = expectedSeq; lost < seq; lost++) problems.Add((lost, "lost in " + where));
            }

            expectedSeq = seq;
            pos = p;
            resynced = true;
            return true;
        }

        payloadLen = 0;
        return false;
    }
}

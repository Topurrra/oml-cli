using System.Runtime.InteropServices;

namespace OmlSearch.Index;

/// <summary>
/// How big one built segment may be for the memory a machine has free. Building a segment keeps the postings, the
/// vocabulary and the documents of the whole segment in memory until the file is written.
/// </summary>
/// <remarks>
/// S12 measured the whole <c>omlsearch index --split N</c> process (default options: typo table on; peak working set
/// and peak commit polled every 200 ms; the callers' document strings, 2 bytes per character, included) on Wikipedia,
/// all-unique random words, millions of tiny documents, one document per file, Cyrillic and CJK text, and repeated
/// words. The peak is not proportional to the segment. It climbs to a plateau of about 2.0 GiB and stays there:
/// Wikipedia 10M characters 0.71 GiB, 20M 1.07, 100M 1.95, 300M 1.96; the worst corpora are at the plateau by 10-20M
/// characters (CJK 10M 1.96, Cyrillic 20M 1.98, tiny documents 20M 1.96 and 60M 2.00, all-unique 35M 1.99). A segment
/// file is at most 2 GB (<see cref="IncrementalSearchStore"/> closes a segment early before it would pass that), which
/// is why the plateau holds for text whose index is large for its size.
/// The model, from those numbers: predicted peak of a segment of 10 million characters or more is the plateau,
/// <see cref="PlateauBytes"/> (2.0 GiB, the worst measured) times <see cref="PlateauMargin"/> (1.25), whatever the
/// size. Where a quarter of the free memory holds that (free memory of about 10 GiB or more) the segment is the
/// 300 million default: a smaller one would not lower the worst-case peak. Below that the plateau cannot be avoided by
/// any size above the floor for the worst corpora, and the rule shrinks the segment by a model fitted in S14.
/// S14 measured the same process (CLI, default options, 130M characters of Wikipedia as 11,619 files, peak working set
/// of 2 builds each) below the plateau: segments of 10M characters 0.40 / 0.41 GiB, 16M 0.62 / 0.57, 32M 0.95 / 1.01,
/// 65M 1.75 / 1.77, 130M 1.88 / 1.86 (plateau). Up to 65M it is a line: a fixed part of 0.18 GiB plus 26.2 bytes per
/// character (least squares, every point within 0.03 GiB). The rule uses <see cref="FixedBytes"/> = 0.2 GiB and
/// <see cref="BytesPerChar"/> = 30 (about 10 to 15% over the fit), so that a build peaks at no more than a
/// quarter of the free memory: segment characters = (free / 4 - 0.2 GiB) / 30. The old step (33 bytes per character,
/// no fixed part) let a build peak at 30% of free memory at 2 GiB free and 27% at 3 GiB; it was right from 4 GiB up.
/// S15b measured text with many different terms per character, which S14 did not (CLI, AOT, peak working set, 2 builds
/// each, segments of every size from 250k characters up). The line above is Wikipedia's. The build memory per
/// character is about 13 bytes (AOT) for Wikipedia, 21 for Wikipedia with an id and a CJK sentence per paragraph, 50
/// for log lines with 32-hex hashes, 140 for random 8-hex words, 330 for random 11-letter identifiers, 750 for CJK
/// text (a segment of 1M CJK characters peaks at 0.70 GiB, 2M at 1.45 GiB): it follows the distinct terms (about 900
/// bytes each: the vocabulary, its per-worker copies, the postings and term dictionary) and the typo-table keys of the
/// eligible words (about 40 bytes each). <see cref="TermDensitySampler"/> measures the three densities on the first 2M
/// characters of the input; <see cref="BytesPerCharFor"/> adds their fitted cost above Wikipedia's densities to the 30
/// bytes; the same formula as before then sizes the segment. Text no denser than Wikipedia gets the S14 size
/// exactly. The build also runs a full collection after each segment
/// (<see cref="IncrementalSearchStore.CollectAfterSegment"/>): without it the collector let the finished segment's
/// arrays pile up beside the next one's (6M CJK characters in segments of 1M peaked at 1.28 GiB instead of 0.70).
/// </remarks>
public static class BuildMemory
{
    /// <summary>
    /// Build memory per input character the rule assumes below the plateau (fitted, with a margin; see the type
    /// remarks).
    /// </summary>
    public const double BytesPerChar = 30;

    /// <summary>Build memory a segment needs whatever its size (fitted: 0.18 GiB, rounded up to 0.2 GiB).</summary>
    public const long FixedBytes = 214_748_365;

    /// <summary>The worst build peak measured for a segment of 10M characters or more: 2.0 GiB.</summary>
    public const long PlateauBytes = 2L << 30;

    /// <summary>Safety factor on <see cref="PlateauBytes"/> for corpora worse than the ones measured.</summary>
    public const double PlateauMargin = 1.25;

    /// <summary>The share of the free physical memory one segment build may peak at.</summary>
    public const double FreeMemoryShare = 0.25;

    /// <summary>
    /// The smallest automatic segment, 10 million characters, so a nearly full machine does not get thousands of tiny
    /// segments.
    /// </summary>
    public const long MinSplitChars = 10_000_000;

    /// <summary>
    /// The automatic segment size: 300 million characters when a quarter of the free memory holds the predicted peak
    /// (<see cref="PlateauBytes"/> times <see cref="PlateauMargin"/>), else <c>(free * 0.25 - FixedBytes) / 30</c>
    /// characters, never below <see cref="MinSplitChars"/>. A non-positive <paramref name="availableBytes"/> (unknown)
    /// gives the default.
    /// </summary>
    public static long ChooseSplitChars(long availableBytes) => ChooseSplitChars(availableBytes, TextDensity.Normal);

    /// <summary>
    /// Wikipedia-like text stays at or below these densities (measured 0.015, 0.48, 0.11): up to them
    /// <see cref="BytesPerChar"/> is unchanged.
    /// </summary>
    public const double NormalTermsPerChar = 0.02, NormalSymKeysPerChar = 0.8, NormalTermCharsPerChar = 0.2;

    /// <summary>
    /// Extra build bytes per character for each unit of density above the normal one (fitted in S15b, see the type
    /// remarks).
    /// </summary>
    public const double BytesPerTerm = 700, BytesPerSymKey = 37, BytesPerTermChar = 133;

    /// <summary>
    /// Safety factor on the extra bytes per character of dense text (fitted to the measured slopes, which it covers by
    /// 2 to 10%).
    /// </summary>
    public const double DensityMargin = 1.1;

    /// <summary>
    /// The smallest automatic segment of dense text (more terms per character than
    /// <see cref="NormalTermsPerChar"/> and the like): 500,000 characters.
    /// </summary>
    public const long MinDenseSplitChars = 500_000;

    /// <summary>
    /// Build memory per input character for text of this density: <see cref="BytesPerChar"/> for text no denser than
    /// Wikipedia, else that plus <see cref="DensityMargin"/> times the fitted cost of the terms, typo-table keys and
    /// term characters above the normal density.
    /// </summary>
    public static double BytesPerCharFor(TextDensity density)
    {
        var extra = BytesPerTerm * Math.Max(0, density.TermsPerChar - NormalTermsPerChar)
                    + BytesPerSymKey * Math.Max(0, density.SymKeysPerChar - NormalSymKeysPerChar)
                    + BytesPerTermChar * Math.Max(0, density.TermCharsPerChar - NormalTermCharsPerChar);
        return BytesPerChar + DensityMargin * extra;
    }

    /// <summary>
    /// The automatic segment size for text of the given density. For <see cref="TextDensity.Normal"/> (and any text no
    /// denser than <see cref="NormalTermsPerChar"/> and the other normal densities) this is exactly the rule of
    /// <see cref="ChooseSplitChars(long)"/>. Denser text uses <see cref="BytesPerCharFor"/> in the same formula and
    /// may go down to <see cref="MinDenseSplitChars"/>.
    /// </summary>
    public static long ChooseSplitChars(long availableBytes, TextDensity density)
    {
        if (availableBytes <= 0)
        {
            return IncrementalSearchStore.DefaultSegmentSplitChars;
        }

        if (availableBytes * FreeMemoryShare >= PlateauBytes * PlateauMargin)
        {
            return IncrementalSearchStore.DefaultSegmentSplitChars;
        }

        var bytesPerChar = BytesPerCharFor(density);
        var chars = (long)((availableBytes * FreeMemoryShare - FixedBytes) / bytesPerChar);
        var floor = bytesPerChar > BytesPerChar ? MinDenseSplitChars : MinSplitChars;
        return Math.Clamp(chars, floor, IncrementalSearchStore.DefaultSegmentSplitChars);
    }

    /// <summary>
    /// The build peak the rule plans for a segment of <paramref name="chars"/> characters of this density: fixed part
    /// plus bytes per character.
    /// </summary>
    public static double PlannedPeakBytes(long chars, TextDensity density) =>
        FixedBytes + chars * BytesPerCharFor(density);

    /// <summary>
    /// Physical memory free right now (including what Windows holds as reusable cache), never more than the memory
    /// this process may use (a container limit). 0 when it cannot be told.
    /// </summary>
    public static long AvailablePhysicalBytes()
    {
        long limit = 0;
        try
        {
            limit = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        }
        catch (Exception) { } // broad on purpose: a runtime probe; any failure means "limit unknown" (0)

        long free = 0;
        if (OperatingSystem.IsWindows())
        {
            var s = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref s) != 0)
            {
                free = (long)Math.Min(s.AvailPhys, long.MaxValue);
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            free = ReadLinuxAvailable();
        }

        if (free <= 0)
        {
            return Math.Max(0, limit);
        }

        return limit > 0 ? Math.Min(free, limit) : free;
    }

    private static long ReadLinuxAvailable()
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                {
                    var digits = new string(line.Where(char.IsAsciiDigit).ToArray());
                    return long.TryParse(digits, System.Globalization.CultureInfo.InvariantCulture, out var kb)
                        ? kb * 1024
                        : 0;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // no /proc/meminfo: 0

        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern int GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}

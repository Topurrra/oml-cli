using System.Globalization;

namespace OmlSearch.Ingestion;

/// <summary>
/// What a folder scan did, filled in by <see cref="FolderScanner"/> while it runs (counters can be read from another
/// thread for progress) and complete once the documents have been enumerated: files and bytes read, and, when a file
/// or size limit stopped the scan, how much was left out.
/// </summary>
public sealed class FolderScanReport
{
    private long _filesRead;
    private long _bytesRead;

    /// <summary>Files read so far (a file the extractor splits into several documents counts once).</summary>
    public long FilesRead => Volatile.Read(ref _filesRead);

    /// <summary>Bytes of the files read so far.</summary>
    public long BytesRead => Volatile.Read(ref _bytesRead);

    /// <summary>True when the file-count limit left files out.</summary>
    public bool FileLimitHit { get; internal set; }

    /// <summary>True when the byte limit stopped the scan before the last file.</summary>
    public bool SizeLimitHit { get; internal set; }

    /// <summary>Supported files that were not read because a limit stopped the scan.</summary>
    public long FilesLeftOut { get; internal set; }

    /// <summary>Bytes of those files.</summary>
    public long BytesLeftOut { get; internal set; }

    public bool Truncated => FileLimitHit || SizeLimitHit;

    internal void AddRead(long bytes)
    {
        Interlocked.Increment(ref _filesRead);
        Interlocked.Add(ref _bytesRead, bytes);
    }

    /// <summary>
    /// One warning line for a truncated scan: which limit stopped it, how much was left out, and the exact flag that
    /// raises it. <paramref name="maxFiles"/> and <paramref name="maxBytes"/> are the limits that applied;
    /// <paramref name="limitsAreDefaults"/> says whether the user did not set them (the message then names the
    /// default). Null when nothing was left out.
    /// </summary>
    public string? DescribeTruncation(long maxFiles, long maxBytes, bool limitsAreDefaults)
    {
        if (!Truncated)
        {
            return null;
        }

        var inv = CultureInfo.InvariantCulture;
        var left =
            $"{FilesLeftOut.ToString("N0", inv)} more file(s), about {ByteSize.Format(BytesLeftOut)}, were not indexed";
        string limit, fix;
        if (FileLimitHit)
        {
            var needed = FilesRead + FilesLeftOut;
            limit = limitsAreDefaults
                ? $"the default limit of {maxFiles.ToString("N0", inv)} files"
                : $"--max-files {maxFiles.ToString("N0", inv)}";
            fix = $"Raise it with --max-files {needed.ToString(inv)}";
        }
        else
        {
            var needed = BytesRead + BytesLeftOut;
            limit = limitsAreDefaults
                ? $"the default limit of {ByteSize.Format(maxBytes)}"
                : $"--max-size {ByteSize.Format(maxBytes)}";
            fix = $"Raise it with --max-size {needed.ToString(inv)} (bytes; 2GB style sizes work too)";
        }

        return $"stopped at {limit}: {left}. {fix}.";
    }
}

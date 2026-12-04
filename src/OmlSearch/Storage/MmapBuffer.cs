using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace OmlSearch.Storage;

/// <summary>
/// Read-only contiguous byte view over either a memory-mapped file or an in-memory buffer.
/// </summary>
internal sealed unsafe class MmapBuffer : IDisposable
{
    private readonly byte[]? _backingArray;
    private GCHandle _pinnedHandle;
    private readonly FileStream? _stream;
    private readonly MemoryMappedFile? _mmf;
    private readonly MemoryMappedViewAccessor? _accessor;
    private byte* _ptr;
    private bool _pointerAcquired;
    private bool _disposed;

    private MmapBuffer(byte[] backingArray)
    {
        _backingArray = backingArray;
        Length = backingArray.Length;
        if (backingArray.Length > 0)
        {
            _pinnedHandle = GCHandle.Alloc(backingArray, GCHandleType.Pinned);
            _ptr = (byte*)_pinnedHandle.AddrOfPinnedObject();
        }
    }

    private MmapBuffer(FileStream stream, MemoryMappedFile mmf, MemoryMappedViewAccessor accessor, long length)
    {
        _stream = stream;
        _mmf = mmf;
        _accessor = accessor;
        Length = length;
        byte* p = null;
        accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
        _ptr = p + accessor.PointerOffset;
        _pointerAcquired = true;
    }

    public long Length { get; }

    public ReadOnlySpan<byte> Span
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Length == 0 || _ptr == null)
            {
                return ReadOnlySpan<byte>.Empty;
            }

            if (Length > int.MaxValue)
            {
                throw new NotSupportedException("Segment files over 2 GB require chunked slicing.");
            }

            return new ReadOnlySpan<byte>(_ptr, (int)Length);
        }
    }

    public ReadOnlySpan<byte> Slice(long offset, int length)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (offset < 0 || length < 0 || offset + length > Length)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        if (length == 0)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        return new ReadOnlySpan<byte>(_ptr + offset, length);
    }

    public static MmapBuffer FromBytes(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return new MmapBuffer(bytes);
    }

    public static MmapBuffer OpenFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var full = Path.GetFullPath(path);
        var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = stream.Length;
        if (length == 0)
        {
            stream.Dispose();
            return new MmapBuffer([]);
        }

        MemoryMappedFile? mmf = null;
        MemoryMappedViewAccessor? accessor = null;
        try
        {
            mmf = MemoryMappedFile.CreateFromFile(
                stream,
                mapName: null,
                capacity: 0,
                MemoryMappedFileAccess.Read,
                HandleInheritability.None,
                leaveOpen: false);
            accessor = mmf.CreateViewAccessor(0, length, MemoryMappedFileAccess.Read);
            return new MmapBuffer(stream, mmf, accessor, length);
        }
        catch
        {
            accessor?.Dispose();
            mmf?.Dispose();
            stream.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_pointerAcquired && _accessor is not null)
        {
            _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            _pointerAcquired = false;
        }

        _accessor?.Dispose();
        _mmf?.Dispose();
        _stream?.Dispose();

        if (_pinnedHandle.IsAllocated)
        {
            _pinnedHandle.Free();
        }

        _ptr = null;
        GC.KeepAlive(_backingArray);
    }
}

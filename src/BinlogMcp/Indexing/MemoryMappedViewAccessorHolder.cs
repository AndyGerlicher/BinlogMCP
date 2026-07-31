using System.IO.MemoryMappedFiles;

namespace BinlogMcp.Indexing;

/// <summary>
/// Owns a memory-mapped view of a sidecar file and the acquired pointer into it.
/// </summary>
/// <remarks>
/// The pointer stays acquired for the lifetime of the holder so that query paths never pay for
/// re-acquiring it. Because the mapping is read-only and the file is published atomically, the pages
/// behind it are immutable and safe to read from any thread.
/// </remarks>
internal sealed unsafe class MemoryMappedViewAccessorHolder : IDisposable
{
    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private byte* _pointer;
    private bool _disposed;

    private MemoryMappedViewAccessorHolder(MemoryMappedFile file, MemoryMappedViewAccessor view, byte* pointer)
    {
        _file = file;
        _view = view;
        _pointer = pointer;
    }

    /// <summary>Base pointer of the mapped file.</summary>
    public byte* Pointer => _pointer;

    /// <summary>Maps <paramref name="path"/> read-only for the lifetime of the returned holder.</summary>
    public static MemoryMappedViewAccessorHolder Open(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        MemoryMappedFile? file = null;
        MemoryMappedViewAccessor? view = null;

        try
        {
            file = MemoryMappedFile.CreateFromFile(
                stream, mapName: null, capacity: 0,
                MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);

            view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);

            byte* pointer = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
            return new MemoryMappedViewAccessorHolder(file, view, pointer);
        }
        catch
        {
            view?.Dispose();
            file?.Dispose();
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Releases the pointer and the mapping.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_pointer is not null)
        {
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _pointer = null;
        }

        _view.Dispose();
        _file.Dispose();
    }
}

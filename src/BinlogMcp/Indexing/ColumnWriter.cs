using System.Buffers;
using System.Runtime.InteropServices;

namespace BinlogMcp.Indexing;

/// <summary>
/// Append-only writer for one index section, buffering blittable values and spilling them to a
/// temporary file.
/// </summary>
/// <typeparam name="T">The unmanaged element type stored in this section.</typeparam>
/// <remarks>
/// Sections are written straight through to disk during the streaming pass so that peak memory stays
/// at the binlog reader's floor rather than growing with the size of the index. The buffer is rented
/// from <see cref="ArrayPool{T}"/> and reused, so the hot append path allocates nothing.
/// </remarks>
internal sealed class ColumnWriter<T> : IDisposable where T : unmanaged
{
    private const int DefaultCapacity = 1 << 16;

    private readonly FileStream _stream;
    private readonly T[] _buffer;
    private int _count;
    private long _total;
    private bool _disposed;

    /// <summary>Creates a writer that spills to <paramref name="path"/>.</summary>
    public ColumnWriter(string path, int capacity = DefaultCapacity)
    {
        Path = path;
        _buffer = ArrayPool<T>.Shared.Rent(capacity);
        _stream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 0,
            FileOptions.SequentialScan);
    }

    /// <summary>Path of the temporary spill file backing this section.</summary>
    public string Path { get; }

    /// <summary>Number of elements appended so far.</summary>
    public long Count => _total;

    /// <summary>Appends a single value.</summary>
    public void Add(T value)
    {
        if (_count == _buffer.Length)
            Flush();

        _buffer[_count++] = value;
        _total++;
    }

    /// <summary>Appends a contiguous run of values.</summary>
    public void AddRange(ReadOnlySpan<T> values)
    {
        foreach (var value in values)
            Add(value);
    }

    /// <summary>Writes any buffered values to disk.</summary>
    public void Flush()
    {
        if (_count > 0)
        {
            _stream.Write(MemoryMarshal.AsBytes(_buffer.AsSpan(0, _count)));
            _count = 0;
        }

        _stream.Flush();
    }

    /// <summary>Flushes and closes the spill file, leaving it on disk for the final assembly step.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Flush();
        _stream.Dispose();
        ArrayPool<T>.Shared.Return(_buffer);
    }
}

/// <summary>
/// Append-only writer for a raw byte section, used for the packed UTF-8 string blob and the embedded
/// source archive.
/// </summary>
internal sealed class BlobWriter : IDisposable
{
    private readonly FileStream _stream;
    private bool _disposed;

    /// <summary>Creates a writer that spills to <paramref name="path"/>.</summary>
    public BlobWriter(string path)
    {
        Path = path;
        _stream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 1 << 20,
            FileOptions.SequentialScan);
    }

    /// <summary>Path of the temporary spill file backing this section.</summary>
    public string Path { get; }

    /// <summary>Number of bytes appended so far.</summary>
    public long Length { get; private set; }

    /// <summary>Appends raw bytes.</summary>
    public void Write(ReadOnlySpan<byte> bytes)
    {
        _stream.Write(bytes);
        Length += bytes.Length;
    }

    /// <summary>Flushes and closes the spill file.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _stream.Flush();
        _stream.Dispose();
    }
}

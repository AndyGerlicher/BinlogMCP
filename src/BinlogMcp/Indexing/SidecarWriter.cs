using System.IO.Hashing;
using System.Runtime.InteropServices;

namespace BinlogMcp.Indexing;

/// <summary>
/// Identity of the binlog an index was built from, used to decide whether a sidecar is still valid.
/// </summary>
/// <param name="Length">Length of the binlog in bytes.</param>
/// <param name="LastWriteUtcTicks">Last write time of the binlog, in UTC ticks.</param>
/// <param name="ContentHash">Hash of a sample of the binlog's bytes.</param>
public readonly record struct SourceIdentity(long Length, long LastWriteUtcTicks, ulong ContentHash)
{
    /// <summary>
    /// Computes the identity of <paramref name="path"/>, hashing the head, middle and tail of the file
    /// rather than the whole thing so validation stays effectively instant on multi-gigabyte logs.
    /// </summary>
    public static SourceIdentity Compute(string path)
    {
        var info = new FileInfo(path);
        var hash = new XxHash3();

        Span<byte> lengthBytes = stackalloc byte[8];
        BitConverter.TryWriteBytes(lengthBytes, info.Length);
        hash.Append(lengthBytes);

        const int SampleSize = 64 * 1024;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var buffer = new byte[SampleSize];
            long[] positions = [0, Math.Max(0, info.Length / 2 - SampleSize / 2), Math.Max(0, info.Length - SampleSize)];
            foreach (var position in positions)
            {
                stream.Position = position;
                var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                hash.Append(buffer.AsSpan(0, read));
            }
        }

        return new SourceIdentity(info.Length, info.LastWriteTimeUtc.Ticks, hash.GetCurrentHashAsUInt64());
    }
}

/// <summary>Build-level facts stored directly in the sidecar header.</summary>
public struct IndexHeaderInfo
{
    /// <summary>Ticks at which the build started.</summary>
    public long BuildStartTicks;

    /// <summary>Ticks at which the build finished.</summary>
    public long BuildEndTicks;

    /// <summary>1 when the build succeeded, 0 when it failed, -1 when unknown.</summary>
    public int BuildSucceeded;

    /// <summary>True when the binlog ended without an end-of-file marker.</summary>
    public bool Truncated;

    /// <summary>Number of records read from the binlog.</summary>
    public long RecordCount;
}

/// <summary>
/// Assembles spilled section files into the final sidecar and publishes it atomically.
/// </summary>
internal static class SidecarWriter
{
    private const int FlagTruncated = 1;

    /// <summary>
    /// Concatenates <paramref name="sections"/> into <paramref name="destinationPath"/>, writing the
    /// header and section table first and padding each section to the format's alignment.
    /// </summary>
    /// <remarks>
    /// The file is built under a temporary name and moved into place only once it is complete, so a
    /// crashed or cancelled index build can never leave a partially written sidecar that a later run
    /// would mistake for valid.
    /// </remarks>
    public static void Write(
        string destinationPath,
        SourceIdentity identity,
        IndexHeaderInfo info,
        IReadOnlyDictionary<IndexSection, SectionSource> sections)
    {
        var tempPath = destinationPath + ".tmp" + Environment.ProcessId.ToString();
        var table = new SectionEntry[IndexFormat.SectionCount];

        try
        {
            using (var output = new FileStream(
                       tempPath, FileMode.Create, FileAccess.Write, FileShare.None,
                       bufferSize: 1 << 20, FileOptions.SequentialScan))
            {
                var tableBytes = IndexFormat.SectionCount * Marshal.SizeOf<SectionEntry>();
                var dataStart = Align(IndexFormat.HeaderSize + tableBytes);
                output.SetLength(0);
                output.Position = dataStart;

                foreach (var (section, source) in sections)
                {
                    var offset = output.Position;
                    long length;

                    if (source.FilePath is not null)
                    {
                        using var input = new FileStream(
                            source.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                            bufferSize: 1 << 20, FileOptions.SequentialScan);
                        input.CopyTo(output, 1 << 20);
                        length = input.Length;
                    }
                    else
                    {
                        output.Write(source.Bytes.Span);
                        length = source.Bytes.Length;
                    }

                    table[(int)section] = new SectionEntry
                    {
                        Offset = offset,
                        Length = length,
                        Count = source.Count
                    };

                    Pad(output);
                }

                output.Position = 0;
                WriteHeader(output, identity, info);
                output.Write(MemoryMarshal.AsBytes(table.AsSpan()));
            }

            File.Move(tempPath, destinationPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    private static void WriteHeader(Stream output, SourceIdentity identity, IndexHeaderInfo info)
    {
        Span<byte> header = stackalloc byte[IndexFormat.HeaderSize];
        header.Clear();

        var cursor = header;
        Write(ref cursor, IndexFormat.Magic);
        Write(ref cursor, IndexFormat.FormatVersion);
        Write(ref cursor, IndexFormat.SectionCount);
        Write(ref cursor, info.BuildSucceeded);
        Write(ref cursor, identity.Length);
        Write(ref cursor, identity.LastWriteUtcTicks);
        Write(ref cursor, identity.ContentHash);
        Write(ref cursor, info.BuildStartTicks);
        Write(ref cursor, info.BuildEndTicks);
        Write(ref cursor, info.RecordCount);
        Write(ref cursor, info.Truncated ? FlagTruncated : 0);

        output.Write(header);
    }

    private static void Write<T>(ref Span<byte> cursor, T value) where T : unmanaged
    {
        MemoryMarshal.Write(cursor, in value);
        cursor = cursor[Marshal.SizeOf<T>()..];
    }

    private static void Pad(Stream output)
    {
        var remainder = (int)(output.Position % IndexFormat.SectionAlignment);
        if (remainder == 0)
            return;

        Span<byte> padding = stackalloc byte[IndexFormat.SectionAlignment];
        padding.Clear();
        output.Write(padding[..(IndexFormat.SectionAlignment - remainder)]);
    }

    private static long Align(long value)
    {
        var remainder = value % IndexFormat.SectionAlignment;
        return remainder == 0 ? value : value + (IndexFormat.SectionAlignment - remainder);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // A leftover temp file is harmless; it will be overwritten by the next build.
        }
        catch (UnauthorizedAccessException)
        {
            // Same as above.
        }
    }
}

/// <summary>Where the bytes of one section come from, plus its logical element count.</summary>
public readonly struct SectionSource
{
    private SectionSource(string? filePath, ReadOnlyMemory<byte> bytes, long count)
    {
        FilePath = filePath;
        Bytes = bytes;
        Count = count;
    }

    /// <summary>Spill file holding the section's bytes, or <see langword="null"/> when inline.</summary>
    public string? FilePath { get; }

    /// <summary>Inline bytes for small sections.</summary>
    public ReadOnlyMemory<byte> Bytes { get; }

    /// <summary>Number of logical elements in the section.</summary>
    public long Count { get; }

    /// <summary>Creates a section sourced from a spill file.</summary>
    public static SectionSource FromFile(string path, long count) => new(path, default, count);

    /// <summary>Creates a section sourced from an in-memory buffer.</summary>
    public static SectionSource FromBytes(ReadOnlyMemory<byte> bytes, long count) => new(null, bytes, count);
}

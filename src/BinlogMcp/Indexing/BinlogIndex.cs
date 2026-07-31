using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BinlogMcp.Indexing;

/// <summary>
/// A typed, random-access view over one index section held in a memory-mapped file.
/// </summary>
/// <typeparam name="T">The unmanaged element type of the section.</typeparam>
/// <remarks>
/// This exists instead of <see cref="ReadOnlySpan{T}"/> because a span's length is an <see cref="int"/>,
/// and the string blob for a large binlog comfortably exceeds two billion bytes. Element access is a
/// bounds check plus a pointer read, so scanning a column is as fast as scanning an array.
/// </remarks>
public readonly unsafe struct Column<T> where T : unmanaged
{
    private readonly T* _pointer;

    internal Column(T* pointer, long count)
    {
        _pointer = pointer;
        Count = count;
    }

    /// <summary>Number of elements in the section.</summary>
    public long Count { get; }

    /// <summary>Whether the section is absent or empty.</summary>
    public bool IsEmpty => Count == 0;

    /// <summary>Reads the element at <paramref name="index"/>.</summary>
    public T this[long index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((ulong)index >= (ulong)Count)
                throw new ArgumentOutOfRangeException(nameof(index));
            return _pointer[index];
        }
    }

    /// <summary>
    /// Returns a span over a slice of the column, for hot loops that want to avoid per-element bounds
    /// checks. The slice must fit in an <see cref="int"/>.
    /// </summary>
    public ReadOnlySpan<T> Slice(long start, int length)
    {
        if (start < 0 || length < 0 || start + length > Count)
            throw new ArgumentOutOfRangeException(nameof(start));
        return new ReadOnlySpan<T>(_pointer + start, length);
    }

    /// <summary>Enumerates the column as a sequence of values.</summary>
    public IEnumerable<T> AsEnumerable()
    {
        for (long i = 0; i < Count; i++)
            yield return this[i];
    }
}

/// <summary>
/// Read-only, memory-mapped view over a binlog sidecar index.
/// </summary>
/// <remarks>
/// Opening an index is a file mapping plus a handful of pointer casts: because the on-disk layout is
/// the in-memory layout, there is no deserialization step regardless of index size. Instances are
/// immutable and safe to query concurrently; per-query scratch state lives in the query helpers.
/// </remarks>
public sealed unsafe class BinlogIndex : IDisposable
{
    private readonly MemoryMappedViewAccessorHolder _holder;
    private readonly SectionEntry[] _sections;
    private readonly byte* _base;

    private BinlogIndex(MemoryMappedViewAccessorHolder holder, byte* basePointer, SectionEntry[] sections, IndexHeader header, string binlogPath)
    {
        _holder = holder;
        _base = basePointer;
        _sections = sections;

        BinlogPath = binlogPath;
        BuildStartTicks = header.BuildStartTicks;
        BuildEndTicks = header.BuildEndTicks;
        BuildSucceeded = header.BuildSucceeded;
        Truncated = header.Truncated;
        RecordCount = header.RecordCount;

        StringOffsets = GetColumn<long>(IndexSection.StringOffsets);
        StringBlob = GetColumn<byte>(IndexSection.StringBlob);
        Projects = GetColumn<ProjectRecord>(IndexSection.Projects);
        Evaluations = GetColumn<EvaluationRecord>(IndexSection.Evaluations);
        Targets = GetColumn<TargetRecord>(IndexSection.Targets);
        Tasks = GetColumn<TaskRecord>(IndexSection.Tasks);
        Diagnostics = GetColumn<DiagnosticRecord>(IndexSection.Diagnostics);
        Items = GetColumn<ItemRecord>(IndexSection.Items);
        ItemMetadataOffsets = GetColumn<int>(IndexSection.ItemMetadataOffsets);
        ItemMetadata = GetColumn<int>(IndexSection.ItemMetadata);
        Properties = GetColumn<PropertyRecord>(IndexSection.Properties);
        Imports = GetColumn<ImportRecord>(IndexSection.Imports);
        EnvironmentVariables = GetColumn<EnvironmentRecord>(IndexSection.EnvironmentVariables);
        MessageFormatIds = GetColumn<int>(IndexSection.MessageFormatIds);
        MessageArgOffsets = GetColumn<int>(IndexSection.MessageArgOffsets);
        MessageArgs = GetColumn<int>(IndexSection.MessageArgs);
        MessageScopes = GetColumn<int>(IndexSection.MessageScopes);
        MessageTimestamps = GetColumn<long>(IndexSection.MessageTimestamps);
        MessageImportance = GetColumn<byte>(IndexSection.MessageImportance);
    }

    /// <summary>Path of the binlog this index was built from.</summary>
    public string BinlogPath { get; }

    /// <summary>Ticks at which the build started.</summary>
    public long BuildStartTicks { get; }

    /// <summary>Ticks at which the build finished.</summary>
    public long BuildEndTicks { get; }

    /// <summary>1 when the build succeeded, 0 when it failed, -1 when unknown.</summary>
    public int BuildSucceeded { get; }

    /// <summary>True when the binlog ended without an end-of-file marker.</summary>
    public bool Truncated { get; }

    /// <summary>Number of records read from the binlog.</summary>
    public long RecordCount { get; }

    /// <summary>Number of distinct interned strings.</summary>
    public long StringCount => Math.Max(0, StringOffsets.Count - 1);

    /// <summary>Number of message rows.</summary>
    public long MessageCount => MessageFormatIds.Count;

    /// <summary>CSR fences into <see cref="StringBlob"/>.</summary>
    public Column<long> StringOffsets { get; }

    /// <summary>Packed UTF-8 bytes of every interned string.</summary>
    public Column<byte> StringBlob { get; }

    /// <summary>Project build rows.</summary>
    public Column<ProjectRecord> Projects { get; }

    /// <summary>Project evaluation rows.</summary>
    public Column<EvaluationRecord> Evaluations { get; }

    /// <summary>Target execution and skip rows.</summary>
    public Column<TargetRecord> Targets { get; }

    /// <summary>Task execution rows.</summary>
    public Column<TaskRecord> Tasks { get; }

    /// <summary>Error and warning rows.</summary>
    public Column<DiagnosticRecord> Diagnostics { get; }

    /// <summary>Item rows.</summary>
    public Column<ItemRecord> Items { get; }

    /// <summary>CSR fences into <see cref="ItemMetadata"/>, counted in name/value pairs.</summary>
    public Column<int> ItemMetadataOffsets { get; }

    /// <summary>Flattened (name, value) string id pairs for item metadata.</summary>
    public Column<int> ItemMetadata { get; }

    /// <summary>Property assignment rows.</summary>
    public Column<PropertyRecord> Properties { get; }

    /// <summary>Resolved import rows.</summary>
    public Column<ImportRecord> Imports { get; }

    /// <summary>Environment variable read rows.</summary>
    public Column<EnvironmentRecord> EnvironmentVariables { get; }

    /// <summary>Format-string id per message. Scanned alone during search.</summary>
    public Column<int> MessageFormatIds { get; }

    /// <summary>CSR fences into <see cref="MessageArgs"/>.</summary>
    public Column<int> MessageArgOffsets { get; }

    /// <summary>String ids of message format arguments.</summary>
    public Column<int> MessageArgs { get; }

    /// <summary>Packed owning scope handle per message.</summary>
    public Column<int> MessageScopes { get; }

    /// <summary>Timestamp ticks per message.</summary>
    public Column<long> MessageTimestamps { get; }

    /// <summary>Message importance per message.</summary>
    public Column<byte> MessageImportance { get; }

    /// <summary>
    /// Raw bytes of the embedded ProjectImports zip archive, or an empty span when the log has none.
    /// </summary>
    /// <remarks>
    /// Captured during indexing so that reading an embedded source file costs a zip lookup rather than
    /// a full re-read of the binlog.
    /// </remarks>
    public ReadOnlySpan<byte> GetSourceArchive()
    {
        var entry = _sections[(int)IndexSection.SourceArchive];
        return entry.Length == 0 ? default : new ReadOnlySpan<byte>(_base + entry.Offset, (int)entry.Length);
    }

    /// <summary>Whether the index contains an embedded sources archive.</summary>
    public bool HasSourceArchive => _sections[(int)IndexSection.SourceArchive].Length > 0;

    /// <summary>
    /// Opens an existing sidecar, returning <see langword="null"/> when it is missing, unreadable, or
    /// no longer matches <paramref name="binlogPath"/>.
    /// </summary>
    public static BinlogIndex? TryOpen(string sidecarPath, string binlogPath, SourceIdentity identity)
    {
        if (!File.Exists(sidecarPath))
            return null;

        MemoryMappedViewAccessorHolder? holder = null;
        try
        {
            holder = MemoryMappedViewAccessorHolder.Open(sidecarPath);
            var basePointer = holder.Pointer;

            var header = Unsafe.ReadUnaligned<IndexHeader>(basePointer);
            if (header.Magic != IndexFormat.Magic ||
                header.FormatVersion != IndexFormat.FormatVersion ||
                header.SectionCount != IndexFormat.SectionCount ||
                header.SourceLength != identity.Length ||
                header.SourceLastWriteUtcTicks != identity.LastWriteUtcTicks ||
                header.SourceContentHash != identity.ContentHash)
            {
                holder.Dispose();
                return null;
            }

            var sections = new SectionEntry[IndexFormat.SectionCount];
            var tablePointer = basePointer + IndexFormat.HeaderSize;
            for (var i = 0; i < sections.Length; i++)
                sections[i] = Unsafe.ReadUnaligned<SectionEntry>(tablePointer + (i * Marshal.SizeOf<SectionEntry>()));

            return new BinlogIndex(holder, basePointer, sections, header, binlogPath);
        }
        catch (Exception) when (holder is not null)
        {
            holder.Dispose();
            return null;
        }
    }

    private Column<T> GetColumn<T>(IndexSection section) where T : unmanaged
    {
        var entry = _sections[(int)section];
        if (entry.Length == 0)
            return default;

        return new Column<T>((T*)(_base + entry.Offset), entry.Count);
    }

    /// <summary>
    /// Materializes the string with the given id, or <see langword="null"/> for
    /// <see cref="IndexFormat.NullStringId"/>.
    /// </summary>
    public string? GetString(int id)
    {
        if (id < 0 || id >= StringCount)
            return null;

        var start = StringOffsets[id];
        var end = StringOffsets[id + 1];
        var length = (int)(end - start);
        return length == 0 ? string.Empty : System.Text.Encoding.UTF8.GetString(_base + _sections[(int)IndexSection.StringBlob].Offset + start, length);
    }

    /// <summary>Returns the raw UTF-8 bytes of the string with the given id.</summary>
    public ReadOnlySpan<byte> GetUtf8(int id)
    {
        if (id < 0 || id >= StringCount)
            return default;

        var start = StringOffsets[id];
        var end = StringOffsets[id + 1];
        return new ReadOnlySpan<byte>(_base + _sections[(int)IndexSection.StringBlob].Offset + start, (int)(end - start));
    }

    /// <summary>
    /// Formats message <paramref name="index"/> from its stored format string and arguments.
    /// </summary>
    /// <remarks>
    /// This is the only place message text is ever materialized, and it is called only for rows that
    /// survive filtering and paging.
    /// </remarks>
    public string? FormatMessage(long index)
    {
        var format = GetString(MessageFormatIds[index]);
        if (format is null)
            return null;

        var start = MessageArgOffsets[index];
        var end = MessageArgOffsets[index + 1];
        var count = end - start;
        if (count <= 0)
            return format;

        var arguments = new object?[count];
        for (var i = 0; i < count; i++)
            arguments[i] = GetString(MessageArgs[start + i]);

        try
        {
            return string.Format(System.Globalization.CultureInfo.CurrentCulture, format, arguments);
        }
        catch (FormatException)
        {
            // A handful of MSBuild messages carry literal braces without arguments. Returning the raw
            // format string is far better than failing the whole query.
            return format;
        }
    }

    /// <summary>Releases the memory mapping once every outstanding lease has been released.</summary>
    public void Dispose() => Release();

    private int _references = 1;

    /// <summary>
    /// Takes an additional reference so the mapping stays alive while a query is in flight.
    /// </summary>
    /// <remarks>
    /// Query paths read directly through a raw pointer into the mapped view. Unmapping while a tool is
    /// mid-scan would fault the process, so eviction only ever drops the cache's own reference.
    /// </remarks>
    public BinlogIndex AddRef()
    {
        Interlocked.Increment(ref _references);
        return this;
    }

    /// <summary>Drops one reference, unmapping the file when the last one goes away.</summary>
    public void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0)
            _holder.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct IndexHeader
    {
        public uint Magic;
        public int FormatVersion;
        public int SectionCount;
        public int BuildSucceeded;
        public long SourceLength;
        public long SourceLastWriteUtcTicks;
        public ulong SourceContentHash;
        public long BuildStartTicks;
        public long BuildEndTicks;
        public long RecordCount;
        public int Flags;

        public readonly bool Truncated => (Flags & 1) != 0;
    }
}

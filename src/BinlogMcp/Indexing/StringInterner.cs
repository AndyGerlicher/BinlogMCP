using System.Runtime.CompilerServices;
using System.Text;

namespace BinlogMcp.Indexing;

/// <summary>
/// Assigns a dense integer id to every distinct string encountered while indexing, and streams the
/// UTF-8 bytes of each newly seen string into the string blob section.
/// </summary>
/// <remarks>
/// <para>
/// The fast path is deliberately <em>reference</em> identity rather than value equality. MSBuild's
/// binlog reader already interns every string it produces against the log's own string table, so
/// repeated strings arrive as the same object. Hashing an object reference is a couple of
/// instructions, whereas hashing the ~1.9 GB of distinct text by content would dominate the pass.
/// </para>
/// <para>
/// Reference identity can only ever <em>miss</em> a duplicate, never conflate two different strings,
/// so the worst case is a slightly larger blob - correctness is unaffected.
/// </para>
/// </remarks>
internal sealed class StringInterner : IDisposable
{
    private readonly Dictionary<string, int> _ids;
    private readonly BlobWriter _blob;
    private readonly ColumnWriter<long> _offsets;
    private byte[] _encodeBuffer = new byte[4096];

    /// <summary>Creates an interner spilling to the given blob and offset section files.</summary>
    public StringInterner(string blobPath, string offsetsPath, int expectedStrings = 1 << 20)
    {
        _ids = new Dictionary<string, int>(expectedStrings, ReferenceComparer.Instance);
        _blob = new BlobWriter(blobPath);
        _offsets = new ColumnWriter<long>(offsetsPath);

        // The offsets column is a CSR fence: entry i is the start of string i, and the final entry
        // closes the last string.
        _offsets.Add(0);
    }

    /// <summary>Number of distinct strings interned.</summary>
    public int Count => _ids.Count;

    /// <summary>Total size of the packed UTF-8 blob in bytes.</summary>
    public long BlobLength => _blob.Length;

    /// <summary>Path of the string blob spill file.</summary>
    public string BlobPath => _blob.Path;

    /// <summary>Path of the string offsets spill file.</summary>
    public string OffsetsPath => _offsets.Path;

    /// <summary>
    /// Returns the id for <paramref name="value"/>, adding it to the blob if it has not been seen.
    /// Returns <see cref="IndexFormat.NullStringId"/> for <see langword="null"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Intern(string? value)
    {
        if (value is null)
            return IndexFormat.NullStringId;

        if (_ids.TryGetValue(value, out var existing))
            return existing;

        return AddSlow(value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int AddSlow(string value)
    {
        var id = _ids.Count;
        _ids.Add(value, id);

        var maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        if (_encodeBuffer.Length < maxBytes)
            _encodeBuffer = new byte[Math.Max(maxBytes, _encodeBuffer.Length * 2)];

        var written = Encoding.UTF8.GetBytes(value, _encodeBuffer);
        _blob.Write(_encodeBuffer.AsSpan(0, written));
        _offsets.Add(_blob.Length);
        return id;
    }

    /// <summary>Flushes and closes the underlying spill files.</summary>
    public void Dispose()
    {
        _blob.Dispose();
        _offsets.Dispose();
    }

    /// <summary>Hashes and compares strings by object identity rather than content.</summary>
    private sealed class ReferenceComparer : IEqualityComparer<string>
    {
        public static readonly ReferenceComparer Instance = new();

        public bool Equals(string? x, string? y) => ReferenceEquals(x, y);

        public int GetHashCode(string obj) => RuntimeHelpers.GetHashCode(obj);
    }
}

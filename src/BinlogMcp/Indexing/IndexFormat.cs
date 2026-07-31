namespace BinlogMcp.Indexing;

/// <summary>
/// On-disk layout constants for the binlog sidecar index.
/// </summary>
/// <remarks>
/// The format is deliberately designed so the on-disk layout <em>is</em> the in-memory layout: every
/// section is a tightly packed array of blittable values that can be handed to
/// <c>MemoryMarshal.Cast</c> over a memory-mapped view. Opening an index therefore costs a file
/// mapping plus a handful of pointer casts - there is no deserialization loop at any size.
/// </remarks>
public static class IndexFormat
{
    /// <summary>"BLGX" - identifies a binlog index sidecar file.</summary>
    public const uint Magic = 0x58474C42;

    /// <summary>
    /// Bumped whenever the physical layout changes. A mismatch forces a rebuild rather than a
    /// misinterpretation of existing bytes.
    /// </summary>
    public const int FormatVersion = 3;

    /// <summary>File extension appended to the binlog path to form the sidecar path.</summary>
    public const string SidecarExtension = ".binlogidx";

    /// <summary>Sections are padded to this boundary so every cast target stays naturally aligned.</summary>
    public const int SectionAlignment = 64;

    /// <summary>Number of entries in the section table. Unused slots are zero-length.</summary>
    public const int SectionCount = (int)IndexSection.Count;

    /// <summary>Byte size of the fixed header that precedes the section table.</summary>
    public const int HeaderSize = 128;

    /// <summary>Sentinel used wherever a string reference is absent (distinct from the empty string).</summary>
    public const int NullStringId = -1;

    /// <summary>Sentinel used wherever a scope/parent reference is absent.</summary>
    public const int NoParent = -1;
}

/// <summary>
/// Identifies a section within the sidecar. Values are persisted, so entries may be appended but
/// never reordered or renumbered without bumping <see cref="IndexFormat.FormatVersion"/>.
/// </summary>
public enum IndexSection
{
    /// <summary>UTF-8 bytes of every interned string, concatenated with no separators.</summary>
    StringBlob = 0,

    /// <summary><c>long[stringCount + 1]</c>. String <c>i</c> is <c>StringBlob[offsets[i]..offsets[i+1]]</c>.</summary>
    StringOffsets = 1,

    /// <summary><c>ProjectRecord[]</c>.</summary>
    Projects = 2,

    /// <summary><c>EvaluationRecord[]</c>.</summary>
    Evaluations = 3,

    /// <summary><c>TargetRecord[]</c>.</summary>
    Targets = 4,

    /// <summary><c>TaskRecord[]</c>.</summary>
    Tasks = 5,

    /// <summary><c>int[messageCount]</c> - format-string id per message. Scanned alone during search.</summary>
    MessageFormatIds = 6,

    /// <summary><c>int[messageCount + 1]</c> - CSR offsets into <see cref="MessageArgs"/>.</summary>
    MessageArgOffsets = 7,

    /// <summary><c>int[]</c> - string ids of message format arguments, grouped by message.</summary>
    MessageArgs = 8,

    /// <summary><c>int[messageCount]</c> - owning scope handle per message.</summary>
    MessageScopes = 9,

    /// <summary><c>long[messageCount]</c> - timestamp ticks per message.</summary>
    MessageTimestamps = 10,

    /// <summary><c>byte[messageCount]</c> - message importance per message.</summary>
    MessageImportance = 11,

    /// <summary><c>ItemRecord[]</c>.</summary>
    Items = 12,

    /// <summary><c>int[itemCount + 1]</c> - CSR offsets into <see cref="ItemMetadata"/>, counted in pairs.</summary>
    ItemMetadataOffsets = 13,

    /// <summary><c>int[]</c> - flattened (nameStringId, valueStringId) pairs grouped by item.</summary>
    ItemMetadata = 14,

    /// <summary><c>DiagnosticRecord[]</c> - errors and warnings.</summary>
    Diagnostics = 15,

    /// <summary><c>ImportRecord[]</c>.</summary>
    Imports = 16,

    /// <summary><c>PropertyRecord[]</c> - evaluation properties and reassignments.</summary>
    Properties = 17,

    /// <summary><c>int[]</c> - parent scope handle per scope, indexed by scope handle.</summary>
    ScopeParents = 18,

    /// <summary><c>EnvironmentRecord[]</c>.</summary>
    EnvironmentVariables = 19,

    /// <summary>Raw bytes of the embedded ProjectImports zip archive, if present.</summary>
    SourceArchive = 20,

    /// <summary>Not a section - the number of defined sections.</summary>
    Count = 21
}

/// <summary>Location and length of one section within the sidecar file.</summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 1)]
public struct SectionEntry
{
    /// <summary>Byte offset of the section from the start of the file.</summary>
    public long Offset;

    /// <summary>Length of the section in bytes.</summary>
    public long Length;

    /// <summary>Number of logical elements in the section.</summary>
    public long Count;
}

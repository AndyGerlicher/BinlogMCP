using System.Runtime.InteropServices;

namespace BinlogMcp.Indexing;

/// <summary>
/// Identifies which table a <see cref="ScopeHandle"/> points into.
/// </summary>
/// <remarks>
/// Scope handles replace the object tree's <c>Parent</c> pointers. Resolving "which project owns this
/// message" is an array lookup rather than a chain walk, which is what made the old
/// <c>GetProjectName</c> helpers quadratic in hot loops.
/// </remarks>
public enum ScopeKind : byte
{
    /// <summary>No owning scope.</summary>
    None = 0,

    /// <summary>The synthetic root scope representing the build itself.</summary>
    Build = 1,

    /// <summary>An entry in the evaluations table.</summary>
    Evaluation = 2,

    /// <summary>An entry in the projects table.</summary>
    Project = 3,

    /// <summary>An entry in the targets table.</summary>
    Target = 4,

    /// <summary>An entry in the tasks table.</summary>
    Task = 5
}

/// <summary>
/// A packed reference to a row in one of the scope tables: the low 28 bits are the row index and the
/// high 4 bits are the <see cref="ScopeKind"/>.
/// </summary>
/// <remarks>
/// Packing into a single <see cref="int"/> keeps scope columns at 4 bytes per row. At ~67 M messages
/// that is the difference between a 268 MB column and a 536 MB one.
/// </remarks>
public readonly record struct ScopeHandle(int Value)
{
    private const int IndexBits = 28;
    private const int IndexMask = (1 << IndexBits) - 1;

    /// <summary>The maximum number of rows addressable in any single scope table.</summary>
    public const int MaxIndex = IndexMask;

    /// <summary>A handle that refers to nothing.</summary>
    public static ScopeHandle None => new(0);

    /// <summary>Creates a handle for the given table and row.</summary>
    public static ScopeHandle Create(ScopeKind kind, int index)
    {
        if ((uint)index > IndexMask)
            throw new ArgumentOutOfRangeException(nameof(index), index, "Scope index exceeds the addressable range.");
        return new ScopeHandle(((int)kind << IndexBits) | index);
    }

    /// <summary>Which table this handle points into.</summary>
    public ScopeKind Kind => (ScopeKind)((uint)Value >> IndexBits);

    /// <summary>The row index within that table.</summary>
    public int Index => Value & IndexMask;

    /// <summary>Whether this handle refers to an actual row.</summary>
    public bool IsNone => Kind == ScopeKind.None;
}

/// <summary>A project evaluation (<c>ProjectEvaluationStarted</c>/<c>Finished</c>).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct EvaluationRecord
{
    /// <summary>MSBuild's evaluation id, used to correlate events back to this row.</summary>
    public int EvaluationId;

    /// <summary>String id of the project file being evaluated.</summary>
    public int ProjectFileId;

    /// <summary>Ticks at which evaluation started.</summary>
    public long StartTicks;

    /// <summary>Ticks at which evaluation finished.</summary>
    public long EndTicks;

    /// <summary>Index of the first row in the properties table belonging to this evaluation.</summary>
    public int PropertyStart;

    /// <summary>Number of property rows belonging to this evaluation.</summary>
    public int PropertyCount;

    /// <summary>Index of the first row in the items table belonging to this evaluation.</summary>
    public int ItemStart;

    /// <summary>Number of item rows belonging to this evaluation.</summary>
    public int ItemCount;

    /// <summary>Expected byte size, asserted at startup.</summary>
    public const int Size = 40;
}

/// <summary>A project build (<c>ProjectStarted</c>/<c>ProjectFinished</c>).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct ProjectRecord
{
    /// <summary>String id of the project file path.</summary>
    public int ProjectFileId;

    /// <summary>String id of the display name (file name without extension).</summary>
    public int NameId;

    /// <summary>String id of the <c>TargetFramework</c> global property, or -1.</summary>
    public int TargetFrameworkId;

    /// <summary>String id of the semicolon-separated entry target names, or -1.</summary>
    public int TargetNamesId;

    /// <summary>Ticks at which the project build started.</summary>
    public long StartTicks;

    /// <summary>Ticks at which the project build finished.</summary>
    public long EndTicks;

    /// <summary>Packed handle of the parent scope (the project that caused this one to build).</summary>
    public int ParentScope;

    /// <summary>Row index of the matching evaluation, or -1.</summary>
    public int EvaluationIndex;

    /// <summary>MSBuild's project context id.</summary>
    public int ProjectContextId;

    /// <summary>MSBuild's project instance id.</summary>
    public int ProjectInstanceId;

    /// <summary>The build node (process) that executed this project.</summary>
    public int NodeId;

    /// <summary>1 when the project build succeeded, 0 when it failed, -1 when unknown.</summary>
    public int Succeeded;

    /// <summary>Expected byte size, asserted at startup.</summary>
    public const int Size = 56;
}

/// <summary>Why a target did not execute. Mirrors MSBuild's <c>TargetSkipReason</c>.</summary>
public enum TargetSkipKind : byte
{
    /// <summary>The target executed.</summary>
    NotSkipped = 0,

    /// <summary>Skipped for a reason MSBuild did not classify.</summary>
    Unknown = 1,

    /// <summary>The target's <c>Condition</c> evaluated to false.</summary>
    ConditionWasFalse = 2,

    /// <summary>The target had already run in this project instance.</summary>
    PreviouslyBuiltSuccessfully = 3,

    /// <summary>The target had already run and failed in this project instance.</summary>
    PreviouslyBuiltUnsuccessfully = 4,

    /// <summary>The target's inputs were newer than its outputs check determined it was up to date.</summary>
    OutputsUpToDate = 5
}

/// <summary>A target execution or skip.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct TargetRecord
{
    /// <summary>String id of the target name.</summary>
    public int NameId;

    /// <summary>String id of the file the target was declared in.</summary>
    public int SourceFileId;

    /// <summary>String id of the <c>DependsOnTargets</c> list, or -1.</summary>
    public int DependsOnTargetsId;

    /// <summary>String id of the target that caused this one to run, or -1.</summary>
    public int ParentTargetId;

    /// <summary>Ticks at which the target started.</summary>
    public long StartTicks;

    /// <summary>Ticks at which the target finished.</summary>
    public long EndTicks;

    /// <summary>Packed handle of the owning project scope.</summary>
    public int ParentScope;

    /// <summary>MSBuild's target id within the project instance.</summary>
    public int TargetId;

    /// <summary>String id of the skip condition text, or -1.</summary>
    public int ConditionId;

    /// <summary>1 when the target succeeded, 0 when it failed, -1 when unknown.</summary>
    public short Succeeded;

    /// <summary>Why the target was skipped; <see cref="TargetSkipKind.NotSkipped"/> when it ran.</summary>
    public TargetSkipKind SkipReason;

    /// <summary>Reserved to keep the record a round size.</summary>
    public byte Reserved;

    /// <summary>Expected byte size, asserted at startup.</summary>
    public const int Size = 48;
}

/// <summary>A task execution.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct TaskRecord
{
    /// <summary>String id of the task name.</summary>
    public int NameId;

    /// <summary>String id of the assembly the task was loaded from, or -1.</summary>
    public int AssemblyId;

    /// <summary>Ticks at which the task started.</summary>
    public long StartTicks;

    /// <summary>Ticks at which the task finished.</summary>
    public long EndTicks;

    /// <summary>Packed handle of the owning target scope.</summary>
    public int ParentScope;

    /// <summary>MSBuild's task id within the project instance.</summary>
    public int TaskId;

    /// <summary>String id of the command line for command-line tasks, or -1.</summary>
    public int CommandLineId;

    /// <summary>1 when the task succeeded, 0 when it failed, -1 when unknown.</summary>
    public int Succeeded;

    /// <summary>Expected byte size, asserted at startup.</summary>
    public const int Size = 40;
}

/// <summary>Distinguishes errors from warnings in the diagnostics table.</summary>
public enum DiagnosticKind : byte
{
    /// <summary>A build error.</summary>
    Error = 0,

    /// <summary>A build warning.</summary>
    Warning = 1
}

/// <summary>A build error or warning. Bounded in count, so these are stored fully resolved.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct DiagnosticRecord
{
    /// <summary>String id of the fully formatted message text.</summary>
    public int MessageId;

    /// <summary>String id of the diagnostic code, or -1.</summary>
    public int CodeId;

    /// <summary>String id of the source file, or -1.</summary>
    public int FileId;

    /// <summary>String id of the owning project file, or -1.</summary>
    public int ProjectFileId;

    /// <summary>String id of the subcategory, or -1.</summary>
    public int SubcategoryId;

    /// <summary>Packed handle of the owning scope.</summary>
    public int Scope;

    /// <summary>Ticks at which the diagnostic was raised.</summary>
    public long Ticks;

    /// <summary>One-based line number, or 0.</summary>
    public int LineNumber;

    /// <summary>One-based column number, or 0.</summary>
    public int ColumnNumber;

    /// <summary>Whether this row is an error or a warning.</summary>
    public DiagnosticKind Kind;

    /// <summary>Reserved to keep the record a round size.</summary>
    public byte Reserved0;

    /// <summary>Reserved to keep the record a round size.</summary>
    public short Reserved1;

    /// <summary>Expected byte size, asserted at startup.</summary>
    public const int Size = 44;
}

/// <summary>Where an item row came from.</summary>
public enum ItemSourceKind : byte
{
    /// <summary>Part of a project evaluation's final item set.</summary>
    Evaluation = 0,

    /// <summary>An input parameter passed to a task.</summary>
    TaskInput = 1,

    /// <summary>An output produced by a task.</summary>
    TaskOutput = 2,

    /// <summary>An item added to the project state by a target.</summary>
    AddItem = 3,

    /// <summary>An item removed from the project state by a target.</summary>
    RemoveItem = 4
}

/// <summary>A single item instance with its metadata stored out of line.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct ItemRecord
{
    /// <summary>String id of the item type (for example <c>Compile</c>, <c>ProjectReference</c>).</summary>
    public int ItemTypeId;

    /// <summary>String id of the item spec (the <c>Include</c> value).</summary>
    public int SpecId;

    /// <summary>Packed handle of the owning scope.</summary>
    public int Scope;

    /// <summary>String id of the task parameter name for task inputs and outputs, or -1.</summary>
    public int ParameterNameId;

    /// <summary>Where this row came from.</summary>
    public ItemSourceKind Source;

    /// <summary>Reserved to keep the record a round size.</summary>
    public byte Reserved0;

    /// <summary>Reserved to keep the record a round size.</summary>
    public short Reserved1;

    /// <summary>Expected byte size, asserted at startup.</summary>
    public const int Size = 20;
}

/// <summary>Where a property row came from.</summary>
public enum PropertySourceKind : byte
{
    /// <summary>Part of an evaluation's final property set.</summary>
    Evaluation = 0,

    /// <summary>The first value assigned to the property.</summary>
    InitialValue = 1,

    /// <summary>A reassignment of an existing property.</summary>
    Reassignment = 2,

    /// <summary>A property produced as a task output.</summary>
    TaskOutput = 3,

    /// <summary>A global property supplied to the build.</summary>
    Global = 4
}

/// <summary>A property assignment. Ordering within a scope is assignment order, which tools rely on.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct PropertyRecord
{
    /// <summary>String id of the property name.</summary>
    public int NameId;

    /// <summary>String id of the assigned value.</summary>
    public int ValueId;

    /// <summary>String id of the previous value for reassignments, or -1.</summary>
    public int PreviousValueId;

    /// <summary>String id of the source location, or -1.</summary>
    public int LocationId;

    /// <summary>Packed handle of the owning scope.</summary>
    public int Scope;

    /// <summary>Monotonic sequence number capturing assignment order across the whole build.</summary>
    public int Sequence;

    /// <summary>Where this row came from.</summary>
    public PropertySourceKind Source;

    /// <summary>Reserved to keep the record a round size.</summary>
    public byte Reserved0;

    /// <summary>Reserved to keep the record a round size.</summary>
    public short Reserved1;

    /// <summary>Expected byte size, asserted at startup.</summary>
    public const int Size = 28;
}

/// <summary>An <c>Import</c> resolved during evaluation.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct ImportRecord
{
    /// <summary>String id of the file containing the <c>Import</c> element.</summary>
    public int ImportingFileId;

    /// <summary>String id of the file that was imported.</summary>
    public int ImportedFileId;

    /// <summary>String id of the unexpanded <c>Project</c> attribute, or -1.</summary>
    public int UnexpandedProjectId;

    /// <summary>Packed handle of the owning evaluation scope.</summary>
    public int Scope;

    /// <summary>Line number of the <c>Import</c> element.</summary>
    public int LineNumber;

    /// <summary>Column number of the <c>Import</c> element.</summary>
    public int ColumnNumber;

    /// <summary>Expected byte size, asserted at startup.</summary>
    public const int Size = 24;
}

/// <summary>An environment variable observed during the build.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct EnvironmentRecord
{
    /// <summary>String id of the variable name.</summary>
    public int NameId;

    /// <summary>String id of the variable value.</summary>
    public int ValueId;

    /// <summary>Packed handle of the scope that read the variable.</summary>
    public int Scope;

    /// <summary>Expected byte size, asserted at startup.</summary>
    public const int Size = 12;
}

/// <summary>Verifies at startup that no compiler padding crept into the persisted record layouts.</summary>
internal static class RecordLayout
{
    /// <summary>Throws when any record's runtime size differs from its persisted size.</summary>
    public static void Verify()
    {
        Check<EvaluationRecord>(EvaluationRecord.Size);
        Check<ProjectRecord>(ProjectRecord.Size);
        Check<TargetRecord>(TargetRecord.Size);
        Check<TaskRecord>(TaskRecord.Size);
        Check<DiagnosticRecord>(DiagnosticRecord.Size);
        Check<ItemRecord>(ItemRecord.Size);
        Check<PropertyRecord>(PropertyRecord.Size);
        Check<ImportRecord>(ImportRecord.Size);
        Check<EnvironmentRecord>(EnvironmentRecord.Size);
        Check<SectionEntry>(24);
    }

    private static void Check<T>(int expected) where T : struct
    {
        var actual = Marshal.SizeOf<T>();
        if (actual != expected)
            throw new InvalidOperationException(
                $"Index record {typeof(T).Name} is {actual} bytes but the format expects {expected}. " +
                "Fix the layout or bump IndexFormat.FormatVersion.");
    }
}

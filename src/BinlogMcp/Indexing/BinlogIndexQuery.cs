namespace BinlogMcp.Indexing;

/// <summary>
/// Resolved names for the scope that owns a row.
/// </summary>
/// <param name="ProjectName">Display name of the enclosing project, or null.</param>
/// <param name="ProjectFile">Path of the enclosing project file, or null.</param>
/// <param name="TargetName">Name of the enclosing target, or null.</param>
/// <param name="TaskName">Name of the enclosing task, or null.</param>
public readonly record struct ScopeNames(string? ProjectName, string? ProjectFile, string? TargetName, string? TaskName);

/// <summary>
/// Query helpers over a <see cref="BinlogIndex"/>.
/// </summary>
/// <remarks>
/// Every ancestor lookup here is an array hop rather than a pointer chase up a tree, which is what
/// makes these safe to call inside loops over tens of millions of rows.
/// </remarks>
public static class BinlogIndexQuery
{
    /// <summary>Resolves the enclosing project row index for a packed scope handle, or -1.</summary>
    public static int ResolveProjectIndex(this BinlogIndex index, int packedScope)
    {
        var scope = new ScopeHandle(packedScope);

        for (var guard = 0; guard < 8; guard++)
        {
            switch (scope.Kind)
            {
                case ScopeKind.Project:
                    return scope.Index;

                case ScopeKind.Target:
                    if (scope.Index >= index.Targets.Count)
                        return -1;
                    scope = new ScopeHandle(index.Targets[scope.Index].ParentScope);
                    break;

                case ScopeKind.Task:
                    if (scope.Index >= index.Tasks.Count)
                        return -1;
                    scope = new ScopeHandle(index.Tasks[scope.Index].ParentScope);
                    break;

                default:
                    return -1;
            }
        }

        return -1;
    }

    /// <summary>Resolves the enclosing evaluation row index for a packed scope handle, or -1.</summary>
    public static int ResolveEvaluationIndex(this BinlogIndex index, int packedScope)
    {
        var scope = new ScopeHandle(packedScope);
        if (scope.Kind == ScopeKind.Evaluation)
            return scope.Index < index.Evaluations.Count ? scope.Index : -1;

        var project = index.ResolveProjectIndex(packedScope);
        if (project < 0)
            return -1;

        var evaluation = index.Projects[project].EvaluationIndex;
        return evaluation >= 0 && evaluation < index.Evaluations.Count ? evaluation : -1;
    }

    /// <summary>Resolves the enclosing target row index for a packed scope handle, or -1.</summary>
    public static int ResolveTargetIndex(this BinlogIndex index, int packedScope)
    {
        var scope = new ScopeHandle(packedScope);

        if (scope.Kind == ScopeKind.Task)
        {
            if (scope.Index >= index.Tasks.Count)
                return -1;
            scope = new ScopeHandle(index.Tasks[scope.Index].ParentScope);
        }

        return scope.Kind == ScopeKind.Target && scope.Index < index.Targets.Count ? scope.Index : -1;
    }

    /// <summary>Resolves the task row index for a packed scope handle, or -1.</summary>
    public static int ResolveTaskIndex(this BinlogIndex index, int packedScope)
    {
        var scope = new ScopeHandle(packedScope);
        return scope.Kind == ScopeKind.Task && scope.Index < index.Tasks.Count ? scope.Index : -1;
    }

    /// <summary>Returns the display name of the project owning a packed scope handle, or null.</summary>
    public static string? GetProjectName(this BinlogIndex index, int packedScope)
    {
        var project = index.ResolveProjectIndex(packedScope);
        if (project >= 0)
            return index.GetString(index.Projects[project].NameId);

        var evaluation = new ScopeHandle(packedScope);
        if (evaluation.Kind == ScopeKind.Evaluation && evaluation.Index < index.Evaluations.Count)
        {
            var file = index.GetString(index.Evaluations[evaluation.Index].ProjectFileId);
            return string.IsNullOrEmpty(file) ? null : Path.GetFileNameWithoutExtension(file);
        }

        return null;
    }

    /// <summary>Returns the file path of the project owning a packed scope handle, or null.</summary>
    public static string? GetProjectFile(this BinlogIndex index, int packedScope)
    {
        var project = index.ResolveProjectIndex(packedScope);
        if (project >= 0)
            return index.GetString(index.Projects[project].ProjectFileId);

        var evaluation = new ScopeHandle(packedScope);
        if (evaluation.Kind == ScopeKind.Evaluation && evaluation.Index < index.Evaluations.Count)
            return index.GetString(index.Evaluations[evaluation.Index].ProjectFileId);

        return null;
    }

    /// <summary>Returns the name of the target owning a packed scope handle, or null.</summary>
    public static string? GetTargetName(this BinlogIndex index, int packedScope)
    {
        var target = index.ResolveTargetIndex(packedScope);
        return target >= 0 ? index.GetString(index.Targets[target].NameId) : null;
    }

    /// <summary>Returns the name of the task a packed scope handle refers to, or null.</summary>
    public static string? GetTaskName(this BinlogIndex index, int packedScope)
    {
        var task = index.ResolveTaskIndex(packedScope);
        return task >= 0 ? index.GetString(index.Tasks[task].NameId) : null;
    }

    /// <summary>Resolves every enclosing scope name in one pass.</summary>
    public static ScopeNames GetScopeNames(this BinlogIndex index, int packedScope)
        => new(
            index.GetProjectName(packedScope),
            index.GetProjectFile(packedScope),
            index.GetTargetName(packedScope),
            index.GetTaskName(packedScope));

    /// <summary>Converts ticks to a <see cref="DateTime"/>.</summary>
    public static DateTime ToDateTime(long ticks) => new(ticks, DateTimeKind.Unspecified);

    /// <summary>Duration in milliseconds between two tick values, never negative.</summary>
    public static double DurationMs(long startTicks, long endTicks)
        => Math.Max(0, (endTicks - startTicks) / (double)TimeSpan.TicksPerMillisecond);

    /// <summary>Metadata name and value string ids for the item at <paramref name="itemIndex"/>.</summary>
    public static IEnumerable<(string Name, string? Value)> GetItemMetadata(this BinlogIndex index, long itemIndex)
    {
        if (index.ItemMetadataOffsets.Count <= itemIndex + 1)
            yield break;

        var start = index.ItemMetadataOffsets[itemIndex];
        var end = index.ItemMetadataOffsets[itemIndex + 1];

        for (var pair = start; pair < end; pair++)
        {
            var name = index.GetString(index.ItemMetadata[pair * 2]);
            if (name is null)
                continue;
            yield return (name, index.GetString(index.ItemMetadata[(pair * 2) + 1]));
        }
    }

    /// <summary>Looks up a single metadata value on an item without materializing the whole set.</summary>
    public static string? GetItemMetadata(this BinlogIndex index, long itemIndex, string metadataName)
    {
        if (index.ItemMetadataOffsets.Count <= itemIndex + 1)
            return null;

        var start = index.ItemMetadataOffsets[itemIndex];
        var end = index.ItemMetadataOffsets[itemIndex + 1];

        for (var pair = start; pair < end; pair++)
        {
            var name = index.GetString(index.ItemMetadata[pair * 2]);
            if (string.Equals(name, metadataName, StringComparison.OrdinalIgnoreCase))
                return index.GetString(index.ItemMetadata[(pair * 2) + 1]);
        }

        return null;
    }
}

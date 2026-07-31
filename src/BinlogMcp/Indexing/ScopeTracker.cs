using Microsoft.Build.Framework;

namespace BinlogMcp.Indexing;

/// <summary>
/// Maps MSBuild's <see cref="BuildEventContext"/> identifiers onto rows in the index's scope tables.
/// </summary>
/// <remarks>
/// This is what lets the index drop the object tree entirely. During the streaming pass we only ever
/// keep the <em>currently open</em> scopes in these dictionaries, so memory stays proportional to build
/// concurrency rather than build size. Every emitted row stores a packed <see cref="ScopeHandle"/>, so
/// answering "which project owns this message" later is a single array lookup.
/// </remarks>
internal sealed class ScopeTracker
{
    private readonly Dictionary<int, int> _evaluationsById = [];
    private readonly Dictionary<(int Node, int Context), int> _projectsByContext = [];
    private readonly Dictionary<(int Node, int Context, int Instance, int Target), int> _targetsById = [];
    private readonly Dictionary<(int Node, int Context, int Instance, int Task), int> _tasksById = [];

    /// <summary>Registers an evaluation row against MSBuild's evaluation id.</summary>
    public void OpenEvaluation(int evaluationId, int index) => _evaluationsById[evaluationId] = index;

    /// <summary>Registers a project row against its build event context.</summary>
    public void OpenProject(BuildEventContext context, int index)
        => _projectsByContext[(context.NodeId, context.ProjectContextId)] = index;

    /// <summary>Registers a target row against its build event context.</summary>
    public void OpenTarget(BuildEventContext context, int index)
        => _targetsById[(context.NodeId, context.ProjectContextId, context.ProjectInstanceId, context.TargetId)] = index;

    /// <summary>Registers a task row against its build event context.</summary>
    public void OpenTask(BuildEventContext context, int index)
        => _tasksById[(context.NodeId, context.ProjectContextId, context.ProjectInstanceId, context.TaskId)] = index;

    /// <summary>Removes and returns the project row for a finished project.</summary>
    public bool CloseProject(BuildEventContext context, out int index)
        => _projectsByContext.Remove((context.NodeId, context.ProjectContextId), out index);

    /// <summary>Removes and returns the target row for a finished target.</summary>
    public bool CloseTarget(BuildEventContext context, out int index)
        => _targetsById.Remove((context.NodeId, context.ProjectContextId, context.ProjectInstanceId, context.TargetId), out index);

    /// <summary>Removes and returns the task row for a finished task.</summary>
    public bool CloseTask(BuildEventContext context, out int index)
        => _tasksById.Remove((context.NodeId, context.ProjectContextId, context.ProjectInstanceId, context.TaskId), out index);

    /// <summary>Removes and returns the evaluation row for a finished evaluation.</summary>
    public bool CloseEvaluation(int evaluationId, out int index)
        => _evaluationsById.Remove(evaluationId, out index);

    /// <summary>Looks up the evaluation row for an evaluation id without closing it.</summary>
    public bool TryGetEvaluation(int evaluationId, out int index)
        => _evaluationsById.TryGetValue(evaluationId, out index);

    /// <summary>Looks up the project row for a build event context without closing it.</summary>
    public bool TryGetProject(BuildEventContext context, out int index)
        => _projectsByContext.TryGetValue((context.NodeId, context.ProjectContextId), out index);

    /// <summary>
    /// Resolves the deepest scope currently open for <paramref name="context"/>, preferring task over
    /// target over project over evaluation.
    /// </summary>
    public ScopeHandle Resolve(BuildEventContext? context)
    {
        if (context is null)
            return ScopeHandle.None;

        if (context.TaskId != BuildEventContext.InvalidTaskId &&
            _tasksById.TryGetValue((context.NodeId, context.ProjectContextId, context.ProjectInstanceId, context.TaskId), out var task))
            return ScopeHandle.Create(ScopeKind.Task, task);

        if (context.TargetId != BuildEventContext.InvalidTargetId &&
            _targetsById.TryGetValue((context.NodeId, context.ProjectContextId, context.ProjectInstanceId, context.TargetId), out var target))
            return ScopeHandle.Create(ScopeKind.Target, target);

        if (context.ProjectContextId != BuildEventContext.InvalidProjectContextId &&
            _projectsByContext.TryGetValue((context.NodeId, context.ProjectContextId), out var project))
            return ScopeHandle.Create(ScopeKind.Project, project);

        if (context.EvaluationId != BuildEventContext.InvalidEvaluationId &&
            _evaluationsById.TryGetValue(context.EvaluationId, out var evaluation))
            return ScopeHandle.Create(ScopeKind.Evaluation, evaluation);

        return ScopeHandle.None;
    }

    /// <summary>Resolves the enclosing project scope, skipping over target and task scopes.</summary>
    public ScopeHandle ResolveProject(BuildEventContext? context)
    {
        if (context is null)
            return ScopeHandle.None;

        if (context.ProjectContextId != BuildEventContext.InvalidProjectContextId &&
            _projectsByContext.TryGetValue((context.NodeId, context.ProjectContextId), out var project))
            return ScopeHandle.Create(ScopeKind.Project, project);

        if (context.EvaluationId != BuildEventContext.InvalidEvaluationId &&
            _evaluationsById.TryGetValue(context.EvaluationId, out var evaluation))
            return ScopeHandle.Create(ScopeKind.Evaluation, evaluation);

        return ScopeHandle.None;
    }

    /// <summary>Number of scopes still open, useful for diagnosing truncated logs.</summary>
    public int OpenCount => _evaluationsById.Count + _projectsByContext.Count + _targetsById.Count + _tasksById.Count;
}

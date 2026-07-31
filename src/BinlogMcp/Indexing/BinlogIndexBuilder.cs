using System.Collections;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging.StructuredLogger;

namespace BinlogMcp.Indexing;

/// <summary>Progress information reported while an index is being built.</summary>
/// <param name="Ratio">Fraction of the binlog consumed so far, between 0 and 1.</param>
/// <param name="RecordsRead">Number of binlog records processed so far.</param>
public readonly record struct IndexBuildProgress(double Ratio, long RecordsRead);

/// <summary>
/// Builds a sidecar index from a binlog in a single streaming pass.
/// </summary>
/// <remarks>
/// <para>
/// The pass uses <see cref="BinaryLog.ReadRecords(Stream)"/>, which deserializes each record lazily and
/// retains nothing, rather than <c>BinaryLog.ReadBuild</c>, which materializes the whole object tree.
/// </para>
/// <para>
/// Crucially it never touches <see cref="BuildEventArgs.Message"/> on message events. That property
/// formats the message from its format string and arguments on demand; doing so for every record on a
/// 1 GB binlog produces roughly 40 billion characters, which is where the original ~100 GB of memory
/// went. Instead the format string and its arguments are interned separately and the message is only
/// ever formatted for rows that actually appear in a bounded query result.
/// </para>
/// <para>
/// Bounded tables (projects, targets, tasks, evaluations) are buffered in memory because their end
/// times and success flags only arrive with the matching <c>Finished</c> event. Unbounded tables
/// (messages, items, metadata, properties) stream straight to spill files.
/// </para>
/// </remarks>
public sealed class BinlogIndexBuilder
{
    private const int ProgressRecordInterval = 1 << 16;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "message")]
    private static extern ref string? RawMessageField(BuildEventArgs args);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "argumentsOrFormattedMessage")]
    private static extern ref object? RawArgumentsField(LazyFormattedBuildEventArgs args);

    /// <summary>
    /// Reads <paramref name="binlogPath"/> and writes a sidecar index to <paramref name="sidecarPath"/>.
    /// </summary>
    /// <param name="binlogPath">Path of the binlog to index.</param>
    /// <param name="sidecarPath">Path the completed sidecar is published to.</param>
    /// <param name="scratchDirectory">Directory used for intermediate spill files.</param>
    /// <param name="progress">Optional receiver of progress updates.</param>
    /// <param name="cancellationToken">Cancels the pass; no sidecar is published if triggered.</param>
    public static void Build(
        string binlogPath,
        string sidecarPath,
        string scratchDirectory,
        IProgress<IndexBuildProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        RecordLayout.Verify();

        var identity = SourceIdentity.Compute(binlogPath);
        Directory.CreateDirectory(scratchDirectory);

        var state = new BuilderState(scratchDirectory);
        try
        {
            state.Run(binlogPath, progress, cancellationToken);
            state.Publish(sidecarPath, identity);
        }
        finally
        {
            state.Dispose();
        }
    }

    /// <summary>Holds every spill writer and in-memory table for one index build.</summary>
    private sealed class BuilderState : IDisposable
    {
        private readonly string _scratch;
        private readonly ScopeTracker _scopes = new();

        private readonly StringInterner _strings;

        // Unbounded tables stream straight to disk.
        private readonly ColumnWriter<int> _messageFormatIds;
        private readonly ColumnWriter<int> _messageArgOffsets;
        private readonly ColumnWriter<int> _messageArgs;
        private readonly ColumnWriter<int> _messageScopes;
        private readonly ColumnWriter<long> _messageTimestamps;
        private readonly ColumnWriter<byte> _messageImportance;
        private readonly ColumnWriter<ItemRecord> _items;
        private readonly ColumnWriter<int> _itemMetadataOffsets;
        private readonly ColumnWriter<int> _itemMetadata;
        private readonly ColumnWriter<PropertyRecord> _properties;
        private readonly ColumnWriter<ImportRecord> _imports;
        private readonly ColumnWriter<EnvironmentRecord> _environment;

        // Bounded tables are buffered so that Finished events can patch their rows.
        private readonly List<EvaluationRecord> _evaluations = [];
        private readonly List<ProjectRecord> _projects = [];
        private readonly List<TargetRecord> _targets = [];
        private readonly List<TaskRecord> _tasks = [];
        private readonly List<DiagnosticRecord> _diagnostics = [];

        private int _messageArgCursor;
        private int _itemMetadataCursor;
        private int _propertySequence;

        private IndexHeaderInfo _info = new() { BuildSucceeded = -1 };

        public BuilderState(string scratch)
        {
            _scratch = scratch;
            _strings = new StringInterner(Path(nameof(IndexSection.StringBlob)), Path(nameof(IndexSection.StringOffsets)));

            _messageFormatIds = new ColumnWriter<int>(Path(nameof(IndexSection.MessageFormatIds)));
            _messageArgOffsets = new ColumnWriter<int>(Path(nameof(IndexSection.MessageArgOffsets)));
            _messageArgs = new ColumnWriter<int>(Path(nameof(IndexSection.MessageArgs)));
            _messageScopes = new ColumnWriter<int>(Path(nameof(IndexSection.MessageScopes)));
            _messageTimestamps = new ColumnWriter<long>(Path(nameof(IndexSection.MessageTimestamps)));
            _messageImportance = new ColumnWriter<byte>(Path(nameof(IndexSection.MessageImportance)));
            _items = new ColumnWriter<ItemRecord>(Path(nameof(IndexSection.Items)));
            _itemMetadataOffsets = new ColumnWriter<int>(Path(nameof(IndexSection.ItemMetadataOffsets)));
            _itemMetadata = new ColumnWriter<int>(Path(nameof(IndexSection.ItemMetadata)));
            _properties = new ColumnWriter<PropertyRecord>(Path(nameof(IndexSection.Properties)));
            _imports = new ColumnWriter<ImportRecord>(Path(nameof(IndexSection.Imports)));
            _environment = new ColumnWriter<EnvironmentRecord>(Path(nameof(IndexSection.EnvironmentVariables)));

            // CSR fences start at zero so that row i spans [offsets[i], offsets[i + 1]).
            _messageArgOffsets.Add(0);
            _itemMetadataOffsets.Add(0);
        }

        private string Path(string name) => System.IO.Path.Combine(_scratch, name + ".bin");

        public void Run(string binlogPath, IProgress<IndexBuildProgress>? progress, CancellationToken cancellationToken)
        {
            using var stream = new FileStream(
                binlogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                bufferSize: 1 << 20, FileOptions.SequentialScan);

            var length = stream.Length;
            long records = 0;
            var stopwatch = Stopwatch.StartNew();
            var lastReport = 0L;

            // Reading records through a BinLogReader instance rather than the static helper lets the
            // embedded sources archive be captured during the same pass, so serving embedded files
            // later does not require re-reading the whole binlog.
            var reader = new BinLogReader();
            reader.OnBlobRead += (kind, bytes) =>
            {
                if (kind == BinaryLogRecordKind.ProjectImportArchive && bytes is { Length: > 0 })
                    SourceArchive = bytes;
            };

            foreach (var record in reader.ReadRecords(stream))
            {
                records++;

                if ((records & (ProgressRecordInterval - 1)) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (progress is not null && stopwatch.ElapsedMilliseconds - lastReport > 250)
                    {
                        lastReport = stopwatch.ElapsedMilliseconds;
                        progress.Report(new IndexBuildProgress(Math.Clamp((double)stream.Position / length, 0, 1), records));
                    }
                }

                if (record.Args is { } args)
                    Handle(args);
            }

            _info.RecordCount = records;
            progress?.Report(new IndexBuildProgress(1, records));
        }

        /// <summary>Raw bytes of the embedded ProjectImports zip archive, when the log contains one.</summary>
        public byte[]? SourceArchive { get; private set; }

        /// <summary>
        /// Dispatches one event. Order matters: <c>TaskParameterEventArgs</c>,
        /// <c>ProjectImportedEventArgs</c>, <c>PropertyReassignmentEventArgs</c>,
        /// <c>EnvironmentVariableReadEventArgs</c> and <c>TaskCommandLineEventArgs</c> all derive from
        /// <see cref="BuildMessageEventArgs"/>, so they must be matched before the generic message case.
        /// </summary>
        private void Handle(BuildEventArgs args)
        {
            switch (args)
            {
                case BuildStartedEventArgs started:
                    _info.BuildStartTicks = started.Timestamp.Ticks;
                    break;

                case BuildFinishedEventArgs finished:
                    _info.BuildEndTicks = finished.Timestamp.Ticks;
                    _info.BuildSucceeded = finished.Succeeded ? 1 : 0;
                    break;

                case ProjectEvaluationStartedEventArgs evaluationStarted:
                    OnEvaluationStarted(evaluationStarted);
                    break;

                case ProjectEvaluationFinishedEventArgs evaluationFinished:
                    OnEvaluationFinished(evaluationFinished);
                    break;

                case ProjectStartedEventArgs projectStarted:
                    OnProjectStarted(projectStarted);
                    break;

                case ProjectFinishedEventArgs projectFinished:
                    OnProjectFinished(projectFinished);
                    break;

                case TargetStartedEventArgs targetStarted:
                    OnTargetStarted(targetStarted);
                    break;

                case TargetFinishedEventArgs targetFinished:
                    OnTargetFinished(targetFinished);
                    break;

                case TargetSkippedEventArgs targetSkipped:
                    OnTargetSkipped(targetSkipped);
                    break;

                case TaskStartedEventArgs taskStarted:
                    OnTaskStarted(taskStarted);
                    break;

                case TaskFinishedEventArgs taskFinished:
                    OnTaskFinished(taskFinished);
                    break;

                case BuildErrorEventArgs error:
                    OnDiagnostic(DiagnosticKind.Error, error.Message, error.Code, error.File, error.ProjectFile,
                        error.Subcategory, error.LineNumber, error.ColumnNumber, error.Timestamp, error.BuildEventContext);
                    break;

                case BuildWarningEventArgs warning:
                    OnDiagnostic(DiagnosticKind.Warning, warning.Message, warning.Code, warning.File, warning.ProjectFile,
                        warning.Subcategory, warning.LineNumber, warning.ColumnNumber, warning.Timestamp, warning.BuildEventContext);
                    break;

                case TaskParameterEventArgs taskParameter:
                    OnTaskParameter(taskParameter);
                    break;

                case ProjectImportedEventArgs imported:
                    OnImport(imported);
                    break;

                case PropertyReassignmentEventArgs reassignment:
                    OnPropertyReassignment(reassignment);
                    break;

                case PropertyInitialValueSetEventArgs initialValue:
                    OnPropertyInitialValue(initialValue);
                    break;

                case EnvironmentVariableReadEventArgs environmentRead:
                    OnEnvironmentRead(environmentRead);
                    break;

                case BuildMessageEventArgs message:
                    OnMessage(message);
                    break;
            }
        }

        private void OnEvaluationStarted(ProjectEvaluationStartedEventArgs args)
        {
            var index = _evaluations.Count;
            var evaluationId = args.BuildEventContext?.EvaluationId ?? BuildEventContext.InvalidEvaluationId;

            _evaluations.Add(new EvaluationRecord
            {
                EvaluationId = evaluationId,
                ProjectFileId = _strings.Intern(args.ProjectFile),
                StartTicks = args.Timestamp.Ticks,
                EndTicks = args.Timestamp.Ticks,
                PropertyStart = (int)_properties.Count,
                ItemStart = (int)_items.Count
            });

            if (evaluationId != BuildEventContext.InvalidEvaluationId)
                _scopes.OpenEvaluation(evaluationId, index);
        }

        private void OnEvaluationFinished(ProjectEvaluationFinishedEventArgs args)
        {
            var evaluationId = args.BuildEventContext?.EvaluationId ?? BuildEventContext.InvalidEvaluationId;
            if (!_scopes.TryGetEvaluation(evaluationId, out var index))
                return;

            var scope = ScopeHandle.Create(ScopeKind.Evaluation, index);
            var record = _evaluations[index];
            record.EndTicks = args.Timestamp.Ticks;

            WriteProperties(args.Properties, scope, PropertySourceKind.Evaluation);
            WriteEvaluationItems(args.Items, scope);

            record.PropertyCount = (int)_properties.Count - record.PropertyStart;
            record.ItemCount = (int)_items.Count - record.ItemStart;
            _evaluations[index] = record;

            _scopes.CloseEvaluation(evaluationId, out _);
        }

        private void OnProjectStarted(ProjectStartedEventArgs args)
        {
            var context = args.BuildEventContext;
            if (context is null)
                return;

            var index = _projects.Count;
            var evaluationIndex = -1;
            if (context.EvaluationId != BuildEventContext.InvalidEvaluationId &&
                _scopes.TryGetEvaluation(context.EvaluationId, out var evaluation))
                evaluationIndex = evaluation;

            var parentScope = args.ParentProjectBuildEventContext is { } parent
                ? _scopes.ResolveProject(parent)
                : ScopeHandle.None;

            _projects.Add(new ProjectRecord
            {
                ProjectFileId = _strings.Intern(args.ProjectFile),
                NameId = _strings.Intern(FriendlyProjectName(args.ProjectFile)),
                TargetFrameworkId = _strings.Intern(GlobalProperty(args, "TargetFramework")),
                TargetNamesId = _strings.Intern(args.TargetNames),
                StartTicks = args.Timestamp.Ticks,
                EndTicks = args.Timestamp.Ticks,
                ParentScope = parentScope.Value,
                EvaluationIndex = evaluationIndex,
                ProjectContextId = context.ProjectContextId,
                ProjectInstanceId = context.ProjectInstanceId,
                NodeId = context.NodeId,
                Succeeded = -1
            });

            _scopes.OpenProject(context, index);

            if (args.GlobalProperties is { } globals)
                WriteProperties(globals, ScopeHandle.Create(ScopeKind.Project, index), PropertySourceKind.Global);
        }

        private void OnProjectFinished(ProjectFinishedEventArgs args)
        {
            if (args.BuildEventContext is not { } context || !_scopes.CloseProject(context, out var index))
                return;

            var record = _projects[index];
            record.EndTicks = args.Timestamp.Ticks;
            record.Succeeded = args.Succeeded ? 1 : 0;
            _projects[index] = record;
        }

        private void OnTargetStarted(TargetStartedEventArgs args)
        {
            var context = args.BuildEventContext;
            if (context is null)
                return;

            var index = _targets.Count;
            _targets.Add(new TargetRecord
            {
                NameId = _strings.Intern(args.TargetName),
                SourceFileId = _strings.Intern(args.TargetFile),
                DependsOnTargetsId = IndexFormat.NullStringId,
                ParentTargetId = _strings.Intern(args.ParentTarget),
                StartTicks = args.Timestamp.Ticks,
                EndTicks = args.Timestamp.Ticks,
                ParentScope = _scopes.ResolveProject(context).Value,
                TargetId = context.TargetId,
                ConditionId = IndexFormat.NullStringId,
                Succeeded = -1,
                SkipReason = TargetSkipKind.NotSkipped
            });

            _scopes.OpenTarget(context, index);
        }

        private void OnTargetFinished(TargetFinishedEventArgs args)
        {
            if (args.BuildEventContext is not { } context || !_scopes.CloseTarget(context, out var index))
                return;

            var record = _targets[index];
            record.EndTicks = args.Timestamp.Ticks;
            record.Succeeded = (short)(args.Succeeded ? 1 : 0);
            _targets[index] = record;
        }

        private void OnTargetSkipped(TargetSkippedEventArgs args)
        {
            var context = args.BuildEventContext;

            _targets.Add(new TargetRecord
            {
                NameId = _strings.Intern(args.TargetName),
                SourceFileId = _strings.Intern(args.TargetFile),
                DependsOnTargetsId = IndexFormat.NullStringId,
                ParentTargetId = _strings.Intern(args.ParentTarget),
                StartTicks = args.Timestamp.Ticks,
                EndTicks = args.Timestamp.Ticks,
                ParentScope = _scopes.ResolveProject(context).Value,
                TargetId = context?.TargetId ?? BuildEventContext.InvalidTargetId,
                ConditionId = _strings.Intern(args.Condition),
                Succeeded = (short)(args.OriginallySucceeded ? 1 : 0),
                SkipReason = MapSkipReason(args)
            });
        }

        private void OnTaskStarted(TaskStartedEventArgs args)
        {
            var context = args.BuildEventContext;
            if (context is null)
                return;

            var index = _tasks.Count;
            _tasks.Add(new TaskRecord
            {
                NameId = _strings.Intern(args.TaskName),
                AssemblyId = _strings.Intern(args.TaskFile),
                StartTicks = args.Timestamp.Ticks,
                EndTicks = args.Timestamp.Ticks,
                ParentScope = _scopes.Resolve(context).Value,
                TaskId = context.TaskId,
                CommandLineId = IndexFormat.NullStringId,
                Succeeded = -1
            });

            _scopes.OpenTask(context, index);
        }

        private void OnTaskFinished(TaskFinishedEventArgs args)
        {
            if (args.BuildEventContext is not { } context || !_scopes.CloseTask(context, out var index))
                return;

            var record = _tasks[index];
            record.EndTicks = args.Timestamp.Ticks;
            record.Succeeded = args.Succeeded ? 1 : 0;
            _tasks[index] = record;
        }

        private void OnDiagnostic(
            DiagnosticKind kind, string? message, string? code, string? file, string? projectFile,
            string? subcategory, int line, int column, DateTime timestamp, BuildEventContext? context)
        {
            _diagnostics.Add(new DiagnosticRecord
            {
                MessageId = _strings.Intern(message),
                CodeId = _strings.Intern(code),
                FileId = _strings.Intern(file),
                ProjectFileId = _strings.Intern(projectFile),
                SubcategoryId = _strings.Intern(subcategory),
                Scope = _scopes.Resolve(context).Value,
                Ticks = timestamp.Ticks,
                LineNumber = line,
                ColumnNumber = column,
                Kind = kind
            });
        }

        private void OnTaskParameter(TaskParameterEventArgs args)
        {
            var source = args.Kind switch
            {
                TaskParameterMessageKind.TaskInput => ItemSourceKind.TaskInput,
                TaskParameterMessageKind.TaskOutput => ItemSourceKind.TaskOutput,
                TaskParameterMessageKind.AddItem => ItemSourceKind.AddItem,
                TaskParameterMessageKind.RemoveItem => ItemSourceKind.RemoveItem,
                _ => ItemSourceKind.AddItem
            };

            var scope = _scopes.Resolve(args.BuildEventContext);
            var itemTypeId = _strings.Intern(args.ItemType);

            // For task inputs and outputs MSBuild reports the task parameter name in ItemType, so the
            // same id serves as the parameter name. Recording it explicitly lets tools filter on
            // parameters such as Sources or DestinationFiles without re-deriving that convention.
            var parameterNameId = source is ItemSourceKind.TaskInput or ItemSourceKind.TaskOutput
                ? itemTypeId
                : IndexFormat.NullStringId;

            if (args.Items is null)
                return;

            foreach (var entry in args.Items)
            {
                if (entry is not ITaskItem item)
                    continue;

                WriteItem(itemTypeId, item, scope, source, parameterNameId);
            }
        }

        private void OnImport(ProjectImportedEventArgs args)
        {
            _imports.Add(new ImportRecord
            {
                ImportingFileId = _strings.Intern(args.ProjectFile),
                ImportedFileId = _strings.Intern(args.ImportedProjectFile),
                UnexpandedProjectId = _strings.Intern(args.UnexpandedProject),
                Scope = _scopes.Resolve(args.BuildEventContext).Value,
                LineNumber = args.LineNumber,
                ColumnNumber = args.ColumnNumber
            });
        }

        private void OnPropertyReassignment(PropertyReassignmentEventArgs args)
        {
            _properties.Add(new PropertyRecord
            {
                NameId = _strings.Intern(args.PropertyName),
                ValueId = _strings.Intern(args.NewValue),
                PreviousValueId = _strings.Intern(args.PreviousValue),
                LocationId = _strings.Intern(args.File),
                Scope = _scopes.Resolve(args.BuildEventContext).Value,
                Sequence = _propertySequence++,
                Source = PropertySourceKind.Reassignment
            });
        }

        private void OnPropertyInitialValue(PropertyInitialValueSetEventArgs args)
        {
            _properties.Add(new PropertyRecord
            {
                NameId = _strings.Intern(args.PropertyName),
                ValueId = _strings.Intern(args.PropertyValue),
                PreviousValueId = IndexFormat.NullStringId,
                LocationId = _strings.Intern(args.PropertySource),
                Scope = _scopes.Resolve(args.BuildEventContext).Value,
                Sequence = _propertySequence++,
                Source = PropertySourceKind.InitialValue
            });
        }

        private void OnEnvironmentRead(EnvironmentVariableReadEventArgs args)
        {
            _environment.Add(new EnvironmentRecord
            {
                NameId = _strings.Intern(args.EnvironmentVariableName),
                ValueId = _strings.Intern(RawMessageField(args)),
                Scope = _scopes.Resolve(args.BuildEventContext).Value
            });
        }

        /// <summary>
        /// Records a message by its unformatted parts. Reading <c>args.Message</c> here would format
        /// every message in the log, which is precisely the cost this index exists to avoid.
        /// </summary>
        private void OnMessage(BuildMessageEventArgs args)
        {
            _messageFormatIds.Add(_strings.Intern(RawMessageField(args)));
            _messageScopes.Add(_scopes.Resolve(args.BuildEventContext).Value);
            _messageTimestamps.Add(args.Timestamp.Ticks);
            _messageImportance.Add((byte)args.Importance);

            if (RawArgumentsField(args) is object?[] arguments)
            {
                foreach (var argument in arguments)
                {
                    _messageArgs.Add(_strings.Intern(argument as string ?? argument?.ToString()));
                    _messageArgCursor++;
                }
            }

            _messageArgOffsets.Add(_messageArgCursor);
        }

        /// <summary>
        /// Records a property set from an evaluation or project start.
        /// </summary>
        /// <remarks>
        /// MSBuild is inconsistent about the element type here: evaluation properties arrive as
        /// <see cref="KeyValuePair{TKey,TValue}"/> while other property collections use
        /// <see cref="DictionaryEntry"/>. Both shapes have to be accepted or the entire property table
        /// silently comes out empty.
        /// </remarks>
        private void WriteProperties(IEnumerable? properties, ScopeHandle scope, PropertySourceKind source)
        {
            if (properties is null)
                return;

            foreach (var entry in properties)
            {
                string? name;
                string? value;

                switch (entry)
                {
                    case KeyValuePair<string, string> pair:
                        name = pair.Key;
                        value = pair.Value;
                        break;

                    case DictionaryEntry dictionaryEntry:
                        name = dictionaryEntry.Key as string;
                        value = dictionaryEntry.Value as string;
                        break;

                    default:
                        continue;
                }

                if (name is null)
                    continue;

                _properties.Add(new PropertyRecord
                {
                    NameId = _strings.Intern(name),
                    ValueId = _strings.Intern(value),
                    PreviousValueId = IndexFormat.NullStringId,
                    LocationId = IndexFormat.NullStringId,
                    Scope = scope.Value,
                    Sequence = _propertySequence++,
                    Source = source
                });
            }
        }

        /// <summary>Records an evaluation's item set, accepting either element shape MSBuild may use.</summary>
        private void WriteEvaluationItems(IEnumerable? items, ScopeHandle scope)
        {
            if (items is null)
                return;

            foreach (var entry in items)
            {
                string? itemType;
                ITaskItem? item;

                switch (entry)
                {
                    case DictionaryEntry dictionaryEntry when dictionaryEntry.Value is ITaskItem taskItem:
                        itemType = dictionaryEntry.Key as string;
                        item = taskItem;
                        break;

                    case KeyValuePair<string, ITaskItem> pair:
                        itemType = pair.Key;
                        item = pair.Value;
                        break;

                    default:
                        continue;
                }

                if (itemType is null || item is null)
                    continue;

                WriteItem(_strings.Intern(itemType), item, scope, ItemSourceKind.Evaluation, IndexFormat.NullStringId);
            }
        }

        private void WriteItem(int itemTypeId, ITaskItem item, ScopeHandle scope, ItemSourceKind source, int parameterNameId)
        {
            _items.Add(new ItemRecord
            {
                ItemTypeId = itemTypeId,
                SpecId = _strings.Intern(item.ItemSpec),
                Scope = scope.Value,
                ParameterNameId = parameterNameId,
                Source = source
            });

            foreach (var nameObject in item.MetadataNames)
            {
                if (nameObject is not string name)
                    continue;

                _itemMetadata.Add(_strings.Intern(name));
                _itemMetadata.Add(_strings.Intern(SafeGetMetadata(item, name)));
                _itemMetadataCursor++;
            }

            _itemMetadataOffsets.Add(_itemMetadataCursor);
        }

        private static string? SafeGetMetadata(ITaskItem item, string name)
        {
            try
            {
                return item.GetMetadata(name);
            }
            catch (Exception)
            {
                // Well-known metadata can throw for malformed item specs; a missing value must not
                // abort indexing of an otherwise usable log.
                return null;
            }
        }

        private static TargetSkipKind MapSkipReason(TargetSkippedEventArgs args) => args.SkipReason switch
        {
            TargetSkipReason.PreviouslyBuiltSuccessfully => TargetSkipKind.PreviouslyBuiltSuccessfully,
            TargetSkipReason.PreviouslyBuiltUnsuccessfully => TargetSkipKind.PreviouslyBuiltUnsuccessfully,
            TargetSkipReason.OutputsUpToDate => TargetSkipKind.OutputsUpToDate,
            TargetSkipReason.ConditionWasFalse => TargetSkipKind.ConditionWasFalse,
            _ => TargetSkipKind.Unknown
        };

        private static string? GlobalProperty(ProjectStartedEventArgs args, string name)
        {
            var globals = args.GlobalProperties;
            if (globals is not null && globals.TryGetValue(name, out var value))
                return value;
            return null;
        }

        private static string? FriendlyProjectName(string? projectFile)
            => string.IsNullOrEmpty(projectFile) ? projectFile : System.IO.Path.GetFileNameWithoutExtension(projectFile);

        public void Publish(string sidecarPath, SourceIdentity identity)
        {
            _info.Truncated = _scopes.OpenCount > 0;

            _strings.Dispose();
            _messageFormatIds.Dispose();
            _messageArgOffsets.Dispose();
            _messageArgs.Dispose();
            _messageScopes.Dispose();
            _messageTimestamps.Dispose();
            _messageImportance.Dispose();
            _items.Dispose();
            _itemMetadataOffsets.Dispose();
            _itemMetadata.Dispose();
            _properties.Dispose();
            _imports.Dispose();
            _environment.Dispose();

            var sections = new Dictionary<IndexSection, SectionSource>
            {
                [IndexSection.StringBlob] = SectionSource.FromFile(_strings.BlobPath, _strings.BlobLength),
                [IndexSection.StringOffsets] = SectionSource.FromFile(_strings.OffsetsPath, _strings.Count + 1),
                [IndexSection.Projects] = Inline(_projects),
                [IndexSection.Evaluations] = Inline(_evaluations),
                [IndexSection.Targets] = Inline(_targets),
                [IndexSection.Tasks] = Inline(_tasks),
                [IndexSection.MessageFormatIds] = SectionSource.FromFile(_messageFormatIds.Path, _messageFormatIds.Count),
                [IndexSection.MessageArgOffsets] = SectionSource.FromFile(_messageArgOffsets.Path, _messageArgOffsets.Count),
                [IndexSection.MessageArgs] = SectionSource.FromFile(_messageArgs.Path, _messageArgs.Count),
                [IndexSection.MessageScopes] = SectionSource.FromFile(_messageScopes.Path, _messageScopes.Count),
                [IndexSection.MessageTimestamps] = SectionSource.FromFile(_messageTimestamps.Path, _messageTimestamps.Count),
                [IndexSection.MessageImportance] = SectionSource.FromFile(_messageImportance.Path, _messageImportance.Count),
                [IndexSection.Items] = SectionSource.FromFile(_items.Path, _items.Count),
                [IndexSection.ItemMetadataOffsets] = SectionSource.FromFile(_itemMetadataOffsets.Path, _itemMetadataOffsets.Count),
                [IndexSection.ItemMetadata] = SectionSource.FromFile(_itemMetadata.Path, _itemMetadata.Count),
                [IndexSection.Diagnostics] = Inline(_diagnostics),
                [IndexSection.Imports] = SectionSource.FromFile(_imports.Path, _imports.Count),
                [IndexSection.Properties] = SectionSource.FromFile(_properties.Path, _properties.Count),
                [IndexSection.EnvironmentVariables] = SectionSource.FromFile(_environment.Path, _environment.Count)
            };

            if (SourceArchive is { Length: > 0 } archive)
                sections[IndexSection.SourceArchive] = SectionSource.FromBytes(archive, archive.Length);

            SidecarWriter.Write(sidecarPath, identity, _info, sections);
        }

        private static SectionSource Inline<T>(List<T> rows) where T : unmanaged
        {
            var span = CollectionsMarshal.AsSpan(rows);
            return SectionSource.FromBytes(MemoryMarshal.AsBytes(span).ToArray(), rows.Count);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_scratch))
                    Directory.Delete(_scratch, recursive: true);
            }
            catch (IOException)
            {
                // Scratch files live under the temp directory and will be cleaned up by the OS.
            }
            catch (UnauthorizedAccessException)
            {
                // Same as above.
            }
        }
    }
}

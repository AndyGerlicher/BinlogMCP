using BinlogMcp.Indexing;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text.Json;

namespace BinlogMcp.Tools;

/// <summary>
/// Item flow tracking tools - trace items through the build process.
/// </summary>
public static partial class BinlogTools
{
    [McpServerTool, Description("Traces an item through the build - shows which targets/tasks consumed, transformed, or output it")]
    public static string TraceItem(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Item type to trace (e.g., 'Compile', 'Reference', 'PackageReference')")] string itemType,
        [Description("Filter by item value/path pattern (optional, case-insensitive substring match)")] string? valuePattern = null,
        [Description("Filter to specific project (optional)")] string? projectFilter = null,
        [Description("Maximum number of items to trace (default: 20)")] int limit = 20)
    {
        if (string.IsNullOrWhiteSpace(itemType))
            return JsonSerializer.Serialize(new { error = "Item type is required" }, JsonOptions);

        return ExecuteBinlogTool(binlogPath, index =>
        {
            var effectiveLimit = ClampLimit(limit);

            // Resolve item type string id once
            var typeId = ResolveStringId(index, itemType);
            if (typeId < 0)
                return (object)new { file = binlogPath, itemType, valuePattern, projectFilter,
                    summary = new { totalItemsTraced = 0 }, itemTraces = Array.Empty<object>() };

            // Build a value-pattern bit vector if needed
            bool[]? valMatches = null;
            if (!string.IsNullOrEmpty(valuePattern))
                valMatches = BinlogSearch.MatchStrings(index, valuePattern);

            // Collect distinct (project, spec) items of this type with AddItem/Evaluation source
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var candidates = new List<(long ItemRow, string Spec, string? Project, string? ProjectFile)>();

            for (long i = 0; i < index.Items.Count; i++)
            {
                if (candidates.Count >= effectiveLimit * 4) break; // over-collect then trim
                var item = index.Items[i];
                if (item.ItemTypeId != typeId) continue;
                if (item.Source != ItemSourceKind.AddItem && item.Source != ItemSourceKind.Evaluation) continue;

                // Apply value pattern filter via bit vector
                if (valMatches != null &&
                    ((uint)item.SpecId >= (uint)valMatches.Length || !valMatches[item.SpecId]))
                    continue;

                var proj     = index.GetProjectName(item.Scope);
                var projFile = index.GetProjectFile(item.Scope);
                if (proj.FailsFilter(projectFilter)) continue;

                var spec = index.GetString(item.SpecId) ?? "";
                var key  = $"{proj}:{spec}";
                if (!seen.Add(key)) continue;

                candidates.Add((i, spec, proj, projFile));
            }

            candidates = candidates.Take(effectiveLimit).ToList();

            // Gather every usage of the candidate specs in ONE pass. Rescanning the item table per
            // candidate would be O(candidates x items), which on a large build is billions of rows.
            var specsOfInterest = new Dictionary<int, List<ItemUsage>>();
            foreach (var candidate in candidates)
                specsOfInterest.TryAdd(index.Items[candidate.ItemRow].SpecId, []);

            if (specsOfInterest.Count > 0)
            {
                for (long i = 0; i < index.Items.Count; i++)
                {
                    var item = index.Items[i];
                    if (item.Source is not (ItemSourceKind.TaskInput or ItemSourceKind.TaskOutput or ItemSourceKind.RemoveItem))
                        continue;
                    if (!specsOfInterest.TryGetValue(item.SpecId, out var usages))
                        continue;
                    if (item.Source == ItemSourceKind.RemoveItem && item.ItemTypeId != typeId)
                        continue;
                    if (usages.Count >= 200)
                        continue;

                    usages.Add(new ItemUsage(item.Source, item.Scope, item.ParameterNameId));
                }
            }

            var itemTraces = candidates.Select(cand =>
            {
                var events = new List<TraceEvent>();
                events.Add(new TraceEvent("Added", null, null, cand.Project, $"Added to {itemType}", null));

                var specId = index.Items[cand.ItemRow].SpecId;
                var wasRemoved = false;

                foreach (var usage in specsOfInterest[specId])
                {
                    if (usage.Source == ItemSourceKind.RemoveItem)
                    {
                        if (wasRemoved) continue;
                        wasRemoved = true;
                        events.Add(new TraceEvent("Removed", index.GetTargetName(usage.Scope), null, index.GetProjectName(usage.Scope), $"Removed from {itemType}", null));
                        continue;
                    }

                    var taskIdx = index.ResolveTaskIndex(usage.Scope);
                    if (taskIdx < 0) continue;

                    var taskProj = index.GetProjectName(usage.Scope);
                    if (taskProj.FailsFilter(projectFilter)) continue;

                    var taskRec = index.Tasks[taskIdx];
                    var paramName = index.GetString(usage.ParameterNameId);
                    events.Add(new TraceEvent(
                        usage.Source == ItemSourceKind.TaskInput ? "Consumed" : "Output",
                        index.GetTargetName(usage.Scope),
                        index.GetString(taskRec.NameId),
                        taskProj,
                        paramName != null ? $"Parameter: {paramName}" : null,
                        Math.Round(BinlogIndexQuery.DurationMs(taskRec.StartTicks, taskRec.EndTicks), 1)));
                }

                var metadata = CollectItemMetadataDict(index, cand.ItemRow);
                return new
                {
                    itemType,
                    value       = TruncateValue(cand.Spec, 150),
                    fileName    = Path.GetFileName(cand.Spec),
                    project     = cand.Project,
                    eventCount  = events.Count,
                    wasConsumed = events.Any(e => e.eventType == "Consumed"),
                    wasOutput   = events.Any(e => e.eventType == "Output"),
                    wasRemoved,
                    metadata,
                    flow        = events
                };
            }).ToList();

            return (object)new
            {
                file         = binlogPath,
                itemType,
                valuePattern,
                projectFilter,
                summary      = new
                {
                    totalItemsTraced  = itemTraces.Count,
                    consumedByTasks   = itemTraces.Count(t => t.wasConsumed),
                    outputByTasks     = itemTraces.Count(t => t.wasOutput),
                    potentiallyUnused = itemTraces.Count(t => !t.wasConsumed && !t.wasOutput)
                },
                itemTraces
            };
        });
    }

    [McpServerTool, Description("Shows item transformations within targets - batching, metadata changes, and item modifications")]
    public static string GetItemTransforms(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Filter by item type (optional, e.g., 'Compile', 'Reference')")] string? itemType = null,
        [Description("Filter to specific project (optional)")] string? projectFilter = null,
        [Description("Filter to specific target (optional)")] string? targetFilter = null)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            bool[]? typeMatches   = !string.IsNullOrEmpty(itemType)     ? BinlogSearch.MatchStrings(index, itemType)     : null;
            bool[]? projMatches   = !string.IsNullOrEmpty(projectFilter)? BinlogSearch.MatchStrings(index, projectFilter): null;
            bool[]? targetMatches = !string.IsNullOrEmpty(targetFilter) ? BinlogSearch.MatchStrings(index, targetFilter) : null;

            // A large build logs tens of millions of item operations. Aggregating on integer ids and
            // keeping only counts plus a few sample specs per (scope, item type) keeps this bounded by
            // the number of distinct targets rather than by the number of item rows.
            var targetOps = new Dictionary<(int ProjectIndex, int TargetIndex), TransformAggregate>();

            for (long i = 0; i < index.Items.Count; i++)
            {
                var item = index.Items[i];
                if (item.Source != ItemSourceKind.AddItem && item.Source != ItemSourceKind.RemoveItem) continue;

                if (typeMatches != null &&
                    ((uint)item.ItemTypeId >= (uint)typeMatches.Length || !typeMatches[item.ItemTypeId]))
                    continue;

                var projIdx = index.ResolveProjectIndex(item.Scope);
                if (projMatches != null)
                {
                    var projNameId = projIdx >= 0 ? index.Projects[projIdx].NameId : -1;
                    if ((uint)projNameId >= (uint)projMatches.Length || !projMatches[projNameId]) continue;
                }

                var targetIdx = index.ResolveTargetIndex(item.Scope);
                if (targetMatches != null)
                {
                    var targetNameId = targetIdx >= 0 ? index.Targets[targetIdx].NameId : -1;
                    if ((uint)targetNameId >= (uint)targetMatches.Length || !targetMatches[targetNameId]) continue;
                }

                var key = (projIdx, targetIdx);
                if (!targetOps.TryGetValue(key, out var aggregate))
                {
                    aggregate = new TransformAggregate();
                    targetOps[key] = aggregate;
                }

                aggregate.Add(item);
            }

            var transformations = targetOps
                .Where(kvp => kvp.Value.OperationCount > 1)
                .OrderByDescending(kvp => kvp.Value.OperationCount)
                .Take(MaxLimit)
                .Select(kvp =>
                {
                    var aggregate = kvp.Value;
                    var project = kvp.Key.ProjectIndex >= 0 ? index.GetString(index.Projects[kvp.Key.ProjectIndex].NameId) : null;
                    var target = kvp.Key.TargetIndex >= 0 ? index.GetString(index.Targets[kvp.Key.TargetIndex].NameId) : "Evaluation";

                    var potentialTransforms = aggregate.ByType
                        .Where(t => t.Value.Adds > 0 && t.Value.Removes > 0)
                        .Select(t => index.GetString(t.Key) ?? "")
                        .ToList();

                    var operations = aggregate.ByType.SelectMany(t => BuildOperations(index, t.Key, t.Value)).ToList();

                    return new
                    {
                        project,
                        target,
                        operationCount = aggregate.OperationCount,
                        addCount       = aggregate.AddCount,
                        removeCount    = aggregate.RemoveCount,
                        itemTypesModified = aggregate.ByType.Keys.Select(id => index.GetString(id) ?? "").ToList(),
                        potentialTransforms,
                        operations
                    };
                })
                .ToList();

            var typeTotals = new Dictionary<int, (int Adds, int Removes)>();
            foreach (var aggregate in targetOps.Values)
            {
                foreach (var (typeId, counts) in aggregate.ByType)
                {
                    typeTotals.TryGetValue(typeId, out var existing);
                    typeTotals[typeId] = (existing.Adds + counts.Adds, existing.Removes + counts.Removes);
                }
            }

            var byItemType = typeTotals
                .Select(kv => new
                {
                    itemType          = index.GetString(kv.Key) ?? "",
                    totalOperations   = kv.Value.Adds + kv.Value.Removes,
                    adds              = kv.Value.Adds,
                    removes           = kv.Value.Removes,
                    totalItemsAffected = kv.Value.Adds + kv.Value.Removes
                })
                .OrderByDescending(x => x.totalOperations)
                .Take(20)
                .ToList();

            return (object)new
            {
                file         = binlogPath,
                itemType,
                projectFilter,
                targetFilter,
                summary      = new
                {
                    targetsWithOperations  = targetOps.Count,
                    totalAddOperations     = targetOps.Values.Sum(o => (long)o.AddCount),
                    totalRemoveOperations  = targetOps.Values.Sum(o => (long)o.RemoveCount),
                    itemTypesModified      = typeTotals.Count,
                    targetsWithTransforms  = transformations.Count(t => t.potentialTransforms.Count > 0)
                },
                byItemType,
                transformations = transformations.Take(30).ToList()
            };
        });
    }

    private static IEnumerable<object> BuildOperations(BinlogIndex index, int itemTypeId, TransformTypeCounts counts)
    {
        var typeName = index.GetString(itemTypeId) ?? "";

        if (counts.Adds > 0)
        {
            yield return new
            {
                operation = "Add",
                itemType = typeName,
                itemCount = counts.Adds,
                sampleItems = counts.AddSamples.Select(id => TruncateValue(index.GetString(id), 80)).ToList()
            };
        }

        if (counts.Removes > 0)
        {
            yield return new
            {
                operation = "Remove",
                itemType = typeName,
                itemCount = counts.Removes,
                sampleItems = counts.RemoveSamples.Select(id => TruncateValue(index.GetString(id), 80)).ToList()
            };
        }
    }

    /// <summary>Add and remove counts for one item type, with a small sample of item specs.</summary>
    private sealed class TransformTypeCounts
    {
        private const int SampleCap = 5;

        public int Adds { get; private set; }

        public int Removes { get; private set; }

        public List<int> AddSamples { get; } = [];

        public List<int> RemoveSamples { get; } = [];

        public void Add(ItemRecord item)
        {
            if (item.Source == ItemSourceKind.AddItem)
            {
                Adds++;
                if (AddSamples.Count < SampleCap) AddSamples.Add(item.SpecId);
            }
            else
            {
                Removes++;
                if (RemoveSamples.Count < SampleCap) RemoveSamples.Add(item.SpecId);
            }
        }
    }

    /// <summary>Item add and remove activity within a single project and target.</summary>
    private sealed class TransformAggregate
    {
        private const int MaxTrackedTypes = 256;

        public Dictionary<int, TransformTypeCounts> ByType { get; } = [];

        public int OperationCount { get; private set; }

        public int AddCount { get; private set; }

        public int RemoveCount { get; private set; }

        public void Add(ItemRecord item)
        {
            OperationCount++;
            if (item.Source == ItemSourceKind.AddItem) AddCount++; else RemoveCount++;

            if (!ByType.TryGetValue(item.ItemTypeId, out var counts))
            {
                if (ByType.Count >= MaxTrackedTypes)
                    return;
                counts = new TransformTypeCounts();
                ByType[item.ItemTypeId] = counts;
            }

            counts.Add(item);
        }
    }

    [McpServerTool, Description("Shows all MSBuild task invocations - which projects called which targets on which child projects")]
    public static string GetMSBuildTaskCalls(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Filter to specific calling project (optional)")] string? callerProjectFilter = null,
        [Description("Filter to specific target being called (optional)")] string? targetFilter = null)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            // Resolve "MSBuild" and "CallTarget" string ids
            var msbuildId    = ResolveStringId(index, "MSBuild");
            var callTargetId = ResolveStringId(index, "CallTarget");

            var buildDurationMs = BinlogIndexQuery.DurationMs(index.BuildStartTicks, index.BuildEndTicks);

            // Collect the scopes of interest first, then sweep the item table once. Looking up each
            // task's parameters by rescanning the items would be O(tasks x items), which on a large
            // build is trillions of comparisons.
            var scopesOfInterest = new Dictionary<int, MSBuildCallParameters>();
            var matchingTasks = new List<long>();
            for (long i = 0; i < index.Tasks.Count; i++)
            {
                var task = index.Tasks[i];
                if (task.NameId != msbuildId && task.NameId != callTargetId) continue;
                if ((index.GetProjectName(task.ParentScope) ?? "").FailsFilter(callerProjectFilter)) continue;

                matchingTasks.Add(i);
                scopesOfInterest[ScopeHandle.Create(ScopeKind.Task, (int)i).Value] = new MSBuildCallParameters();
            }

            if (scopesOfInterest.Count > 0)
            {
                for (long j = 0; j < index.Items.Count; j++)
                {
                    var item = index.Items[j];
                    if (item.Source != ItemSourceKind.TaskInput) continue;
                    if (!scopesOfInterest.TryGetValue(item.Scope, out var parameters)) continue;

                    var paramName = index.GetString(item.ParameterNameId);
                    if (string.Equals(paramName, "Projects", StringComparison.OrdinalIgnoreCase))
                        parameters.AddProject(index.GetString(item.SpecId));
                    else if (string.Equals(paramName, "Targets", StringComparison.OrdinalIgnoreCase))
                        parameters.AddTarget(index.GetString(item.SpecId));
                    else if (string.Equals(paramName, "Properties", StringComparison.OrdinalIgnoreCase))
                        parameters.AddProperty(TruncateValue(index.GetString(item.SpecId), 50));
                }
            }

            var calls = new List<MSBuildCallView>();
            foreach (var taskIndex in matchingTasks)
            {
                var task = index.Tasks[taskIndex];
                var parameters = scopesOfInterest[ScopeHandle.Create(ScopeKind.Task, (int)taskIndex).Value];

                if (!string.IsNullOrEmpty(targetFilter) &&
                    !parameters.Targets.Any(t => (t ?? "").MatchesFilter(targetFilter)))
                    continue;

                calls.Add(new MSBuildCallView(
                    index.GetProjectName(task.ParentScope),
                    index.GetTargetName(task.ParentScope),
                    index.GetString(task.NameId),
                    Math.Round(BinlogIndexQuery.DurationMs(task.StartTicks, task.EndTicks), 1),
                    parameters.Projects,
                    parameters.Targets,
                    parameters.Properties));
            }

            var sortedCalls = calls.OrderByDescending(c => c.DurationMs).ToList();

            var callGraph = sortedCalls
                .Where(c => c.TargetProjects.Count > 0)
                .GroupBy(c => c.CallerProject ?? "Unknown")
                .Select(g => new
                {
                    callerProject    = g.Key,
                    callCount        = g.Count(),
                    totalDurationMs  = Math.Round(g.Sum(c => c.DurationMs), 1),
                    targetProjects   = g.SelectMany(c => c.TargetProjects).Distinct().Take(DefaultLimit).ToList(),
                    targetsInvoked   = g.SelectMany(c => c.Targets).Where(t => t != null).Distinct().Take(DefaultLimit).ToList()
                })
                .OrderByDescending(x => x.callCount)
                .Take(DefaultLimit)
                .ToList();

            var totalDuration = sortedCalls.Sum(c => c.DurationMs);

            return (object)new
            {
                file               = binlogPath,
                callerProjectFilter,
                targetFilter,
                summary            = new
                {
                    totalMSBuildCalls    = sortedCalls.Count,
                    totalCallDurationMs  = Math.Round(totalDuration, 1),
                    percentOfBuild       = buildDurationMs > 0 ? Math.Round(totalDuration / buildDurationMs * 100, 1) : 0,
                    uniqueCallers        = callGraph.Count,
                    recursiveCalls       = 0
                },
                callGraph,
                calls = sortedCalls.Take(50).Select(c => new
                {
                    callerProject      = c.CallerProject,
                    callerTarget       = c.CallerTarget,
                    taskType           = c.TaskType,
                    durationMs         = c.DurationMs,
                    targetProjects     = c.TargetProjects.Select(Path.GetFileName).ToList(),
                    targetProjectPaths = c.TargetProjects,
                    targetsInvoked     = c.Targets,
                    propertiesPassed   = c.Properties.Count > 0 ? c.Properties : null
                }).ToList()
            };
        });
    }

    /// <summary>Parameters gathered for one MSBuild or CallTarget invocation.</summary>
    private sealed class MSBuildCallParameters
    {
        private const int ProjectCap = 200;
        private const int TargetCap = 50;
        private const int PropertyCap = 5;

        public List<string?> Projects { get; } = [];

        public List<string?> Targets { get; } = [];

        public List<string?> Properties { get; } = [];

        public void AddProject(string? value)
        {
            if (Projects.Count < ProjectCap) Projects.Add(value);
        }

        public void AddTarget(string? value)
        {
            if (Targets.Count < TargetCap) Targets.Add(value);
        }

        public void AddProperty(string? value)
        {
            if (Properties.Count < PropertyCap) Properties.Add(value);
        }
    }

    /// <summary>One MSBuild or CallTarget invocation projected for output.</summary>
    private sealed record MSBuildCallView(
        string? CallerProject,
        string? CallerTarget,
        string? TaskType,
        double DurationMs,
        List<string?> TargetProjects,
        List<string?> Targets,
        List<string?> Properties);

    [McpServerTool, Description("Gets detailed item metadata for items of a specific type. Useful for debugging item transforms, understanding build inputs, and diagnosing metadata propagation.")]
    public static string GetItemMetadata(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Item type to analyze (e.g., 'Compile', 'Reference', 'PackageReference', 'ProjectReference')")] string itemType,
        [Description("Filter by item value/path pattern (optional)")] string? valueFilter = null,
        [Description("Filter to specific project (optional)")] string? projectFilter = null,
        [Description("Filter to specific metadata name (optional)")] string? metadataFilter = null,
        [Description("Output format: json (default), markdown, csv")] string format = "json",
        [Description("Maximum items to return (default: 100)")] int limit = 100)
    {
        if (string.IsNullOrWhiteSpace(itemType))
            return JsonSerializer.Serialize(new { error = "Item type is required" }, JsonOptions);

        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;

        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, $"Item Metadata: {itemType}", index =>
        {
            var effectiveLimit = ClampLimit(limit);

            var typeId = ResolveStringId(index, itemType);
            if (typeId < 0)
                return (object)new
                {
                    file = binlogPath, itemType, valueFilter, projectFilter, metadataFilter,
                    summary = new { totalItems = 0, itemsShown = 0, uniqueMetadataNames = 0, itemsWithMetadata = 0, itemsWithoutMetadata = 0 },
                    metadataSummary = Array.Empty<object>(), items = Array.Empty<object>()
                };

            bool[]? valMatches  = !string.IsNullOrEmpty(valueFilter)    ? BinlogSearch.MatchStrings(index, valueFilter)    : null;
            bool[]? metaMatches = !string.IsNullOrEmpty(metadataFilter) ? BinlogSearch.MatchStrings(index, metadataFilter) : null;

            // Collect all matching item rows
            var allItems = new List<(long Row, string? Spec, string? Project)>();
            for (long i = 0; i < index.Items.Count; i++)
            {
                var item = index.Items[i];
                if (item.ItemTypeId != typeId) continue;
                if (item.Source != ItemSourceKind.Evaluation && item.Source != ItemSourceKind.AddItem) continue;

                if (valMatches != null &&
                    ((uint)item.SpecId >= (uint)valMatches.Length || !valMatches[item.SpecId]))
                    continue;

                var proj = index.GetProjectName(item.Scope);
                if ((proj ?? "").FailsFilter(projectFilter)) continue;

                allItems.Add((i, index.GetString(item.SpecId), proj));
            }

            // Collect metadata stats across all rows (bounded by actual item count)
            var metadataStats = new Dictionary<string, (int Count, HashSet<string?> Samples)>(StringComparer.OrdinalIgnoreCase);
            var withMeta  = 0;
            var withoutMeta = 0;

            foreach (var (row, _, _) in allItems)
            {
                var pairs = index.GetItemMetadata(row).ToList();
                var hasMeta = false;
                foreach (var (name, value) in pairs)
                {
                    if (metaMatches != null)
                    {
                        // filter by metadata name
                        var nameId = -1;
                        for (var si = 0; si < (int)index.StringCount; si++)
                            if (string.Equals(index.GetString(si), name, StringComparison.OrdinalIgnoreCase)) { nameId = si; break; }
                        if (nameId < 0 || (uint)nameId >= (uint)metaMatches.Length || !metaMatches[nameId])
                            continue;
                    }
                    hasMeta = true;
                    if (!metadataStats.TryGetValue(name, out var s))
                    {
                        s = (0, new HashSet<string?>(StringComparer.Ordinal));
                        metadataStats[name] = s;
                    }
                    metadataStats[name] = (s.Count + 1, s.Samples);
                    if (s.Samples.Count < 20) s.Samples.Add(value);
                }
                if (hasMeta) withMeta++; else withoutMeta++;
            }

            var metadataSummary = metadataStats
                .OrderByDescending(kv => kv.Value.Count)
                .Select(kv => new
                {
                    name         = kv.Key,
                    count        = kv.Value.Count,
                    uniqueValues = kv.Value.Samples.Distinct().Count(),
                    sampleValues = kv.Value.Samples.Distinct().Take(5).Select(v => TruncateValue(v, 50)).ToList()
                })
                .ToList();

            // Build detail list for first effectiveLimit items
            var itemDetails = allItems.Take(effectiveLimit).Select(entry =>
            {
                var (row, spec, proj) = entry;
                var targetName = index.GetTargetName(index.Items[row].Scope) ?? "Evaluation";
                var pairs = index.GetItemMetadata(row)
                    .Where(p => metaMatches == null ||
                        metadataStats.ContainsKey(p.Name)) // already filtered above
                    .Select(p => new { name = p.Name, value = TruncateValue(p.Value, 200) })
                    .ToList();
                return new
                {
                    value        = TruncateValue(spec, 150),
                    fileName     = Path.GetFileName(spec ?? ""),
                    project      = proj,
                    target       = targetName,
                    metadataCount = pairs.Count,
                    metadata     = pairs
                };
            }).ToList();

            // Check for Version / HintPath / Private patterns
            var patterns = new List<object>();
            if (metadataStats.ContainsKey("Version"))
            {
                var versionDist = allItems
                    .Select(e => index.GetItemMetadata(e.Row, "Version"))
                    .Where(v => v != null)
                    .GroupBy(v => v)
                    .OrderByDescending(g => g.Count())
                    .Take(10)
                    .Select(g => new { version = g.Key, count = g.Count() })
                    .ToList();
                patterns.Add(new { type = "Version Distribution", data = versionDist });
            }
            if (metadataStats.ContainsKey("HintPath"))
            {
                var roots = allItems
                    .Select(e => GetPathRoot(index.GetItemMetadata(e.Row, "HintPath")))
                    .GroupBy(r => r)
                    .OrderByDescending(g => g.Count())
                    .Take(5)
                    .Select(g => new { root = g.Key, count = g.Count() })
                    .ToList();
                patterns.Add(new { type = "HintPath Roots", data = roots });
            }
            if (metadataStats.ContainsKey("Private") || metadataStats.ContainsKey("CopyLocal"))
            {
                var copyLocal = allItems
                    .SelectMany(e =>
                    {
                        var priv = index.GetItemMetadata(e.Row, "Private");
                        var cl   = index.GetItemMetadata(e.Row, "CopyLocal");
                        var res  = new List<string>();
                        if (priv != null) res.Add($"Private={priv}");
                        if (cl   != null) res.Add($"CopyLocal={cl}");
                        return res;
                    })
                    .GroupBy(s => s)
                    .Select(g => new { setting = g.Key, count = g.Count() })
                    .ToList();
                patterns.Add(new { type = "CopyLocal/Private Settings", data = copyLocal });
            }

            var sampleWithout = allItems
                .Where(e => !index.GetItemMetadata(e.Row).Any())
                .Take(10)
                .Select(e => TruncateValue(e.Spec, 100))
                .ToList();

            return (object)new
            {
                file          = binlogPath,
                itemType,
                valueFilter,
                projectFilter,
                metadataFilter,
                summary       = new
                {
                    totalItems          = allItems.Count,
                    itemsShown          = itemDetails.Count,
                    uniqueMetadataNames = metadataStats.Count,
                    itemsWithMetadata   = withMeta,
                    itemsWithoutMetadata = withoutMeta
                },
                metadataSummary,
                patterns      = patterns.Count > 0 ? patterns : null,
                items         = itemDetails,
                sampleItemsWithoutMetadata = sampleWithout.Count > 0 ? sampleWithout : null
            };
        });
    }

    private static string GetPathRoot(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "Unknown";
        try
        {
            var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2 ? $"{parts[0]}/{parts[1]}/..." : path;
        }
        catch { return "Unknown"; }
    }

    /// <summary>Scans the string table to find the id for an exact (case-insensitive) match.</summary>
    private static int ResolveStringId(BinlogIndex index, string value)
    {
        for (var i = 0; i < (int)index.StringCount; i++)
        {
            if (string.Equals(index.GetString(i), value, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    /// <summary>One task input, output or removal referencing a traced item spec.</summary>
    private readonly record struct ItemUsage(ItemSourceKind Source, int Scope, int ParameterNameId);

    /// <summary>One step in a traced item's lifetime.</summary>
    private sealed record TraceEvent(
        string eventType,
        string? target,
        string? task,
        string? project,
        string? details,
        double? durationMs);}

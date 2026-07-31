using BinlogMcp.Indexing;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text.Json;

namespace BinlogMcp.Tools;

public static partial class BinlogTools
{
    [McpServerTool, Description("Searches binlog content for messages, errors, warnings, targets, tasks, or properties matching a query")]
    public static string SearchBinlog(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Search query (case-insensitive substring match)")] string query,
        [Description("Type to search: 'all', 'messages', 'errors', 'warnings', 'targets', 'tasks', 'properties' (default: all)")] string searchType = "all",
        [Description("Maximum results to return (default: 50)")] int limit = 50)
    {
        if (string.IsNullOrWhiteSpace(query))
            return JsonSerializer.Serialize(new { error = "Search query cannot be empty" }, JsonOptions);

        return ExecuteBinlogTool(binlogPath, index =>
        {
            var effectiveLimit = ClampLimit(limit);
            var searchAll = string.Equals(searchType, "all", StringComparison.OrdinalIgnoreCase);
            var doMessages  = searchAll || searchType.Equals("messages",   StringComparison.OrdinalIgnoreCase);
            var doErrors    = searchAll || searchType.Equals("errors",     StringComparison.OrdinalIgnoreCase);
            var doWarnings  = searchAll || searchType.Equals("warnings",   StringComparison.OrdinalIgnoreCase);
            var doTargets   = searchAll || searchType.Equals("targets",    StringComparison.OrdinalIgnoreCase);
            var doTasks     = searchAll || searchType.Equals("tasks",      StringComparison.OrdinalIgnoreCase);
            var doProperties= searchAll || searchType.Equals("properties", StringComparison.OrdinalIgnoreCase);

            // One parallel scan over the string table - O(distinct strings), not O(rows)
            var stringMatches = BinlogSearch.MatchStrings(index, query);

            var errors   = new List<object>();
            var warnings = new List<object>();

            if (doErrors || doWarnings)
            {
                for (long i = 0; i < index.Diagnostics.Count; i++)
                {
                    var d = index.Diagnostics[i];
                    var isError = d.Kind == DiagnosticKind.Error;
                    if (isError ? !doErrors : !doWarnings)
                        continue;
                    var msgId  = d.MessageId;
                    var codeId = d.CodeId;
                    if (!((uint)msgId  < (uint)stringMatches.Length && stringMatches[msgId]) &&
                        !((uint)codeId < (uint)stringMatches.Length && stringMatches[codeId]))
                        continue;

                    var entry = (object)new
                    {
                        message    = index.GetString(d.MessageId),
                        code       = index.GetString(d.CodeId),
                        file       = index.GetString(d.FileId),
                        lineNumber = d.LineNumber,
                        project    = index.GetString(d.ProjectFileId) ?? index.GetProjectFile(d.Scope)
                    };
                    if (isError) errors.Add(entry);
                    else         warnings.Add(entry);
                }
            }

            var targets = new List<object>();
            if (doTargets)
            {
                for (long i = 0; i < index.Targets.Count; i++)
                {
                    if (targets.Count >= effectiveLimit) break;
                    var t = index.Targets[i];
                    if ((uint)t.NameId >= (uint)stringMatches.Length || !stringMatches[t.NameId]) continue;
                    targets.Add(new
                    {
                        name      = index.GetString(t.NameId),
                        project   = index.GetProjectName(t.ParentScope),
                        succeeded = t.Succeeded == 1,
                        durationMs = Math.Round(BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks), 1)
                    });
                }
            }

            var tasks = new List<object>();
            if (doTasks)
            {
                for (long i = 0; i < index.Tasks.Count; i++)
                {
                    if (tasks.Count >= effectiveLimit) break;
                    var t = index.Tasks[i];
                    if ((uint)t.NameId >= (uint)stringMatches.Length || !stringMatches[t.NameId]) continue;
                    tasks.Add(new
                    {
                        name         = index.GetString(t.NameId),
                        project      = index.GetProjectName(t.ParentScope),
                        parentTarget = index.GetTargetName(t.ParentScope),
                        durationMs   = Math.Round(BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks), 1)
                    });
                }
            }

            var properties = new List<object>();
            var propDedup  = new HashSet<string>(StringComparer.Ordinal);
            if (doProperties)
            {
                for (long i = 0; i < index.Properties.Count; i++)
                {
                    if (properties.Count >= effectiveLimit) break;
                    var p = index.Properties[i];
                    var nameHit = (uint)p.NameId  < (uint)stringMatches.Length && stringMatches[p.NameId];
                    var valHit  = (uint)p.ValueId < (uint)stringMatches.Length && stringMatches[p.ValueId];
                    if (!nameHit && !valHit) continue;

                    var name  = index.GetString(p.NameId);
                    var value = index.GetString(p.ValueId);
                    var proj  = index.GetProjectName(p.Scope);
                    if (!propDedup.Add($"{proj}:{name}={value}")) continue;
                    properties.Add(new { name, value, project = proj });
                }
            }

            var messages      = new List<object>();
            long messageCount = 0;
            if (doMessages)
            {
                var msgMatches = BinlogSearch.FindMessages(index, stringMatches, effectiveLimit, out messageCount);
                foreach (var m in msgMatches)
                    messages.Add(new { text = m.Text, project = index.GetProjectName(m.Scope) });
            }

            return (object)new
            {
                file         = binlogPath,
                query,
                searchType,
                totalMatches = errors.Count + warnings.Count + messages.Count + targets.Count + tasks.Count + properties.Count,
                errors       = errors.Take(effectiveLimit).ToList(),
                errorCount   = errors.Count,
                warnings     = warnings.Take(effectiveLimit).ToList(),
                warningCount = warnings.Count,
                messages     = messages.Take(effectiveLimit).ToList(),
                messageCount,
                targets      = targets.Take(effectiveLimit).ToList(),
                targetCount  = targets.Count,
                tasks        = tasks.Take(effectiveLimit).ToList(),
                taskCount    = tasks.Count,
                properties   = properties.Take(effectiveLimit).ToList(),
                propertyCount = properties.Count
            };
        });
    }

    [McpServerTool, Description("Gets MSBuild properties from a binlog file. Can filter by name or get all properties.")]
    public static string GetProperties(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Output format: json (default), markdown, csv")] string format = "json",
        [Description("Filter properties by name (case-insensitive substring match, optional)")] string? nameFilter = null,
        [Description("Include origin information (source file, context) for each property (default: false)")] bool includeOrigin = false,
        [Description("Maximum number of properties to return (default: 100)")] int limit = 100)
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;

        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, "MSBuild Properties", index =>
        {
            var effectiveLimit = ClampLimit(limit);

            bool[]? nameFilterMatches = null;
            if (!string.IsNullOrEmpty(nameFilter))
                nameFilterMatches = BinlogSearch.MatchStrings(index, nameFilter);

            var commonPropertyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Configuration", "Platform", "TargetFramework", "TargetFrameworks",
                "OutputPath", "OutputType", "AssemblyName", "RootNamespace",
                "Version", "AssemblyVersion", "FileVersion", "PackageVersion",
                "MSBuildProjectDirectory", "MSBuildProjectFile"
            };

            // Track distinct property name ids for the total count
            var distinctNameIds = new HashSet<int>();
            // For important properties: latest assignment by Sequence
            var importantLatest = new Dictionary<string, (int ValueId, int Sequence)>(StringComparer.OrdinalIgnoreCase);

            // Intermediate rows before dedup/sort
            var rows = new List<(int NameId, int ValueId, int Scope, int LocationId, PropertySourceKind Source, int Sequence)>();

            for (long i = 0; i < index.Properties.Count; i++)
            {
                var p = index.Properties[i];
                if (nameFilterMatches != null &&
                    ((uint)p.NameId >= (uint)nameFilterMatches.Length || !nameFilterMatches[p.NameId]))
                    continue;

                distinctNameIds.Add(p.NameId);

                var nameStr = index.GetString(p.NameId);
                if (nameStr != null && commonPropertyNames.Contains(nameStr))
                {
                    if (!importantLatest.TryGetValue(nameStr, out var ex) || p.Sequence > ex.Sequence)
                        importantLatest[nameStr] = (p.ValueId, p.Sequence);
                }

                // Cap intermediate buffer to avoid runaway allocation
                if (rows.Count < MaxLimit * 4)
                    rows.Add((p.NameId, p.ValueId, p.Scope, p.LocationId, p.Source, p.Sequence));
            }

            var importantProperties = importantLatest
                .OrderBy(kv => kv.Key)
                .Select(kv => new { name = kv.Key, value = index.GetString(kv.Value.ValueId) })
                .ToList();

            object propertyData;
            if (includeOrigin)
            {
                propertyData = rows
                    .Select(r =>
                    {
                        var name     = index.GetString(r.NameId);
                        var value    = index.GetString(r.ValueId);
                        var proj     = index.GetProjectName(r.Scope);
                        var projFile = index.GetProjectFile(r.Scope);
                        var location = index.GetString(r.LocationId);
                        var target   = index.GetTargetName(r.Scope);
                        string? context =
                            target != null            ? $"Target: {target}" :
                            r.Source == PropertySourceKind.Evaluation ? "Project evaluation" :
                            r.Source == PropertySourceKind.Global     ? "Initial properties (environment/global)" :
                                                                         "Unknown source";
                        return new { name, value, project = proj, sourceFile = location, context, projFile, _seq = r.Sequence };
                    })
                    .Where(r => r.name != null)
                    .DistinctBy(r => $"{r.projFile}:{r.name}={r.value}:{r.sourceFile}")
                    .OrderBy(r => r.name)
                    .Take(effectiveLimit)
                    .Select(r => new { r.name, r.value, project = r.project, r.sourceFile, r.context })
                    .ToList();
            }
            else
            {
                propertyData = rows
                    .Select(r => new
                    {
                        name     = index.GetString(r.NameId),
                        value    = index.GetString(r.ValueId),
                        project  = index.GetProjectName(r.Scope),
                        projFile = index.GetProjectFile(r.Scope)
                    })
                    .Where(r => r.name != null)
                    .DistinctBy(r => $"{r.projFile}:{r.name}={r.value}")
                    .OrderBy(r => r.name)
                    .Take(effectiveLimit)
                    .Select(r => new { r.name, r.value, r.project })
                    .ToList();
            }

            return (object)new
            {
                file            = binlogPath,
                nameFilter,
                includeOrigin,
                totalProperties = distinctNameIds.Count,
                returnedCount   = ((System.Collections.ICollection)propertyData).Count,
                importantProperties,
                properties      = propertyData
            };
        });
    }

    [McpServerTool, Description("Gets MSBuild item groups from a binlog file (Compile, Reference, PackageReference, etc.)")]
    public static string GetItems(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Output format: json (default), markdown, csv")] string format = "json",
        [Description("Item type to retrieve (e.g., 'Compile', 'Reference', 'PackageReference'). If not specified, returns summary of all item types.")] string? itemType = null,
        [Description("Maximum number of items to return (default: 100)")] int limit = 100)
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;

        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, "MSBuild Items", index =>
        {
            var effectiveLimit = ClampLimit(limit);

            if (string.IsNullOrEmpty(itemType))
            {
                // Summary: count items per type (Evaluation + AddItem rows only)
                var typeCounts = new Dictionary<int, long>();
                for (long i = 0; i < index.Items.Count; i++)
                {
                    var item = index.Items[i];
                    if (item.Source != ItemSourceKind.Evaluation && item.Source != ItemSourceKind.AddItem)
                        continue;
                    typeCounts.TryGetValue(item.ItemTypeId, out var c);
                    typeCounts[item.ItemTypeId] = c + 1;
                }

                var itemTypeSummary = typeCounts
                    .Select(kv => new { itemType = index.GetString(kv.Key), count = kv.Value })
                    .Where(x => x.itemType != null)
                    .OrderByDescending(x => x.count)
                    .ToList();

                return (object)new { file = binlogPath, totalItemTypes = itemTypeSummary.Count, itemTypes = itemTypeSummary };
            }

            // Resolve the item type name to a string id once (scan string table, not item rows)
            var typeId = -1;
            for (var si = 0; si < (int)index.StringCount; si++)
            {
                if (string.Equals(index.GetString(si), itemType, StringComparison.OrdinalIgnoreCase))
                {
                    typeId = si;
                    break;
                }
            }

            if (typeId < 0)
                return (object)new { file = binlogPath, itemType, totalItems = 0, items = Array.Empty<object>() };

            var items  = new List<object>();
            var dedup  = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (long i = 0; i < index.Items.Count; i++)
            {
                if (items.Count >= effectiveLimit) break;
                var item = index.Items[i];
                if (item.ItemTypeId != typeId) continue;
                if (item.Source != ItemSourceKind.Evaluation && item.Source != ItemSourceKind.AddItem) continue;

                var spec     = index.GetString(item.SpecId);
                var projFile = index.GetProjectFile(item.Scope);
                if (!dedup.Add($"{projFile}:{spec}")) continue;

                var metadata = CollectItemMetadataDict(index, i);
                items.Add(new { include = spec, project = projFile, metadata });
            }

            return (object)new { file = binlogPath, itemType, totalItems = items.Count, items };
        });
    }

    private static Dictionary<string, string>? CollectItemMetadataDict(BinlogIndex index, long itemRow)
    {
        var pairs = index.GetItemMetadata(itemRow).ToList();
        if (pairs.Count == 0) return null;
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in pairs)
            dict[name] = value ?? "";
        return dict;
    }

    [McpServerTool, Description("Detects MSBuild properties that are set multiple times, which can indicate conflicts, unintended overrides, or inefficiency")]
    public static string GetPropertyReassignments(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Filter to specific property name (optional)")] string? propertyFilter = null,
        [Description("Minimum number of assignments to show (default: 2)")] int minAssignments = 2,
        [Description("Maximum assignments to list per property (default: 20)")] int maxAssignmentsPerProperty = 20)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            bool[]? filterMatches = null;
            if (!string.IsNullOrEmpty(propertyFilter))
                filterMatches = BinlogSearch.MatchStrings(index, propertyFilter);

            var sampleCap = Math.Clamp(maxAssignmentsPerProperty, 1, 100);

            // A large build records millions of property assignments and the same name recurs in every
            // evaluation. Aggregating in one pass, and keeping only a bounded sample per name, keeps
            // this proportional to the number of distinct property names rather than to assignments.
            var byName = new Dictionary<int, PropertyAggregate>();
            for (long i = 0; i < index.Properties.Count; i++)
            {
                var p = index.Properties[i];
                if (filterMatches != null &&
                    ((uint)p.NameId >= (uint)filterMatches.Length || !filterMatches[p.NameId]))
                    continue;

                if (!byName.TryGetValue(p.NameId, out var aggregate))
                {
                    aggregate = new PropertyAggregate();
                    byName[p.NameId] = aggregate;
                }

                aggregate.Add(p, sampleCap);
            }

            var commonConflictProps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Configuration", "Platform", "TargetFramework", "OutputPath",
                "IntermediateOutputPath", "BaseOutputPath", "BaseIntermediateOutputPath",
                "AssemblyName", "RootNamespace", "Version"
            };

            var reassignments = byName
                .Where(kv => kv.Value.Count >= minAssignments)
                .OrderByDescending(kv => kv.Value.Count)
                .Take(MaxLimit)
                .Select(kv =>
                {
                    var aggregate = kv.Value;
                    var sorted = aggregate.Sample.OrderBy(p => p.Sequence).ToList();
                    return new
                    {
                        property = index.GetString(kv.Key) ?? "",
                        assignmentCount = aggregate.Count,
                        distinctValueCount = aggregate.DistinctValueCount,
                        hasConflict = aggregate.DistinctValueCount > 1,
                        finalValue = index.GetString(aggregate.FinalValueId),
                        assignmentsTruncated = aggregate.Count > sorted.Count,
                        assignments = sorted.Select(p => new
                        {
                            value = TruncateValue(index.GetString(p.ValueId), 100),
                            project = index.GetProjectName(p.Scope),
                            sourceFile = index.GetString(p.LocationId)
                        }).ToList()
                    };
                })
                .ToList();

            var conflicts = reassignments.Where(r => r.hasConflict).ToList();
            var redundant = reassignments.Where(r => !r.hasConflict).ToList();
            var importantConflicts = conflicts.Where(c => commonConflictProps.Contains(c.property)).Take(DefaultLimit).ToList();

            return (object)new
            {
                file            = binlogPath,
                propertyFilter,
                minAssignments,
                summary         = new
                {
                    totalReassignedProperties = reassignments.Count,
                    propertiesWithConflicts   = conflicts.Count,
                    redundantAssignments      = redundant.Count,
                    totalAssignments          = reassignments.Sum(r => r.assignmentCount)
                },
                importantConflicts = importantConflicts.Count > 0 ? importantConflicts : null,
                conflicts          = conflicts.Take(30).ToList(),
                redundantAssignments = redundant.Take(20).ToList()
            };
        });
    }

    /// <summary>
    /// Running totals for one property name, holding only a bounded sample of its assignments.
    /// </summary>
    private sealed class PropertyAggregate
    {
        private const int MaxTrackedValues = 64;
        private readonly HashSet<int> _valueIds = [];

        public List<PropertyRecord> Sample { get; } = [];

        public int Count { get; private set; }

        public int DistinctValueCount { get; private set; }

        public int FinalValueId { get; private set; } = IndexFormat.NullStringId;

        private int _finalSequence = int.MinValue;

        public void Add(PropertyRecord record, int sampleCap)
        {
            Count++;

            if (_valueIds.Count < MaxTrackedValues && _valueIds.Add(record.ValueId))
                DistinctValueCount = _valueIds.Count;

            if (record.Sequence > _finalSequence)
            {
                _finalSequence = record.Sequence;
                FinalValueId = record.ValueId;
            }

            if (Sample.Count < sampleCap)
                Sample.Add(record);
        }
    }

    [McpServerTool, Description("Traces a property's full evaluation history - shows initial value, each reassignment, and final value with source locations")]
    public static string TraceProperty(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Property name to trace (required)")] string propertyName,
        [Description("Filter to specific project (optional)")] string? projectFilter = null)
    {
        if (string.IsNullOrWhiteSpace(propertyName))
            return JsonSerializer.Serialize(new { error = "Property name is required" }, JsonOptions);

        return ExecuteBinlogTool(binlogPath, index =>
        {
            // Substring scan to get candidate string ids, then exact-match to filter
            var nameMatches = BinlogSearch.MatchStrings(index, propertyName);

            var byProject = new Dictionary<string, List<PropertyRecord>>(StringComparer.OrdinalIgnoreCase);
            var projectFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (long i = 0; i < index.Properties.Count; i++)
            {
                var p = index.Properties[i];
                if ((uint)p.NameId >= (uint)nameMatches.Length || !nameMatches[p.NameId]) continue;
                // Exact-match guard (MatchStrings is substring)
                if (!string.Equals(index.GetString(p.NameId), propertyName, StringComparison.OrdinalIgnoreCase)) continue;

                var projName = index.GetProjectName(p.Scope) ?? "Global";
                if (projName.FailsFilter(projectFilter)) continue;

                if (!byProject.TryGetValue(projName, out var list))
                {
                    list = [];
                    byProject[projName] = list;
                    projectFiles[projName] = index.GetProjectFile(p.Scope) ?? "";
                }
                list.Add(p);
            }

            var projectTraces = byProject.Select(kvp =>
            {
                var sorted  = kvp.Value.OrderBy(p => p.Sequence).ToList();
                var changes = new List<object>();
                string? prev = null;

                for (var step = 0; step < sorted.Count; step++)
                {
                    var rec     = sorted[step];
                    var value   = index.GetString(rec.ValueId);
                    var isChange  = prev != null && prev != value;
                    var location  = index.GetString(rec.LocationId);
                    var targetName = index.GetTargetName(rec.Scope);
                    var context =
                        targetName != null                           ? $"Target: {targetName}" :
                        rec.Source == PropertySourceKind.Evaluation ? "Project evaluation" :
                        rec.Source == PropertySourceKind.Global     ? "Initial properties (environment/global)" :
                                                                       "Unknown source";
                    changes.Add(new
                    {
                        step          = step + 1,
                        value         = TruncateValue(value, 200),
                        previousValue = isChange ? TruncateValue(prev, 100) : null,
                        sourceFile    = location != null ? Path.GetFileName(location) : null,
                        fullSourcePath = location,
                        context,
                        isInitial = step == 0,
                        isFinal   = step == sorted.Count - 1,
                        isChange
                    });
                    prev = value;
                }

                var distinctVals = sorted.Select(r => index.GetString(r.ValueId)).Distinct().ToList();
                return new
                {
                    project          = kvp.Key,
                    projectFile      = projectFiles.GetValueOrDefault(kvp.Key),
                    totalAssignments = sorted.Count,
                    valueChanges     = distinctVals.Count - 1,
                    initialValue     = index.GetString(sorted[0].ValueId),
                    finalValue       = index.GetString(sorted[^1].ValueId),
                    hasConflict      = distinctVals.Count > 1,
                    trace            = changes
                };
            }).ToList();

            var allValues = byProject.Values
                .SelectMany(l => l.Select(r => index.GetString(r.ValueId)))
                .Distinct().ToList();
            var allFinalValues = projectTraces.Select(p => p.finalValue).Distinct().ToList();

            return (object)new
            {
                file         = binlogPath,
                propertyName,
                projectFilter,
                summary      = new
                {
                    totalAssignments            = byProject.Values.Sum(l => l.Count),
                    projectsWithProperty        = projectTraces.Count,
                    distinctValues              = allValues.Count,
                    hasInconsistentFinalValues  = allFinalValues.Count > 1,
                    allDistinctValues           = allValues.Take(10).Select(v => TruncateValue(v, 100)).ToList()
                },
                projectTraces
            };
        });
    }

}

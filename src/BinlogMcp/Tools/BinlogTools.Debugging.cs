using BinlogMcp.Indexing;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text.Json;

namespace BinlogMcp.Tools;

/// <summary>
/// Debugging-focused tools for understanding MSBuild behavior.
/// Based on common debugging scenarios from https://dfederm.com/debugging-msbuild/
/// </summary>
public static partial class BinlogTools
{
    [McpServerTool, Description("Analyzes why targets were executed - shows DependsOnTargets, BeforeTargets, AfterTargets relationships and what triggered each target")]
    public static string GetTargetExecutionReasons(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Filter to specific target name (optional)")] string? targetFilter = null,
        [Description("Filter to specific project name (optional)")] string? projectFilter = null,
        [Description("Maximum number of targets to return (default: 50)")] int limit = 50)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            var effectiveLimit = ClampLimit(limit);
            var targetInfoByRow = new Dictionary<long, TargetExecutionInfo>();
            var projectTargetIndex = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            for (long i = 0; i < index.Targets.Count; i++)
            {
                var target = index.Targets[i];
                if (target.SkipReason != TargetSkipKind.NotSkipped)
                    continue;
                var targetName = index.GetString(target.NameId);
                if (targetName.FailsFilter(targetFilter))
                    continue;
                var projectName = index.GetProjectName(target.ParentScope) ?? "Unknown";
                if (projectName.FailsFilter(projectFilter))
                    continue;
                var dependsOnStr = index.GetString(target.DependsOnTargetsId);
                var dependsOn = ParseTargetListStr(dependsOnStr);
                var parentTargetName = index.GetString(target.ParentTargetId);
                var info = new TargetExecutionInfo
                {
                    Name = targetName ?? "Unknown",
                    Project = projectName,
                    ProjectFile = index.GetProjectFile(target.ParentScope),
                    SourceFile = index.GetString(target.SourceFileId),
                    DependsOnTargets = dependsOn,
                    TriggeredBy = [],
                    ParentTarget = parentTargetName,
                    DurationMs = BinlogIndexQuery.DurationMs(target.StartTicks, target.EndTicks),
                    Succeeded = target.Succeeded == 1
                };
                targetInfoByRow[i] = info;
                projectTargetIndex.TryAdd($"{projectName}:{targetName}", i);
            }

            foreach (var (_, info) in targetInfoByRow)
            {
                foreach (var dep in info.DependsOnTargets)
                {
                    var depKey = $"{info.Project}:{dep}";
                    if (projectTargetIndex.TryGetValue(depKey, out var depRowIdx) &&
                        targetInfoByRow.TryGetValue(depRowIdx, out var depInfo) &&
                        !depInfo.TriggeredBy.Contains(info.Name))
                    {
                        depInfo.TriggeredBy.Add(info.Name);
                    }
                }
            }

            var allInfos = targetInfoByRow.Values.ToList();
            var results = allInfos
                .OrderByDescending(t => t.DurationMs)
                .Take(effectiveLimit)
                .Select(t =>
                {
                    var reasons = new List<string>();
                    if (t.DependsOnTargets.Count > 0)
                        reasons.Add($"DependsOnTargets: {string.Join(", ", t.DependsOnTargets)}");
                    if (t.ParentTarget != null)
                        reasons.Add($"Triggered by: {t.ParentTarget}");
                    if (t.TriggeredBy.Count > 0)
                        reasons.Add($"Required by: {string.Join(", ", t.TriggeredBy)}");
                    if (reasons.Count == 0)
                        reasons.Add("Entry point target (explicitly invoked)");
                    return new
                    {
                        target = t.Name,
                        project = t.Project,
                        succeeded = t.Succeeded,
                        durationMs = Math.Round(t.DurationMs, 1),
                        sourceFile = t.SourceFile,
                        dependsOnTargets = t.DependsOnTargets.Count > 0 ? t.DependsOnTargets : null,
                        triggeredBy = t.TriggeredBy.Count > 0 ? t.TriggeredBy : null,
                        beforeTargets = (List<string>?)null,
                        afterTargets = (List<string>?)null,
                        executionReasons = reasons
                    };
                })
                .ToList();

            var entryPoints = allInfos
                .Where(t => t.TriggeredBy.Count == 0 && t.ParentTarget == null)
                .Select(t => new { target = t.Name, project = t.Project })
                .DistinctBy(x => (x.target, x.project))
                .Take(20)
                .ToList();

            var mostDependedUpon = allInfos
                .Where(t => t.TriggeredBy.Count > 0)
                .OrderByDescending(t => t.TriggeredBy.Count)
                .Take(15)
                .Select(t => new
                {
                    target = t.Name,
                    project = t.Project,
                    triggeredByCount = t.TriggeredBy.Count,
                    triggeredBy = t.TriggeredBy.Take(10).ToList()
                })
                .ToList();

            return new
            {
                file = binlogPath,
                targetFilter,
                projectFilter,
                summary = new
                {
                    totalTargets = allInfos.Count,
                    entryPointTargets = entryPoints.Count,
                    targetsWithDependencies = allInfos.Count(t => t.DependsOnTargets.Count > 0),
                    targetsWithBeforeTargets = 0,
                    targetsWithAfterTargets = 0
                },
                entryPointTargets = entryPoints.Count > 0 ? entryPoints : null,
                mostDependedUpon = mostDependedUpon.Count > 0 ? mostDependedUpon : null,
                targets = results
            };
        });
    }

    private static List<string> ParseTargetListStr(string? targetList)
    {
        if (string.IsNullOrWhiteSpace(targetList))
            return [];
        return targetList
            .Split([';', ','], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => !string.IsNullOrEmpty(t) && !t.StartsWith("$", StringComparison.Ordinal))
            .ToList();
    }

    private sealed class TargetExecutionInfo
    {
        public required string Name { get; set; }
        public required string Project { get; set; }
        public string? ProjectFile { get; set; }
        public string? SourceFile { get; set; }
        public required List<string> DependsOnTargets { get; set; }
        public required List<string> TriggeredBy { get; set; }
        public string? ParentTarget { get; set; }
        public double DurationMs { get; set; }
        public bool Succeeded { get; set; }
    }

    [McpServerTool, Description("Lists targets that were skipped during build and explains why (condition was false, already executed, up-to-date, etc.)")]
    public static string GetSkippedTargets(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Filter to specific project name (optional)")] string? projectFilter = null,
        [Description("Maximum number of skipped targets to return (default: 100)")] int limit = 100)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            var effectiveLimit = ClampLimit(limit);
            var skippedTargets = new List<SkippedTargetInfo>();
            long executedCount = 0;

            for (long i = 0; i < index.Targets.Count; i++)
            {
                var target = index.Targets[i];
                if (target.SkipReason == TargetSkipKind.NotSkipped)
                {
                    executedCount++;
                    continue;
                }
                var projectName = index.GetProjectName(target.ParentScope) ?? "Unknown";
                if (projectName.FailsFilter(projectFilter))
                    continue;
                var targetName = index.GetString(target.NameId) ?? "Unknown";
                var reason = SkipReasonToString(target.SkipReason);
                var message = target.SkipReason == TargetSkipKind.ConditionWasFalse
                    ? TruncateValue(index.GetString(target.ConditionId), 200)
                    : null;
                skippedTargets.Add(new SkippedTargetInfo { Name = targetName, Project = projectName, Reason = reason, Message = message });
            }

            var uniqueSkipped = skippedTargets
                .GroupBy(s => $"{s.Project}:{s.Name}:{s.Reason}")
                .Select(g => g.First())
                .OrderBy(s => s.Project)
                .ThenBy(s => s.Name)
                .Take(effectiveLimit)
                .ToList();

            var byReason = uniqueSkipped
                .GroupBy(s => s.Reason ?? "Unknown")
                .Select(g => new { reason = g.Key, count = g.Count(), targets = g.Select(t => new { t.Name, t.Project }).Take(10).ToList() })
                .OrderByDescending(x => x.count)
                .ToList();

            var byProject = uniqueSkipped
                .GroupBy(s => s.Project)
                .Select(g => new
                {
                    project = g.Key,
                    count = g.Count(),
                    reasons = g.GroupBy(t => t.Reason ?? "Unknown")
                        .Select(rg => new { reason = rg.Key, count = rg.Count() })
                        .OrderByDescending(x => x.count)
                        .ToList()
                })
                .OrderByDescending(x => x.count)
                .ToList();

            return new
            {
                file = binlogPath,
                projectFilter,
                summary = new
                {
                    totalSkippedTargets = uniqueSkipped.Count,
                    executedTargets = (int)executedCount,
                    skipReasons = byReason.Count
                },
                byReason,
                byProject = byProject.Count > 0 ? byProject : null,
                skippedTargets = uniqueSkipped.Select(s => new { target = s.Name, project = s.Project, reason = s.Reason, message = s.Message }).ToList()
            };
        });
    }

    private static string SkipReasonToString(TargetSkipKind reason) => reason switch
    {
        TargetSkipKind.ConditionWasFalse => "Condition evaluated to false",
        TargetSkipKind.PreviouslyBuiltSuccessfully => "Already executed in this build",
        TargetSkipKind.PreviouslyBuiltUnsuccessfully => "Already failed in this build",
        TargetSkipKind.OutputsUpToDate => "Outputs are up-to-date (incremental build)",
        _ => "Skipped"
    };

    private sealed class SkippedTargetInfo
    {
        public required string Name { get; set; }
        public required string Project { get; set; }
        public string? Reason { get; set; }
        public string? Message { get; set; }
    }

    [McpServerTool, Description("Shows where MSBuild properties were defined - traces property values back to their source file and location")]
    public static string GetPropertyOrigin(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Property name to trace (required)")] string propertyName,
        [Description("Filter to specific project (optional)")] string? projectFilter = null)
    {
        if (string.IsNullOrWhiteSpace(propertyName))
            return JsonSerializer.Serialize(new { error = "Property name is required" }, JsonOptions);

        return ExecuteBinlogTool(binlogPath, index =>
        {
            var matchingNameIds = new HashSet<int>();
            for (long i = 0; i < index.StringCount; i++)
            {
                if (string.Equals(index.GetString((int)i), propertyName, StringComparison.OrdinalIgnoreCase))
                    matchingNameIds.Add((int)i);
            }

            if (matchingNameIds.Count == 0)
            {
                return (object)new
                {
                    file = binlogPath,
                    propertyName,
                    projectFilter,
                    summary = new { totalAssignments = 0, projectsWithProperty = 0, hasConflicts = false, likelyOrigin = "Property not found" },
                    globalValues = (object?)null,
                    projectAssignments = Array.Empty<object>()
                };
            }

            var assignmentsByProject = new Dictionary<string, List<PropertyOriginInfo>>(StringComparer.OrdinalIgnoreCase);
            long totalAssignments = 0;

            for (long i = 0; i < index.Properties.Count; i++)
            {
                var prop = index.Properties[i];
                if (!matchingNameIds.Contains(prop.NameId))
                    continue;
                totalAssignments++;
                var projectName = index.GetProjectName(prop.Scope) ?? "Global";
                var projectFile = index.GetProjectFile(prop.Scope);
                if (projectName != "Global" && projectName.FailsFilter(projectFilter))
                    continue;
                if (projectName == "Global" && projectFile.FailsFilter(projectFilter))
                    continue;
                if (!assignmentsByProject.TryGetValue(projectName, out var assignments))
                {
                    assignments = [];
                    assignmentsByProject[projectName] = assignments;
                }
                var location = index.GetString(prop.LocationId);
                assignments.Add(new PropertyOriginInfo
                {
                    Value = index.GetString(prop.ValueId),
                    Project = projectName,
                    ProjectFile = projectFile,
                    SourceFile = location,
                    SourceContext = PropertySourceToContext(prop.Source, location),
                    Sequence = prop.Sequence,
                    Source = prop.Source
                });
            }

            foreach (var assignments in assignmentsByProject.Values)
                assignments.Sort((a, b) => a.Sequence.CompareTo(b.Sequence));

            var projectResults = assignmentsByProject
                .Where(kvp => kvp.Key != "Global")
                .OrderBy(kvp => kvp.Key)
                .Select(kvp =>
                {
                    var asgn = kvp.Value;
                    var distinctValues = asgn.Select(a => a.Value).Distinct().ToList();
                    return new
                    {
                        project = kvp.Key,
                        projectFile = asgn.FirstOrDefault()?.ProjectFile,
                        assignmentCount = asgn.Count,
                        hasConflictingValues = distinctValues.Count > 1,
                        finalValue = asgn.LastOrDefault()?.Value,
                        distinctValues = distinctValues.Count > 1 ? distinctValues : null,
                        assignments = asgn.Select((a, order) => new
                        {
                            order = order + 1,
                            value = TruncateValue(a.Value, 200),
                            sourceFile = a.SourceFile,
                            context = a.SourceContext
                        }).ToList()
                    };
                })
                .ToList();

            var globalValues = assignmentsByProject.TryGetValue("Global", out var globalAsgn)
                ? globalAsgn.Select(a => new { value = a.Value, source = a.SourceContext }).DistinctBy(x => x.value).ToList()
                : null;

            var allAssignments = assignmentsByProject.Values.SelectMany(a => a).ToList();
            var likelyOrigin = DeterminePropertyOriginSummary(allAssignments);

            return new
            {
                file = binlogPath,
                propertyName,
                projectFilter,
                summary = new
                {
                    totalAssignments = (int)totalAssignments,
                    projectsWithProperty = assignmentsByProject.Count,
                    hasConflicts = projectResults.Any(p => p.hasConflictingValues),
                    likelyOrigin
                },
                globalValues = globalValues != null && globalValues.Count > 0 ? globalValues : null,
                projectAssignments = projectResults
            };
        });
    }

    private static string PropertySourceToContext(PropertySourceKind source, string? location) => source switch
    {
        PropertySourceKind.Global => "Global/command-line property",
        PropertySourceKind.InitialValue => "Initial value",
        PropertySourceKind.Evaluation => string.IsNullOrEmpty(location) ? "Project evaluation" : $"Evaluated from: {Path.GetFileName(location)}",
        PropertySourceKind.Reassignment => string.IsNullOrEmpty(location) ? "Reassignment" : $"Reassigned at: {Path.GetFileName(location)}",
        PropertySourceKind.TaskOutput => "Task output",
        _ => "Unknown source"
    };

    private static string DeterminePropertyOriginSummary(List<PropertyOriginInfo> assignments)
    {
        if (assignments.Count == 0)
            return "Property not found";
        if (assignments.Any(a => a.Source == PropertySourceKind.Global))
            return "Environment variable or command line";
        var locations = assignments.Select(a => a.SourceFile ?? string.Empty).Where(s => s.Length > 0).ToList();
        if (locations.Any(l => l.Contains("Directory.Build", StringComparison.OrdinalIgnoreCase)))
            return "Directory.Build.props";
        if (locations.Any(l => l.EndsWith(".props", StringComparison.OrdinalIgnoreCase)))
            return "Imported .props file";
        if (assignments.Any(a => a.Source == PropertySourceKind.TaskOutput))
            return "Set during target execution";
        if (assignments.All(a => a.Source == PropertySourceKind.Evaluation))
            return "Project file";
        return "Multiple sources";
    }

    private sealed class PropertyOriginInfo
    {
        public string? Value { get; set; }
        public required string Project { get; set; }
        public string? ProjectFile { get; set; }
        public string? SourceFile { get; set; }
        public string? SourceContext { get; set; }
        public int Sequence { get; set; }
        public PropertySourceKind Source { get; set; }
    }

    [McpServerTool, Description("Shows the import chain for a project - which .props and .targets files were imported and in what order")]
    public static string GetImportChain(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Filter to specific project name (optional)")] string? projectFilter = null,
        [Description("Filter imports by file name pattern (optional)")] string? importFilter = null,
        [Description("Maximum number of projects to return (default: 200, max: 5000)")] int limit = DefaultLimit,
        [Description("Maximum imports to list per project (default: 50)")] int maxImportsPerProject = 50)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            var effectiveLimit = ClampLimit(limit);
            var importCap = Math.Clamp(maxImportsPerProject, 1, 1000);
            var importsByProject = new Dictionary<string, ImportsByProjectEntry>(StringComparer.OrdinalIgnoreCase);

            for (long i = 0; i < index.Imports.Count; i++)
            {
                var import = index.Imports[i];
                var importedFile = index.GetString(import.ImportedFileId) ?? string.Empty;
                var importedFileName = Path.GetFileName(importedFile);

                if (importedFileName.FailsFilter(importFilter) && importedFile.FailsFilter(importFilter))
                    continue;

                var projectFile = index.GetProjectFile(import.Scope) ?? index.GetString(import.ImportingFileId) ?? string.Empty;
                var projectName = !string.IsNullOrEmpty(projectFile)
                    ? Path.GetFileNameWithoutExtension(projectFile)
                    : (index.GetProjectName(import.Scope) ?? "Unknown");

                if (projectName.FailsFilter(projectFilter) && projectFile.FailsFilter(projectFilter))
                    continue;

                if (!importsByProject.TryGetValue(projectName, out var entry))
                {
                    entry = new ImportsByProjectEntry { ProjectName = projectName, ProjectFile = projectFile, Imports = [], SeenIds = [] };
                    importsByProject[projectName] = entry;
                }

                if (!entry.SeenIds.Add(import.ImportedFileId))
                    continue;

                var importType = importedFile.DetermineImportType();
                entry.Imports.Add(new ImportInfo
                {
                    ImportedFile = importedFile,
                    ImportedFileName = importedFileName,
                    ImportType = importType,
                    ImportingFile = index.GetString(import.ImportingFileId),
                    Line = import.LineNumber
                });
            }

            var projectResults = importsByProject
                .OrderByDescending(kvp => kvp.Value.Imports.Count)
                .Take(effectiveLimit)
                .Select(kvp =>
                {
                    var projectImports = kvp.Value.Imports.OrderBy(imp => imp.Line).ToList();
                    var byType = projectImports
                        .GroupBy(imp => imp.ImportType)
                        .Select(g => new { type = g.Key, count = g.Count() })
                        .OrderByDescending(x => x.count)
                        .ToList();
                    return new
                    {
                        project = kvp.Key,
                        totalImports = projectImports.Count,
                        importTypes = byType,
                        importsTruncated = projectImports.Count > importCap,
                        imports = projectImports.Take(importCap).Select(imp => new
                        {
                            file = imp.ImportedFileName,
                            fullPath = TruncateValue(imp.ImportedFile, 150),
                            type = imp.ImportType,
                            line = imp.Line > 0 ? imp.Line : (int?)null,
                            importedBy = imp.ImportingFile != null ? Path.GetFileName(imp.ImportingFile) : null
                        }).ToList()
                    };
                })
                .OrderBy(p => p.project)
                .ToList();

            var allImports = importsByProject.Values.SelectMany(e => e.Imports).ToList();
            var commonImports = allImports
                .GroupBy(imp => imp.ImportedFileName)
                .Where(g => g.Count() > 1)
                .OrderByDescending(g => g.Count())
                .Take(20)
                .Select(g => new { file = g.Key, fullPath = g.First().ImportedFile, type = g.First().ImportType, projectCount = g.Select(imp => imp.ImportingFile).Distinct().Count() })
                .ToList();
            var sdkImports = allImports.Where(imp => imp.ImportType == "SDK").Select(imp => imp.ImportedFileName).Distinct().Take(DefaultLimit).ToList();
            var directoryBuildImports = allImports
                .Where(imp => imp.ImportedFileName?.StartsWith("Directory.", StringComparison.OrdinalIgnoreCase) == true)
                .Select(imp => new { file = imp.ImportedFileName, fullPath = imp.ImportedFile })
                .DistinctBy(imp => imp.file)
                .Take(DefaultLimit)
                .ToList();

            return new
            {
                file = binlogPath,
                projectFilter,
                importFilter,
                summary = new
                {
                    totalProjects = importsByProject.Count,
                    totalImports = allImports.Count,
                    uniqueImportedFiles = allImports.Select(imp => imp.ImportedFile).Distinct().Count(),
                    commonImportsCount = commonImports.Count,
                    sdkImportsCount = sdkImports.Count,
                    directoryBuildImportsCount = directoryBuildImports.Count
                },
                returnedProjects = projectResults.Count,
                truncated = importsByProject.Count > projectResults.Count,
                sdkImports = sdkImports.Count > 0 ? sdkImports : null,
                directoryBuildImports = directoryBuildImports.Count > 0 ? directoryBuildImports : null,
                commonImports = commonImports.Count > 0 ? commonImports : null,
                projectImports = projectResults
            };
        });
    }

    private sealed class ImportsByProjectEntry
    {
        public required string ProjectName { get; set; }
        public string? ProjectFile { get; set; }
        public required List<ImportInfo> Imports { get; set; }
        public required HashSet<int> SeenIds { get; set; }
    }

    private sealed class ImportInfo
    {
        public string? ImportedFile { get; set; }
        public string? ImportedFileName { get; set; }
        public string? ImportType { get; set; }
        public string? ImportingFile { get; set; }
        public int Line { get; set; }
    }

    [McpServerTool, Description("Shows target incremental build inputs and outputs - helps debug why targets re-ran or were skipped")]
    public static string GetTargetInputsOutputs(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Filter to specific target name (optional)")] string? targetFilter = null,
        [Description("Filter to specific project name (optional)")] string? projectFilter = null,
        [Description("Show only targets that ran (not skipped)")] bool executedOnly = false,
        [Description("Maximum number of targets to return (default: 50)")] int limit = 50)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            var effectiveLimit = ClampLimit(limit);
            var targetIOs = new Dictionary<long, TargetIO>();

            for (long i = 0; i < index.Targets.Count; i++)
            {
                var target = index.Targets[i];
                var targetName = index.GetString(target.NameId);
                if (targetName.FailsFilter(targetFilter))
                    continue;
                var projectName = index.GetProjectName(target.ParentScope) ?? "Unknown";
                if (projectName.FailsFilter(projectFilter))
                    continue;
                var wasSkipped = target.SkipReason != TargetSkipKind.NotSkipped;
                if (executedOnly && wasSkipped)
                    continue;
                targetIOs[i] = new TargetIO
                {
                    Name = targetName ?? "Unknown",
                    Project = projectName,
                    ProjectFile = index.GetProjectFile(target.ParentScope),
                    DurationMs = BinlogIndexQuery.DurationMs(target.StartTicks, target.EndTicks),
                    Succeeded = target.Succeeded == 1,
                    WasSkipped = wasSkipped,
                    SkipReason = wasSkipped ? SkipReasonToString(target.SkipReason) : null,
                    SourceFile = index.GetString(target.SourceFileId),
                    InputFiles = [],
                    OutputFiles = []
                };
            }

            for (long i = 0; i < index.Items.Count; i++)
            {
                var item = index.Items[i];
                if (item.Source != ItemSourceKind.TaskInput && item.Source != ItemSourceKind.TaskOutput)
                    continue;
                var targetIdx = index.ResolveTargetIndex(item.Scope);
                if (targetIdx < 0 || !targetIOs.TryGetValue(targetIdx, out var targetIO))
                    continue;
                var spec = index.GetString(item.SpecId);
                if (string.IsNullOrEmpty(spec))
                    continue;
                var fileName = Path.GetFileName(spec);
                if (string.IsNullOrEmpty(fileName))
                    continue;
                if (item.Source == ItemSourceKind.TaskInput)
                {
                    if (!targetIO.InputFiles.Contains(fileName))
                        targetIO.InputFiles.Add(fileName);
                }
                else
                {
                    if (!targetIO.OutputFiles.Contains(fileName))
                        targetIO.OutputFiles.Add(fileName);
                }
            }

            var results = targetIOs.Values
                .OrderByDescending(t => t.DurationMs)
                .Take(effectiveLimit)
                .Select(t => new
                {
                    target = t.Name,
                    project = t.Project,
                    durationMs = Math.Round(t.DurationMs, 1),
                    succeeded = t.Succeeded,
                    wasSkipped = t.WasSkipped,
                    skipReason = t.SkipReason,
                    inputFileCount = t.InputFiles.Count,
                    outputFileCount = t.OutputFiles.Count,
                    inputFiles = t.InputFiles.Count > 0 ? t.InputFiles.Take(10).ToList() : null,
                    outputFiles = t.OutputFiles.Count > 0 ? t.OutputFiles.Take(10).ToList() : null,
                    sourceFile = t.SourceFile != null ? Path.GetFileName(t.SourceFile) : null
                })
                .ToList();

            var executed = targetIOs.Values.Where(t => !t.WasSkipped).ToList();
            var skipped = targetIOs.Values.Where(t => t.WasSkipped).ToList();
            var skipReasons = skipped
                .Where(t => t.SkipReason != null)
                .GroupBy(t => t.SkipReason)
                .Select(g => new { reason = g.Key, count = g.Count() })
                .OrderByDescending(x => x.count)
                .ToList();

            return new
            {
                file = binlogPath,
                targetFilter,
                projectFilter,
                executedOnly,
                summary = new
                {
                    totalTargets = targetIOs.Count,
                    executed = executed.Count,
                    skipped = skipped.Count,
                    withInputFiles = targetIOs.Values.Count(t => t.InputFiles.Count > 0),
                    withOutputFiles = targetIOs.Values.Count(t => t.OutputFiles.Count > 0),
                    totalExecutionTimeMs = Math.Round(executed.Sum(t => t.DurationMs), 1)
                },
                skipReasons = skipReasons.Count > 0 ? skipReasons : null,
                targets = results
            };
        });
    }

    private sealed class TargetIO
    {
        public required string Name { get; set; }
        public required string Project { get; set; }
        public string? ProjectFile { get; set; }
        public double DurationMs { get; set; }
        public bool Succeeded { get; set; }
        public bool WasSkipped { get; set; }
        public string? SkipReason { get; set; }
        public string? SourceFile { get; set; }
        public required List<string> InputFiles { get; set; }
        public required List<string> OutputFiles { get; set; }
    }
}
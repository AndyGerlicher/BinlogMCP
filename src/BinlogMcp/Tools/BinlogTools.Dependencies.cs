using BinlogMcp.Indexing;
using ModelContextProtocol.Server;
using System.ComponentModel;

namespace BinlogMcp.Tools;

public static partial class BinlogTools
{
    [McpServerTool, Description("Gets project dependency graph showing which projects depend on which, build order, and parallel vs sequential execution")]
    public static string GetProjectDependencies(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Output format: json (default), markdown, csv")] string format = "json",
        [Description("Include target-level details showing which targets triggered child builds (default: false)")] bool includeTargetDetails = false)
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;

        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, "Project Dependencies", index =>
        {
            // Resolve the ProjectReference item type string ID in one pass
            int projectRefTypeId = -1;
            for (long i = 0; i < index.StringCount; i++)
            {
                if (string.Equals(index.GetString((int)i), "ProjectReference", StringComparison.OrdinalIgnoreCase))
                {
                    projectRefTypeId = (int)i;
                    break;
                }
            }

            // Collect unique projects by file path
            var projectMap = new Dictionary<string, ProjectInfo>(StringComparer.OrdinalIgnoreCase);
            for (long i = 0; i < index.Projects.Count; i++)
            {
                var proj = index.Projects[i];
                var projectFile = index.GetString(proj.ProjectFileId);
                if (string.IsNullOrEmpty(projectFile))
                    continue;
                if (!projectMap.TryGetValue(projectFile, out var info))
                {
                    info = new ProjectInfo
                    {
                        Name = index.GetString(proj.NameId) ?? Path.GetFileNameWithoutExtension(projectFile),
                        ProjectFile = projectFile,
                        TargetFramework = index.GetString(proj.TargetFrameworkId),
                        Dependencies = [],
                        StartTicks = proj.StartTicks,
                        EndTicks = proj.EndTicks
                    };
                    projectMap[projectFile] = info;
                }
                else
                {
                    if (proj.StartTicks < info.StartTicks) info.StartTicks = proj.StartTicks;
                    if (proj.EndTicks > info.EndTicks) info.EndTicks = proj.EndTicks;
                }
            }

            // Collect ProjectReference items to build dependency edges
            if (projectRefTypeId >= 0)
            {
                for (long i = 0; i < index.Items.Count; i++)
                {
                    var item = index.Items[i];
                    if (item.ItemTypeId != projectRefTypeId)
                        continue;
                    if (item.Source != ItemSourceKind.Evaluation)
                        continue;
                    var ownerProjectFile = index.GetProjectFile(item.Scope);
                    if (string.IsNullOrEmpty(ownerProjectFile) || !projectMap.TryGetValue(ownerProjectFile, out var ownerInfo))
                        continue;
                    var referencedSpec = index.GetString(item.SpecId);
                    if (string.IsNullOrEmpty(referencedSpec))
                        continue;
                    var ownerDir = Path.GetDirectoryName(ownerProjectFile);
                    if (!string.IsNullOrEmpty(ownerDir))
                    {
                        var fullPath = Path.GetFullPath(Path.Combine(ownerDir, referencedSpec));
                        if (!ownerInfo.Dependencies.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
                            ownerInfo.Dependencies.Add(fullPath);
                    }
                }
            }

            var buildOrder = projectMap.Values
                .OrderBy(p => p.StartTicks)
                .Select((p, idx) => new { p.ProjectFile, Order = idx + 1 })
                .ToDictionary(x => x.ProjectFile, x => x.Order, StringComparer.OrdinalIgnoreCase);

            var projectList = projectMap.Values
                .Select(p => (p.Name, p.StartTicks, p.EndTicks))
                .ToList();
            var parallelGroups = DetectParallelGroupsFromTicks(projectList);

            var projectsOutput = projectMap.Values
                .OrderBy(p => p.StartTicks)
                .Select(p =>
                {
                    var durationMs = BinlogIndexQuery.DurationMs(p.StartTicks, p.EndTicks);
                    return new
                    {
                        name = p.Name,
                        projectFile = p.ProjectFile,
                        targetFramework = p.TargetFramework,
                        buildOrder = buildOrder.GetValueOrDefault(p.ProjectFile, 0),
                        durationMs = Math.Round(durationMs, 1),
                        durationFormatted = FormatDuration(TimeSpan.FromMilliseconds(durationMs)),
                        startTime = BinlogIndexQuery.ToDateTime(p.StartTicks).ToTimeString(),
                        endTime = BinlogIndexQuery.ToDateTime(p.EndTicks).ToTimeString(),
                        dependsOn = p.Dependencies
                            .Take(200)
                            .Select(d => projectMap.TryGetValue(d, out var dep) ? dep.Name : Path.GetFileNameWithoutExtension(d))
                            .ToList(),
                        dependencyCount = p.Dependencies.Count
                    };
                })
                .ToList();

            var allDependencies = projectMap.Values.SelectMany(p => p.Dependencies).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var rootProjects = projectMap.Keys.Where(p => !allDependencies.Contains(p)).ToList();

            // Target invocations: find MSBuild tasks and their input items
            object? targetInvocations = null;
            if (includeTargetDetails)
            {
                int msbuildNameId = -1, callTargetNameId = -1;
                int projectsParamId = -1, targetsParamId = -1;
                for (long i = 0; i < index.StringCount; i++)
                {
                    var s = index.GetString((int)i);
                    if (string.Equals(s, "MSBuild", StringComparison.OrdinalIgnoreCase)) msbuildNameId = (int)i;
                    else if (string.Equals(s, "CallTarget", StringComparison.OrdinalIgnoreCase)) callTargetNameId = (int)i;
                    else if (string.Equals(s, "Projects", StringComparison.OrdinalIgnoreCase)) projectsParamId = (int)i;
                    else if (string.Equals(s, "Targets", StringComparison.OrdinalIgnoreCase)) targetsParamId = (int)i;
                }

                var invocations = new List<object>();

                // Collect the task scopes first and sweep the item table once; looking up each task's
                // parameters by rescanning items would be O(tasks x items).
                var taskScopes = new Dictionary<int, (List<string> Projects, List<string> Targets)>();
                var msbuildTasks = new List<long>();
                for (long taskIdx = 0; taskIdx < index.Tasks.Count; taskIdx++)
                {
                    var task = index.Tasks[taskIdx];
                    if (task.NameId != msbuildNameId && task.NameId != callTargetNameId)
                        continue;
                    msbuildTasks.Add(taskIdx);
                    taskScopes[ScopeHandle.Create(ScopeKind.Task, (int)taskIdx).Value] = ([], []);
                }

                if (taskScopes.Count > 0)
                {
                    for (long itemIdx = 0; itemIdx < index.Items.Count; itemIdx++)
                    {
                        var item = index.Items[itemIdx];
                        if (item.Source != ItemSourceKind.TaskInput)
                            continue;
                        if (!taskScopes.TryGetValue(item.Scope, out var buckets))
                            continue;
                        var spec = index.GetString(item.SpecId);
                        if (string.IsNullOrEmpty(spec))
                            continue;
                        if (item.ParameterNameId == projectsParamId && buckets.Projects.Count < 200)
                            buckets.Projects.Add(Path.GetFileName(spec));
                        else if (item.ParameterNameId == targetsParamId && buckets.Targets.Count < 50)
                            buckets.Targets.Add(spec);
                    }
                }

                foreach (var taskIdx in msbuildTasks)
                {
                    var task = index.Tasks[taskIdx];
                    var (targetProjects, targetTargets) = taskScopes[ScopeHandle.Create(ScopeKind.Task, (int)taskIdx).Value];
                    if (targetProjects.Count > 0 || targetTargets.Count > 0)
                    {
                        invocations.Add(new
                        {
                            callerProject = index.GetProjectName(task.ParentScope),
                            callerTarget = index.GetTargetName(task.ParentScope),
                            targetProjects,
                            targetsInvoked = targetTargets,
                            durationMs = Math.Round(BinlogIndexQuery.DurationMs(task.StartTicks, task.EndTicks), 1)
                        });
                    }
                }

                var byCallerProject = invocations
                    .Cast<dynamic>()
                    .GroupBy(i => (string?)i.callerProject ?? "Unknown")
                    .Select(g => new
                    {
                        project = g.Key,
                        callCount = g.Count(),
                        callerTargets = g.Select(i => (string?)i.callerTarget).Where(t => t != null).Distinct().Take(50).ToList(),
                        childProjectsCalled = g.SelectMany(i => (IEnumerable<string>)i.targetProjects).Distinct().Take(100).ToList(),
                        childTargetsInvoked = g.SelectMany(i => (IEnumerable<string>)i.targetsInvoked).Where(t => t != null).Distinct().Take(50).ToList()
                    })
                    .OrderByDescending(x => x.callCount)
                    .Take(DefaultLimit)
                    .ToList();

                targetInvocations = new
                {
                    totalInvocations = invocations.Count,
                    byCallerProject,
                    recentCalls = invocations.Take(30).ToList()
                };
            }

            return new
            {
                file = binlogPath,
                includeTargetDetails,
                projectCount = projectMap.Count,
                rootProjects = rootProjects.Select(p => projectMap[p].Name).Take(DefaultLimit).ToList(),
                parallelism = new
                {
                    maxParallelProjects = parallelGroups.Count > 0 ? parallelGroups.Max(g => g.Count) : 1,
                    // A wide build can put thousands of project names into a single group; the counts
                    // are what matter, not an exhaustive listing.
                    parallelGroupCount = parallelGroups.Count,
                    parallelGroups = parallelGroups.Take(20).Select(g => g.Take(50).ToList()).ToList()
                },
                returnedProjects = Math.Min(projectsOutput.Count, MaxLimit),
                truncated = projectsOutput.Count > MaxLimit,
                projects = projectsOutput.Take(MaxLimit).ToList(),
                targetInvocations
            };
        });
    }

    private static List<List<string>> DetectParallelGroupsFromTicks(List<(string Name, long StartTicks, long EndTicks)> projects)
    {
        if (projects.Count == 0) return [];
        var groups = new List<List<string>>();
        var sorted = projects.OrderBy(p => p.StartTicks).ToList();
        var currentGroup = new List<string> { sorted[0].Name };
        var groupEndTicks = sorted[0].EndTicks;
        for (int i = 1; i < sorted.Count; i++)
        {
            var proj = sorted[i];
            if (proj.StartTicks < groupEndTicks)
            {
                currentGroup.Add(proj.Name);
                if (proj.EndTicks > groupEndTicks) groupEndTicks = proj.EndTicks;
            }
            else
            {
                if (currentGroup.Count > 1) groups.Add(currentGroup);
                currentGroup = [proj.Name];
                groupEndTicks = proj.EndTicks;
            }
        }
        if (currentGroup.Count > 1) groups.Add(currentGroup);
        return groups;
    }

    private sealed class ProjectInfo
    {
        public required string Name { get; set; }
        public required string ProjectFile { get; set; }
        public string? TargetFramework { get; set; }
        public required List<string> Dependencies { get; set; }
        public long StartTicks { get; set; }
        public long EndTicks { get; set; }
    }

    [McpServerTool, Description("Analyzes NuGet package restore from a binlog - shows packages, timing, and any restore issues")]
    public static string GetNuGetRestoreAnalysis(
        [Description("Path to the binlog file")] string binlogPath)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            // Resolve item type IDs in one pass
            int packageRefTypeId = -1;
            for (long i = 0; i < index.StringCount; i++)
            {
                if (string.Equals(index.GetString((int)i), "PackageReference", StringComparison.OrdinalIgnoreCase))
                {
                    packageRefTypeId = (int)i;
                    break;
                }
            }

            // Find restore targets
            var restoreTargets = new List<object>();
            double totalRestoreTime = 0;
            for (long i = 0; i < index.Targets.Count; i++)
            {
                var target = index.Targets[i];
                if (target.SkipReason != TargetSkipKind.NotSkipped)
                    continue;
                var targetName = index.GetString(target.NameId) ?? string.Empty;
                if (!targetName.Contains("Restore", StringComparison.OrdinalIgnoreCase) &&
                    !targetName.Contains("NuGet", StringComparison.OrdinalIgnoreCase))
                    continue;
                var durationMs = BinlogIndexQuery.DurationMs(target.StartTicks, target.EndTicks);
                totalRestoreTime += durationMs;
                restoreTargets.Add(new
                {
                    name = targetName,
                    project = index.GetProjectName(target.ParentScope),
                    durationMs = Math.Round(durationMs, 1),
                    succeeded = target.Succeeded == 1
                });
            }

            // Find PackageReference evaluation items
            var packagesByProject = new Dictionary<string, List<(string Package, string? Version)>>(StringComparer.OrdinalIgnoreCase);
            if (packageRefTypeId >= 0)
            {
                for (long i = 0; i < index.Items.Count; i++)
                {
                    var item = index.Items[i];
                    if (item.ItemTypeId != packageRefTypeId)
                        continue;
                    if (item.Source != ItemSourceKind.Evaluation)
                        continue;
                    var projectFile = index.GetProjectFile(item.Scope) ?? string.Empty;
                    var projectKey = Path.GetFileName(projectFile) ?? "Unknown";
                    if (!packagesByProject.TryGetValue(projectKey, out var pkgList))
                    {
                        pkgList = [];
                        packagesByProject[projectKey] = pkgList;
                    }
                    var packageName = index.GetString(item.SpecId) ?? string.Empty;
                    var version = index.GetItemMetadata(i, "Version");
                    var pkgKey = $"{projectFile}:{packageName}";
                    if (!pkgList.Any(p => string.Equals(p.Package, packageName, StringComparison.OrdinalIgnoreCase)))
                        pkgList.Add((packageName, version));
                }
            }

            var totalPackages = packagesByProject.Values.Sum(p => p.Count);

            // Find NU* diagnostics
            var restoreWarnings = new List<object>();
            var restoreErrors = new List<object>();
            for (long i = 0; i < index.Diagnostics.Count; i++)
            {
                var diag = index.Diagnostics[i];
                var code = index.GetString(diag.CodeId) ?? string.Empty;
                if (!code.StartsWith("NU", StringComparison.OrdinalIgnoreCase))
                    continue;
                var item = new { code, message = TruncateValue(index.GetString(diag.MessageId), 200), project = Path.GetFileName(index.GetString(diag.ProjectFileId)) };
                if (diag.Kind == DiagnosticKind.Warning)
                    restoreWarnings.Add(item);
                else
                    restoreErrors.Add(item);
            }

            var packagesByProjectOutput = packagesByProject
                .Select(kvp => new
                {
                    project = kvp.Key,
                    packageCount = kvp.Value.Count,
                    packages = kvp.Value.Select(p => new { package = p.Package, version = p.Version }).ToList()
                })
                .OrderByDescending(p => p.packageCount)
                .ToList();

            var sortedRestoreTargets = restoreTargets
                .Cast<dynamic>()
                .OrderByDescending(t => (double)t.durationMs)
                .Take(20)
                .ToList<object>();

            return new
            {
                file = binlogPath,
                summary = new
                {
                    totalRestoreTimeMs = Math.Round(totalRestoreTime, 1),
                    totalRestoreTimeFormatted = FormatDuration(TimeSpan.FromMilliseconds(totalRestoreTime)),
                    totalPackages,
                    projectsWithPackages = packagesByProject.Count,
                    restoreWarnings = restoreWarnings.Count,
                    restoreErrors = restoreErrors.Count
                },
                restoreTargets = sortedRestoreTargets,
                packagesByProject = packagesByProjectOutput,
                restoreWarnings = restoreWarnings.Count > 0 ? restoreWarnings : null,
                restoreErrors = restoreErrors.Count > 0 ? restoreErrors : null,
                restoreMessages = (object?)null
            };
        });
    }

    [McpServerTool, Description("Analyzes assembly references from a binlog - shows all references, their paths, and any issues")]
    public static string GetAssemblyReferences(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Output format: json (default), markdown, csv")] string format = "json",
        [Description("Filter by project name (optional)")] string? projectFilter = null)
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;

        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, "Assembly References", index =>
        {
            // Resolve type IDs
            int referenceTypeId = -1, projRefTypeId = -1;
            for (long i = 0; i < index.StringCount; i++)
            {
                var s = index.GetString((int)i);
                if (string.Equals(s, "Reference", StringComparison.OrdinalIgnoreCase)) referenceTypeId = (int)i;
                else if (string.Equals(s, "ProjectReference", StringComparison.OrdinalIgnoreCase)) projRefTypeId = (int)i;
                if (referenceTypeId >= 0 && projRefTypeId >= 0) break;
            }

            var assemblyReferences = new List<(string Assembly, string? HintPath, string? Project, string? ProjectFile)>();
            var projectReferences = new List<(string Referenced, string? FullPath, string? FromProject, string? FromProjectFile)>();
            var seenAssemblyRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenProjRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (long i = 0; i < index.Items.Count; i++)
            {
                var item = index.Items[i];
                if (item.Source != ItemSourceKind.Evaluation)
                    continue;

                if (item.ItemTypeId == referenceTypeId)
                {
                    var projectFile = index.GetProjectFile(item.Scope);
                    var projectName = Path.GetFileName(projectFile);
                    if (!projectName.MatchesFilter(projectFilter))
                        continue;
                    var assembly = index.GetString(item.SpecId) ?? string.Empty;
                    var dedupeKey = $"{projectFile}:{assembly}";
                    if (!seenAssemblyRefs.Add(dedupeKey))
                        continue;
                    var hintPath = index.GetItemMetadata(i, "HintPath");
                    assemblyReferences.Add((assembly, hintPath, projectName, projectFile));
                }
                else if (item.ItemTypeId == projRefTypeId)
                {
                    var fromProjectFile = index.GetProjectFile(item.Scope);
                    var fromProject = Path.GetFileName(fromProjectFile);
                    if (!fromProject.MatchesFilter(projectFilter))
                        continue;
                    var refSpec = index.GetString(item.SpecId) ?? string.Empty;
                    var dedupeKey = $"{fromProjectFile}:{refSpec}";
                    if (!seenProjRefs.Add(dedupeKey))
                        continue;
                    projectReferences.Add((Path.GetFileName(refSpec), refSpec, fromProject, fromProjectFile));
                }
            }

            assemblyReferences = assemblyReferences.OrderBy(r => r.Assembly).ToList();
            projectReferences = projectReferences.OrderBy(r => r.Referenced).ToList();

            // Ref warnings
            var referenceWarnings = new List<object>();
            var seenWarnKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (long i = 0; i < index.Diagnostics.Count; i++)
            {
                var diag = index.Diagnostics[i];
                if (diag.Kind != DiagnosticKind.Warning)
                    continue;
                var code = index.GetString(diag.CodeId) ?? string.Empty;
                if (!code.StartsWith("CS", StringComparison.OrdinalIgnoreCase) &&
                    !code.StartsWith("MSB", StringComparison.OrdinalIgnoreCase))
                    continue;
                var msg = index.GetString(diag.MessageId) ?? string.Empty;
                if (!msg.Contains("reference", StringComparison.OrdinalIgnoreCase) &&
                    !msg.Contains("assembly", StringComparison.OrdinalIgnoreCase))
                    continue;
                var dedupeKey = $"{code}:{msg}";
                if (!seenWarnKeys.Add(dedupeKey))
                    continue;
                referenceWarnings.Add(new { code, message = msg, project = Path.GetFileName(index.GetString(diag.ProjectFileId)) });
            }

            var referencesByProject = assemblyReferences
                .GroupBy(r => r.Project ?? "Unknown")
                .Select(g => new
                {
                    project = g.Key,
                    referenceCount = g.Count(),
                    references = g.Select(r => new { assembly = r.Assembly, hintPath = r.HintPath }).Take(20).ToList()
                })
                .OrderByDescending(p => p.referenceCount)
                .Take(DefaultLimit)
                .ToList();

            var uniqueAssemblies = assemblyReferences.Select(r => r.Assembly).Distinct().Count();

            return new
            {
                file = binlogPath,
                projectFilter,
                summary = new
                {
                    totalReferences = assemblyReferences.Count,
                    uniqueAssemblies,
                    projectReferences = projectReferences.Count,
                    projectsWithReferences = referencesByProject.Count,
                    referenceWarnings = referenceWarnings.Count
                },
                referencesByProject,
                projectReferences = projectReferences.Take(MaxLimit).Select(r => new
                {
                    referencedProject = r.Referenced,
                    fullPath = r.FullPath,
                    fromProject = r.FromProject,
                    fromProjectFile = r.FromProjectFile
                }).ToList(),
                referenceWarnings = referenceWarnings.Count > 0 ? referenceWarnings.Take(DefaultLimit).ToList() : null
            };
        });
    }

    [McpServerTool, Description("Detects projects that are built but whose outputs aren't referenced by any other project, which may indicate dead code or unnecessary build work")]
    public static string GetUnusedProjectOutputs(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Exclude test projects from analysis (default: true)")] bool excludeTests = true)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            int projRefTypeId = -1, referenceTypeId = -1;
            for (long i = 0; i < index.StringCount; i++)
            {
                var s = index.GetString((int)i);
                if (string.Equals(s, "ProjectReference", StringComparison.OrdinalIgnoreCase)) projRefTypeId = (int)i;
                else if (string.Equals(s, "Reference", StringComparison.OrdinalIgnoreCase)) referenceTypeId = (int)i;
                if (projRefTypeId >= 0 && referenceTypeId >= 0) break;
            }

            var projectInfos = new Dictionary<string, UnusedProjectInfo>(StringComparer.OrdinalIgnoreCase);
            long buildStartTicks = index.BuildStartTicks;
            long buildEndTicks = index.BuildEndTicks;

            for (long i = 0; i < index.Projects.Count; i++)
            {
                var proj = index.Projects[i];
                var projectFile = index.GetString(proj.ProjectFileId);
                if (string.IsNullOrEmpty(projectFile))
                    continue;
                if (projectInfos.ContainsKey(projectFile))
                    continue;
                var name = index.GetString(proj.NameId) ?? Path.GetFileNameWithoutExtension(projectFile);
                var isTestProject = name.Contains("Test", StringComparison.OrdinalIgnoreCase) ||
                                    name.EndsWith(".Test", StringComparison.OrdinalIgnoreCase) ||
                                    name.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase);
                projectInfos[projectFile] = new UnusedProjectInfo
                {
                    Name = name,
                    ProjectFile = projectFile,
                    AssemblyName = name,
                    TargetFramework = index.GetString(proj.TargetFrameworkId),
                    IsTestProject = isTestProject,
                    DurationMs = BinlogIndexQuery.DurationMs(proj.StartTicks, proj.EndTicks),
                    ReferencedBy = []
                };
            }

            var referencedProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var assemblyReferences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (long i = 0; i < index.Items.Count; i++)
            {
                var item = index.Items[i];
                if (item.Source != ItemSourceKind.Evaluation)
                    continue;

                if (item.ItemTypeId == projRefTypeId)
                {
                    var ownerFile = index.GetProjectFile(item.Scope);
                    var refSpec = index.GetString(item.SpecId);
                    if (string.IsNullOrEmpty(ownerFile) || string.IsNullOrEmpty(refSpec))
                        continue;
                    var ownerDir = Path.GetDirectoryName(ownerFile);
                    if (string.IsNullOrEmpty(ownerDir))
                        continue;
                    var fullPath = Path.GetFullPath(Path.Combine(ownerDir, refSpec));
                    referencedProjects.Add(fullPath);
                    if (projectInfos.TryGetValue(fullPath, out var refProject))
                    {
                        var ownerName = projectInfos.TryGetValue(ownerFile, out var owner)
                            ? owner.Name
                            : Path.GetFileNameWithoutExtension(ownerFile);
                        if (!refProject.ReferencedBy.Contains(ownerName))
                            refProject.ReferencedBy.Add(ownerName);
                    }
                }
                else if (item.ItemTypeId == referenceTypeId)
                {
                    var assemblySpec = index.GetString(item.SpecId);
                    if (!string.IsNullOrEmpty(assemblySpec))
                        assemblyReferences.Add(assemblySpec.Split(',')[0].Trim());
                }
            }

            var unusedProjects = projectInfos.Values
                .Where(p => !referencedProjects.Contains(p.ProjectFile) &&
                           !assemblyReferences.Contains(p.AssemblyName) &&
                           (!excludeTests || !p.IsTestProject))
                .OrderByDescending(p => p.DurationMs)
                .ToList();

            var entryPoints = unusedProjects
                .Where(p => p.Name.EndsWith(".App", StringComparison.OrdinalIgnoreCase) ||
                           p.Name.EndsWith(".Exe", StringComparison.OrdinalIgnoreCase) ||
                           p.Name.Contains("Program", StringComparison.OrdinalIgnoreCase) ||
                           p.Name.Contains("Console", StringComparison.OrdinalIgnoreCase) ||
                           p.Name.Contains("Web", StringComparison.OrdinalIgnoreCase) ||
                           p.Name.Contains("Api", StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Name)
                .ToList();

            var potentiallyUnused = unusedProjects.Where(p => !entryPoints.Contains(p.Name)).ToList();
            var totalWastedTime = potentiallyUnused.Sum(p => p.DurationMs);
            var buildDuration = BinlogIndexQuery.DurationMs(buildStartTicks, buildEndTicks);

            return new
            {
                file = binlogPath,
                excludeTests,
                summary = new
                {
                    totalProjects = projectInfos.Count,
                    unreferencedProjects = unusedProjects.Count,
                    likelyEntryPoints = entryPoints.Count,
                    potentiallyUnused = potentiallyUnused.Count,
                    potentialWastedTimeMs = Math.Round(totalWastedTime, 1),
                    potentialWastedTimeFormatted = FormatDuration(TimeSpan.FromMilliseconds(totalWastedTime)),
                    wastedPercentOfBuild = buildDuration > 0 ? Math.Round(totalWastedTime / buildDuration * 100, 1) : 0
                },
                likelyEntryPoints = entryPoints.Count > 0 ? entryPoints : null,
                potentiallyUnusedProjects = potentiallyUnused.Select(p => new
                {
                    name = p.Name,
                    projectFile = p.ProjectFile,
                    targetFramework = p.TargetFramework,
                    durationMs = Math.Round(p.DurationMs, 1),
                    durationFormatted = FormatDuration(TimeSpan.FromMilliseconds(p.DurationMs)),
                    isTestProject = p.IsTestProject
                }).ToList(),
                allUnreferencedProjects = unusedProjects.Select(p => new
                {
                    name = p.Name,
                    projectFile = p.ProjectFile,
                    isTestProject = p.IsTestProject,
                    isLikelyEntryPoint = entryPoints.Contains(p.Name)
                }).ToList()
            };
        });
    }

    private sealed class UnusedProjectInfo
    {
        public required string Name { get; set; }
        public required string ProjectFile { get; set; }
        public required string AssemblyName { get; set; }
        public string? TargetFramework { get; set; }
        public bool IsTestProject { get; set; }
        public double DurationMs { get; set; }
        public required List<string> ReferencedBy { get; set; }
    }

    [McpServerTool, Description("Analyzes target dependency graph showing which targets depend on which, finds circular dependencies and redundant dependency chains")]
    public static string GetTargetDependencyGraph(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Filter to specific project name (optional)")] string? projectFilter = null,
        [Description("Filter to specific target name (optional)")] string? targetFilter = null)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            var targetInfos = new Dictionary<string, TargetDepInfo>(StringComparer.OrdinalIgnoreCase);
            var projectTargets = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            for (long i = 0; i < index.Targets.Count; i++)
            {
                var target = index.Targets[i];
                var projectName = index.GetProjectName(target.ParentScope) ?? "Unknown";
                if (projectName.FailsFilter(projectFilter))
                    continue;
                var targetName = index.GetString(target.NameId);
                if (targetName.FailsFilter(targetFilter))
                    continue;

                var key = $"{projectName}:{targetName}";
                if (!targetInfos.ContainsKey(key))
                {
                    var dependsOnStr = index.GetString(target.DependsOnTargetsId);
                    var dependsOn = dependsOnStr?.Split([';'], StringSplitOptions.RemoveEmptyEntries)
                        .Select(d => d.Trim()).Where(d => !string.IsNullOrEmpty(d)).ToList() ?? [];
                    targetInfos[key] = new TargetDepInfo
                    {
                        Name = targetName ?? "Unknown",
                        Project = projectName,
                        DependsOn = dependsOn,
                        DependedOnBy = [],
                        DurationMs = BinlogIndexQuery.DurationMs(target.StartTicks, target.EndTicks),
                        WasSkipped = target.SkipReason != TargetSkipKind.NotSkipped
                    };
                    if (!projectTargets.TryGetValue(projectName, out var projTargetList))
                    {
                        projTargetList = [];
                        projectTargets[projectName] = projTargetList;
                    }
                    if (!projTargetList.Contains(targetName ?? string.Empty))
                        projTargetList.Add(targetName ?? string.Empty);
                }
            }

            foreach (var kvp in targetInfos)
            {
                foreach (var dep in kvp.Value.DependsOn)
                {
                    var depKey = $"{kvp.Value.Project}:{dep}";
                    if (targetInfos.TryGetValue(depKey, out var depTarget) && !depTarget.DependedOnBy.Contains(kvp.Value.Name))
                        depTarget.DependedOnBy.Add(kvp.Value.Name);
                }
            }

            var circularDeps = new List<object>();
            var visited = new HashSet<string>();
            var recursionStack = new HashSet<string>();
            foreach (var kvp in targetInfos)
            {
                var cycle = FindTargetCycle(kvp.Key, targetInfos, visited, recursionStack, []);
                if (cycle != null && cycle.Count > 0)
                    circularDeps.Add(new { project = kvp.Value.Project, cycle });
            }

            var rootTargets = targetInfos.Values.Where(t => t.DependedOnBy.Count == 0).Select(t => new { t.Name, t.Project }).ToList();
            var leafTargets = targetInfos.Values.Where(t => t.DependsOn.Count == 0 && t.DependedOnBy.Count > 0)
                .Select(t => new { t.Name, t.Project, dependedOnBy = t.DependedOnBy.Count })
                .OrderByDescending(t => t.dependedOnBy).ToList();

            var bottlenecks = targetInfos.Values.Where(t => t.DependedOnBy.Count >= 3)
                .OrderByDescending(t => t.DependedOnBy.Count)
                .Select(t => new { target = t.Name, project = t.Project, dependedOnByCount = t.DependedOnBy.Count, dependedOnBy = t.DependedOnBy.Take(10).ToList(), durationMs = Math.Round(t.DurationMs, 1) })
                .Take(20)
                .ToList();

            var redundantDeps = new List<object>();
            foreach (var kvp in targetInfos)
            {
                var deps = kvp.Value.DependsOn;
                if (deps.Count < 2) continue;
                foreach (var dep1 in deps)
                {
                    var dep1Key = $"{kvp.Value.Project}:{dep1}";
                    if (!targetInfos.TryGetValue(dep1Key, out var dep1Info)) continue;
                    foreach (var dep2 in deps)
                    {
                        if (dep1 == dep2) continue;
                        if (dep1Info.DependsOn.Contains(dep2))
                            redundantDeps.Add(new { target = kvp.Value.Name, project = kvp.Value.Project, directDep = dep2, transitiveVia = dep1, reason = $"{kvp.Value.Name} directly depends on {dep2}, but {dep1} already depends on {dep2}" });
                    }
                }
            }

            var graphOutput = targetInfos.Values
                .OrderByDescending(t => t.DependedOnBy.Count).ThenByDescending(t => t.DurationMs)
                .Take(50)
                .Select(t => new { target = t.Name, project = t.Project, dependsOn = t.DependsOn, dependedOnBy = t.DependedOnBy, durationMs = Math.Round(t.DurationMs, 1), wasSkipped = t.WasSkipped })
                .ToList();

            return new
            {
                file = binlogPath,
                projectFilter,
                targetFilter,
                summary = new
                {
                    totalTargets = targetInfos.Count,
                    projectsAnalyzed = projectTargets.Count,
                    rootTargets = rootTargets.Count,
                    leafTargets = leafTargets.Count,
                    circularDependencies = circularDeps.Count,
                    redundantDependencies = redundantDeps.Count,
                    potentialBottlenecks = bottlenecks.Count
                },
                circularDependencies = circularDeps.Count > 0 ? circularDeps.Take(10).ToList() : null,
                redundantDependencies = redundantDeps.Count > 0 ? redundantDeps.Take(20).ToList() : null,
                bottlenecks = bottlenecks.Count > 0 ? bottlenecks : null,
                rootTargets = rootTargets.Take(20).ToList(),
                leafTargets = leafTargets.Take(20).ToList(),
                dependencyGraph = graphOutput
            };
        });
    }

    private static List<string>? FindTargetCycle(
        string startKey,
        Dictionary<string, TargetDepInfo> targetInfos,
        HashSet<string> visited,
        HashSet<string> recursionStack,
        List<string> path)
    {
        if (recursionStack.Contains(startKey))
        {
            var cycleStart = path.IndexOf(startKey.Split(':').Last());
            if (cycleStart >= 0)
                return path.Skip(cycleStart).Append(startKey.Split(':').Last()).ToList();
            return [startKey.Split(':').Last()];
        }
        if (visited.Contains(startKey))
            return null;
        visited.Add(startKey);
        recursionStack.Add(startKey);
        if (targetInfos.TryGetValue(startKey, out var info))
        {
            path.Add(info.Name);
            foreach (var dep in info.DependsOn)
            {
                var depKey = $"{info.Project}:{dep}";
                var cycle = FindTargetCycle(depKey, targetInfos, visited, recursionStack, path);
                if (cycle != null) return cycle;
            }
            path.RemoveAt(path.Count - 1);
        }
        recursionStack.Remove(startKey);
        return null;
    }

    private sealed class TargetDepInfo
    {
        public required string Name { get; set; }
        public required string Project { get; set; }
        public required List<string> DependsOn { get; set; }
        public required List<string> DependedOnBy { get; set; }
        public double DurationMs { get; set; }
        public bool WasSkipped { get; set; }
    }

    [McpServerTool, Description("Detects SDK and framework version mismatches across projects - finds TargetFramework inconsistencies, package version conflicts, and runtime mismatches")]
    public static string GetSdkFrameworkMismatch(
        [Description("Path to the binlog file")] string binlogPath)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            // Resolve important property name IDs in one pass
            var importantPropNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "TargetFramework", "TargetFrameworks", "TargetFrameworkVersion",
                "RuntimeIdentifier", "RuntimeIdentifiers", "PlatformTarget",
                "LangVersion", "Nullable", "ImplicitUsings",
                "SdkVersion", "NetCoreSdkVersion", "MSBuildSDKsPath",
                "NETStandardImplicitPackageVersion", "RuntimeFrameworkVersion"
            };
            var importantPropIds = new Dictionary<int, string>();
            for (long i = 0; i < index.StringCount; i++)
            {
                var s = index.GetString((int)i);
                if (s is not null && importantPropNames.Contains(s))
                    importantPropIds[(int)i] = s;
            }

            int packageRefTypeId = -1;
            for (long i = 0; i < index.StringCount; i++)
            {
                if (string.Equals(index.GetString((int)i), "PackageReference", StringComparison.OrdinalIgnoreCase))
                {
                    packageRefTypeId = (int)i;
                    break;
                }
            }

            // Collect framework info per project
            var projectFrameworks = new Dictionary<string, ProjectFrameworkInfo>(StringComparer.OrdinalIgnoreCase);
            for (long i = 0; i < index.Projects.Count; i++)
            {
                var proj = index.Projects[i];
                var projectFile = index.GetString(proj.ProjectFileId);
                if (string.IsNullOrEmpty(projectFile) || projectFrameworks.ContainsKey(projectFile))
                    continue;
                projectFrameworks[projectFile] = new ProjectFrameworkInfo
                {
                    ProjectFile = projectFile,
                    ProjectName = index.GetString(proj.NameId) ?? Path.GetFileNameWithoutExtension(projectFile),
                    TargetFramework = index.GetString(proj.TargetFrameworkId),
                    Properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    PackageReferences = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                };
            }

            // Collect important properties per project (last assignment wins via scan order)
            for (long i = 0; i < index.Properties.Count; i++)
            {
                var prop = index.Properties[i];
                if (!importantPropIds.TryGetValue(prop.NameId, out var propName))
                    continue;
                var projectFile = index.GetProjectFile(prop.Scope);
                if (string.IsNullOrEmpty(projectFile) || !projectFrameworks.TryGetValue(projectFile, out var info))
                    continue;
                var value = index.GetString(prop.ValueId);
                if (!string.IsNullOrEmpty(value))
                    info.Properties[propName] = value;
            }

            // Collect PackageReference items
            if (packageRefTypeId >= 0)
            {
                for (long i = 0; i < index.Items.Count; i++)
                {
                    var item = index.Items[i];
                    if (item.ItemTypeId != packageRefTypeId || item.Source != ItemSourceKind.Evaluation)
                        continue;
                    var projectFile = index.GetProjectFile(item.Scope);
                    if (string.IsNullOrEmpty(projectFile) || !projectFrameworks.TryGetValue(projectFile, out var info))
                        continue;
                    var packageName = index.GetString(item.SpecId);
                    if (string.IsNullOrEmpty(packageName))
                        continue;
                    var version = index.GetItemMetadata(i, "Version") ?? "unknown";
                    info.PackageReferences[packageName] = version;
                }
            }

            var frameworkVersions = projectFrameworks.Values
                .Where(p => !string.IsNullOrEmpty(p.TargetFramework))
                .GroupBy(p => p.TargetFramework!)
                .Select(g => new { framework = g.Key, count = g.Count(), projects = g.Select(p => p.ProjectName).ToList() })
                .OrderByDescending(x => x.count)
                .ToList();

            var langVersions = projectFrameworks.Values
                .Where(p => p.Properties.ContainsKey("LangVersion"))
                .GroupBy(p => p.Properties["LangVersion"])
                .Select(g => new { langVersion = g.Key, count = g.Count(), projects = g.Select(p => p.ProjectName).ToList() })
                .OrderByDescending(x => x.count)
                .ToList();

            var runtimeIds = projectFrameworks.Values
                .Where(p => p.Properties.ContainsKey("RuntimeIdentifier") || p.Properties.ContainsKey("RuntimeIdentifiers"))
                .Select(p => new { project = p.ProjectName, rid = p.Properties.TryGetValue("RuntimeIdentifier", out var rid) ? rid : p.Properties.GetValueOrDefault("RuntimeIdentifiers") })
                .Where(x => !string.IsNullOrEmpty(x.rid))
                .GroupBy(x => x.rid!)
                .Select(g => new { runtimeIdentifier = g.Key, count = g.Count(), projects = g.Select(x => x.project).ToList() })
                .ToList();

            var platforms = projectFrameworks.Values
                .Where(p => p.Properties.ContainsKey("PlatformTarget"))
                .GroupBy(p => p.Properties["PlatformTarget"])
                .Select(g => new { platform = g.Key, count = g.Count(), projects = g.Select(p => p.ProjectName).ToList() })
                .OrderByDescending(x => x.count)
                .ToList();

            var packageVersions = projectFrameworks.Values
                .SelectMany(p => p.PackageReferences.Select(pr => new { project = p.ProjectName, package = pr.Key, version = pr.Value }))
                .GroupBy(x => x.package)
                .Where(g => g.Select(x => x.version).Distinct().Count() > 1)
                .Select(g => new
                {
                    package = g.Key,
                    versions = g.GroupBy(x => x.version)
                        .Select(vg => new { version = vg.Key, projects = vg.Select(x => x.project).ToList() })
                        .OrderByDescending(x => x.projects.Count)
                        .ToList()
                })
                .OrderByDescending(x => x.versions.Count)
                .ToList();

            var mismatchWarnings = new List<object>();
            var mismatchCodes = new HashSet<string>(["MSB3277", "MSB3243", "MSB3270", "NU1605", "NU1608"], StringComparer.OrdinalIgnoreCase);
            var seenWarnKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (long i = 0; i < index.Diagnostics.Count; i++)
            {
                var diag = index.Diagnostics[i];
                if (diag.Kind != DiagnosticKind.Warning) continue;
                var code = index.GetString(diag.CodeId) ?? string.Empty;
                if (!mismatchCodes.Any(mc => code.StartsWith(mc, StringComparison.OrdinalIgnoreCase))) continue;
                var msg = TruncateValue(index.GetString(diag.MessageId), 200) ?? string.Empty;
                var key = $"{code}:{msg}";
                if (!seenWarnKeys.Add(key)) continue;
                mismatchWarnings.Add(new { code, message = msg, project = Path.GetFileName(index.GetString(diag.ProjectFileId)) });
            }

            var nullableSettings = projectFrameworks.Values
                .Where(p => p.Properties.ContainsKey("Nullable"))
                .GroupBy(p => p.Properties["Nullable"])
                .Select(g => new { nullable = g.Key, count = g.Count(), projects = g.Select(p => p.ProjectName).ToList() })
                .ToList();

            var hasFrameworkMismatch = frameworkVersions.Count > 1;
            var hasLangVersionMismatch = langVersions.Count > 1;
            var hasPlatformMismatch = platforms.Count > 1;
            var hasNullableMismatch = nullableSettings.Count > 1;

            var recommendations = new List<string>();
            if (hasFrameworkMismatch) recommendations.Add("Consider standardizing TargetFramework across all projects using Directory.Build.props");
            if (hasLangVersionMismatch) recommendations.Add("Standardize LangVersion in Directory.Build.props to ensure consistent C# features");
            if (hasPlatformMismatch) recommendations.Add("Align PlatformTarget settings to avoid runtime issues");
            if (hasNullableMismatch) recommendations.Add("Consider enabling Nullable consistently across the solution");
            if (packageVersions.Count > 0) recommendations.Add("Use Central Package Management (Directory.Packages.props) to consolidate package versions");
            if (mismatchWarnings.Count > 0) recommendations.Add("Resolve assembly reference conflicts to prevent runtime errors");

            return new
            {
                file = binlogPath,
                summary = new
                {
                    totalProjects = projectFrameworks.Count,
                    frameworkMismatch = hasFrameworkMismatch,
                    langVersionMismatch = hasLangVersionMismatch,
                    platformMismatch = hasPlatformMismatch,
                    nullableMismatch = hasNullableMismatch,
                    packageVersionConflicts = packageVersions.Count,
                    mismatchWarnings = mismatchWarnings.Count
                },
                targetFrameworks = frameworkVersions,
                langVersions = langVersions.Count > 0 ? langVersions : null,
                runtimeIdentifiers = runtimeIds.Count > 0 ? runtimeIds : null,
                platformTargets = platforms.Count > 0 ? platforms : null,
                nullableSettings = nullableSettings.Count > 0 ? nullableSettings : null,
                packageVersionConflicts = packageVersions.Count > 0 ? packageVersions.Take(20).ToList() : null,
                mismatchWarnings = mismatchWarnings.Count > 0 ? mismatchWarnings : null,
                recommendations = recommendations.Count > 0 ? recommendations : null
            };
        });
    }

    private sealed class ProjectFrameworkInfo
    {
        public required string ProjectFile { get; set; }
        public required string ProjectName { get; set; }
        public string? TargetFramework { get; set; }
        public required Dictionary<string, string> Properties { get; set; }
        public required Dictionary<string, string> PackageReferences { get; set; }
    }
}
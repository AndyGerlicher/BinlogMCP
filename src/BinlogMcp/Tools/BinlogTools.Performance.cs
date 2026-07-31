using BinlogMcp.Indexing;
using ModelContextProtocol.Server;
using System.ComponentModel;

namespace BinlogMcp.Tools;

public static partial class BinlogTools
{
    [McpServerTool, Description("Gets target execution details including timing information, sorted by duration (slowest first)")]
    public static string GetTargets(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Output format: json (default), markdown, csv, timeline")] string format = "json",
        [Description("Filter targets by project name (optional)")] string? projectFilter = null,
        [Description("Include skipped targets with skip reasons (default: false)")] bool includeSkipped = false,
        [Description("Maximum number of targets to return (default: 50)")] int limit = 50)
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;
        var effectiveLimit = ClampLimit(limit);
        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, "Target Execution", index =>
        {
            var executed = new List<object>();
            var skipped = new List<object>();
            long totalExecuted = 0;
            for (long i = 0; i < index.Targets.Count; i++)
            {
                var t = index.Targets[i];
                var tName = index.GetString(t.NameId) ?? "";
                var projectName = index.GetProjectName(t.ParentScope);
                if (!string.IsNullOrEmpty(projectFilter) &&
                    (projectName == null || !projectName.Contains(projectFilter, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var durationMs = BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks);
                if (t.SkipReason == TargetSkipKind.NotSkipped)
                {
                    totalExecuted++;
                    executed.Add(new
                    {
                        name = tName,
                        project = projectName,
                        succeeded = t.Succeeded == 1,
                        skipped = false,
                        skipReason = (string?)null,
                        durationMs,
                        durationFormatted = FormatDuration(TimeSpan.FromMilliseconds(durationMs)),
                        startTime = BinlogIndexQuery.ToDateTime(t.StartTicks).ToTimeString(),
                        endTime = BinlogIndexQuery.ToDateTime(t.EndTicks).ToTimeString()
                    });
                }
                else if (includeSkipped)
                {
                    var condition = index.GetString(t.ConditionId);
                    var reason = t.SkipReason switch
                    {
                        TargetSkipKind.ConditionWasFalse => "Condition was false" + (condition != null ? $": {condition}" : ""),
                        TargetSkipKind.PreviouslyBuiltSuccessfully => "Previously built successfully",
                        TargetSkipKind.PreviouslyBuiltUnsuccessfully => "Previously built unsuccessfully",
                        TargetSkipKind.OutputsUpToDate => "Outputs up to date",
                        _ => "Unknown"
                    };
                    skipped.Add(new
                    {
                        name = tName, project = projectName, succeeded = false, skipped = true,
                        skipReason = reason, durationMs = 0.0, durationFormatted = "0ms",
                        startTime = (string?)null, endTime = (string?)null
                    });
                }
            }
            var sortedExecuted = executed.Cast<dynamic>().OrderByDescending(t => (double)t.durationMs).Cast<object>().ToList();
            var totalDurationMs = executed.Cast<dynamic>().Sum(t => (double)t.durationMs);
            var allTargets = includeSkipped
                ? sortedExecuted.Concat(skipped).Take(effectiveLimit).ToList()
                : sortedExecuted.Take(effectiveLimit).ToList();
            return new
            {
                file = binlogPath, projectFilter, includeSkipped,
                totalTargets = (int)totalExecuted,
                skippedTargetCount = includeSkipped ? (int?)skipped.Count : null,
                returnedTargets = allTargets.Count,
                totalDurationMs,
                totalDurationFormatted = FormatDuration(TimeSpan.FromMilliseconds(totalDurationMs)),
                targets = allTargets
            };
        });
    }

    [McpServerTool, Description("Gets task execution details including timing, sorted by duration (slowest first)")]
    public static string GetTasks(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Output format: json (default), markdown, csv, timeline")] string format = "json",
        [Description("Filter tasks by name (optional)")] string? taskFilter = null,
        [Description("Maximum number of tasks to return (default: 50)")] int limit = 50)
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;
        var effectiveLimit = ClampLimit(limit);
        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, "Task Execution", index =>
        {
            var allTasks = new List<(string name, string? assembly, string? parentTarget, string? project, double durationMs, string start, string end)>();
            for (long i = 0; i < index.Tasks.Count; i++)
            {
                var t = index.Tasks[i];
                var name = index.GetString(t.NameId) ?? "";
                if (!string.IsNullOrEmpty(taskFilter) && !name.Contains(taskFilter, StringComparison.OrdinalIgnoreCase))
                    continue;
                allTasks.Add((name, index.GetString(t.AssemblyId), index.GetTargetName(t.ParentScope),
                    index.GetProjectName(t.ParentScope), BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks),
                    BinlogIndexQuery.ToDateTime(t.StartTicks).ToTimeString(),
                    BinlogIndexQuery.ToDateTime(t.EndTicks).ToTimeString()));
            }
            var taskData = allTasks
                .OrderByDescending(t => t.durationMs)
                .Take(effectiveLimit)
                .Select(t => new
                {
                    name = t.name, sourceFile = t.assembly, parentTarget = t.parentTarget,
                    project = t.project, durationMs = t.durationMs,
                    durationFormatted = FormatDuration(TimeSpan.FromMilliseconds(t.durationMs)),
                    startTime = t.start, endTime = t.end
                })
                .ToList();
            var taskSummary = allTasks
                .GroupBy(t => t.name)
                .Select(g => new
                {
                    name = g.Key, invocations = g.Count(),
                    totalDurationMs = g.Sum(t => t.durationMs),
                    avgDurationMs = g.Average(t => t.durationMs)
                })
                .OrderByDescending(t => t.totalDurationMs)
                .Take(10)
                .ToList();
            return new { file = binlogPath, taskFilter, totalTasks = allTasks.Count, returnedTasks = taskData.Count, slowestTaskTypes = taskSummary, tasks = taskData };
        });
    }

    [McpServerTool, Description("Gets the critical path - the longest chain of sequential operations that determined the build duration")]
    public static string GetCriticalPath(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Output format: json (default), markdown, timeline")] string format = "json")
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;
        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, "Critical Path", index =>
        {
            var buildDurationMs = BinlogIndexQuery.DurationMs(index.BuildStartTicks, index.BuildEndTicks);
            var targets = new List<(string name, string? project, double durationMs, long endTicks, long startTicks)>();
            for (long i = 0; i < index.Targets.Count; i++)
            {
                var t = index.Targets[i];
                if (t.SkipReason != TargetSkipKind.NotSkipped) continue;
                var durationMs = BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks);
                if (durationMs <= 0) continue;
                targets.Add((index.GetString(t.NameId) ?? "", index.GetProjectName(t.ParentScope), durationMs, t.EndTicks, t.StartTicks));
            }
            var criticalTargets = targets
                .OrderByDescending(t => t.endTicks)
                .ThenByDescending(t => t.durationMs)
                .Take(20)
                .Select(t => new
                {
                    name = t.name, project = t.project, durationMs = t.durationMs,
                    durationFormatted = FormatDuration(TimeSpan.FromMilliseconds(t.durationMs)),
                    startTime = BinlogIndexQuery.ToDateTime(t.startTicks).ToTimeString(),
                    endTime = BinlogIndexQuery.ToDateTime(t.endTicks).ToTimeString(),
                    percentOfBuild = buildDurationMs > 0 ? Math.Round(t.durationMs / buildDurationMs * 100, 1) : 0.0
                })
                .ToList();
            return new
            {
                file = binlogPath, buildDurationMs,
                buildDurationFormatted = FormatDuration(TimeSpan.FromMilliseconds(buildDurationMs)),
                criticalPathTargets = criticalTargets
            };
        });
    }

    [McpServerTool, Description("Comprehensive build performance analysis - identifies bottlenecks, slow targets/tasks, and optimization opportunities")]
    public static string GetPerformanceReport(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Output format: json (default), markdown, csv, timeline")] string format = "json")
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;
        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, "Performance Report", index =>
        {
            var buildDurationMs = BinlogIndexQuery.DurationMs(index.BuildStartTicks, index.BuildEndTicks);
            var allTargets = new List<(string name, string? project, double durationMs)>();
            for (long i = 0; i < index.Targets.Count; i++)
            {
                var t = index.Targets[i];
                if (t.SkipReason != TargetSkipKind.NotSkipped) continue;
                allTargets.Add((index.GetString(t.NameId) ?? "", index.GetProjectName(t.ParentScope), BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks)));
            }
            var slowestTargets = allTargets.OrderByDescending(t => t.durationMs).Take(15)
                .Select(t => new { name = t.name, project = t.project, durationMs = Math.Round(t.durationMs, 1), percentOfBuild = buildDurationMs > 0 ? Math.Round(t.durationMs / buildDurationMs * 100, 1) : 0.0 })
                .ToList();
            var allTasks = new List<(string name, string? project, string? target, double durationMs)>();
            for (long i = 0; i < index.Tasks.Count; i++)
            {
                var t = index.Tasks[i];
                allTasks.Add((index.GetString(t.NameId) ?? "", index.GetProjectName(t.ParentScope), index.GetTargetName(t.ParentScope), BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks)));
            }
            var slowestTasks = allTasks.OrderByDescending(t => t.durationMs).Take(15)
                .Select(t => new { name = t.name, project = t.project, target = t.target, durationMs = Math.Round(t.durationMs, 1), percentOfBuild = buildDurationMs > 0 ? Math.Round(t.durationMs / buildDurationMs * 100, 1) : 0.0 })
                .ToList();
            var taskTypeSummary = allTasks.GroupBy(t => t.name).Select(g =>
            {
                var totalMs = g.Sum(t => t.durationMs);
                return new { name = g.Key, count = g.Count(), totalMs = Math.Round(totalMs, 1), avgMs = Math.Round(g.Average(t => t.durationMs), 1), percentOfBuild = buildDurationMs > 0 ? Math.Round(totalMs / buildDurationMs * 100, 1) : 0.0 };
            }).OrderByDescending(x => x.totalMs).Take(15).ToList();
            var projectByFile = new Dictionary<int, (string name, double durationMs)>();
            for (long i = 0; i < index.Projects.Count; i++)
            {
                var p = index.Projects[i];
                var dur = BinlogIndexQuery.DurationMs(p.StartTicks, p.EndTicks);
                if (!projectByFile.ContainsKey(p.ProjectFileId))
                    projectByFile[p.ProjectFileId] = (index.GetString(p.NameId) ?? "", dur);
                else { var e = projectByFile[p.ProjectFileId]; if (dur > e.durationMs) projectByFile[p.ProjectFileId] = (e.name, dur); }
            }
            var projectTiming = projectByFile.Values.OrderByDescending(p => p.durationMs).Take(10)
                .Select(p => new { name = p.name, durationMs = Math.Round(p.durationMs, 1), percentOfBuild = buildDurationMs > 0 ? Math.Round(p.durationMs / buildDurationMs * 100, 1) : 0.0 })
                .ToList();
            var hints = new List<string>();
            var cscTime = allTasks.Where(t => string.Equals(t.name, "Csc", StringComparison.OrdinalIgnoreCase)).Sum(t => t.durationMs);
            if (buildDurationMs > 0 && cscTime > buildDurationMs * 0.5)
                hints.Add($"Compilation takes {Math.Round(cscTime / buildDurationMs * 100)}% of build time. Consider incremental builds or splitting large projects.");
            var copyTime = allTasks.Where(t => string.Equals(t.name, "Copy", StringComparison.OrdinalIgnoreCase)).Sum(t => t.durationMs);
            if (buildDurationMs > 0 && copyTime > buildDurationMs * 0.2)
                hints.Add($"File copying takes {Math.Round(copyTime / buildDurationMs * 100)}% of build time. Consider reducing copied files or using symbolic links.");
            return new
            {
                file = binlogPath,
                summary = new { buildDurationMs = Math.Round(buildDurationMs, 1), buildDurationFormatted = FormatDuration(TimeSpan.FromMilliseconds(buildDurationMs)), succeeded = index.BuildSucceeded == 1, totalTargets = allTargets.Count, totalTasks = allTasks.Count, totalProjects = projectByFile.Count },
                slowestTargets, slowestTasks, taskTypeSummary, projectTiming,
                optimizationHints = hints.Count > 0 ? hints : null
            };
        });
    }

    [McpServerTool, Description("Detailed C# compilation performance analysis - Csc task timing, files compiled, and compiler options")]
    public static string GetCompilerPerformance(
        [Description("Path to the binlog file")] string binlogPath)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            var buildDurationMs = BinlogIndexQuery.DurationMs(index.BuildStartTicks, index.BuildEndTicks);
            var compilerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Csc", "Vbc", "Fsc" };
            var compilerTasks = new List<(string name, string? project, double durationMs, int commandLineId)>();
            for (long i = 0; i < index.Tasks.Count; i++)
            {
                var t = index.Tasks[i];
                var name = index.GetString(t.NameId) ?? "";
                if (!compilerNames.Contains(name)) continue;
                compilerTasks.Add((name, index.GetProjectName(t.ParentScope), BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks), t.CommandLineId));
            }
            var totalCompileTime = compilerTasks.Sum(t => t.durationMs);
            var compilerSummary = compilerTasks.GroupBy(t => t.name)
                .Select(g => new { compiler = g.Key, invocations = g.Count(), totalMs = Math.Round(g.Sum(t => t.durationMs), 1), avgMs = Math.Round(g.Average(t => t.durationMs), 1) })
                .ToList();
            var compilationByProject = compilerTasks.OrderByDescending(t => t.durationMs).Take(20)
                .Select(t =>
                {
                    var outputAssembly = "";
                    var cmdLine = index.GetString(t.commandLineId);
                    if (cmdLine != null)
                    {
                        var outIdx = cmdLine.IndexOf("/out:", StringComparison.OrdinalIgnoreCase);
                        if (outIdx >= 0) { var rest = cmdLine[(outIdx + 5)..]; var sp = rest.IndexOf(' '); outputAssembly = Path.GetFileName(sp >= 0 ? rest[..sp] : rest).Trim('"'); }
                    }
                    return new { project = t.project, compiler = t.name, durationMs = Math.Round(t.durationMs, 1), sourceFiles = 0, outputAssembly, msPerFile = 0.0 };
                })
                .ToList();
            return new
            {
                file = binlogPath,
                summary = new { totalCompileTimeMs = Math.Round(totalCompileTime, 1), totalCompileTimeFormatted = FormatDuration(TimeSpan.FromMilliseconds(totalCompileTime)), compilerInvocations = compilerTasks.Count, percentOfBuild = buildDurationMs > 0 ? Math.Round(totalCompileTime / buildDurationMs * 100, 1) : 0.0 },
                compilerSummary, compilationByProject
            };
        });
    }

    [McpServerTool, Description("Analyzes build parallelism - shows concurrent operations, sequential bottlenecks, and parallelization efficiency")]
    public static string GetParallelismAnalysis(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Output format: json (default), markdown, timeline")] string format = "json")
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;
        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, "Parallelism Analysis", index =>
        {
            var buildDurationMs = BinlogIndexQuery.DurationMs(index.BuildStartTicks, index.BuildEndTicks);
            var projectByFile = new Dictionary<int, (string name, long minStart, long maxEnd)>();
            for (long i = 0; i < index.Projects.Count; i++)
            {
                var p = index.Projects[i];
                if (!projectByFile.TryGetValue(p.ProjectFileId, out var existing))
                    projectByFile[p.ProjectFileId] = (index.GetString(p.NameId) ?? "", p.StartTicks, p.EndTicks);
                else
                    projectByFile[p.ProjectFileId] = (existing.name, Math.Min(existing.minStart, p.StartTicks), Math.Max(existing.maxEnd, p.EndTicks));
            }
            var uniqueProjects = projectByFile.Values.ToList();
            const int sampleCount = 20;
            var intervalMs = buildDurationMs / sampleCount;
            var parallelismOverTime = new List<object>();
            for (int i = 0; i < sampleCount; i++)
            {
                var offsetMs = i * intervalMs;
                var sampleTicks = index.BuildStartTicks + (long)(offsetMs * TimeSpan.TicksPerMillisecond);
                var activeProjects = uniqueProjects.Count(p => p.minStart <= sampleTicks && p.maxEnd >= sampleTicks);
                parallelismOverTime.Add(new { timeMs = Math.Round(offsetMs), activeProjects });
            }
            var maxParallel = parallelismOverTime.Count > 0 ? parallelismOverTime.Max(p => ((dynamic)p).activeProjects) : 1;
            var avgParallel = parallelismOverTime.Count > 0 ? parallelismOverTime.Average(p => (double)((dynamic)p).activeProjects) : 1;
            var projectOverlaps = uniqueProjects.Select(p =>
            {
                var overlapping = uniqueProjects.Count(other => other.name != p.name && other.minStart < p.maxEnd && other.maxEnd > p.minStart);
                var durationMs = BinlogIndexQuery.DurationMs(p.minStart, p.maxEnd);
                return new { project = p.name, durationMs = Math.Round(durationMs, 1), overlappingProjects = overlapping, isSequentialBottleneck = overlapping == 0 && durationMs > buildDurationMs * 0.1 };
            }).OrderByDescending(p => p.durationMs).ToList();
            var sequentialBottlenecks = projectOverlaps.Where(p => p.isSequentialBottleneck).ToList();
            var totalProjectTime = uniqueProjects.Sum(p => BinlogIndexQuery.DurationMs(p.minStart, p.maxEnd));
            var theoreticalMinTime = totalProjectTime / Math.Max(maxParallel, 1);
            var parallelEfficiency = theoreticalMinTime > 0 ? Math.Round(theoreticalMinTime / buildDurationMs * 100, 1) : 100.0;
            return new
            {
                file = binlogPath,
                summary = new { buildDurationMs = Math.Round(buildDurationMs, 1), totalProjectTime = Math.Round(totalProjectTime, 1), maxParallelProjects = maxParallel, avgParallelProjects = Math.Round(avgParallel, 1), parallelEfficiencyPercent = parallelEfficiency, sequentialBottleneckCount = sequentialBottlenecks.Count },
                parallelismOverTime,
                projectOverlaps = projectOverlaps.Take(15).ToList(),
                sequentialBottlenecks = sequentialBottlenecks.Count > 0 ? sequentialBottlenecks : null
            };
        });
    }

    [McpServerTool, Description("Analyzes slow file operations - Copy, Move, Delete tasks and other I/O-bound operations")]
    public static string GetSlowOperations(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Minimum duration in milliseconds to include (default: 10)")] int minDurationMs = 10)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            var buildDurationMs = BinlogIndexQuery.DurationMs(index.BuildStartTicks, index.BuildEndTicks);
            var ioTasks = new List<(string name, string? project, string? target, double durationMs, int commandLineId)>();
            var totalCopyTime = 0.0;
            var totalExecTime = 0.0;
            for (long i = 0; i < index.Tasks.Count; i++)
            {
                var t = index.Tasks[i];
                var name = index.GetString(t.NameId) ?? "";
                var dur = BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks);
                if (string.Equals(name, "Copy", StringComparison.OrdinalIgnoreCase)) totalCopyTime += dur;
                else if (string.Equals(name, "Exec", StringComparison.OrdinalIgnoreCase)) totalExecTime += dur;
                if (!IoTaskNames.Contains(name) || dur < minDurationMs) continue;
                ioTasks.Add((name, index.GetProjectName(t.ParentScope), index.GetTargetName(t.ParentScope), dur, t.CommandLineId));
            }
            ioTasks.Sort((a, b) => b.durationMs.CompareTo(a.durationMs));
            var taskTypeSummary = ioTasks.GroupBy(t => t.name)
                .Select(g => new { taskType = g.Key, count = g.Count(), totalMs = Math.Round(g.Sum(t => t.durationMs), 1), avgMs = Math.Round(g.Average(t => t.durationMs), 1), maxMs = Math.Round(g.Max(t => t.durationMs), 1) })
                .OrderByDescending(x => x.totalMs).ToList();
            var slowestTasks = ioTasks.Take(30)
                .Select(t => new { task = t.name, project = t.project, target = t.target, durationMs = Math.Round(t.durationMs, 1), details = TruncateValue(index.GetString(t.commandLineId), 100) ?? "" })
                .ToList();
            return new
            {
                file = binlogPath, minDurationMs,
                summary = new { buildDurationMs = Math.Round(buildDurationMs, 1), totalCopyTimeMs = Math.Round(totalCopyTime, 1), totalExecTimeMs = Math.Round(totalExecTime, 1), ioTaskCount = ioTasks.Count, ioPercentOfBuild = buildDurationMs > 0 ? Math.Round((totalCopyTime + totalExecTime) / buildDurationMs * 100, 1) : 0.0 },
                taskTypeSummary, slowestTasks
            };
        });
    }

    [McpServerTool, Description("Detects tasks that run multiple times with identical or similar inputs, indicating redundant/wasted work")]
    public static string GetRedundantOperations(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Minimum number of executions to consider redundant (default: 2)")] int minExecutions = 2,
        [Description("Maximum executions to list per task group (default: 20)")] int maxExecutionsPerGroup = 20)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            var executionCap = Math.Clamp(maxExecutionsPerGroup, 1, 100);
            var buildDurationMs = BinlogIndexQuery.DurationMs(index.BuildStartTicks, index.BuildEndTicks);
            var taskGroups = new Dictionary<string, List<(string? project, string? target, double durationMs, long startTicks)>>(StringComparer.OrdinalIgnoreCase);
            for (long i = 0; i < index.Tasks.Count; i++)
            {
                var t = index.Tasks[i];
                var name = index.GetString(t.NameId) ?? "";
                var cmdLine = index.GetString(t.CommandLineId);
                var sig = cmdLine != null ? $"{name}|{cmdLine}" : name;
                if (!taskGroups.TryGetValue(sig, out var list)) { list = []; taskGroups[sig] = list; }
                list.Add((index.GetProjectName(t.ParentScope), index.GetTargetName(t.ParentScope), BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks), t.StartTicks));
            }
            var redundantTasks = taskGroups
                .Where(kv => kv.Value.Count >= minExecutions)
                .OrderByDescending(kv => kv.Value.Sum(e => e.durationMs))
                .Take(MaxLimit)
                .Select(kv =>
                {
                    var executions = kv.Value;
                    var totalTime = executions.Sum(e => e.durationMs);
                    var wastedTime = totalTime - executions.Max(e => e.durationMs);
                    var pipeIdx = kv.Key.IndexOf('|');
                    var taskName = pipeIdx >= 0 ? kv.Key[..pipeIdx] : kv.Key;
                    return new
                    {
                        taskName, executionCount = executions.Count,
                        totalTimeMs = Math.Round(totalTime, 1), wastedTimeMs = Math.Round(wastedTime, 1),
                        signature = TruncateValue(kv.Key, 150),
                        // A single task signature can repeat tens of thousands of times in a large
                        // build; listing them all produces tens of megabytes of JSON and helps nobody.
                        executionsTruncated = executions.Count > executionCap,
                        executions = executions.OrderBy(e => e.startTicks).Take(executionCap).Select(e => new { project = e.project, target = e.target, durationMs = Math.Round(e.durationMs, 1), time = BinlogIndexQuery.ToDateTime(e.startTicks).ToTimeString() }).ToList()
                    };
                })
                .ToList();
            var byTaskType = redundantTasks.GroupBy(r => r.taskName)
                .Select(g => new { taskName = g.Key, redundantCalls = g.Sum(r => r.executionCount - 1), totalWastedMs = Math.Round(g.Sum(r => r.wastedTimeMs), 1), instances = g.Count() })
                .OrderByDescending(x => x.totalWastedMs).Take(DefaultLimit).ToList();
            var totalWastedTime = redundantTasks.Sum(r => r.wastedTimeMs);
            return new
            {
                file = binlogPath, minExecutions,
                summary = new { redundantTaskGroups = redundantTasks.Count, totalRedundantExecutions = redundantTasks.Sum(r => r.executionCount - 1), totalWastedTimeMs = Math.Round(totalWastedTime, 1), wastedTimeFormatted = FormatDuration(TimeSpan.FromMilliseconds(totalWastedTime)), wastedPercentOfBuild = buildDurationMs > 0 ? Math.Round(totalWastedTime / buildDurationMs * 100, 1) : 0.0 },
                byTaskType, redundantTasks = redundantTasks.Take(30).ToList()
            };
        });
    }

    [McpServerTool, Description("Per-project performance breakdown - shows timing rollup by project to identify which projects are the slowest")]
    public static string GetProjectPerformance(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Output format: json (default), markdown, csv")] string format = "json",
        [Description("Include detailed target breakdown per project (default: false)")] bool includeTargetDetails = false,
        [Description("Maximum number of projects to return (default: 50)")] int limit = 50)
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;
        var effectiveLimit = ClampLimit(limit);
        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, "Project Performance", index =>
        {
            var buildDurationMs = BinlogIndexQuery.DurationMs(index.BuildStartTicks, index.BuildEndTicks);
            var projectRanges = new Dictionary<int, (string name, long minStart, long maxEnd)>();
            for (long i = 0; i < index.Projects.Count; i++)
            {
                var p = index.Projects[i];
                if (!projectRanges.TryGetValue(p.ProjectFileId, out var existing))
                    projectRanges[p.ProjectFileId] = (index.GetString(p.NameId) ?? "", p.StartTicks, p.EndTicks);
                else
                    projectRanges[p.ProjectFileId] = (existing.name, Math.Min(existing.minStart, p.StartTicks), Math.Max(existing.maxEnd, p.EndTicks));
            }
            var taskTimeByProject = new Dictionary<int, (double total, double compiler, double copy, int count)>();
            for (long i = 0; i < index.Tasks.Count; i++)
            {
                var t = index.Tasks[i];
                var projIdx = index.ResolveProjectIndex(t.ParentScope);
                if (projIdx < 0) continue;
                var pfid = index.Projects[projIdx].ProjectFileId;
                var dur = BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks);
                var tname = index.GetString(t.NameId) ?? "";
                var isComp = tname.Equals("Csc", StringComparison.OrdinalIgnoreCase) || tname.Equals("Vbc", StringComparison.OrdinalIgnoreCase) || tname.Equals("Fsc", StringComparison.OrdinalIgnoreCase);
                var isCopy = tname.Equals("Copy", StringComparison.OrdinalIgnoreCase);
                if (!taskTimeByProject.TryGetValue(pfid, out var e)) taskTimeByProject[pfid] = (dur, isComp ? dur : 0, isCopy ? dur : 0, 1);
                else taskTimeByProject[pfid] = (e.total + dur, e.compiler + (isComp ? dur : 0), e.copy + (isCopy ? dur : 0), e.count + 1);
            }
            var targetCountByProject = new Dictionary<int, int>();
            var targetListByProject = includeTargetDetails ? new Dictionary<int, List<(string name, double durationMs)>>() : null;
            for (long i = 0; i < index.Targets.Count; i++)
            {
                var t = index.Targets[i];
                if (t.SkipReason != TargetSkipKind.NotSkipped) continue;
                var projIdx = index.ResolveProjectIndex(t.ParentScope);
                if (projIdx < 0) continue;
                var pfid = index.Projects[projIdx].ProjectFileId;
                targetCountByProject[pfid] = targetCountByProject.GetValueOrDefault(pfid, 0) + 1;
                if (includeTargetDetails) { if (!targetListByProject!.TryGetValue(pfid, out var lst)) { lst = []; targetListByProject[pfid] = lst; } lst.Add((index.GetString(t.NameId) ?? "", BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks))); }
            }
            var projectData = projectRanges.Select(kv =>
            {
                var (name, minStart, maxEnd) = kv.Value;
                var wallClockMs = BinlogIndexQuery.DurationMs(minStart, maxEnd);
                taskTimeByProject.TryGetValue(kv.Key, out var taskTime);
                targetCountByProject.TryGetValue(kv.Key, out var targetCount);
                var projFile = index.GetString(kv.Key) ?? "";
                var startOffsetMs = BinlogIndexQuery.DurationMs(index.BuildStartTicks, minStart);
                object? slowestTargets = null;
                if (includeTargetDetails && targetListByProject != null && targetListByProject.TryGetValue(kv.Key, out var tl))
                    slowestTargets = tl.OrderByDescending(t => t.durationMs).Take(5).Select(t => new { name = t.name, durationMs = Math.Round(t.durationMs, 1) }).ToList();
                return new { project = name, projectFile = Path.GetFileName(projFile), wallClockMs = Math.Round(wallClockMs, 1), targetTimeMs = Math.Round(taskTime.total, 1), compilerTimeMs = Math.Round(taskTime.compiler, 1), copyTimeMs = Math.Round(taskTime.copy, 1), targetCount, taskCount = taskTime.count, percentOfBuild = buildDurationMs > 0 ? Math.Round(wallClockMs / buildDurationMs * 100, 1) : 0.0, startOffset = Math.Round(startOffsetMs, 1), slowestTargets };
            }).OrderByDescending(p => p.wallClockMs).Take(effectiveLimit).ToList();
            var totalProjectTime = projectData.Sum(p => p.wallClockMs);
            var totalCompilerTime = projectData.Sum(p => p.compilerTimeMs);
            var totalCopyTime = projectData.Sum(p => p.copyTimeMs);
            var bottlenecks = new List<string>();
            var topProject = projectData.FirstOrDefault();
            if (topProject != null && topProject.percentOfBuild > 40) bottlenecks.Add($"Project '{topProject.project}' takes {topProject.percentOfBuild}% of build time");
            if (buildDurationMs > 0 && totalCompilerTime > buildDurationMs * 0.5) bottlenecks.Add($"Compilation takes {Math.Round(totalCompilerTime / buildDurationMs * 100)}% of build time");
            if (buildDurationMs > 0 && totalCopyTime > buildDurationMs * 0.2) bottlenecks.Add($"File copying takes {Math.Round(totalCopyTime / buildDurationMs * 100)}% of build time");
            return new
            {
                file = binlogPath,
                summary = new { buildDurationMs = Math.Round(buildDurationMs, 1), buildDurationFormatted = FormatDuration(TimeSpan.FromMilliseconds(buildDurationMs)), projectCount = projectData.Count, totalProjectTimeMs = Math.Round(totalProjectTime, 1), totalCompilerTimeMs = Math.Round(totalCompilerTime, 1), totalCopyTimeMs = Math.Round(totalCopyTime, 1) },
                bottlenecks = bottlenecks.Count > 0 ? bottlenecks : null,
                projects = projectData
            };
        });
    }

    [McpServerTool, Description("Focused performance comparison between two builds - highlights timing regressions and improvements")]
    public static string ComparePerformance(
        [Description("Path to the baseline (older/faster) binlog file")] string baselinePath,
        [Description("Path to the comparison (newer/slower) binlog file")] string comparisonPath,
        [Description("Output format: json (default), markdown, csv")] string format = "json",
        [Description("Minimum timing change in ms to report (default: 100)")] double minChangeMs = 100)
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;
        return ExecuteBinlogComparisonWithFormat(baselinePath, comparisonPath, outputFormat, "Performance Comparison", (baseIndex, compIndex) =>
        {
            var baselineDurationMs = BinlogIndexQuery.DurationMs(baseIndex.BuildStartTicks, baseIndex.BuildEndTicks);
            var comparisonDurationMs = BinlogIndexQuery.DurationMs(compIndex.BuildStartTicks, compIndex.BuildEndTicks);
            var overallChangeMs = comparisonDurationMs - baselineDurationMs;
            var overallChangePercent = baselineDurationMs > 0 ? (overallChangeMs / baselineDurationMs) * 100 : 0;
            var baseData = CollectIndexPerformanceData(baseIndex);
            var compData = CollectIndexPerformanceData(compIndex);
            var projectChanges = new List<object>();
            foreach (var project in baseData.ProjectTiming.Keys.Union(compData.ProjectTiming.Keys))
            {
                var baseMs = baseData.ProjectTiming.GetValueOrDefault(project, 0); var compMs = compData.ProjectTiming.GetValueOrDefault(project, 0); var changeMs = compMs - baseMs;
                if (Math.Abs(changeMs) >= minChangeMs) projectChanges.Add(new { project, baselineMs = Math.Round(baseMs, 1), comparisonMs = Math.Round(compMs, 1), changeMs = Math.Round(changeMs, 1), changePercent = baseMs > 0 ? Math.Round(changeMs / baseMs * 100, 1) : (compMs > 0 ? 100.0 : 0.0), status = changeMs > 0 ? "slower" : "faster" });
            }
            var targetChanges = new List<object>();
            foreach (var target in baseData.TargetTiming.Keys.Union(compData.TargetTiming.Keys))
            {
                var baseMs = baseData.TargetTiming.GetValueOrDefault(target, 0); var compMs = compData.TargetTiming.GetValueOrDefault(target, 0); var changeMs = compMs - baseMs;
                if (Math.Abs(changeMs) >= minChangeMs) targetChanges.Add(new { target, baselineMs = Math.Round(baseMs, 1), comparisonMs = Math.Round(compMs, 1), changeMs = Math.Round(changeMs, 1), changePercent = baseMs > 0 ? Math.Round(changeMs / baseMs * 100, 1) : (compMs > 0 ? 100.0 : 0.0), status = changeMs > 0 ? "slower" : "faster" });
            }
            var taskTypeChanges = new List<object>();
            foreach (var taskType in baseData.TaskTypeTiming.Keys.Union(compData.TaskTypeTiming.Keys))
            {
                var baseMs = baseData.TaskTypeTiming.GetValueOrDefault(taskType, 0); var compMs = compData.TaskTypeTiming.GetValueOrDefault(taskType, 0); var changeMs = compMs - baseMs;
                if (Math.Abs(changeMs) >= minChangeMs) taskTypeChanges.Add(new { taskType, baselineMs = Math.Round(baseMs, 1), comparisonMs = Math.Round(compMs, 1), changeMs = Math.Round(changeMs, 1), changePercent = baseMs > 0 ? Math.Round(changeMs / baseMs * 100, 1) : (compMs > 0 ? 100.0 : 0.0), status = changeMs > 0 ? "slower" : "faster" });
            }
            var sortedProjectChanges = projectChanges.Cast<dynamic>().OrderByDescending(p => Math.Abs((double)p.changeMs)).Take(20).ToList();
            var sortedTargetChanges = targetChanges.Cast<dynamic>().OrderByDescending(t => Math.Abs((double)t.changeMs)).Take(30).ToList();
            var sortedTaskTypeChanges = taskTypeChanges.Cast<dynamic>().OrderByDescending(t => Math.Abs((double)t.changeMs)).Take(15).ToList();
            var regressions = sortedProjectChanges.Where(p => (double)p.changeMs > 0).ToList();
            var improvements = sortedProjectChanges.Where(p => (double)p.changeMs < 0).ToList();
            return new
            {
                baselineFile = baselinePath, comparisonFile = comparisonPath, minChangeMs,
                summary = new { baselineDurationMs = Math.Round(baselineDurationMs, 1), comparisonDurationMs = Math.Round(comparisonDurationMs, 1), overallChangeMs = Math.Round(overallChangeMs, 1), overallChangePercent = Math.Round(overallChangePercent, 1), overallChangeFormatted = FormatDurationChange(overallChangeMs), verdict = overallChangeMs > 500 ? "SLOWER" : (overallChangeMs < -500 ? "FASTER" : "SIMILAR"), baselineParallelism = baseData.MaxParallelProjects, comparisonParallelism = compData.MaxParallelProjects },
                projectRegressions = regressions.Count > 0 ? regressions : null,
                projectImprovements = improvements.Count > 0 ? improvements : null,
                targetChanges = sortedTargetChanges.Count > 0 ? sortedTargetChanges : null,
                taskTypeChanges = sortedTaskTypeChanges.Count > 0 ? sortedTaskTypeChanges : null
            };
        });
    }

    private static IndexPerformanceData CollectIndexPerformanceData(BinlogIndex index)
    {
        var data = new IndexPerformanceData();
        var projectByName = new Dictionary<string, (long minStart, long maxEnd)>(StringComparer.OrdinalIgnoreCase);
        for (long i = 0; i < index.Projects.Count; i++)
        {
            var p = index.Projects[i];
            var name = index.GetString(p.NameId) ?? "Unknown";
            if (!projectByName.TryGetValue(name, out var existing)) projectByName[name] = (p.StartTicks, p.EndTicks);
            else projectByName[name] = (Math.Min(existing.minStart, p.StartTicks), Math.Max(existing.maxEnd, p.EndTicks));
        }
        foreach (var kv in projectByName) data.ProjectTiming[kv.Key] = BinlogIndexQuery.DurationMs(kv.Value.minStart, kv.Value.maxEnd);
        for (long i = 0; i < index.Targets.Count; i++)
        {
            var t = index.Targets[i];
            if (t.SkipReason != TargetSkipKind.NotSkipped) continue;
            var name = index.GetString(t.NameId) ?? "";
            var dur = BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks);
            data.TargetTiming[name] = data.TargetTiming.GetValueOrDefault(name, 0) + dur;
        }
        for (long i = 0; i < index.Tasks.Count; i++)
        {
            var t = index.Tasks[i];
            var name = index.GetString(t.NameId) ?? "";
            var dur = BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks);
            data.TaskTypeTiming[name] = data.TaskTypeTiming.GetValueOrDefault(name, 0) + dur;
        }
        var buildDurationMs = BinlogIndexQuery.DurationMs(index.BuildStartTicks, index.BuildEndTicks);
        if (buildDurationMs > 0)
        {
            var uniqueProjects = projectByName.Values.ToList();
            const int sc = 20;
            var intervalTicks = (long)((buildDurationMs / sc) * TimeSpan.TicksPerMillisecond);
            var maxParallel = 0;
            for (int i = 0; i < sc; i++)
            {
                var sampleTicks = index.BuildStartTicks + (i * intervalTicks);
                var active = uniqueProjects.Count(p => p.minStart <= sampleTicks && p.maxEnd >= sampleTicks);
                if (active > maxParallel) maxParallel = active;
            }
            data.MaxParallelProjects = Math.Max(maxParallel, 1);
        }
        return data;
    }

    private static string FormatDurationChange(double changeMs)
    {
        var sign = changeMs >= 0 ? "+" : "";
        return $"{sign}{FormatDuration(TimeSpan.FromMilliseconds(Math.Abs(changeMs)))}";
    }

    private sealed class IndexPerformanceData
    {
        public Dictionary<string, double> ProjectTiming { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, double> TargetTiming { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, double> TaskTypeTiming { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int MaxParallelProjects { get; set; } = 1;
    }

    [McpServerTool, Description("Identifies what's blocking parallelism - finds serialization points, long-running targets that block others, and dependency bottlenecks")]
    public static string GetParallelismBlockers(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Output format: json (default), markdown")] string format = "json",
        [Description("Minimum duration in ms for a target to be considered a blocker (default: 500)")] double minBlockerDurationMs = 500)
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;
        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, "Parallelism Blockers", index =>
        {
            var buildDurationMs = BinlogIndexQuery.DurationMs(index.BuildStartTicks, index.BuildEndTicks);

            var projectByFile = new Dictionary<int, (string name, long minStart, long maxEnd)>();
            for (long i = 0; i < index.Projects.Count; i++)
            {
                var p = index.Projects[i];
                if (!projectByFile.TryGetValue(p.ProjectFileId, out var existing)) projectByFile[p.ProjectFileId] = (index.GetString(p.NameId) ?? "", p.StartTicks, p.EndTicks);
                else projectByFile[p.ProjectFileId] = (existing.name, Math.Min(existing.minStart, p.StartTicks), Math.Max(existing.maxEnd, p.EndTicks));
            }

            var projectRanges = projectByFile.Values.ToList();
            var fileIds = projectByFile.Keys.ToArray();
            var rangeByFile = projectByFile;

            // Counting how many project intervals overlap a target is the hot operation here, and a
            // large build has ~1.4M targets against thousands of projects. Sorting the interval
            // endpoints once turns each count into two binary searches instead of a linear scan.
            var sortedStarts = projectRanges.Select(p => p.minStart).ToArray();
            var sortedEnds = projectRanges.Select(p => p.maxEnd).ToArray();
            Array.Sort(sortedStarts);
            Array.Sort(sortedEnds);

            static int CountLessThan(long[] sorted, long value)
            {
                var index = Array.BinarySearch(sorted, value);
                if (index < 0) return ~index;
                while (index > 0 && sorted[index - 1] == value) index--;
                return index;
            }

            static int CountLessOrEqual(long[] sorted, long value)
            {
                var index = Array.BinarySearch(sorted, value);
                if (index < 0) return ~index;
                while (index < sorted.Length && sorted[index] == value) index++;
                return index;
            }

            const int sampleCount = 100;
            var intervalTicks = buildDurationMs > 0 ? (long)((buildDurationMs / sampleCount) * TimeSpan.TicksPerMillisecond) : 1L;
            var serializationPeriods = new List<(long startTicks, long endTicks, string project)>();
            long? serializationStartTicks = null;
            string? serializationProject = null;
            for (int i = 0; i < sampleCount; i++)
            {
                var sampleTicks = index.BuildStartTicks + (i * intervalTicks);
                var activeCount = CountLessOrEqual(sortedStarts, sampleTicks) - CountLessThan(sortedEnds, sampleTicks);
                if (activeCount == 1)
                {
                    if (serializationStartTicks == null)
                    {
                        serializationStartTicks = sampleTicks;
                        serializationProject = projectRanges.FirstOrDefault(p => p.minStart <= sampleTicks && p.maxEnd >= sampleTicks).name;
                    }
                }
                else if (serializationStartTicks != null) { serializationPeriods.Add((serializationStartTicks.Value, sampleTicks, serializationProject ?? "")); serializationStartTicks = null; serializationProject = null; }
            }
            if (serializationStartTicks != null) serializationPeriods.Add((serializationStartTicks.Value, index.BuildEndTicks, serializationProject ?? ""));
            var serializationByProject = serializationPeriods.GroupBy(p => p.project)
                .Select(g => new { project = g.Key, serializationTimeMs = Math.Round(g.Sum(p => BinlogIndexQuery.DurationMs(p.startTicks, p.endTicks)), 1), periods = g.Count() })
                .OrderByDescending(p => p.serializationTimeMs).Take(10).ToList();

            var blockerCandidates = new List<(double durationMs, object payload)>();
            var blockerCount = 0;
            for (long i = 0; i < index.Targets.Count; i++)
            {
                var t = index.Targets[i];
                if (t.SkipReason != TargetSkipKind.NotSkipped) continue;
                var durationMs = BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks);
                if (durationMs < minBlockerDurationMs) continue;

                var projIdx = index.ResolveProjectIndex(t.ParentScope);
                var projFileId = projIdx >= 0 ? index.Projects[projIdx].ProjectFileId : -1;

                var waitingProjects = CountLessThan(sortedStarts, t.EndTicks) - CountLessOrEqual(sortedStarts, t.StartTicks);

                // Intervals overlap when one starts before the other ends and ends after it starts.
                var overlappingProjects = CountLessThan(sortedStarts, t.EndTicks) - CountLessOrEqual(sortedEnds, t.StartTicks);
                if (projFileId >= 0 && rangeByFile.TryGetValue(projFileId, out var own) && own.minStart < t.EndTicks && own.maxEnd > t.StartTicks)
                    overlappingProjects--;
                if (overlappingProjects < 0) overlappingProjects = 0;

                var isSerializationPoint = overlappingProjects == 0;
                if (!isSerializationPoint && waitingProjects == 0) continue;

                blockerCount++;
                blockerCandidates.Add((durationMs, new { target = index.GetString(t.NameId) ?? "", project = index.GetProjectName(t.ParentScope), durationMs = Math.Round(durationMs, 1), waitingProjects, overlappingProjects, isSerializationPoint, startOffset = Math.Round(BinlogIndexQuery.DurationMs(index.BuildStartTicks, t.StartTicks), 1) }));

                // Keep the working set bounded: only the slowest handful are ever reported.
                if (blockerCandidates.Count >= 4096)
                {
                    blockerCandidates.Sort((a, b) => b.durationMs.CompareTo(a.durationMs));
                    blockerCandidates.RemoveRange(20, blockerCandidates.Count - 20);
                }
            }
            blockerCandidates.Sort((a, b) => b.durationMs.CompareTo(a.durationMs));
            var blockersSorted = blockerCandidates.Take(20).Select(b => b.payload).ToList();
            var topBlockerDurationMs = blockerCandidates.Count > 0 ? blockerCandidates[0].durationMs : 0.0;
            var topBlockerTarget = blockerCandidates.Count > 0 ? blockersSorted[0] : null;

            var sequentialProjects = projectRanges.Select(p =>
            {
                var overlapping = CountLessThan(sortedStarts, p.maxEnd) - CountLessOrEqual(sortedEnds, p.minStart) - 1;
                if (overlapping < 0) overlapping = 0;
                var durationMs = BinlogIndexQuery.DurationMs(p.minStart, p.maxEnd);
                return new { project = p.name, durationMs = Math.Round(durationMs, 1), overlappingProjects = overlapping, isSequential = overlapping == 0 };
            }).Where(p => p.isSequential && p.durationMs >= minBlockerDurationMs).OrderByDescending(p => p.durationMs).Take(DefaultLimit).ToList();

            var totalSerializationTime = serializationByProject.Sum(p => p.serializationTimeMs);
            var serializationPercent = buildDurationMs > 0 ? Math.Round(totalSerializationTime / buildDurationMs * 100, 1) : 0.0;
            var recommendations = new List<string>();
            if (serializationPercent > 30) recommendations.Add($"Build spends {serializationPercent}% of time in serialized execution. Consider improving dependency structure.");
            if (sequentialProjects.Count > 0) { var top = sequentialProjects[0]; recommendations.Add($"Project '{top.project}' ({top.durationMs}ms) runs without any parallel work. Consider dependency restructuring."); }
            if (topBlockerTarget != null && buildDurationMs > 0 && topBlockerDurationMs > buildDurationMs * 0.2)
                recommendations.Add($"A target takes {Math.Round(topBlockerDurationMs / buildDurationMs * 100)}% of build. Consider splitting or optimizing.");
            return new
            {
                file = binlogPath, minBlockerDurationMs,
                summary = new { buildDurationMs = Math.Round(buildDurationMs, 1), projectCount = projectRanges.Count, totalSerializationTimeMs = Math.Round(totalSerializationTime, 1), serializationPercent, sequentialProjectCount = sequentialProjects.Count, targetBlockerCount = blockerCount },
                recommendations = recommendations.Count > 0 ? recommendations : null,
                serializationByProject = serializationByProject.Count > 0 ? serializationByProject : null,
                sequentialProjects = sequentialProjects.Count > 0 ? sequentialProjects : null,
                targetBlockers = blockersSorted.Count > 0 ? blockersSorted : null
            };
        });
    }

    [McpServerTool, Description("Deep dive into a single target's performance - shows all tasks, parameters, I/O operations, and timing breakdown")]
    public static string AnalyzeTarget(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Name of the target to analyze")] string targetName,
        [Description("Output format: json (default), markdown")] string format = "json",
        [Description("Filter to specific project (optional)")] string? projectFilter = null)
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;
        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, $"Target Analysis: {targetName}", index =>
        {
            var buildDurationMs = BinlogIndexQuery.DurationMs(index.BuildStartTicks, index.BuildEndTicks);
            var matchingTargetIndices = new List<long>();
            for (long i = 0; i < index.Targets.Count; i++)
            {
                var t = index.Targets[i];
                if (t.SkipReason != TargetSkipKind.NotSkipped) continue;
                var tName = index.GetString(t.NameId);
                if (!string.Equals(tName, targetName, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(projectFilter))
                {
                    var projectName = index.GetProjectName(t.ParentScope);
                    if (projectName == null || !projectName.Contains(projectFilter, StringComparison.OrdinalIgnoreCase)) continue;
                }
                matchingTargetIndices.Add(i);
            }
            if (matchingTargetIndices.Count == 0)
                return new { file = binlogPath, targetName, projectFilter, error = $"Target '{targetName}' not found" + (projectFilter != null ? $" in project '{projectFilter}'" : "") };
            var tasksByTargetIndex = new Dictionary<long, List<long>>();
            for (long i = 0; i < index.Tasks.Count; i++)
            {
                var t = index.Tasks[i];
                var tIdx = index.ResolveTargetIndex(t.ParentScope);
                if (tIdx < 0) continue;
                if (!tasksByTargetIndex.TryGetValue(tIdx, out var list)) { list = []; tasksByTargetIndex[tIdx] = list; }
                list.Add(i);
            }
            var executions = matchingTargetIndices.Select(ti =>
            {
                var t = index.Targets[ti];
                var targetDurationMs = BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks);
                var projectName = index.GetProjectName(t.ParentScope);
                var taskRows = tasksByTargetIndex.TryGetValue(ti, out var tl) ? tl : [];
                var taskAnalysis = taskRows.Select(taskIdx =>
                {
                    var task = index.Tasks[taskIdx];
                    var tDurMs = BinlogIndexQuery.DurationMs(task.StartTicks, task.EndTicks);
                    return new { task = index.GetString(task.NameId) ?? "", durationMs = Math.Round(tDurMs, 1), percentOfTarget = targetDurationMs > 0 ? Math.Round(tDurMs / targetDurationMs * 100, 1) : 0.0, isIoTask = IoTaskNames.Contains(index.GetString(task.NameId) ?? ""), parameters = (object?)null };
                }).OrderByDescending(t2 => t2.durationMs).ToList();
                var taskTypeSummary = taskRows.GroupBy(taskIdx => index.GetString(index.Tasks[taskIdx].NameId) ?? "")
                    .Select(g => new { taskType = g.Key, count = g.Count(), totalMs = Math.Round(g.Sum(taskIdx => BinlogIndexQuery.DurationMs(index.Tasks[taskIdx].StartTicks, index.Tasks[taskIdx].EndTicks)), 1) })
                    .OrderByDescending(s => s.totalMs).ToList();
                var ioTimeMs = taskRows.Where(taskIdx => IoTaskNames.Contains(index.GetString(index.Tasks[taskIdx].NameId) ?? "")).Sum(taskIdx => BinlogIndexQuery.DurationMs(index.Tasks[taskIdx].StartTicks, index.Tasks[taskIdx].EndTicks));
                return new { project = projectName, succeeded = t.Succeeded == 1, durationMs = Math.Round(targetDurationMs, 1), durationFormatted = FormatDuration(TimeSpan.FromMilliseconds(targetDurationMs)), percentOfBuild = buildDurationMs > 0 ? Math.Round(targetDurationMs / buildDurationMs * 100, 1) : 0.0, startTime = BinlogIndexQuery.ToDateTime(t.StartTicks).ToTimeString(), endTime = BinlogIndexQuery.ToDateTime(t.EndTicks).ToTimeString(), taskCount = taskRows.Count, ioTimeMs = Math.Round(ioTimeMs, 1), ioPercent = targetDurationMs > 0 ? Math.Round(ioTimeMs / targetDurationMs * 100, 1) : 0.0, taskTypeSummary, tasks = taskAnalysis.Take(20).ToList() };
            }).OrderByDescending(e => e.durationMs).ToList();
            var totalDuration = executions.Sum(e => e.durationMs);
            var avgDuration = executions.Count > 0 ? totalDuration / executions.Count : 0;
            return new { file = binlogPath, targetName, projectFilter, summary = new { executionCount = executions.Count, totalDurationMs = Math.Round(totalDuration, 1), avgDurationMs = Math.Round(avgDuration, 1), maxDurationMs = executions.Count > 0 ? executions.Max(e => e.durationMs) : 0.0, percentOfBuild = buildDurationMs > 0 ? Math.Round(totalDuration / buildDurationMs * 100, 1) : 0.0 }, executions };
        });
    }
}

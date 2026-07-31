using BinlogMcp.Indexing;
using ModelContextProtocol.Server;
using System.ComponentModel;

namespace BinlogMcp.Tools;

public static partial class BinlogTools
{
    [McpServerTool, Description("Gets environment variables that were set during the build. Useful for diagnosing build behavior differences between machines.")]
    public static string GetEnvironmentVariables(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Filter environment variable names (case-insensitive contains)")] string? filter = null,
        [Description("Show only MSBuild/DOTNET/COMPLUS related variables")] bool msbuildOnly = false,
        [Description("Output format: json (default), markdown, csv")] string format = "json")
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;

        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, "Environment Variables", index =>
        {
            // Deduplicate by name (keep first occurrence).
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var envVars = new List<object>();

            for (long i = 0; i < index.EnvironmentVariables.Count; i++)
            {
                var rec = index.EnvironmentVariables[i];
                var name = index.GetString(rec.NameId);
                if (string.IsNullOrEmpty(name)) continue;
                if (!seen.Add(name)) continue;

                if (msbuildOnly)
                {
                    var upper = name.ToUpperInvariant();
                    if (!upper.StartsWith("MSBUILD") && !upper.StartsWith("DOTNET") && !upper.StartsWith("COMPLUS"))
                        continue;
                }

                if (name.FailsFilter(filter)) continue;

                var value = index.GetString(rec.ValueId);
                envVars.Add(new
                {
                    name,
                    value = TruncateValue(value, 500),
                    category = CategorizeEnvVar(name)
                });
            }

            envVars.Sort((a, b) => string.Compare(((dynamic)a).name, ((dynamic)b).name, StringComparison.OrdinalIgnoreCase));

            var categories = envVars
                .GroupBy(e => (string)((dynamic)e).category)
                .ToDictionary(g => g.Key, g => g.Count());

            return new
            {
                file = binlogPath,
                filter,
                msbuildOnly,
                count = envVars.Count,
                categories,
                variables = envVars
            };
        });
    }

    private static string CategorizeEnvVar(string name)
    {
        var upper = name.ToUpperInvariant();
        return upper switch
        {
            _ when upper.StartsWith("MSBUILD") => "MSBuild",
            _ when upper.StartsWith("DOTNET") => ".NET",
            _ when upper.StartsWith("COMPLUS") => "CLR",
            _ when upper.StartsWith("NUGET") => "NuGet",
            _ when upper.StartsWith("VS") || upper.Contains("VISUAL") => "Visual Studio",
            _ when upper == "PATH" || upper == "PATHEXT" => "System Path",
            _ when upper.Contains("TEMP") || upper.Contains("TMP") => "Temp Directories",
            _ when upper.Contains("PROGRAM") || upper.Contains("APPDATA") || upper.Contains("HOME") => "System Directories",
            _ => "Other"
        };
    }

    [McpServerTool, Description("Exports timeline data for external visualization tools. Provides hierarchical timing data for projects, targets, and tasks.")]
    public static string GetTimeline(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Level of detail: 'projects', 'targets', 'tasks' (default: targets)")] string level = "targets",
        [Description("Minimum duration in milliseconds to include (default: 0)")] double minDurationMs = 0,
        [Description("Filter by project name (case-insensitive contains)")] string? projectFilter = null,
        [Description("Maximum number of top-level project events to return (default: 200, max: 5000)")] int limit = DefaultLimit,
        [Description("Maximum child events to include per project (default: 50)")] int maxChildrenPerProject = 50)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            var showTasks = level.Equals("tasks", StringComparison.OrdinalIgnoreCase);
            var showTargets = showTasks || level.Equals("targets", StringComparison.OrdinalIgnoreCase);

            var buildStart = index.BuildStartTicks;

            // Build a map from target row index to its tasks for quick lookup when showTasks.
            Dictionary<int, List<long>>? targetToTaskRows = null;
            if (showTasks)
            {
                targetToTaskRows = new Dictionary<int, List<long>>();
                for (long t = 0; t < index.Tasks.Count; t++)
                {
                    var task = index.Tasks[t];
                    var targetIdx = index.ResolveTargetIndex(task.ParentScope);
                    if (targetIdx < 0) continue;
                    if (!targetToTaskRows.TryGetValue(targetIdx, out var list))
                    {
                        list = [];
                        targetToTaskRows[targetIdx] = list;
                    }
                    list.Add(t);
                }
            }

            // Build a map from project row index to its target rows.
            var projectToTargetRows = new Dictionary<int, List<long>>();
            if (showTargets)
            {
                for (long t = 0; t < index.Targets.Count; t++)
                {
                    var target = index.Targets[t];
                    var projIdx = index.ResolveProjectIndex(target.ParentScope);
                    if (projIdx < 0) continue;
                    if (!projectToTargetRows.TryGetValue(projIdx, out var list))
                    {
                        list = [];
                        projectToTargetRows[projIdx] = list;
                    }
                    list.Add(t);
                }
            }

            // Deduplicate projects by name+targetFramework (keep first occurrence).
            var seenProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var events = new List<TimelineEvent>();

            for (long p = 0; p < index.Projects.Count; p++)
            {
                var project = index.Projects[p];
                var projectName = index.GetString(project.NameId) ?? "Unknown";
                var targetFramework = index.GetString(project.TargetFrameworkId);
                var dedupeKey = projectName + "\x00" + (targetFramework ?? "");

                if (!seenProjects.Add(dedupeKey)) continue;
                if (projectName.FailsFilter(projectFilter)) continue;

                var projectDurationMs = BinlogIndexQuery.DurationMs(project.StartTicks, project.EndTicks);
                if (projectDurationMs < minDurationMs) continue;

                var projectEvent = new TimelineEvent
                {
                    Id = $"project_{projectName}_{targetFramework}",
                    Name = projectName,
                    Type = "project",
                    StartMs = BinlogIndexQuery.DurationMs(buildStart, project.StartTicks),
                    DurationMs = projectDurationMs,
                    Metadata = new Dictionary<string, object?>
                    {
                        ["targetFramework"] = targetFramework,
                        ["succeeded"] = project.Succeeded == 1
                    }
                };

                if (showTargets && projectToTargetRows.TryGetValue((int)p, out var targetRows))
                {
                    projectEvent.Children = [];
                    foreach (var tIdx in targetRows)
                    {
                        var target = index.Targets[tIdx];
                        var targetDurationMs = BinlogIndexQuery.DurationMs(target.StartTicks, target.EndTicks);
                        if (targetDurationMs < minDurationMs) continue;

                        var targetName = index.GetString(target.NameId) ?? "Unknown";
                        var targetEvent = new TimelineEvent
                        {
                            Id = $"target_{projectName}_{targetName}",
                            Name = targetName,
                            Type = "target",
                            StartMs = BinlogIndexQuery.DurationMs(buildStart, target.StartTicks),
                            DurationMs = targetDurationMs,
                            Metadata = new Dictionary<string, object?>
                            {
                                ["succeeded"] = target.Succeeded == 1
                            }
                        };

                        if (showTasks && targetToTaskRows != null && targetToTaskRows.TryGetValue((int)tIdx, out var taskRows))
                        {
                            targetEvent.Children = [];
                            foreach (var taskIdx in taskRows)
                            {
                                var task = index.Tasks[taskIdx];
                                var taskDurationMs = BinlogIndexQuery.DurationMs(task.StartTicks, task.EndTicks);
                                if (taskDurationMs < minDurationMs) continue;

                                var taskName = index.GetString(task.NameId) ?? "Unknown";
                                targetEvent.Children.Add(new TimelineEvent
                                {
                                    Id = $"task_{projectName}_{targetName}_{taskName}",
                                    Name = taskName,
                                    Type = "task",
                                    StartMs = BinlogIndexQuery.DurationMs(buildStart, task.StartTicks),
                                    DurationMs = taskDurationMs,
                                    Metadata = new Dictionary<string, object?>
                                    {
                                        ["succeeded"] = task.Succeeded == 1
                                    }
                                });
                            }
                        }

                        projectEvent.Children.Add(targetEvent);
                    }
                }

                events.Add(projectEvent);
            }

            events.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));

            // A large build produces hundreds of thousands of nested events; serializing them all
            // yields hundreds of megabytes of JSON. Keep the longest-running slice, which is what a
            // timeline is actually read for.
            var effectiveLimit = ClampLimit(limit);
            var childCap = Math.Clamp(maxChildrenPerProject, 1, 2000);
            var totalEvents = CountEvents(events);
            var truncated = events.Count > effectiveLimit;

            var selected = events
                .OrderByDescending(e => e.DurationMs)
                .Take(effectiveLimit)
                .OrderBy(e => e.StartMs)
                .ToList();

            foreach (var projectEvent in selected)
                truncated |= TrimChildren(projectEvent, childCap);

            return new
            {
                file = binlogPath,
                level,
                minDurationMs,
                buildStartTime = BinlogIndexQuery.ToDateTime(buildStart).ToString("o"),
                buildDurationMs = BinlogIndexQuery.DurationMs(buildStart, index.BuildEndTicks),
                eventCount = totalEvents,
                returnedEventCount = CountEvents(selected),
                truncated,
                events = selected
            };
        });
    }

    /// <summary>Keeps only the longest-running children at each level, reporting whether any were dropped.</summary>
    private static bool TrimChildren(TimelineEvent node, int cap)
    {
        if (node.Children is not { Count: > 0 })
            return false;

        var trimmed = node.Children.Count > cap;
        if (trimmed)
        {
            var kept = node.Children.OrderByDescending(c => c.DurationMs).Take(cap).OrderBy(c => c.StartMs).ToList();
            node.Children.Clear();
            node.Children.AddRange(kept);
        }

        foreach (var child in node.Children)
            trimmed |= TrimChildren(child, cap);

        return trimmed;
    }

    private static int CountEvents(List<TimelineEvent> events)
    {
        var count = events.Count;
        foreach (var e in events)
        {
            if (e.Children != null)
                count += CountEvents(e.Children);
        }
        return count;
    }

    private class TimelineEvent
    {
        public required string Id { get; set; }
        public required string Name { get; set; }
        public required string Type { get; set; }
        public double StartMs { get; set; }
        public double DurationMs { get; set; }
        public Dictionary<string, object?>? Metadata { get; set; }
        public List<TimelineEvent>? Children { get; set; }
    }
}

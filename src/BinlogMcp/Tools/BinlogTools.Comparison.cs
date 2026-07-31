using BinlogMcp.Indexing;
using ModelContextProtocol.Server;
using System.ComponentModel;

namespace BinlogMcp.Tools;

public static partial class BinlogTools
{
    [McpServerTool, Description("Compares two binlog files to show what changed between builds (timing, errors, warnings, targets)")]
    public static string CompareBinlogs(
        [Description("Path to the baseline (older) binlog file")] string baselinePath,
        [Description("Path to the comparison (newer) binlog file")] string comparisonPath,
        [Description("Output format: json (default), markdown, csv")] string format = "json")
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;

        return ExecuteBinlogComparisonWithFormat(baselinePath, comparisonPath, outputFormat, "Build Comparison", (baseline, comparison) =>
        {
            var baselineDiags = CollectDiagsForComparison(baseline);
            var comparisonDiags = CollectDiagsForComparison(comparison);

            var baselineDurationMs = BinlogIndexQuery.DurationMs(baseline.BuildStartTicks, baseline.BuildEndTicks);
            var comparisonDurationMs = BinlogIndexQuery.DurationMs(comparison.BuildStartTicks, comparison.BuildEndTicks);

            var buildComparison = new
            {
                baseline = new
                {
                    succeeded = baseline.BuildSucceeded == 1,
                    duration = FormatDuration(TimeSpan.FromMilliseconds(baselineDurationMs)),
                    durationMs = baselineDurationMs,
                    errorCount = baselineDiags.Errors.Count,
                    warningCount = baselineDiags.Warnings.Count
                },
                comparison = new
                {
                    succeeded = comparison.BuildSucceeded == 1,
                    duration = FormatDuration(TimeSpan.FromMilliseconds(comparisonDurationMs)),
                    durationMs = comparisonDurationMs,
                    errorCount = comparisonDiags.Errors.Count,
                    warningCount = comparisonDiags.Warnings.Count
                },
                durationChange = FormatDurationChange(baselineDurationMs, comparisonDurationMs)
            };

            var baselineErrorKeys = baselineDiags.Errors.Select(e => $"{e.Code}:{e.File}:{e.Line}").ToHashSet();
            var comparisonErrorKeys = comparisonDiags.Errors.Select(e => $"{e.Code}:{e.File}:{e.Line}").ToHashSet();

            var newErrors = comparisonDiags.Errors
                .Where(e => !baselineErrorKeys.Contains($"{e.Code}:{e.File}:{e.Line}"))
                .Select(e => new { Code = e.Code, File = e.File, LineNumber = e.Line, message = e.Text })
                .ToList();
            var fixedErrors = baselineDiags.Errors
                .Where(e => !comparisonErrorKeys.Contains($"{e.Code}:{e.File}:{e.Line}"))
                .Select(e => new { Code = e.Code, File = e.File, LineNumber = e.Line, message = e.Text })
                .ToList();

            var baselineWarnKeys = baselineDiags.Warnings.Select(w => $"{w.Code}:{w.File}:{w.Line}").ToHashSet();
            var comparisonWarnKeys = comparisonDiags.Warnings.Select(w => $"{w.Code}:{w.File}:{w.Line}").ToHashSet();
            var newWarnings = comparisonDiags.Warnings
                .Where(w => !baselineWarnKeys.Contains($"{w.Code}:{w.File}:{w.Line}"))
                .Select(w => new { Code = w.Code, File = w.File, LineNumber = w.Line, message = w.Text })
                .Take(20).ToList();
            var fixedWarnings = baselineDiags.Warnings
                .Where(w => !comparisonWarnKeys.Contains($"{w.Code}:{w.File}:{w.Line}"))
                .Select(w => new { Code = w.Code, File = w.File, LineNumber = w.Line, message = w.Text })
                .Take(20).ToList();

            var baselineTargetTimes = CollectTargetTimings(baseline);
            var comparisonTargetTimes = CollectTargetTimings(comparison);

            var targetChanges = comparisonTargetTimes.Keys
                .Union(baselineTargetTimes.Keys)
                .Select(name =>
                {
                    var baseMs = baselineTargetTimes.GetValueOrDefault(name, 0);
                    var compMs = comparisonTargetTimes.GetValueOrDefault(name, 0);
                    var changeMs = compMs - baseMs;
                    return new
                    {
                        name,
                        baselineMs = baseMs,
                        comparisonMs = compMs,
                        changeMs,
                        changePercent = baseMs > 0 ? Math.Round((changeMs / baseMs) * 100, 1) : (compMs > 0 ? 100.0 : 0)
                    };
                })
                .Where(t => Math.Abs(t.changeMs) > 100)
                .OrderByDescending(t => Math.Abs(t.changeMs))
                .Take(15)
                .ToList();

            var baselineAnalysis = AnalyzeBuildTypeFromIndex(baseline);
            var comparisonAnalysis = AnalyzeBuildTypeFromIndex(comparison);

            var conclusion = GenerateComparisonConclusion(
                baselineAnalysis, comparisonAnalysis,
                baselineDurationMs, comparisonDurationMs,
                baseline.BuildSucceeded == 1, comparison.BuildSucceeded == 1);

            return new
            {
                baselineFile = baselinePath,
                comparisonFile = comparisonPath,
                summary = buildComparison,
                buildTypeAnalysis = new
                {
                    baseline = new
                    {
                        totalTargets = baselineAnalysis.TotalTargets,
                        executedTargets = baselineAnalysis.ExecutedTargets,
                        skippedTargets = baselineAnalysis.SkippedTargets,
                        skippedPercent = baselineAnalysis.SkippedPercent,
                        upToDateMessages = baselineAnalysis.UpToDateMessageCount,
                        compilationTargetsExecuted = baselineAnalysis.CompilationTargetsExecuted,
                        isLikelyCleanBuild = baselineAnalysis.IsLikelyClean,
                        isLikelyIncrementalBuild = baselineAnalysis.IsLikelyIncremental
                    },
                    comparison = new
                    {
                        totalTargets = comparisonAnalysis.TotalTargets,
                        executedTargets = comparisonAnalysis.ExecutedTargets,
                        skippedTargets = comparisonAnalysis.SkippedTargets,
                        skippedPercent = comparisonAnalysis.SkippedPercent,
                        upToDateMessages = comparisonAnalysis.UpToDateMessageCount,
                        compilationTargetsExecuted = comparisonAnalysis.CompilationTargetsExecuted,
                        isLikelyCleanBuild = comparisonAnalysis.IsLikelyClean,
                        isLikelyIncrementalBuild = comparisonAnalysis.IsLikelyIncremental
                    }
                },
                errors = new
                {
                    newCount = newErrors.Count,
                    fixedCount = fixedErrors.Count,
                    newErrors,
                    fixedErrors
                },
                warnings = new
                {
                    newCount = comparisonDiags.Warnings.Count - baselineDiags.Warnings.Count + fixedWarnings.Count,
                    fixedCount = fixedWarnings.Count,
                    newWarnings,
                    fixedWarnings
                },
                targetTimingChanges = targetChanges,
                conclusion
            };
        });
    }

    private sealed record DiagEntry(string? Text, string? Code, string? File, int Line);

    private sealed class ComparisonDiags
    {
        public List<DiagEntry> Errors { get; } = [];
        public List<DiagEntry> Warnings { get; } = [];
    }

    private static ComparisonDiags CollectDiagsForComparison(BinlogIndex index)
    {
        var result = new ComparisonDiags();
        for (long i = 0; i < index.Diagnostics.Count; i++)
        {
            var d = index.Diagnostics[i];
            var entry = new DiagEntry(
                index.GetString(d.MessageId),
                index.GetString(d.CodeId),
                index.GetString(d.FileId),
                d.LineNumber);
            if (d.Kind == DiagnosticKind.Error)
                result.Errors.Add(entry);
            else
                result.Warnings.Add(entry);
        }
        return result;
    }

    private static Dictionary<string, double> CollectTargetTimings(BinlogIndex index)
    {
        var timings = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        for (long i = 0; i < index.Targets.Count; i++)
        {
            var t = index.Targets[i];
            if (t.SkipReason != TargetSkipKind.NotSkipped) continue;
            var name = index.GetString(t.NameId);
            if (name == null) continue;
            timings[name] = timings.GetValueOrDefault(name) + BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks);
        }
        return timings;
    }

    private static string FormatDurationChange(double baselineMs, double comparisonMs)
    {
        var changeMs = comparisonMs - baselineMs;
        var changePercent = baselineMs > 0 ? (changeMs / baselineMs) * 100 : 0;
        var sign = changeMs >= 0 ? "+" : "";
        return $"{sign}{FormatDuration(TimeSpan.FromMilliseconds(changeMs))} ({sign}{changePercent:0.#}%)";
    }

    private static IndexBuildTypeAnalysis AnalyzeBuildTypeFromIndex(BinlogIndex index)
    {
        var executedCount = 0;
        var skippedCount = 0;
        var upToDateCount = 0;
        var compilationTargets = 0;
        double totalExecutionMs = 0;

        for (long i = 0; i < index.Targets.Count; i++)
        {
            var t = index.Targets[i];
            if (t.SkipReason != TargetSkipKind.NotSkipped)
            {
                skippedCount++;
                if (t.SkipReason == TargetSkipKind.OutputsUpToDate)
                    upToDateCount++;
            }
            else
            {
                executedCount++;
                totalExecutionMs += BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks);
                var name = index.GetString(t.NameId);
                if (name != null &&
                    (name.Equals("CoreCompile", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("Csc", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("Vbc", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("Fsc", StringComparison.OrdinalIgnoreCase)))
                    compilationTargets++;
            }
        }

        var total = executedCount + skippedCount;
        var skippedPercent = total > 0 ? (double)skippedCount / total * 100 : 0;
        var isLikelyIncremental = skippedPercent > 60 || upToDateCount > 50;
        var isLikelyClean = skippedPercent < 20 && compilationTargets > 0;

        return new IndexBuildTypeAnalysis
        {
            TotalTargets = total,
            ExecutedTargets = executedCount,
            SkippedTargets = skippedCount,
            SkippedPercent = Math.Round(skippedPercent, 1),
            UpToDateMessageCount = upToDateCount,
            CompilationTargetsExecuted = compilationTargets,
            TotalExecutionTimeMs = totalExecutionMs,
            IsLikelyIncremental = isLikelyIncremental,
            IsLikelyClean = isLikelyClean
        };
    }

    private static string GenerateComparisonConclusion(
        IndexBuildTypeAnalysis baselineAnalysis,
        IndexBuildTypeAnalysis comparisonAnalysis,
        double baselineDurationMs,
        double comparisonDurationMs,
        bool baselineSucceeded,
        bool comparisonSucceeded)
    {
        var durationChangePercent = baselineDurationMs > 0
            ? ((comparisonDurationMs - baselineDurationMs) / baselineDurationMs) * 100
            : 0;

        if (baselineSucceeded && !comparisonSucceeded)
            return "BUILD REGRESSION: Comparison build failed while baseline succeeded. Check errors section.";
        if (!baselineSucceeded && comparisonSucceeded)
            return "BUILD FIXED: Comparison build succeeded while baseline failed.";

        if (durationChangePercent < -40)
        {
            if (baselineAnalysis.CompilationTargetsExecuted > 0 && comparisonAnalysis.CompilationTargetsExecuted > 0)
                return $"INCREMENTAL BUILD LIKELY: Comparison build is {Math.Abs(durationChangePercent):0.#}% faster than baseline. " +
                       $"Both builds executed {comparisonAnalysis.CompilationTargetsExecuted} compilation targets, but comparison completed " +
                       $"in {FormatDuration(TimeSpan.FromMilliseconds(comparisonDurationMs))} vs baseline's {FormatDuration(TimeSpan.FromMilliseconds(baselineDurationMs))}. " +
                       "This pattern suggests the comparison build had cached outputs and performed minimal actual work.";
            if (baselineAnalysis.CompilationTargetsExecuted > 0)
                return $"INCREMENTAL BUILD DETECTED: Comparison build is {Math.Abs(durationChangePercent):0.#}% faster. " +
                       $"Baseline executed {baselineAnalysis.CompilationTargetsExecuted} compilation targets while comparison executed {comparisonAnalysis.CompilationTargetsExecuted}. " +
                       "The comparison appears to be a no-op incremental build (all outputs up-to-date).";
            return $"SIGNIFICANT SPEEDUP: Comparison build is {Math.Abs(durationChangePercent):0.#}% faster than baseline " +
                   $"({FormatDuration(TimeSpan.FromMilliseconds(comparisonDurationMs))} vs {FormatDuration(TimeSpan.FromMilliseconds(baselineDurationMs))}). " +
                   "This suggests the comparison build had more cached/up-to-date outputs.";
        }

        if (durationChangePercent > 40)
            return $"CLEAN BUILD LIKELY: Comparison build is {durationChangePercent:0.#}% slower than baseline. " +
                   "This pattern suggests the comparison build performed a full rebuild while baseline may have been incremental.";

        if (baselineAnalysis.IsLikelyClean && comparisonAnalysis.IsLikelyIncremental)
            return $"INCREMENTAL BUILD DETECTED: The comparison build appears to be an incremental build " +
                   $"(skipped {comparisonAnalysis.SkippedPercent:0.#}% of targets, {comparisonAnalysis.UpToDateMessageCount} up-to-date outputs) " +
                   $"while baseline was likely a clean build (only {baselineAnalysis.SkippedPercent:0.#}% skipped). " +
                   $"The {Math.Abs(durationChangePercent):0.#}% faster build time is expected behavior for incremental builds.";

        if (baselineAnalysis.IsLikelyIncremental && comparisonAnalysis.IsLikelyClean)
            return $"CLEAN BUILD DETECTED: The comparison build appears to be a clean build " +
                   $"(only {comparisonAnalysis.SkippedPercent:0.#}% skipped) while baseline was likely incremental " +
                   $"({baselineAnalysis.SkippedPercent:0.#}% skipped). The longer build time is expected.";

        if (baselineAnalysis.IsLikelyIncremental && comparisonAnalysis.IsLikelyIncremental)
        {
            if (Math.Abs(durationChangePercent) < 10) return "Both builds appear to be incremental builds with similar performance.";
            return durationChangePercent > 0
                ? $"Both builds are incremental. Comparison is {durationChangePercent:0.#}% slower - investigate targets that executed."
                : $"Both builds are incremental. Comparison is {Math.Abs(durationChangePercent):0.#}% faster.";
        }

        if (baselineAnalysis.IsLikelyClean && comparisonAnalysis.IsLikelyClean)
        {
            if (Math.Abs(durationChangePercent) < 10) return "Both builds appear to be clean builds with similar performance.";
            if (durationChangePercent > 20) return $"PERFORMANCE REGRESSION: Comparison build is {durationChangePercent:0.#}% slower. Review targetTimingChanges for bottlenecks.";
            if (durationChangePercent < -20) return $"PERFORMANCE IMPROVEMENT: Comparison build is {Math.Abs(durationChangePercent):0.#}% faster.";
            return $"Both builds are clean builds. Duration changed by {durationChangePercent:0.#}%.";
        }

        if (durationChangePercent > 20) return $"Comparison build is {durationChangePercent:0.#}% slower than baseline.";
        if (durationChangePercent < -20) return $"Comparison build is {Math.Abs(durationChangePercent):0.#}% faster than baseline.";
        return "Builds have similar performance characteristics.";
    }

    private sealed class IndexBuildTypeAnalysis
    {
        public int TotalTargets { get; init; }
        public int ExecutedTargets { get; init; }
        public int SkippedTargets { get; init; }
        public double SkippedPercent { get; init; }
        public int UpToDateMessageCount { get; init; }
        public int CompilationTargetsExecuted { get; init; }
        public double TotalExecutionTimeMs { get; init; }
        public bool IsLikelyIncremental { get; init; }
        public bool IsLikelyClean { get; init; }
    }

    [McpServerTool, Description("Compares MSBuild property values between two builds - shows added, removed, and changed properties")]
    public static string DiffProperties(
        [Description("Path to the baseline (older) binlog file")] string baselinePath,
        [Description("Path to the comparison (newer) binlog file")] string comparisonPath,
        [Description("Output format: json (default), markdown, csv")] string format = "json",
        [Description("Filter properties by name pattern (optional)")] string? nameFilter = null,
        [Description("Only show important/common properties like Configuration, Platform, OutputPath (default: false)")] bool importantOnly = false)
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;

        return ExecuteBinlogComparisonWithFormat(baselinePath, comparisonPath, outputFormat, "Property Differences", (baseline, comparison) =>
        {
            var baselineProps = CollectPropertiesFromIndex(baseline, nameFilter);
            var comparisonProps = CollectPropertiesFromIndex(comparison, nameFilter);

            var importantNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Configuration", "Platform", "TargetFramework", "TargetFrameworks",
                "OutputPath", "OutputType", "AssemblyName", "RootNamespace",
                "Version", "AssemblyVersion", "FileVersion", "PackageVersion",
                "LangVersion", "Nullable", "ImplicitUsings", "TreatWarningsAsErrors",
                "MSBuildProjectDirectory", "MSBuildProjectFile", "RuntimeIdentifier"
            };

            if (importantOnly)
            {
                baselineProps = baselineProps.Where(kvp => importantNames.Contains(kvp.Key.Split(':')[0])).ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
                comparisonProps = comparisonProps.Where(kvp => importantNames.Contains(kvp.Key.Split(':')[0])).ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
            }

            var allKeys = baselineProps.Keys.Union(comparisonProps.Keys).ToHashSet();
            var added = new List<object>();
            var removed = new List<object>();
            var changed = new List<object>();
            var unchanged = 0;

            foreach (var key in allKeys)
            {
                var parts = key.Split(':', 2);
                var propName = parts[0];
                var project = parts.Length > 1 ? parts[1] : null;
                var hasBaseline = baselineProps.TryGetValue(key, out var baseValue);
                var hasComparison = comparisonProps.TryGetValue(key, out var compValue);

                if (hasBaseline && hasComparison)
                {
                    if (baseValue != compValue)
                        changed.Add(new { property = propName, project, baselineValue = TruncateValue(baseValue, 100), comparisonValue = TruncateValue(compValue, 100), isImportant = importantNames.Contains(propName) });
                    else
                        unchanged++;
                }
                else if (hasComparison && !hasBaseline)
                    added.Add(new { property = propName, project, value = TruncateValue(compValue, 100), isImportant = importantNames.Contains(propName) });
                else if (hasBaseline && !hasComparison)
                    removed.Add(new { property = propName, project, value = TruncateValue(baseValue, 100), isImportant = importantNames.Contains(propName) });
            }

            var sortedChanged = changed.Cast<dynamic>().OrderByDescending(c => (bool)c.isImportant).ThenBy(c => (string)c.property).Take(50).ToList();
            var sortedAdded = added.Cast<dynamic>().OrderByDescending(a => (bool)a.isImportant).ThenBy(a => (string)a.property).Take(30).ToList();
            var sortedRemoved = removed.Cast<dynamic>().OrderByDescending(r => (bool)r.isImportant).ThenBy(r => (string)r.property).Take(30).ToList();
            var importantChanges = changed.Cast<dynamic>().Where(c => (bool)c.isImportant).ToList();

            return new
            {
                baselineFile = baselinePath,
                comparisonFile = comparisonPath,
                nameFilter,
                importantOnly,
                summary = new
                {
                    totalBaselineProperties = baselineProps.Count,
                    totalComparisonProperties = comparisonProps.Count,
                    addedCount = added.Count,
                    removedCount = removed.Count,
                    changedCount = changed.Count,
                    unchangedCount = unchanged,
                    importantChangesCount = importantChanges.Count
                },
                importantChanges = importantChanges.Count > 0 ? importantChanges : null,
                changed = sortedChanged,
                added = sortedAdded,
                removed = sortedRemoved
            };
        });
    }

    private static Dictionary<string, string?> CollectPropertiesFromIndex(BinlogIndex index, string? nameFilter)
    {
        bool[]? filterMatches = null;
        if (!string.IsNullOrEmpty(nameFilter))
            filterMatches = BinlogSearch.MatchStrings(index, nameFilter);

        var latest = new Dictionary<string, (int ValueId, int Sequence)>(StringComparer.OrdinalIgnoreCase);

        for (long i = 0; i < index.Properties.Count; i++)
        {
            var p = index.Properties[i];
            if (filterMatches != null && ((uint)p.NameId >= (uint)filterMatches.Length || !filterMatches[p.NameId]))
                continue;

            var name = index.GetString(p.NameId);
            if (name == null) continue;
            var project = index.GetProjectName(p.Scope) ?? "Global";
            var key = $"{name}:{project}";

            if (!latest.TryGetValue(key, out var ex) || p.Sequence > ex.Sequence)
                latest[key] = (p.ValueId, p.Sequence);
        }

        return latest.ToDictionary(kv => kv.Key, kv => index.GetString(kv.Value.ValueId), StringComparer.OrdinalIgnoreCase);
    }

    [McpServerTool, Description("Compares MSBuild items between two builds - shows added, removed items (Compile, PackageReference, Reference, etc.)")]
    public static string DiffItems(
        [Description("Path to the baseline (older) binlog file")] string baselinePath,
        [Description("Path to the comparison (newer) binlog file")] string comparisonPath,
        [Description("Item type to compare (e.g., 'Compile', 'PackageReference', 'Reference'). If not specified, compares common types.")] string? itemType = null)
    {
        return ExecuteBinlogComparison(baselinePath, comparisonPath, (baseline, comparison) =>
        {
            var itemTypes = string.IsNullOrEmpty(itemType)
                ? new[] { "Compile", "PackageReference", "Reference", "ProjectReference", "Content", "None" }
                : new[] { itemType };

            var results = new List<object>();

            foreach (var type in itemTypes)
            {
                var baselineItems = CollectItemsFromIndex(baseline, type);
                var comparisonItems = CollectItemsFromIndex(comparison, type);
                var allKeys = baselineItems.Keys.Union(comparisonItems.Keys).ToHashSet();
                var added = new List<object>();
                var removed = new List<object>();
                var versionChanged = new List<object>();

                foreach (var key in allKeys)
                {
                    var hasBaseline = baselineItems.TryGetValue(key, out var baseInfo);
                    var hasComparison = comparisonItems.TryGetValue(key, out var compInfo);
                    var itemSpec = key.Split(':')[0];
                    var proj = key.Contains(':') ? key.Split(':')[1] : null;

                    if (hasBaseline && hasComparison)
                    {
                        if (baseInfo.version != null && compInfo.version != null && baseInfo.version != compInfo.version)
                            versionChanged.Add(new { item = itemSpec, project = proj, baselineVersion = baseInfo.version, comparisonVersion = compInfo.version });
                    }
                    else if (hasComparison && !hasBaseline)
                        added.Add(new { item = itemSpec, project = proj, version = compInfo.version, metadata = compInfo.metadata });
                    else if (hasBaseline && !hasComparison)
                        removed.Add(new { item = itemSpec, project = proj, version = baseInfo.version });
                }

                if (added.Count > 0 || removed.Count > 0 || versionChanged.Count > 0)
                    results.Add(new
                    {
                        itemType = type,
                        baselineCount = baselineItems.Count,
                        comparisonCount = comparisonItems.Count,
                        addedCount = added.Count,
                        removedCount = removed.Count,
                        versionChangedCount = versionChanged.Count,
                        added = added.Take(30).ToList(),
                        removed = removed.Take(30).ToList(),
                        versionChanged = versionChanged.Take(20).ToList()
                    });
            }

            var totalAdded = results.Sum(r => ((dynamic)r).addedCount);
            var totalRemoved = results.Sum(r => ((dynamic)r).removedCount);
            var totalVersionChanged = results.Sum(r => ((dynamic)r).versionChangedCount);

            return new
            {
                baselineFile = baselinePath,
                comparisonFile = comparisonPath,
                itemTypeFilter = itemType,
                summary = new { itemTypesCompared = results.Count, totalAdded, totalRemoved, totalVersionChanged },
                itemDiffs = results
            };
        });
    }

    private static Dictionary<string, (string? version, Dictionary<string, string>? metadata)> CollectItemsFromIndex(BinlogIndex index, string itemType)
    {
        var typeId = ResolveStringId(index, itemType);
        if (typeId < 0)
            return new Dictionary<string, (string? version, Dictionary<string, string>? metadata)>(StringComparer.OrdinalIgnoreCase);

        var items = new Dictionary<string, (string? version, Dictionary<string, string>? metadata)>(StringComparer.OrdinalIgnoreCase);

        for (long i = 0; i < index.Items.Count; i++)
        {
            var item = index.Items[i];
            if (item.ItemTypeId != typeId) continue;
            if (item.Source != ItemSourceKind.Evaluation && item.Source != ItemSourceKind.AddItem) continue;

            var spec = index.GetString(item.SpecId);
            if (spec == null) continue;

            var projectFile = index.GetProjectFile(item.Scope) ?? "Unknown";
            var projectName = Path.GetFileNameWithoutExtension(projectFile);
            var key = $"{spec}:{projectName}";
            if (items.ContainsKey(key)) continue;

            var metaDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? version = null;
            foreach (var (metaName, metaValue) in index.GetItemMetadata(i))
            {
                metaDict[metaName] = metaValue ?? "";
                if (string.Equals(metaName, "Version", StringComparison.OrdinalIgnoreCase))
                    version = metaValue;
            }

            items[key] = (version, metaDict.Count > 0 ? metaDict : null);
        }

        return items;
    }

    [McpServerTool, Description("Compares target execution between two builds - shows which targets ran in one build but not the other")]
    public static string DiffTargetExecution(
        [Description("Path to the baseline (older) binlog file")] string baselinePath,
        [Description("Path to the comparison (newer) binlog file")] string comparisonPath,
        [Description("Output format: json (default), markdown, csv, timeline")] string format = "json",
        [Description("Filter to specific project name (optional)")] string? projectFilter = null,
        [Description("Minimum duration in ms to include (default: 0)")] double minDurationMs = 0)
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;

        return ExecuteBinlogComparisonWithFormat(baselinePath, comparisonPath, outputFormat, "Target Execution Differences", (baseline, comparison) =>
        {
            var baselineTargets = CollectTargetExecutionsFromIndex(baseline, projectFilter);
            var comparisonTargets = CollectTargetExecutionsFromIndex(comparison, projectFilter);
            var allKeys = baselineTargets.Keys.Union(comparisonTargets.Keys).ToHashSet();
            var onlyInBaseline = new List<object>();
            var onlyInComparison = new List<object>();
            var inBoth = new List<object>();
            var statusChanged = new List<object>();

            foreach (var key in allKeys)
            {
                var hasBaseline = baselineTargets.TryGetValue(key, out var baseInfo);
                var hasComparison = comparisonTargets.TryGetValue(key, out var compInfo);
                var baseDuration = hasBaseline ? baseInfo.durationMs : 0;
                var compDuration = hasComparison ? compInfo.durationMs : 0;
                if (baseDuration < minDurationMs && compDuration < minDurationMs) continue;

                var parts = key.Split(':', 2);
                var targetName = parts[0];
                var project = parts.Length > 1 ? parts[1] : null;

                if (hasBaseline && hasComparison)
                {
                    if (baseInfo.succeeded != compInfo.succeeded)
                        statusChanged.Add(new { target = targetName, project, baselineSucceeded = baseInfo.succeeded, comparisonSucceeded = compInfo.succeeded, baselineDurationMs = Math.Round(baseDuration, 1), comparisonDurationMs = Math.Round(compDuration, 1) });
                    else
                    {
                        var durationChange = compDuration - baseDuration;
                        if (Math.Abs(durationChange) > 100)
                            inBoth.Add(new { target = targetName, project, baselineDurationMs = Math.Round(baseDuration, 1), comparisonDurationMs = Math.Round(compDuration, 1), durationChangeMs = Math.Round(durationChange, 1), changePercent = baseDuration > 0 ? Math.Round(durationChange / baseDuration * 100, 1) : 0 });
                    }
                }
                else if (hasComparison && !hasBaseline)
                    onlyInComparison.Add(new { target = targetName, project, succeeded = compInfo.succeeded, durationMs = Math.Round(compDuration, 1) });
                else if (hasBaseline && !hasComparison)
                    onlyInBaseline.Add(new { target = targetName, project, succeeded = baseInfo.succeeded, durationMs = Math.Round(baseDuration, 1) });
            }

            var sortedOnlyBaseline = onlyInBaseline.Cast<dynamic>().OrderByDescending(t => (double)t.durationMs).Take(30).ToList();
            var sortedOnlyComparison = onlyInComparison.Cast<dynamic>().OrderByDescending(t => (double)t.durationMs).Take(30).ToList();
            var sortedTimingChanges = inBoth.Cast<dynamic>().OrderByDescending(t => Math.Abs((double)t.durationChangeMs)).Take(30).ToList();

            return new
            {
                baselineFile = baselinePath,
                comparisonFile = comparisonPath,
                projectFilter,
                minDurationMs,
                summary = new
                {
                    baselineTargetCount = baselineTargets.Count,
                    comparisonTargetCount = comparisonTargets.Count,
                    onlyInBaselineCount = onlyInBaseline.Count,
                    onlyInComparisonCount = onlyInComparison.Count,
                    statusChangedCount = statusChanged.Count,
                    significantTimingChanges = inBoth.Count
                },
                statusChanged = statusChanged.Count > 0 ? statusChanged : null,
                onlyInBaseline = sortedOnlyBaseline.Count > 0 ? sortedOnlyBaseline : null,
                onlyInComparison = sortedOnlyComparison.Count > 0 ? sortedOnlyComparison : null,
                timingChanges = sortedTimingChanges.Count > 0 ? sortedTimingChanges : null
            };
        });
    }

    private static Dictionary<string, (bool succeeded, double durationMs)> CollectTargetExecutionsFromIndex(BinlogIndex index, string? projectFilter)
    {
        var targets = new Dictionary<string, (bool succeeded, double durationMs)>(StringComparer.OrdinalIgnoreCase);
        for (long i = 0; i < index.Targets.Count; i++)
        {
            var t = index.Targets[i];
            var projectName = index.GetProjectName(t.ParentScope) ?? "Unknown";
            if (projectName.FailsFilter(projectFilter)) continue;

            var name = index.GetString(t.NameId);
            if (name == null) continue;

            var key = $"{name}:{projectName}";
            var duration = BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks);

            if (targets.TryGetValue(key, out var existing))
                targets[key] = (t.Succeeded == 1 && existing.succeeded, existing.durationMs + duration);
            else
                targets[key] = (t.Succeeded == 1, duration);
        }
        return targets;
    }

    [McpServerTool, Description("Compares MSBuild import chains between two builds - shows which .props/.targets files were added or removed")]
    public static string DiffImports(
        [Description("Path to the baseline (older) binlog file")] string baselinePath,
        [Description("Path to the comparison (newer) binlog file")] string comparisonPath,
        [Description("Filter to specific project name (optional)")] string? projectFilter = null)
    {
        return ExecuteBinlogComparison(baselinePath, comparisonPath, (baseline, comparison) =>
        {
            var baselineImports = CollectImportsFromIndex(baseline, projectFilter);
            var comparisonImports = CollectImportsFromIndex(comparison, projectFilter);
            var allKeys = baselineImports.Keys.Union(comparisonImports.Keys).ToHashSet();
            var added = new List<object>();
            var removed = new List<object>();
            var inBoth = 0;

            foreach (var key in allKeys)
            {
                var hasBaseline = baselineImports.TryGetValue(key, out var baseInfo);
                var hasComparison = comparisonImports.TryGetValue(key, out var compInfo);
                var parts = key.Split(':', 2);
                var importFile = parts[0];
                var project = parts.Length > 1 ? parts[1] : null;

                if (hasBaseline && hasComparison) inBoth++;
                else if (hasComparison && !hasBaseline)
                    added.Add(new { file = Path.GetFileName(importFile), fullPath = TruncateValue(importFile, 150), project, type = compInfo });
                else if (hasBaseline && !hasComparison)
                    removed.Add(new { file = Path.GetFileName(importFile), fullPath = TruncateValue(importFile, 150), project, type = baseInfo });
            }

            var addedByType = added.Cast<dynamic>().GroupBy(a => (string)a.type).Select(g => new { type = g.Key, count = g.Count(), files = g.Select(f => (string)f.file).Take(10).ToList() }).ToList();
            var removedByType = removed.Cast<dynamic>().GroupBy(r => (string)r.type).Select(g => new { type = g.Key, count = g.Count(), files = g.Select(f => (string)f.file).Take(10).ToList() }).ToList();
            var significantAdded = added.Cast<dynamic>().Where(a => ((string)a.type).Contains("SDK") || ((string)a.type).Contains("Directory") || ((string)a.file).Contains("Directory.Build")).ToList();
            var significantRemoved = removed.Cast<dynamic>().Where(r => ((string)r.type).Contains("SDK") || ((string)r.type).Contains("Directory") || ((string)r.file).Contains("Directory.Build")).ToList();

            return new
            {
                baselineFile = baselinePath,
                comparisonFile = comparisonPath,
                projectFilter,
                summary = new
                {
                    baselineImportCount = baselineImports.Count,
                    comparisonImportCount = comparisonImports.Count,
                    addedCount = added.Count,
                    removedCount = removed.Count,
                    unchangedCount = inBoth,
                    significantChanges = significantAdded.Count + significantRemoved.Count
                },
                significantChanges = significantAdded.Count > 0 || significantRemoved.Count > 0
                    ? (object)new { added = significantAdded, removed = significantRemoved }
                    : null,
                addedByType = addedByType.Count > 0 ? addedByType : null,
                removedByType = removedByType.Count > 0 ? removedByType : null,
                added = added.Take(30).ToList(),
                removed = removed.Take(30).ToList()
            };
        });
    }

    private static Dictionary<string, string> CollectImportsFromIndex(BinlogIndex index, string? projectFilter)
    {
        var imports = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (long i = 0; i < index.Imports.Count; i++)
        {
            var imp = index.Imports[i];
            var projectName = index.GetProjectName(imp.Scope) ?? index.GetProjectFile(imp.Scope) ?? "Unknown";
            if (projectName.FailsFilter(projectFilter)) continue;

            var importedFile = index.GetString(imp.ImportedFileId);
            if (string.IsNullOrEmpty(importedFile)) continue;

            imports.TryAdd($"{importedFile}:{projectName}", importedFile.DetermineImportType());
        }
        return imports;
    }

    [McpServerTool, Description("Analyzes incremental build behavior - shows which targets ran vs were skipped and why")]
    public static string GetIncrementalBuildAnalysis(
        [Description("Path to the binlog file")] string binlogPath)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            var executedTargets = new List<(string Name, string Project, double DurationMs)>();
            var skippedCount = 0;

            for (long i = 0; i < index.Targets.Count; i++)
            {
                var t = index.Targets[i];
                var name = index.GetString(t.NameId) ?? "";
                var project = index.GetProjectName(t.ParentScope) ?? "Unknown";
                var durationMs = BinlogIndexQuery.DurationMs(t.StartTicks, t.EndTicks);

                if (t.SkipReason != TargetSkipKind.NotSkipped)
                    skippedCount++;
                else
                    executedTargets.Add((name, project, durationMs));
            }

            var totalTargets = (int)index.Targets.Count;
            var executedCount = executedTargets.Count;
            var incrementalEfficiency = totalTargets > 0
                ? Math.Round((double)skippedCount / totalTargets * 100, 1)
                : 0;

            var targetsByProject = executedTargets
                .GroupBy(t => t.Project)
                .Select(g => new
                {
                    project = g.Key,
                    executedCount = g.Count(),
                    totalDurationMs = g.Sum(t => t.DurationMs),
                    targets = g.OrderByDescending(t => t.DurationMs)
                        .Take(10)
                        .Select(t => new { name = t.Name, durationMs = t.DurationMs })
                        .ToList()
                })
                .OrderByDescending(p => p.totalDurationMs)
                .ToList();

            var upToDateMatches = BinlogSearch.MatchStrings(index, "up-to-date");
            var skippingMatches = BinlogSearch.MatchStrings(index, "Skipping target");
            var upToDateMessages = new List<object>();

            for (long i = 0; i < index.MessageCount && upToDateMessages.Count < 50; i++)
            {
                if (!BinlogSearch.IsMatch(index, upToDateMatches, i) && !BinlogSearch.IsMatch(index, skippingMatches, i))
                    continue;
                upToDateMessages.Add(new { message = index.FormatMessage(i), project = index.GetProjectName(index.MessageScopes[i]) });
            }

            var outOfDateMatches = BinlogSearch.MatchStrings(index, "out of date");
            var newerThanMatches = BinlogSearch.MatchStrings(index, "newer than");
            var rebuildTriggers = new List<object>();

            for (long i = 0; i < index.MessageCount && rebuildTriggers.Count < 30; i++)
            {
                if (!BinlogSearch.IsMatch(index, outOfDateMatches, i) && !BinlogSearch.IsMatch(index, newerThanMatches, i))
                    continue;
                rebuildTriggers.Add(new { message = index.FormatMessage(i), project = index.GetProjectName(index.MessageScopes[i]) });
            }

            return (object)new
            {
                file = binlogPath,
                summary = new
                {
                    totalTargets,
                    executedTargets = executedCount,
                    skippedTargets = skippedCount,
                    incrementalEfficiencyPercent = incrementalEfficiency,
                    totalExecutionTimeMs = executedTargets.Sum(t => t.DurationMs)
                },
                targetsByProject,
                upToDateMessages = upToDateMessages.Count > 0 ? upToDateMessages : null,
                rebuildTriggers = rebuildTriggers.Count > 0 ? rebuildTriggers : null
            };
        });
    }
}
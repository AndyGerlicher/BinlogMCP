using BinlogMcp.Formatting;
using BinlogMcp.Indexing;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text.Json;

namespace BinlogMcp.Tools;

/// <summary>MCP tools for analyzing MSBuild binary logs.</summary>
[McpServerToolType]
public static partial class BinlogTools
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    internal static readonly HashSet<string> IoTaskNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Copy", "Move", "Delete", "Touch", "MakeDir", "RemoveDir",
        "WriteLinesToFile", "ReadLinesFromFile", "Exec", "DownloadFile"
    };

    /// <summary>Default number of rows a tool returns when the caller does not specify a limit.</summary>
    internal const int DefaultLimit = 200;

    /// <summary>Hard ceiling on the number of rows any single tool call may return.</summary>
    internal const int MaxLimit = 5000;

    /// <summary>Clamps a caller-supplied limit into the supported range.</summary>
    internal static int ClampLimit(int limit) => limit <= 0 ? DefaultLimit : Math.Min(limit, MaxLimit);

    /// <summary>
    /// Largest response any tool may return, in characters. Configurable via
    /// <c>BINLOG_MAX_RESPONSE_CHARS</c>.
    /// </summary>
    /// <remarks>
    /// Per-tool limits are the primary defence, but this is the backstop that guarantees a single
    /// pathological query can never emit a payload too large for an MCP client to consume.
    /// </remarks>
    internal static int MaxResponseChars { get; } = GetMaxResponseChars();

    private static int GetMaxResponseChars()
    {
        var configured = Environment.GetEnvironmentVariable("BINLOG_MAX_RESPONSE_CHARS");
        return int.TryParse(configured, out var value) && value > 4096 ? value : 4_000_000;
    }

    /// <summary>
    /// Replaces an oversized response with a short diagnostic telling the caller how to narrow it.
    /// </summary>
    private static string EnforceResponseLimit(string response, string toolContext)
    {
        if (response.Length <= MaxResponseChars)
            return response;

        return JsonSerializer.Serialize(new
        {
            error = $"Result too large: {response.Length:N0} characters exceeds the {MaxResponseChars:N0} character limit.",
            hint = "Re-run with a smaller 'limit', or add a filter to narrow the result set.",
            context = toolContext,
            truncated = true
        }, JsonOptions);
    }

    [McpServerTool, Description("Gets binlog cache statistics and optionally clears the cache")]
    public static string GetCacheStats(
        [Description("Set to true to clear the cache after returning stats")] bool clearCache = false)
    {
        var stats = BinlogCache.GetStats();

        if (clearCache)
        {
            BinlogCache.Clear();
        }

        return JsonSerializer.Serialize(new
        {
            enabled = stats.IsEnabled,
            cachedCount = stats.CachedCount,
            maxSize = stats.MaxSize,
            estimatedMemoryMB = Math.Round(stats.EstimatedMemoryMB, 2),
            cacheCleared = clearCache,
            cachedFiles = stats.CachedFiles.Select(f => new
            {
                path = f.Path,
                lastModified = f.LastModified.ToDateTimeString(),
                lastAccessed = f.LastAccessed.ToDateTimeString()
            }).ToList()
        }, JsonOptions);
    }

    [McpServerTool, Description("Lists all binlog files in a directory")]
    public static string ListBinlogs(
        [Description("Directory path to search for binlog files")] string directoryPath,
        [Description("Search subdirectories recursively (default: false)")] bool recursive = false)
    {
        var validationError = ValidateDirectoryExists(directoryPath);
        if (validationError != null)
            return validationError;

        var searchOption = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var binlogFiles = Directory.GetFiles(directoryPath, "*.binlog", searchOption);

        var results = binlogFiles.Select(filePath =>
        {
            var fileInfo = new FileInfo(filePath);
            return new
            {
                path = filePath,
                fileName = fileInfo.Name,
                sizeBytes = fileInfo.Length,
                sizeFormatted = FormatFileSize(fileInfo.Length),
                lastModified = fileInfo.LastWriteTime.ToDateTimeString()
            };
        })
        .OrderByDescending(f => f.lastModified)
        .ToList();

        return JsonSerializer.Serialize(new
        {
            directory = directoryPath,
            recursive,
            count = results.Count,
            files = results
        }, JsonOptions);
    }

    private static string FormatFileSize(long bytes)
    {
        string[] sizes = ["B", "KB", "MB", "GB"];
        int order = 0;
        double size = bytes;
        while (size >= 1024 && order < sizes.Length - 1)
        {
            order++;
            size /= 1024;
        }
        return $"{size:0.##} {sizes[order]}";
    }

    [McpServerTool, Description("Gets a summary of a binlog file including build result, duration, errors and warnings count")]
    public static string GetBuildSummary(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Output format: json (default), markdown")] string format = "json")
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;

        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, "Build Summary", index =>
        {
            var errorCount = 0;
            var warningCount = 0;
            for (long i = 0; i < index.Diagnostics.Count; i++)
            {
                if (index.Diagnostics[i].Kind == DiagnosticKind.Error)
                    errorCount++;
                else
                    warningCount++;
            }

            var duration = TimeSpan.FromTicks(Math.Max(0, index.BuildEndTicks - index.BuildStartTicks));

            var distinctProjects = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            for (long i = 0; i < index.Projects.Count; i++)
            {
                var project = index.Projects[i];
                var name = index.GetString(project.NameId);
                if (name is not null)
                    distinctProjects.TryAdd(name, index.GetString(project.TargetFrameworkId));
            }

            return new
            {
                file = binlogPath,
                succeeded = index.BuildSucceeded == 1,
                truncated = index.Truncated,
                startTime = BinlogIndexQuery.ToDateTime(index.BuildStartTicks).ToDateTimeString(),
                endTime = BinlogIndexQuery.ToDateTime(index.BuildEndTicks).ToDateTimeString(),
                duration = new
                {
                    totalSeconds = duration.TotalSeconds,
                    formatted = FormatDuration(duration)
                },
                errorCount,
                warningCount,
                projectCount = distinctProjects.Count,
                targetCount = index.Targets.Count,
                taskCount = index.Tasks.Count,
                messageCount = index.MessageCount,
                projects = distinctProjects
                    .Take(MaxLimit)
                    .Select(p => new { name = p.Key, targetFramework = p.Value })
                    .ToList()
            };
        });
    }

    internal static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalHours >= 1)
            return $"{duration.Hours}h {duration.Minutes}m {duration.Seconds}s";
        if (duration.TotalMinutes >= 1)
            return $"{duration.Minutes}m {duration.Seconds}s";
        return $"{duration.TotalSeconds:0.##}s";
    }

    [McpServerTool, Description("Gets all errors from a binlog file")]
    public static string GetErrors(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Output format: json (default), markdown, csv")] string format = "json",
        [Description("Maximum number of errors to return (default: 200, max: 5000)")] int limit = DefaultLimit)
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;

        var effectiveLimit = ClampLimit(limit);

        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, "Build Errors", index =>
        {
            var errors = CollectDiagnostics(index, DiagnosticKind.Error, effectiveLimit, out var total);
            return new
            {
                file = binlogPath,
                count = total,
                returned = errors.Count,
                truncated = total > errors.Count,
                errors
            };
        });
    }

    [McpServerTool, Description("Gets all warnings from a binlog file")]
    public static string GetWarnings(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Output format: json (default), markdown, csv")] string format = "json",
        [Description("Maximum number of warnings to return (default: 200, max: 5000)")] int limit = DefaultLimit)
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;

        var effectiveLimit = ClampLimit(limit);

        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, "Build Warnings", index =>
        {
            var warnings = CollectDiagnostics(index, DiagnosticKind.Warning, effectiveLimit, out var total);
            return new
            {
                file = binlogPath,
                count = total,
                returned = warnings.Count,
                truncated = total > warnings.Count,
                warnings
            };
        });
    }

    /// <summary>
    /// Collects diagnostics of one kind, materializing text only for rows that fit inside the limit.
    /// </summary>
    internal static List<DiagnosticView> CollectDiagnostics(BinlogIndex index, DiagnosticKind kind, int limit, out long total)
    {
        var results = new List<DiagnosticView>();
        total = 0;

        for (long i = 0; i < index.Diagnostics.Count; i++)
        {
            var diagnostic = index.Diagnostics[i];
            if (diagnostic.Kind != kind)
                continue;

            total++;
            if (results.Count >= limit)
                continue;

            results.Add(new DiagnosticView(
                index.GetString(diagnostic.MessageId),
                index.GetString(diagnostic.CodeId),
                index.GetString(diagnostic.FileId),
                diagnostic.LineNumber,
                diagnostic.ColumnNumber,
                index.GetString(diagnostic.ProjectFileId) ?? index.GetProjectFile(diagnostic.Scope),
                index.GetProjectName(diagnostic.Scope),
                index.GetTargetName(diagnostic.Scope),
                index.GetTaskName(diagnostic.Scope)));
        }

        return results;
    }

    /// <summary>A diagnostic row projected for JSON output.</summary>
    /// <param name="message">Formatted diagnostic text.</param>
    /// <param name="code">Diagnostic code, such as CS1002.</param>
    /// <param name="file">Source file the diagnostic points at.</param>
    /// <param name="lineNumber">One-based line number.</param>
    /// <param name="columnNumber">One-based column number.</param>
    /// <param name="projectFile">Owning project file.</param>
    /// <param name="project">Owning project display name.</param>
    /// <param name="target">Owning target name.</param>
    /// <param name="task">Owning task name.</param>
    public readonly record struct DiagnosticView(
        string? message,
        string? code,
        string? file,
        int lineNumber,
        int columnNumber,
        string? projectFile,
        string? project,
        string? target,
        string? task);

    #region Validation Helpers

    /// <summary>
    /// Validates that a file exists. Returns error JSON if not found, null if valid.
    /// </summary>
    internal static string? ValidateFileExists(string path, string? fileDescription = null)
    {
        if (!File.Exists(path))
        {
            var desc = fileDescription != null ? $"{fileDescription} file" : "File";
            return JsonSerializer.Serialize(new { error = $"{desc} not found: {path}" }, JsonOptions);
        }
        return null;
    }

    /// <summary>
    /// Validates that a directory exists. Returns error JSON if not found, null if valid.
    /// </summary>
    internal static string? ValidateDirectoryExists(string path)
    {
        if (!Directory.Exists(path))
            return JsonSerializer.Serialize(new { error = $"Directory not found: {path}" }, JsonOptions);
        return null;
    }

    #endregion

    #region Index Execution Helpers

    /// <summary>
    /// Executes a tool against the streaming index for a single binlog, with standard error handling.
    /// </summary>
    internal static string ExecuteBinlogTool(string binlogPath, Func<BinlogIndex, object> toolLogic)
    {
        var validationError = ValidateFileExists(binlogPath);
        if (validationError != null)
            return validationError;

        try
        {
            using var lease = BinlogCache.Acquire(binlogPath);
            return EnforceResponseLimit(JsonSerializer.Serialize(toolLogic(lease.Index), JsonOptions), binlogPath);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = $"Failed to read binlog: {ex.Message}" }, JsonOptions);
        }
    }

    /// <summary>
    /// Executes a tool against the streaming index for a single binlog, with format support.
    /// </summary>
    internal static string ExecuteBinlogToolWithFormat(
        string binlogPath,
        OutputFormat format,
        string title,
        Func<BinlogIndex, object> toolLogic)
    {
        var validationError = ValidateFileExists(binlogPath);
        if (validationError != null)
            return validationError;

        try
        {
            using var lease = BinlogCache.Acquire(binlogPath);
            return EnforceResponseLimit(OutputFormatter.Format(toolLogic(lease.Index), format, title), title);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = $"Failed to read binlog: {ex.Message}" }, JsonOptions);
        }
    }

    /// <summary>Executes a tool that compares the indexes of two binlogs.</summary>
    internal static string ExecuteBinlogComparison(
        string baselinePath,
        string comparisonPath,
        Func<BinlogIndex, BinlogIndex, object> toolLogic)
    {
        var baselineError = ValidateFileExists(baselinePath, "Baseline");
        if (baselineError != null)
            return baselineError;

        var comparisonError = ValidateFileExists(comparisonPath, "Comparison");
        if (comparisonError != null)
            return comparisonError;

        try
        {
            using var baseline = BinlogCache.Acquire(baselinePath);
            using var comparison = BinlogCache.Acquire(comparisonPath);
            return EnforceResponseLimit(JsonSerializer.Serialize(toolLogic(baseline.Index, comparison.Index), JsonOptions), baselinePath);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = $"Failed to compare binlogs: {ex.Message}" }, JsonOptions);
        }
    }

    /// <summary>Executes a tool that compares the indexes of two binlogs, with format support.</summary>
    internal static string ExecuteBinlogComparisonWithFormat(
        string baselinePath,
        string comparisonPath,
        OutputFormat format,
        string title,
        Func<BinlogIndex, BinlogIndex, object> toolLogic)
    {
        var baselineError = ValidateFileExists(baselinePath, "Baseline");
        if (baselineError != null)
            return baselineError;

        var comparisonError = ValidateFileExists(comparisonPath, "Comparison");
        if (comparisonError != null)
            return comparisonError;

        try
        {
            using var baseline = BinlogCache.Acquire(baselinePath);
            using var comparison = BinlogCache.Acquire(comparisonPath);
            return EnforceResponseLimit(OutputFormatter.Format(toolLogic(baseline.Index, comparison.Index), format, title), title);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = $"Failed to compare binlogs: {ex.Message}" }, JsonOptions);
        }
    }

    #endregion

    #region Format Helpers

    /// <summary>
    /// Tries to parse a format string and returns an error JSON if invalid.
    /// </summary>
    internal static string? TryParseFormatWithError(string? format, out OutputFormat outputFormat)
    {
        if (OutputFormatter.TryParseFormat(format, out outputFormat))
            return null;

        return JsonSerializer.Serialize(new { error = $"Invalid format: {format}. Valid formats: json, markdown, csv, timeline" }, JsonOptions);
    }

    #endregion

    #region Duration Helpers

    /// <summary>
    /// Calculates duration in milliseconds from start and end times.
    /// </summary>
    internal static double GetDurationMs(DateTime startTime, DateTime endTime)
        => (endTime - startTime).TotalMilliseconds;

    /// <summary>
    /// Calculates duration as TimeSpan from start and end times.
    /// </summary>
    internal static TimeSpan GetDuration(DateTime startTime, DateTime endTime)
        => endTime - startTime;

    #endregion

    #region String Helpers
    /// <summary>
    /// Truncates a string to a maximum length, appending "..." if truncated.
    /// </summary>
    internal static string? TruncateValue(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
            return value;
        return value.Length <= maxLength ? value : value[..maxLength] + "...";
    }

    #endregion
}

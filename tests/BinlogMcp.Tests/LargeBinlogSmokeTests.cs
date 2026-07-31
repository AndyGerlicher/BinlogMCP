using BinlogMcp.Tools;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace BinlogMcp.Tests;

/// <summary>
/// Exercises every tool against a very large binlog to catch scaling regressions.
/// </summary>
/// <remarks>
/// The tools that matter most here are the ones that touch the unbounded tables - messages, items and
/// item metadata - because a single accidental full scan or unbounded materialization there is the
/// difference between a millisecond response and an out-of-memory crash. Set
/// <c>BINLOGMCP_LARGE_BINLOG</c> to a large .binlog to enable; the tests skip silently otherwise, so
/// they cost nothing on machines without one.
/// </remarks>
public class LargeBinlogSmokeTests(ITestOutputHelper output)
{
    private const string PathVariable = "BINLOGMCP_LARGE_BINLOG";

    /// <summary>Tools that take a single binlog path and are safe to invoke with defaults.</summary>
    private static readonly string[] SingleBinlogTools =
    [
        nameof(BinlogTools.GetBuildSummary),
        nameof(BinlogTools.GetErrors),
        nameof(BinlogTools.GetWarnings),
        nameof(BinlogTools.GetTargets),
        nameof(BinlogTools.GetTasks),
        nameof(BinlogTools.GetCriticalPath),
        nameof(BinlogTools.GetPerformanceReport),
        nameof(BinlogTools.GetCompilerPerformance),
        nameof(BinlogTools.GetParallelismAnalysis),
        nameof(BinlogTools.GetSlowOperations),
        nameof(BinlogTools.GetRedundantOperations),
        nameof(BinlogTools.GetProjectPerformance),
        nameof(BinlogTools.GetParallelismBlockers),
        nameof(BinlogTools.GetProperties),
        nameof(BinlogTools.GetItems),
        nameof(BinlogTools.GetPropertyReassignments),
        nameof(BinlogTools.GetItemTransforms),
        nameof(BinlogTools.GetMSBuildTaskCalls),
        nameof(BinlogTools.GetSkippedTargets),
        nameof(BinlogTools.GetTargetExecutionReasons),
        nameof(BinlogTools.GetImportChain),
        nameof(BinlogTools.GetTargetInputsOutputs),
        nameof(BinlogTools.GetProjectDependencies),
        nameof(BinlogTools.GetNuGetRestoreAnalysis),
        nameof(BinlogTools.GetAssemblyReferences),
        nameof(BinlogTools.GetUnusedProjectOutputs),
        nameof(BinlogTools.GetTargetDependencyGraph),
        nameof(BinlogTools.GetSdkFrameworkMismatch),
        nameof(BinlogTools.GetDuplicateFileWrites),
        nameof(BinlogTools.GetFileAccessPatterns),
        nameof(BinlogTools.GetEnvironmentVariables),
        nameof(BinlogTools.GetTimeline),
        nameof(BinlogTools.GetFailureDiagnosis),
        nameof(BinlogTools.GetWarningTrendsAnalysis),
        nameof(BinlogTools.GetEvaluatedProject),
        nameof(BinlogTools.ListEmbeddedSourceFiles)
    ];

    private static string? LargeBinlogPath
    {
        get
        {
            var path = Environment.GetEnvironmentVariable(PathVariable);
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? path : null;
        }
    }

    [Fact]
    public void AllTools_LargeBinlog_SucceedAndStayFast()
    {
        var binlogPath = LargeBinlogPath;
        if (binlogPath is null)
            return;

        // Warm the index once so the per-tool timings measure query cost, not index construction.
        var indexStopwatch = Stopwatch.StartNew();
        BinlogTools.GetBuildSummary(binlogPath);
        indexStopwatch.Stop();
        output.WriteLine($"index ready in {indexStopwatch.Elapsed}");
        output.WriteLine($"working set {Environment.WorkingSet >> 20:N0} MB");

        var failures = new List<string>();
        var slow = new List<string>();
        var oversized = new List<string>();

        // xUnit buffers ITestOutputHelper until the test ends, which is useless when the point of the
        // run is to find a tool that never returns. A progress file lets the offender be identified
        // while the run is still in flight.
        var progressPath = Environment.GetEnvironmentVariable("BINLOGMCP_SMOKE_LOG");
        void Progress(string line)
        {
            output.WriteLine(line);
            if (progressPath is not null)
                File.AppendAllText(progressPath, line + Environment.NewLine);
        }

        foreach (var toolName in SingleBinlogTools)
        {
            var method = typeof(BinlogTools).GetMethod(toolName, BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(method);

            var arguments = BuildArguments(method, binlogPath);

            Progress($"{toolName,-28} starting");
            var stopwatch = Stopwatch.StartNew();
            var result = (string?)method.Invoke(null, arguments);
            stopwatch.Stop();

            Progress($"{toolName,-28} {stopwatch.ElapsedMilliseconds,8:N0} ms {result?.Length ?? 0,12:N0} chars ws={Environment.WorkingSet >> 20:N0}MB");

            if (string.IsNullOrWhiteSpace(result))
            {
                failures.Add($"{toolName}: returned no output");
                continue;
            }

            using var document = JsonDocument.Parse(result);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("error", out var error))
            {
                failures.Add($"{toolName}: {error.GetString()}");
            }

            if (stopwatch.Elapsed > TimeSpan.FromSeconds(30))
                slow.Add($"{toolName}: {stopwatch.Elapsed}");

            // A response an order of magnitude past the paging defaults means a limit is missing
            // somewhere, which is the failure mode that made these tools unusable on large builds.
            if (result.Length > 5_000_000)
                oversized.Add($"{toolName}: {result.Length:N0} characters");
        }

        Progress($"peak working set {Process.GetCurrentProcess().PeakWorkingSet64 >> 20:N0} MB");

        Assert.True(failures.Count == 0, "Tools returned errors:\n" + string.Join("\n", failures));
        Assert.True(oversized.Count == 0, "Tools returned oversized responses:\n" + string.Join("\n", oversized));
        Assert.True(slow.Count == 0, "Tools exceeded the 30s budget:\n" + string.Join("\n", slow));
    }

    [Fact]
    public void SearchBinlog_LargeBinlog_IsBoundedAndFast()
    {
        var binlogPath = LargeBinlogPath;
        if (binlogPath is null)
            return;

        BinlogTools.GetBuildSummary(binlogPath);

        var stopwatch = Stopwatch.StartNew();
        var result = BinlogTools.SearchBinlog(binlogPath, "Copying file");
        stopwatch.Stop();

        output.WriteLine($"SearchBinlog took {stopwatch.ElapsedMilliseconds:N0} ms, {result.Length:N0} chars");

        using var document = JsonDocument.Parse(result);
        Assert.False(document.RootElement.TryGetProperty("error", out _));

        // Searching tens of millions of messages must not degrade into a full text materialization.
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), $"SearchBinlog took {stopwatch.Elapsed}");
    }

    /// <summary>Fills a tool's parameters with the binlog path plus its declared defaults.</summary>
    private static object?[] BuildArguments(MethodInfo method, string binlogPath)
    {
        var parameters = method.GetParameters();
        var arguments = new object?[parameters.Length];

        for (var i = 0; i < parameters.Length; i++)
        {
            arguments[i] = i == 0
                ? binlogPath
                : parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null;
        }

        return arguments;
    }
}

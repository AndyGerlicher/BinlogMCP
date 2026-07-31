using BinlogMcp.Indexing;
using System.Diagnostics;

namespace BinlogMcp;

/// <summary>
/// Diagnostic command line entry points, used to build and inspect a sidecar index without going
/// through the MCP protocol.
/// </summary>
internal static class IndexCommand
{
    /// <summary>Handles <c>index</c> and <c>index-stats</c>, returning null when the args are not ours.</summary>
    public static int? TryRun(string[] args)
    {
        if (args.Length < 2)
            return null;

        return args[0] switch
        {
            "index" => BuildIndex(args[1], force: args.Contains("--force")),
            "index-stats" => PrintStats(args[1]),
            "index-search" => SearchIndex(args[1], args.Length > 2 ? args[2] : string.Empty),
            "call" => CallTool(args[1], args[2..]),
            _ => null
        };
    }

    /// <summary>
    /// Invokes an MCP tool by method name with positional arguments, for diagnostics and benchmarking.
    /// </summary>
    private static int CallTool(string toolName, string[] toolArgs)
    {
        var method = typeof(Tools.BinlogTools)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .FirstOrDefault(m => string.Equals(m.Name, toolName, StringComparison.OrdinalIgnoreCase));

        if (method is null)
        {
            Console.Error.WriteLine($"Unknown tool: {toolName}");
            Console.Error.WriteLine("Available: " + string.Join(", ", typeof(Tools.BinlogTools)
                .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .Where(m => m.ReturnType == typeof(string))
                .Select(m => m.Name)
                .OrderBy(n => n)));
            return 1;
        }

        var parameters = method.GetParameters();
        var values = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            if (i < toolArgs.Length && toolArgs[i] != "-")
                values[i] = Convert.ChangeType(toolArgs[i], Nullable.GetUnderlyingType(parameters[i].ParameterType) ?? parameters[i].ParameterType);
            else
                values[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null;
        }

        var stopwatch = Stopwatch.StartNew();
        var result = (string?)method.Invoke(null, values);
        stopwatch.Stop();

        Console.Error.WriteLine($"[{toolName} took {stopwatch.ElapsedMilliseconds:N0} ms, {result?.Length ?? 0:N0} chars]");
        Console.WriteLine(result);
        return 0;
    }

    private static int SearchIndex(string binlogPath, string query)
    {
        var stopwatch = Stopwatch.StartNew();
        using var index = BinlogIndexProvider.Open(binlogPath);
        var opened = stopwatch.Elapsed;

        stopwatch.Restart();
        var stringMatches = BinlogSearch.MatchStrings(index, query);
        var pass1 = stopwatch.Elapsed;
        var matchedStrings = stringMatches.Count(m => m);

        stopwatch.Restart();
        var results = BinlogSearch.FindMessages(index, stringMatches, limit: 10, out var total);
        var pass2 = stopwatch.Elapsed;

        Console.WriteLine($"open              {opened}");
        Console.WriteLine($"pass1 strings     {pass1}  ({matchedStrings:N0} of {index.StringCount:N0} strings matched)");
        Console.WriteLine($"pass2 messages    {pass2}  ({total:N0} of {index.MessageCount:N0} messages matched)");
        foreach (var result in results)
            Console.WriteLine($"  [{index.GetProjectName(result.Scope)}] {Truncate(result.Text, 130)}");
        return 0;
    }

    private static int BuildIndex(string binlogPath, bool force)
    {
        if (!File.Exists(binlogPath))
        {
            Console.Error.WriteLine($"Binlog not found: {binlogPath}");
            return 1;
        }

        if (force)
            BinlogIndexProvider.DeleteSidecar(binlogPath);

        var stopwatch = Stopwatch.StartNew();
        var lastPercent = -1;
        var progress = new Progress<IndexBuildProgress>(update =>
        {
            var percent = (int)(update.Ratio * 100);
            if (percent == lastPercent)
                return;
            lastPercent = percent;
            Console.Error.Write($"\rIndexing {percent,3}%  {update.RecordsRead:N0} records  {stopwatch.Elapsed:mm\\:ss}");
        });

        using var index = BinlogIndexProvider.Open(binlogPath, progress);
        Console.Error.WriteLine();

        var sidecar = BinlogIndexProvider.GetSidecarPath(binlogPath);
        var process = Process.GetCurrentProcess();
        Console.WriteLine($"elapsed          {stopwatch.Elapsed}");
        Console.WriteLine($"peak working set {process.PeakWorkingSet64 >> 20:N0} MB");
        Console.WriteLine($"sidecar          {sidecar} ({new FileInfo(sidecar).Length >> 20:N0} MB)");
        PrintIndex(index);
        return 0;
    }

    private static int PrintStats(string binlogPath)
    {
        var stopwatch = Stopwatch.StartNew();
        using var index = BinlogIndexProvider.Open(binlogPath);
        Console.WriteLine($"open elapsed     {stopwatch.Elapsed}");
        PrintIndex(index);
        return 0;
    }

    private static void PrintIndex(BinlogIndex index)
    {
        Console.WriteLine($"records          {index.RecordCount:N0}");
        Console.WriteLine($"truncated        {index.Truncated}");
        Console.WriteLine($"succeeded        {index.BuildSucceeded}");
        Console.WriteLine($"duration         {TimeSpan.FromTicks(Math.Max(0, index.BuildEndTicks - index.BuildStartTicks))}");
        Console.WriteLine($"strings          {index.StringCount:N0}  blob {index.StringBlob.Count >> 20:N0} MB");
        Console.WriteLine($"projects         {index.Projects.Count:N0}");
        Console.WriteLine($"evaluations      {index.Evaluations.Count:N0}");
        Console.WriteLine($"targets          {index.Targets.Count:N0}");
        Console.WriteLine($"tasks            {index.Tasks.Count:N0}");
        Console.WriteLine($"messages         {index.MessageCount:N0}  args {index.MessageArgs.Count:N0}");
        Console.WriteLine($"items            {index.Items.Count:N0}  metadata {index.ItemMetadata.Count / 2:N0}");
        Console.WriteLine($"properties       {index.Properties.Count:N0}");
        Console.WriteLine($"imports          {index.Imports.Count:N0}");
        Console.WriteLine($"diagnostics      {index.Diagnostics.Count:N0}");
        Console.WriteLine($"environment      {index.EnvironmentVariables.Count:N0}");

        if (index.MessageCount > 0)
        {
            Console.WriteLine("sample messages:");
            for (long i = 0; i < Math.Min(3, index.MessageCount); i++)
                Console.WriteLine("  " + Truncate(index.FormatMessage(i), 140));
        }

        if (index.Diagnostics.Count > 0)
        {
            Console.WriteLine("sample diagnostics:");
            for (long i = 0; i < Math.Min(3, index.Diagnostics.Count); i++)
            {
                var diagnostic = index.Diagnostics[i];
                Console.WriteLine($"  [{diagnostic.Kind}] {index.GetString(diagnostic.CodeId)} {Truncate(index.GetString(diagnostic.MessageId), 120)}");
            }
        }
    }

    private static string Truncate(string? value, int max)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        value = value.ReplaceLineEndings(" ");
        return value.Length <= max ? value : value[..max] + "...";
    }
}

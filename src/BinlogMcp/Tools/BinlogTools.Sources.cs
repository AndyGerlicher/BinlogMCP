using ModelContextProtocol.Server;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Compression;
using System.Text.Json;

namespace BinlogMcp.Tools;

public static partial class BinlogTools
{
    // Cache of embedded source files keyed by (normalizedPath, lastWriteUtcTicks).
    private static readonly ConcurrentDictionary<(string Path, long Ticks), List<EmbeddedSourceEntry>> _sourceArchiveCache = new();

    [McpServerTool, Description("Lists all embedded source files in the binlog's source archive. Binlogs can contain the actual project files (.csproj, .props, .targets, Directory.Build.props, etc.) that were used during the build. Use this to discover what files are available for inspection.")]
    public static string ListEmbeddedSourceFiles(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Optional filter pattern to match against file paths (case-insensitive substring match)")] string? filter = null)
    {
        var validationError = ValidateFileExists(binlogPath);
        if (validationError != null) return validationError;

        try
        {
            var entries = LoadSourceArchive(binlogPath);

            if (entries.Count == 0)
            {
                return JsonSerializer.Serialize(new
                {
                    message = "No embedded source files found in this binlog. The build may not have been recorded with embedded source files.",
                    fileCount = 0,
                    files = Array.Empty<object>()
                }, JsonOptions);
            }

            var files = entries
                .Where(f => string.IsNullOrEmpty(filter) || f.FullPath.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
                .Select(f => new
                {
                    path = f.FullPath,
                    sizeChars = f.Content.Length,
                    extension = Path.GetExtension(f.FullPath).ToLowerInvariant()
                })
                .ToList();

            var extensionSummary = files
                .GroupBy(f => f.extension)
                .OrderByDescending(g => g.Count())
                .Select(g => new { extension = g.Key, count = g.Count() })
                .ToList();

            return JsonSerializer.Serialize(new
            {
                fileCount = files.Count,
                totalFiles = entries.Count,
                filtered = !string.IsNullOrEmpty(filter),
                extensionSummary,
                files
            }, JsonOptions);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = $"Failed to read binlog: {ex.Message}" }, JsonOptions);
        }
    }

    [McpServerTool, Description("Reads the content of a specific embedded source file from the binlog. Use ListEmbeddedSourceFiles first to discover available files. This is essential for root-cause analysis - lets you read the actual .csproj, .props, .targets, Directory.Build.props and other MSBuild files that were used during the build.")]
    public static string GetEmbeddedSourceFile(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Path of the embedded file to read (as returned by ListEmbeddedSourceFiles)")] string filePath)
    {
        var validationError = ValidateFileExists(binlogPath);
        if (validationError != null) return validationError;

        try
        {
            var entries = LoadSourceArchive(binlogPath);

            if (entries.Count == 0)
                return JsonSerializer.Serialize(new { error = "No embedded source files found in this binlog." }, JsonOptions);

            // Exact match
            var match = entries.FirstOrDefault(f => f.FullPath == filePath)
                ?? entries.FirstOrDefault(f => f.FullPath.Equals(filePath, StringComparison.OrdinalIgnoreCase));

            if (match != null)
                return JsonSerializer.Serialize(new { path = match.FullPath, sizeChars = match.Content.Length, content = match.Content }, JsonOptions);

            // File-name only match
            var fileName = Path.GetFileName(filePath);
            var nameMatches = entries
                .Where(f => Path.GetFileName(f.FullPath).Equals(fileName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.FullPath)
                .ToList();

            if (nameMatches.Count == 1)
                return JsonSerializer.Serialize(new
                {
                    path = nameMatches[0].FullPath,
                    sizeChars = nameMatches[0].Content.Length,
                    content = nameMatches[0].Content,
                    note = $"Matched by file name. Full path: {nameMatches[0].FullPath}"
                }, JsonOptions);

            if (nameMatches.Count > 1)
                return JsonSerializer.Serialize(new
                {
                    error = $"File not found: '{filePath}'.  Multiple files match the name '{fileName}'. ",
                    suggestions = nameMatches.Select(f => f.FullPath).Take(10).ToList()
                }, JsonOptions);

            var suggestions = entries
                .Where(f => f.FullPath.Contains(filePath, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.FullPath)
                .Select(f => f.FullPath)
                .Take(10)
                .ToList();

            return JsonSerializer.Serialize(new
            {
                error = $"File not found: '{filePath}'",
                suggestions = suggestions.Count > 0 ? suggestions : null as List<string>,
                hint = suggestions.Count == 0 ? "Use ListEmbeddedSourceFiles to see available files." : null
            }, JsonOptions);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = $"Failed to read binlog: {ex.Message}" }, JsonOptions);
        }
    }

    private static List<EmbeddedSourceEntry> LoadSourceArchive(string binlogPath)
    {
        var normalized = Path.GetFullPath(binlogPath);
        var ticks = new FileInfo(normalized).LastWriteTimeUtc.Ticks;
        var key = (normalized, ticks);

        return _sourceArchiveCache.GetOrAdd(key, k =>
        {
            var entries = new List<EmbeddedSourceEntry>();

            // The archive is captured into the sidecar during indexing, so this is a lookup rather
            // than a second full pass over the binlog.
            using var lease = BinlogCache.Acquire(k.Path);
            if (!lease.Index.HasSourceArchive)
                return entries;

            var zipBytes = lease.Index.GetSourceArchive().ToArray();
            if (zipBytes.Length == 0)
                return entries;

            using var ms = new MemoryStream(zipBytes);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

            foreach (var entry in zip.Entries)
            {
                // Restore canonical path separators (zip stores forward slashes; on Windows the
                // original paths used backslashes with the drive letter prefix stripped).
                var fullPath = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                // Prepend drive separator so paths look like "C:\..." again when the first segment
                // is a single letter (the zip strips the colon: "C\Program Files\..." -> "C:\...")
                if (fullPath.Length >= 2 && fullPath[1] == Path.DirectorySeparatorChar &&
                    char.IsLetter(fullPath[0]))
                {
                    fullPath = fullPath[0] + ":" + fullPath[1..];
                }

                try
                {
                    using var stream = entry.Open();
                    using var sr = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
                    entries.Add(new EmbeddedSourceEntry(fullPath, sr.ReadToEnd()));
                }
                catch
                {
                    // Skip unreadable entries
                }
            }

            return entries;
        });
    }

    private sealed record EmbeddedSourceEntry(string FullPath, string Content);
}
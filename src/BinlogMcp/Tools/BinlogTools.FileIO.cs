using BinlogMcp.Indexing;
using ModelContextProtocol.Server;
using System.ComponentModel;

namespace BinlogMcp.Tools;

/// <summary>
/// File I/O analysis tools - duplicate writes, access patterns, caching opportunities.
/// </summary>
public static partial class BinlogTools
{
    [McpServerTool, Description("Detects files that are written multiple times during a build, which can indicate wasteful I/O or build misconfiguration")]
    public static string GetDuplicateFileWrites(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Minimum number of writes to consider as duplicate (default: 2)")] int minWrites = 2)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            var fileWrites = new Dictionary<string, List<FileWriteInfo>>(StringComparer.OrdinalIgnoreCase);

            // Resolve "DestinationFiles" string id once to avoid per-item GetString calls.
            int destFilesId = -1;
            for (var s = 0; s < index.StringCount; s++)
            {
                var str = index.GetString(s);
                if (string.Equals(str, "DestinationFiles", StringComparison.OrdinalIgnoreCase))
                {
                    destFilesId = s;
                    break;
                }
            }

            // Resolve "Copy" task name id.
            int copyTaskNameId = -1;
            for (var s = 0; s < index.StringCount; s++)
            {
                var str = index.GetString(s);
                if (string.Equals(str, "Copy", StringComparison.OrdinalIgnoreCase))
                {
                    copyTaskNameId = s;
                    break;
                }
            }

            // Scan items for Copy task DestinationFiles inputs.
            if (destFilesId >= 0 && copyTaskNameId >= 0)
            {
                for (long i = 0; i < index.Items.Count; i++)
                {
                    var item = index.Items[i];
                    if (item.Source != ItemSourceKind.TaskInput) continue;
                    if (item.ParameterNameId != destFilesId) continue;

                    var taskIdx = index.ResolveTaskIndex(item.Scope);
                    if (taskIdx < 0) continue;
                    var task = index.Tasks[taskIdx];
                    if (task.NameId != copyTaskNameId) continue;

                    var dest = index.GetString(item.SpecId);
                    var projectName = index.GetProjectName(item.Scope);
                    var timestamp = BinlogIndexQuery.ToDateTime(task.StartTicks);
                    RecordFileWrite(fileWrites, dest, "Copy", projectName, timestamp);
                }
            }

            // Also look for other file-writing tasks by structured items.
            var fileWritingTaskNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "WriteLinesToFile", "Touch", "Move", "Csc", "Vbc", "Fsc" };
            var outputParamNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "File", "OutputAssembly", "DestinationFile" };

            for (long i = 0; i < index.Items.Count; i++)
            {
                var item = index.Items[i];
                if (item.Source != ItemSourceKind.TaskInput && item.Source != ItemSourceKind.TaskOutput) continue;

                var paramName = index.GetString(item.ParameterNameId);
                if (paramName == null || !outputParamNames.Contains(paramName)) continue;

                var taskIdx = index.ResolveTaskIndex(item.Scope);
                if (taskIdx < 0) continue;

                var taskName = index.GetString(index.Tasks[taskIdx].NameId);
                if (taskName == null || !fileWritingTaskNames.Contains(taskName)) continue;

                var dest = index.GetString(item.SpecId);
                var projectName = index.GetProjectName(item.Scope);
                var timestamp = BinlogIndexQuery.ToDateTime(index.Tasks[taskIdx].StartTicks);
                RecordFileWrite(fileWrites, dest, taskName, projectName, timestamp);
            }

            // Message-based fallback via BinlogSearch (only if structured data found nothing useful).
            if (fileWrites.Count == 0)
            {
                var matches = BinlogSearch.MatchStrings(index, "Copying file");
                for (long row = 0; row < index.MessageCount; row++)
                {
                    if (!BinlogSearch.IsMatch(index, matches, row)) continue;
                    var text = index.FormatMessage(row);
                    if (text == null) continue;
                    var toIndex = text.LastIndexOf(" to ", StringComparison.OrdinalIgnoreCase);
                    if (toIndex <= 0) continue;
                    var destPath = text[(toIndex + 4)..].Trim().Trim('"', '.');
                    if (!string.IsNullOrEmpty(destPath))
                        RecordFileWrite(fileWrites, destPath, "Copy", index.GetProjectName(index.MessageScopes[row]),
                            BinlogIndexQuery.ToDateTime(index.MessageTimestamps[row]));
                }
            }

            var duplicates = fileWrites
                .Where(kv => kv.Value.Count >= minWrites)
                .OrderByDescending(kv => kv.Value.Count)
                .Select(kv => new
                {
                    file = kv.Key,
                    fileName = Path.GetFileName(kv.Key),
                    writeCount = kv.Value.Count,
                    writes = kv.Value
                        .OrderBy(w => w.Timestamp)
                        .Select(w => new
                        {
                            task = w.TaskName,
                            project = w.ProjectName,
                            time = w.Timestamp.ToTimeString()
                        })
                        .ToList()
                })
                .ToList();

            var byExtension = duplicates
                .GroupBy(d => Path.GetExtension(d.file)?.ToLowerInvariant() ?? "")
                .Select(g => new
                {
                    extension = string.IsNullOrEmpty(g.Key) ? "(no extension)" : g.Key,
                    count = g.Count(),
                    totalWrites = g.Sum(d => d.writeCount)
                })
                .OrderByDescending(x => x.totalWrites)
                .ToList();

            var totalWrites = duplicates.Sum(d => d.writeCount);
            var uniqueFiles = duplicates.Count;
            var wastedWrites = totalWrites - uniqueFiles;

            return new
            {
                file = binlogPath,
                minWrites,
                summary = new
                {
                    filesWithDuplicateWrites = uniqueFiles,
                    totalWrites,
                    wastedWrites,
                    wastePercentage = totalWrites > 0 ? Math.Round((double)wastedWrites / totalWrites * 100, 1) : 0
                },
                byExtension,
                duplicates = duplicates.Take(50).ToList()
            };
        });
    }

    private static void RecordFileWrite(Dictionary<string, List<FileWriteInfo>> writes, string? filePath, string taskName, string? projectName, DateTime timestamp)
    {
        if (string.IsNullOrEmpty(filePath))
            return;

        filePath = filePath.Replace('/', '\\').Trim();

        if (!writes.TryGetValue(filePath, out var list))
        {
            list = [];
            writes[filePath] = list;
        }

        list.Add(new FileWriteInfo
        {
            TaskName = taskName,
            ProjectName = projectName,
            Timestamp = timestamp
        });
    }

    private class FileWriteInfo
    {
        public required string TaskName { get; set; }
        public string? ProjectName { get; set; }
        public DateTime Timestamp { get; set; }
    }

    [McpServerTool, Description("Analyzes file access patterns during build - identifies frequently read files, shared files across projects, and caching opportunities")]
    public static string GetFileAccessPatterns(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Minimum access count to include (default: 2)")] int minAccess = 2)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            var fileAccesses = new Dictionary<string, FileAccessInfo>(StringComparer.OrdinalIgnoreCase);

            // Resolve parameter name ids we care about once.
            int sourcesId = -1, referencesId = -1, sourceFilesId = -1, fileParamId = -1, compileTypeId = -1, referenceTypeId = -1;
            for (var s = 0; s < index.StringCount; s++)
            {
                var str = index.GetString(s);
                if (str == null) continue;
                if (string.Equals(str, "Sources", StringComparison.OrdinalIgnoreCase)) sourcesId = s;
                else if (string.Equals(str, "References", StringComparison.OrdinalIgnoreCase)) referencesId = s;
                else if (string.Equals(str, "SourceFiles", StringComparison.OrdinalIgnoreCase)) sourceFilesId = s;
                else if (string.Equals(str, "File", StringComparison.OrdinalIgnoreCase)) fileParamId = s;
                else if (string.Equals(str, "Compile", StringComparison.OrdinalIgnoreCase)) compileTypeId = s;
                else if (string.Equals(str, "Reference", StringComparison.OrdinalIgnoreCase)) referenceTypeId = s;
            }

            var compilerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Csc", "Vbc", "Fsc" };
            var copyName = "Copy";
            var readLinesName = "ReadLinesFromFile";

            for (long i = 0; i < index.Items.Count; i++)
            {
                var item = index.Items[i];

                // Evaluation Compile items
                if (item.Source == ItemSourceKind.Evaluation && item.ItemTypeId == compileTypeId)
                {
                    var spec = index.GetString(item.SpecId);
                    var projectName = index.GetProjectName(item.Scope);
                    RecordFileAccess(fileAccesses, spec, "Compile", "MSBuild", projectName);
                    continue;
                }

                // Evaluation Reference items -> HintPath
                if (item.Source == ItemSourceKind.Evaluation && item.ItemTypeId == referenceTypeId)
                {
                    var hintPath = index.GetItemMetadata(i, "HintPath");
                    if (!string.IsNullOrEmpty(hintPath))
                    {
                        var projectName = index.GetProjectName(item.Scope);
                        RecordFileAccess(fileAccesses, hintPath, "Reference", "MSBuild", projectName);
                    }
                    continue;
                }

                if (item.Source != ItemSourceKind.TaskInput) continue;

                var taskIdx = index.ResolveTaskIndex(item.Scope);
                if (taskIdx < 0) continue;
                var taskName = index.GetString(index.Tasks[taskIdx].NameId);
                if (taskName == null) continue;

                var projectNameTask = index.GetProjectName(item.Scope);

                if (compilerNames.Contains(taskName))
                {
                    if (item.ParameterNameId == sourcesId)
                        RecordFileAccess(fileAccesses, index.GetString(item.SpecId), "Compile", taskName, projectNameTask);
                    else if (item.ParameterNameId == referencesId)
                        RecordFileAccess(fileAccesses, index.GetString(item.SpecId), "Reference", taskName, projectNameTask);
                }
                else if (string.Equals(taskName, copyName, StringComparison.OrdinalIgnoreCase) && item.ParameterNameId == sourceFilesId)
                {
                    RecordFileAccess(fileAccesses, index.GetString(item.SpecId), "Copy", taskName, projectNameTask);
                }
                else if (string.Equals(taskName, readLinesName, StringComparison.OrdinalIgnoreCase) && item.ParameterNameId == fileParamId)
                {
                    RecordFileAccess(fileAccesses, index.GetString(item.SpecId), "Read", taskName, projectNameTask);
                }
            }

            var frequentlyAccessed = fileAccesses.Values
                .Where(f => f.AccessCount >= minAccess)
                .OrderByDescending(f => f.AccessCount)
                .ToList();

            var byAccessType = frequentlyAccessed
                .SelectMany(f => f.AccessTypes.Select(at => new { File = f, Type = at }))
                .GroupBy(x => x.Type)
                .Select(g => new
                {
                    accessType = g.Key,
                    fileCount = g.Select(x => x.File.FilePath).Distinct().Count(),
                    totalAccesses = g.Sum(x => x.File.AccessCount)
                })
                .OrderByDescending(x => x.totalAccesses)
                .ToList();

            var sharedFiles = frequentlyAccessed
                .Where(f => f.Projects.Count > 1)
                .OrderByDescending(f => f.Projects.Count)
                .ThenByDescending(f => f.AccessCount)
                .Take(30)
                .Select(f => new
                {
                    file = TruncateValue(f.FilePath, 100),
                    fileName = Path.GetFileName(f.FilePath),
                    accessCount = f.AccessCount,
                    projectCount = f.Projects.Count,
                    projects = f.Projects.Take(10).ToList(),
                    accessTypes = f.AccessTypes.ToList()
                })
                .ToList();

            var cachingOpportunities = frequentlyAccessed
                .Where(f => f.AccessCount >= 3)
                .OrderByDescending(f => f.AccessCount)
                .Take(20)
                .Select(f => new
                {
                    file = TruncateValue(f.FilePath, 100),
                    fileName = Path.GetFileName(f.FilePath),
                    accessCount = f.AccessCount,
                    potentialSavings = f.AccessCount - 1,
                    accessedBy = f.Projects.Take(5).ToList(),
                    recommendation = GetCachingRecommendation(f)
                })
                .ToList();

            var byExtension = frequentlyAccessed
                .GroupBy(f => Path.GetExtension(f.FilePath)?.ToLowerInvariant() ?? "unknown")
                .Select(g => new
                {
                    extension = g.Key,
                    fileCount = g.Count(),
                    totalAccesses = g.Sum(f => f.AccessCount),
                    avgAccessPerFile = Math.Round((double)g.Sum(f => f.AccessCount) / g.Count(), 1)
                })
                .OrderByDescending(x => x.totalAccesses)
                .Take(15)
                .ToList();

            var hotFiles = frequentlyAccessed
                .Take(30)
                .Select(f => new
                {
                    file = TruncateValue(f.FilePath, 100),
                    fileName = Path.GetFileName(f.FilePath),
                    accessCount = f.AccessCount,
                    projectCount = f.Projects.Count,
                    accessTypes = f.AccessTypes.ToList()
                })
                .ToList();

            return new
            {
                file = binlogPath,
                minAccess,
                summary = new
                {
                    totalFilesTracked = fileAccesses.Count,
                    frequentlyAccessedFiles = frequentlyAccessed.Count,
                    sharedAcrossProjects = sharedFiles.Count,
                    cachingOpportunities = cachingOpportunities.Count,
                    totalAccesses = frequentlyAccessed.Sum(f => f.AccessCount)
                },
                byAccessType,
                byExtension,
                hotFiles,
                sharedFiles = sharedFiles.Count > 0 ? sharedFiles : null,
                cachingOpportunities = cachingOpportunities.Count > 0 ? cachingOpportunities : null
            };
        });
    }

    private static void RecordFileAccess(
        Dictionary<string, FileAccessInfo> accesses,
        string? filePath,
        string accessType,
        string taskName,
        string? projectName)
    {
        if (string.IsNullOrEmpty(filePath))
            return;

        filePath = filePath.Replace('/', '\\').Trim();

        if (!accesses.TryGetValue(filePath, out var info))
        {
            info = new FileAccessInfo
            {
                FilePath = filePath,
                AccessCount = 0,
                AccessTypes = [],
                Tasks = [],
                Projects = []
            };
            accesses[filePath] = info;
        }

        info.AccessCount++;
        if (!info.AccessTypes.Contains(accessType))
            info.AccessTypes.Add(accessType);
        if (!info.Tasks.Contains(taskName))
            info.Tasks.Add(taskName);
        if (!string.IsNullOrEmpty(projectName) && !info.Projects.Contains(projectName))
            info.Projects.Add(projectName);
    }

    private static string GetCachingRecommendation(FileAccessInfo info)
    {
        var ext = Path.GetExtension(info.FilePath)?.ToLowerInvariant();

        if (ext is ".dll" or ".exe")
            return "Assembly loaded multiple times - consider assembly reference optimization";
        if (ext is ".cs" or ".vb" or ".fs")
            return "Source file compiled by multiple projects - consider shared project or common library";
        if (ext is ".xml" or ".json" or ".config")
            return "Config file read multiple times - consider build-time caching";
        if (info.Projects.Count > 1)
            return "File shared across projects - consider centralized location or Directory.Build.props";

        return "Frequently accessed file - review build configuration";
    }

    private class FileAccessInfo
    {
        public required string FilePath { get; set; }
        public int AccessCount { get; set; }
        public required List<string> AccessTypes { get; set; }
        public required List<string> Tasks { get; set; }
        public required List<string> Projects { get; set; }
    }
}

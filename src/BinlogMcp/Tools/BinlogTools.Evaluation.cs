using BinlogMcp.Indexing;
using ModelContextProtocol.Server;
using System.ComponentModel;

namespace BinlogMcp.Tools;

/// <summary>
/// Project evaluation tools - shows the "flattened" view of a project after all imports and property evaluations.
/// </summary>
public static partial class BinlogTools
{
    [McpServerTool, Description("Shows the evaluated (flattened) view of a project - final property values, item groups, and import chain after all MSBuild evaluation is complete. This is useful for understanding what a project looks like after Directory.Build.props, SDK imports, and all property/item manipulations.")]
    public static string GetEvaluatedProject(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Output format: json (default), markdown, csv")] string format = "json",
        [Description("Filter to specific project name or file path (optional - if not specified, shows first/main project)")] string? projectFilter = null,
        [Description("Include all properties (default: false shows only important properties)")] bool includeAllProperties = false,
        [Description("Include item metadata details (default: false)")] bool includeItemMetadata = false,
        [Description("Maximum items per item type to return (default: 20)")] int maxItemsPerType = 20)
    {
        var formatError = TryParseFormatWithError(format, out var outputFormat);
        if (formatError != null) return formatError;

        return ExecuteBinlogToolWithFormat(binlogPath, outputFormat, "Evaluated Project", index =>
        {
            var (evalIndex, evalName, evalFile) = FindTargetEvaluation(index, projectFilter);

            if (evalIndex < 0)
            {
                var available = new List<string>();
                for (long i = 0; i < index.Evaluations.Count; i++)
                    available.Add(Path.GetFileNameWithoutExtension(index.GetString(index.Evaluations[i].ProjectFileId) ?? "") ?? "");
                return (object)new
                {
                    error = projectFilter != null
                        ? $"Project matching '{projectFilter}' not found"
                        : "No projects found in binlog",
                    availableProjects = available.Distinct().Where(n => n.Length > 0).Take(20).ToList()
                };
            }

            var eval = index.Evaluations[evalIndex];

            var finalProperties = BuildFinalPropertyValues(index, eval);
            var itemGroups = BuildEvalItemGroups(index, eval, includeItemMetadata, maxItemsPerType);
            var projectImports = CollectEvalImports(index, evalIndex);
            var propertyConflicts = DetectEvalPropertyConflicts(index, eval);

            var propDict = finalProperties.ToDictionary(p => p.name, p => p.value, StringComparer.OrdinalIgnoreCase);
            var metadata = BuildEvalProjectMetadata(propDict, evalName, evalFile);

            var outputProperties = includeAllProperties
                ? finalProperties.OrderBy(p => p.name).ToList()
                : GetImportantEvalProperties(finalProperties);

            var categorizedProperties = CategorizeEvalProperties(outputProperties);

            return (object)new
            {
                file = binlogPath,
                project = new { name = evalName, projectFile = evalFile, metadata },
                summary = new
                {
                    totalProperties = finalProperties.Count,
                    shownProperties = outputProperties.Count,
                    totalItemTypes = itemGroups.Count,
                    totalItems = itemGroups.Sum(g => g.TotalCount),
                    totalImports = projectImports.Count,
                    propertyConflicts = propertyConflicts.Count
                },
                properties = categorizedProperties,
                itemGroups = itemGroups.Select(g => new
                {
                    itemType = g.ItemType,
                    totalCount = g.TotalCount,
                    shownCount = g.ShownCount,
                    items = g.Items
                }).ToList(),
                imports = projectImports.Select(imp => new
                {
                    file = Path.GetFileName(imp.file),
                    fullPath = TruncateValue(imp.file, 120),
                    type = imp.type,
                    order = imp.order
                }).ToList(),
                conflicts = propertyConflicts.Count > 0 ? propertyConflicts : null
            };
        });
    }

    private static (int Index, string Name, string? File) FindTargetEvaluation(BinlogIndex index, string? filter)
    {
        if (index.Evaluations.Count == 0)
            return (-1, "", null);

        if (!string.IsNullOrEmpty(filter))
        {
            for (long i = 0; i < index.Evaluations.Count; i++)
            {
                var eval = index.Evaluations[i];
                var file = index.GetString(eval.ProjectFileId);
                var name = string.IsNullOrEmpty(file) ? "" : Path.GetFileNameWithoutExtension(file);
                if ((name?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true) ||
                    (file?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true))
                    return ((int)i, name ?? "", file);
            }
            return (-1, "", null);
        }

        var first = index.Evaluations[0];
        var firstFile = index.GetString(first.ProjectFileId);
        return (0, string.IsNullOrEmpty(firstFile) ? "" : Path.GetFileNameWithoutExtension(firstFile) ?? "", firstFile);
    }

    private static List<(string name, string? value, string? source)> BuildFinalPropertyValues(BinlogIndex index, EvaluationRecord eval)
    {
        // Take final value = highest Sequence per name within the evaluation range
        var latest = new Dictionary<int, (int ValueId, int Scope, int Sequence)>();
        var end = eval.PropertyStart + eval.PropertyCount;
        for (var i = eval.PropertyStart; i < end; i++)
        {
            var p = index.Properties[i];
            if (!latest.TryGetValue(p.NameId, out var ex) || p.Sequence > ex.Sequence)
                latest[p.NameId] = (p.ValueId, p.Scope, p.Sequence);
        }

        return latest.Select<KeyValuePair<int, (int ValueId, int Scope, int Sequence)>, (string name, string? value, string? source)>(kv =>
        {
            var name = index.GetString(kv.Key) ?? "";
            var value = index.GetString(kv.Value.ValueId);
            var targetName = index.GetTargetName(kv.Value.Scope);
            string? context = targetName != null ? $"Target: {targetName}" : "Project evaluation";
            return (name, value, context);
        }).ToList();
    }

    private static List<EvalItemGroupInfo> BuildEvalItemGroups(BinlogIndex index, EvaluationRecord eval, bool includeMetadata, int maxItemsPerType)
    {
        var byType = new Dictionary<int, List<long>>();
        var end = eval.ItemStart + eval.ItemCount;
        for (var i = eval.ItemStart; i < end; i++)
        {
            var item = index.Items[i];
            if (!byType.TryGetValue(item.ItemTypeId, out var list))
            {
                list = [];
                byType[item.ItemTypeId] = list;
            }
            list.Add(i);
        }

        return byType.Select(kv =>
        {
            var typeName = index.GetString(kv.Key) ?? "";
            var allSpecs = kv.Value
                .Select(row => index.GetString(index.Items[row].SpecId))
                .Where(s => s != null)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            object items;
            if (includeMetadata)
            {
                items = kv.Value
                    .DistinctBy(row => index.GetString(index.Items[row].SpecId), StringComparer.OrdinalIgnoreCase)
                    .Take(maxItemsPerType)
                    .Select(row =>
                    {
                        var meta = CollectItemMetadataDict(index, row);
                        return (object)new { include = index.GetString(index.Items[row].SpecId), metadata = meta };
                    })
                    .ToList();
            }
            else
            {
                items = allSpecs.Take(maxItemsPerType).ToList();
            }

            return new EvalItemGroupInfo
            {
                ItemType = typeName,
                TotalCount = allSpecs.Count,
                ShownCount = Math.Min(allSpecs.Count, maxItemsPerType),
                Items = items
            };
        })
        .OrderByDescending(g => g.TotalCount)
        .ToList();
    }

    private static List<(string file, string type, int order)> CollectEvalImports(BinlogIndex index, int evalIndex)
    {
        var result = new List<(string file, string type, int order)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var order = 0;
        var evalScopeValue = ScopeHandle.Create(ScopeKind.Evaluation, evalIndex).Value;

        for (long i = 0; i < index.Imports.Count; i++)
        {
            var imp = index.Imports[i];
            if (imp.Scope != evalScopeValue) continue;

            var importedFile = index.GetString(imp.ImportedFileId);
            if (string.IsNullOrEmpty(importedFile) || !seen.Add(importedFile)) continue;

            result.Add((importedFile, importedFile.DetermineImportType(), ++order));
        }

        return result;
    }

    private static List<object> DetectEvalPropertyConflicts(BinlogIndex index, EvaluationRecord eval)
    {
        var valuesByName = new Dictionary<int, List<string?>>();
        var end = eval.PropertyStart + eval.PropertyCount;
        for (var i = eval.PropertyStart; i < end; i++)
        {
            var p = index.Properties[i];
            if (!valuesByName.TryGetValue(p.NameId, out var vals))
            {
                vals = [];
                valuesByName[p.NameId] = vals;
            }
            vals.Add(index.GetString(p.ValueId));
        }

        return valuesByName
            .Where(kv => kv.Value.Distinct().Count() > 1)
            .Select(kv =>
            {
                var distinct = kv.Value.Distinct().ToList();
                return (object)new
                {
                    property = index.GetString(kv.Key) ?? "",
                    valueCount = distinct.Count,
                    finalValue = kv.Value.Last(),
                    values = distinct.Select(v => TruncateValue(v, 80)).ToList()
                };
            })
            .OrderByDescending(c => ((dynamic)c).valueCount)
            .Take(20)
            .ToList();
    }

    private static object BuildEvalProjectMetadata(Dictionary<string, string?> propDict, string projectName, string? projectFile)
    {
        return new
        {
            name = projectName,
            file = projectFile != null ? Path.GetFileName(projectFile) : null,
            sdk = propDict.GetValueOrDefault("UsingMicrosoftNETSdk") == "true" ? "Microsoft.NET.Sdk" :
                  propDict.GetValueOrDefault("MSBuildProjectExtension"),
            targetFramework = propDict.GetValueOrDefault("TargetFramework") ?? propDict.GetValueOrDefault("TargetFrameworks"),
            configuration = propDict.GetValueOrDefault("Configuration"),
            platform = propDict.GetValueOrDefault("Platform"),
            outputType = propDict.GetValueOrDefault("OutputType"),
            assemblyName = propDict.GetValueOrDefault("AssemblyName"),
            rootNamespace = propDict.GetValueOrDefault("RootNamespace"),
            langVersion = propDict.GetValueOrDefault("LangVersion"),
            nullable = propDict.GetValueOrDefault("Nullable"),
            implicitUsings = propDict.GetValueOrDefault("ImplicitUsings")
        };
    }

    private class EvalItemGroupInfo
    {
        public required string ItemType { get; set; }
        public int TotalCount { get; set; }
        public int ShownCount { get; set; }
        public required object Items { get; set; }
    }

    private static List<(string name, string? value, string? source)> GetImportantEvalProperties(
        List<(string name, string? value, string? source)> properties)
    {
        var importantNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AssemblyName", "RootNamespace", "ProjectGuid",
            "TargetFramework", "TargetFrameworks", "RuntimeIdentifier", "RuntimeIdentifiers",
            "UsingMicrosoftNETSdk", "MSBuildProjectExtension",
            "Configuration", "Platform", "OutputType",
            "OutputPath", "IntermediateOutputPath", "BaseOutputPath", "BaseIntermediateOutputPath",
            "Version", "AssemblyVersion", "FileVersion", "PackageVersion", "InformationalVersion",
            "LangVersion", "Nullable", "ImplicitUsings", "EnableDefaultItems",
            "TreatWarningsAsErrors", "WarningLevel", "NoWarn",
            "PackageId", "IsPackable", "GeneratePackageOnBuild",
            "PublishDir", "SelfContained", "PublishSingleFile", "PublishTrimmed",
            "EnableDefaultCompileItems", "EnableDefaultNoneItems",
            "MSBuildProjectDirectory", "MSBuildProjectFile", "MSBuildThisFileDirectory"
        };

        return properties
            .Where(p => importantNames.Contains(p.name))
            .OrderBy(p => p.name)
            .ToList();
    }

    private static object CategorizeEvalProperties(List<(string name, string? value, string? source)> properties)
    {
        var categories = new Dictionary<string, List<object>>
        {
            ["identity"] = [], ["framework"] = [], ["build"] = [], ["versioning"] = [],
            ["csharp"] = [], ["nuget"] = [], ["paths"] = [], ["other"] = []
        };

        var categoryMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AssemblyName"] = "identity", ["RootNamespace"] = "identity", ["ProjectGuid"] = "identity",
            ["TargetFramework"] = "framework", ["TargetFrameworks"] = "framework",
            ["RuntimeIdentifier"] = "framework", ["RuntimeIdentifiers"] = "framework",
            ["UsingMicrosoftNETSdk"] = "framework",
            ["Configuration"] = "build", ["Platform"] = "build", ["OutputType"] = "build",
            ["OutputPath"] = "build", ["IntermediateOutputPath"] = "build",
            ["BaseOutputPath"] = "build", ["BaseIntermediateOutputPath"] = "build",
            ["Version"] = "versioning", ["AssemblyVersion"] = "versioning",
            ["FileVersion"] = "versioning", ["PackageVersion"] = "versioning",
            ["InformationalVersion"] = "versioning",
            ["LangVersion"] = "csharp", ["Nullable"] = "csharp", ["ImplicitUsings"] = "csharp",
            ["TreatWarningsAsErrors"] = "csharp", ["WarningLevel"] = "csharp", ["NoWarn"] = "csharp",
            ["PackageId"] = "nuget", ["IsPackable"] = "nuget", ["GeneratePackageOnBuild"] = "nuget",
            ["MSBuildProjectDirectory"] = "paths", ["MSBuildProjectFile"] = "paths",
            ["MSBuildThisFileDirectory"] = "paths", ["PublishDir"] = "paths"
        };

        foreach (var prop in properties)
        {
            var category = categoryMap.GetValueOrDefault(prop.name, "other");
            categories[category].Add(new
            {
                name = prop.name,
                value = TruncateValue(prop.value, 150),
                source = prop.source
            });
        }

        return categories
            .Where(kvp => kvp.Value.Count > 0)
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
    }
}
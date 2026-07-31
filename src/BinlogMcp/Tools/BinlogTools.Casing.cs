using BinlogMcp.Indexing;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace BinlogMcp.Tools;

/// <summary>
/// Casing analysis tools - detect and fix path casing mismatches using binlog data.
/// </summary>
public static partial class BinlogTools
{
    [McpServerTool, Description("Scans a binlog for path casing mismatches - finds paths in properties, items, and imports where the casing differs from the actual filesystem. Returns mismatches with their definition site (source file, property/item name, context) so an agent can trace root causes and apply fixes.")]
    public static string GetCasingMismatches(
        [Description("Path to the binlog file")] string binlogPath,
        [Description("Root directory of the repository for resolving paths (optional - inferred from binlog if not specified)")] string? repoRoot = null,
        [Description("Filter to specific project name (optional)")] string? projectFilter = null,
        [Description("Maximum number of mismatches to return (default: 100)")] int limit = 100,
        [Description("Include paths outside the repo root (SDK, NuGet, etc.) - default: false")] bool includeExternal = false)
    {
        return ExecuteBinlogTool(binlogPath, index =>
        {
            var effectiveRoot = repoRoot;
            if (string.IsNullOrEmpty(effectiveRoot))
                effectiveRoot = InferRepoRootFromIndex(index);
            if (!string.IsNullOrEmpty(effectiveRoot))
                effectiveRoot = Path.GetFullPath(effectiveRoot);

            var mismatches = new List<object>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Check properties with path-like values
            for (long i = 0; i < index.Properties.Count; i++)
            {
                if (mismatches.Count >= limit) break;
                var p = index.Properties[i];
                var value = index.GetString(p.ValueId);
                if (string.IsNullOrEmpty(value) || !LooksLikePath(value) || ContainsMSBuildExpression(value)) continue;

                var projectName = index.GetProjectName(p.Scope);
                if (projectName.FailsFilter(projectFilter)) continue;

                var mismatch = CheckPathCasing(value, effectiveRoot, includeExternal, seen);
                if (mismatch == null) continue;

                var propName = index.GetString(p.NameId);
                var sourceFile = index.GetString(p.LocationId);
                var targetName = index.GetTargetName(p.Scope);
                var context = targetName != null ? $"Target: {targetName}" : "Project evaluation";

                mismatches.Add(new
                {
                    observedPath = value,
                    canonicalPath = mismatch.Value.canonicalPath,
                    mismatchSegments = mismatch.Value.mismatchSegments,
                    originKind = "Property",
                    propertyOrItemName = propName,
                    sourceFile,
                    sourceContext = context,
                    projectFile = index.GetProjectFile(p.Scope),
                    project = projectName,
                    isRepoLocal = IsUnderRoot(value, effectiveRoot),
                });
            }

            // 2. Check item specs (Evaluation and AddItem sources)
            for (long i = 0; i < index.Items.Count; i++)
            {
                if (mismatches.Count >= limit) break;
                var item = index.Items[i];
                if (item.Source != ItemSourceKind.Evaluation && item.Source != ItemSourceKind.AddItem) continue;

                var spec = index.GetString(item.SpecId);
                if (string.IsNullOrEmpty(spec) || !LooksLikePath(spec) || ContainsMSBuildExpression(spec)) continue;

                var projectName = index.GetProjectName(item.Scope);
                if (projectName.FailsFilter(projectFilter)) continue;

                var mismatch = CheckPathCasing(spec, effectiveRoot, includeExternal, seen);
                if (mismatch == null) continue;

                var itemType = index.GetString(item.ItemTypeId);
                var targetName = index.GetTargetName(item.Scope);
                var context = targetName != null ? $"Target: {targetName}, Item: {itemType}" : $"Evaluation, Item: {itemType}";

                mismatches.Add(new
                {
                    observedPath = spec,
                    canonicalPath = mismatch.Value.canonicalPath,
                    mismatchSegments = mismatch.Value.mismatchSegments,
                    originKind = "Item",
                    propertyOrItemName = itemType,
                    sourceFile = index.GetProjectFile(item.Scope),
                    sourceContext = context,
                    projectFile = index.GetProjectFile(item.Scope),
                    project = projectName,
                    isRepoLocal = IsUnderRoot(spec, effectiveRoot),
                });
            }

            // 3. Check import paths
            for (long i = 0; i < index.Imports.Count; i++)
            {
                if (mismatches.Count >= limit) break;
                var imp = index.Imports[i];

                var importedPath = index.GetString(imp.ImportedFileId);
                if (string.IsNullOrEmpty(importedPath) || ContainsMSBuildExpression(importedPath)) continue;

                var projectName = index.GetProjectName(imp.Scope)
                    ?? Path.GetFileNameWithoutExtension(index.GetProjectFile(imp.Scope) ?? "");
                if (projectName.FailsFilter(projectFilter)) continue;

                var mismatch = CheckPathCasing(importedPath, effectiveRoot, includeExternal, seen);
                if (mismatch == null) continue;

                var importingFile = index.GetString(imp.ImportingFileId);
                mismatches.Add(new
                {
                    observedPath = importedPath,
                    canonicalPath = mismatch.Value.canonicalPath,
                    mismatchSegments = mismatch.Value.mismatchSegments,
                    originKind = "Import",
                    propertyOrItemName = (string?)null,
                    sourceFile = importingFile,
                    sourceContext = $"Import of {Path.GetFileName(importedPath)}",
                    projectFile = importingFile,
                    project = projectName,
                    isRepoLocal = IsUnderRoot(importedPath, effectiveRoot),
                });
            }

            return (object)new
            {
                binlogPath,
                repoRoot = effectiveRoot,
                totalMismatches = mismatches.Count,
                truncated = mismatches.Count >= limit,
                mismatches
            };
        });
    }

    [McpServerTool, Description("Fixes a specific path casing mismatch in an MSBuild source file. Uses XML-aware editing to surgically replace the incorrect casing in the identified property or item element. Always verify the mismatch first with GetCasingMismatches.")]
    public static string FixCasingMismatch(
        [Description("Path to the MSBuild source file (.csproj, .props, .targets, etc.)")] string sourceFile,
        [Description("The old (incorrect) path value to find")] string oldValue,
        [Description("The new (correct) path value to replace with")] string newValue,
        [Description("Repository root - if specified, only files under this directory can be modified (safety guard against editing SDK/NuGet files)")] string? repoRoot = null,
        [Description("Property or item name to scope the fix (optional - if provided, only fixes within that element)")] string? elementName = null,
        [Description("Dry run - report what would change without modifying the file (default: true)")] bool dryRun = true)
    {
        var validationError = ValidateFileExists(sourceFile);
        if (validationError != null) return validationError;

        // Safety guard: reject files outside repo root
        if (!string.IsNullOrEmpty(repoRoot))
        {
            var fullSource = Path.GetFullPath(sourceFile);
            var fullRoot = Path.GetFullPath(repoRoot);
            if (!fullSource.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                return JsonSerializer.Serialize(new
                {
                    error = $"Source file is outside the repo root. File: {fullSource}, RepoRoot: {fullRoot}. " +
                            "This is a safety guard to prevent modifying SDK, NuGet, or other external files."
                }, JsonOptions);
            }
        }

        try
        {
            if (string.Equals(oldValue, newValue, StringComparison.Ordinal))
                return JsonSerializer.Serialize(new { result = "no_change", message = "Old and new values are identical" }, JsonOptions);

            if (!string.Equals(oldValue, newValue, StringComparison.OrdinalIgnoreCase))
                return JsonSerializer.Serialize(new { error = "Old and new values differ by more than casing. This tool only fixes casing differences." }, JsonOptions);

            // Read with encoding detection
            var encoding = DetectEncoding(sourceFile);
            var content = File.ReadAllText(sourceFile, encoding);

            XDocument doc;
            try
            {
                doc = XDocument.Parse(content, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
            }
            catch (Exception ex)
            {
                return JsonSerializer.Serialize(new { error = $"Failed to parse XML: {ex.Message}" }, JsonOptions);
            }

            var replacements = new List<object>();
            var modified = false;

            // Walk all elements looking for matching values
            foreach (var element in doc.Descendants())
            {
                // If elementName is specified, only look at matching elements
                if (!string.IsNullOrEmpty(elementName) &&
                    !element.Name.LocalName.Equals(elementName, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Check element text content
                if (element.Value != null && !element.HasElements)
                {
                    var text = element.Value;
                    if (ContainsPathCaseMismatch(text, oldValue, out var fixedText, newValue))
                    {
                        replacements.Add(new
                        {
                            element = element.Name.LocalName,
                            attribute = (string?)null,
                            oldText = text,
                            newText = fixedText,
                            line = ((IXmlLineInfo)element).HasLineInfo() ? ((IXmlLineInfo)element).LineNumber : (int?)null
                        });

                        if (!dryRun)
                        {
                            element.Value = fixedText;
                            modified = true;
                        }
                    }
                }

                // Check attributes
                foreach (var attr in element.Attributes())
                {
                    if (ContainsPathCaseMismatch(attr.Value, oldValue, out var fixedAttr, newValue))
                    {
                        replacements.Add(new
                        {
                            element = element.Name.LocalName,
                            attribute = attr.Name.LocalName,
                            oldText = attr.Value,
                            newText = fixedAttr,
                            line = ((IXmlLineInfo)element).HasLineInfo() ? ((IXmlLineInfo)element).LineNumber : (int?)null
                        });

                        if (!dryRun)
                        {
                            attr.Value = fixedAttr;
                            modified = true;
                        }
                    }
                }
            }

            if (modified)
            {
                // Write back preserving encoding
                using var writer = new StreamWriter(sourceFile, false, encoding);
                doc.Save(writer, SaveOptions.DisableFormatting);
            }

            return JsonSerializer.Serialize(new
            {
                result = replacements.Count == 0 ? "not_found" : (dryRun ? "dry_run" : "fixed"),
                sourceFile,
                dryRun,
                replacementCount = replacements.Count,
                replacements,
                message = replacements.Count == 0
                    ? $"No occurrences of '{oldValue}' found in {sourceFile}"
                    : dryRun
                        ? $"Would fix {replacements.Count} occurrence(s). Set dryRun=false to apply."
                        : $"Fixed {replacements.Count} occurrence(s) in {sourceFile}"
            }, JsonOptions);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = $"Failed to fix casing: {ex.Message}" }, JsonOptions);
        }
    }

    #region Casing Analysis Helpers

    /// <summary>
    /// Checks whether a path has casing that differs from disk. Returns null if no mismatch.
    /// </summary>
    private static (string canonicalPath, List<object> mismatchSegments)? CheckPathCasing(
        string observedPath, string? repoRoot, bool includeExternal, HashSet<string> seen)
    {
        // Normalize to absolute path
        string absolutePath;
        try
        {
            absolutePath = Path.GetFullPath(observedPath);
        }
        catch
        {
            return null; // Invalid path
        }

        // Dedup
        if (!seen.Add(absolutePath)) return null;

        // Filter to repo-local if requested
        if (!includeExternal && !IsUnderRoot(absolutePath, repoRoot))
            return null;

        // The path must exist on disk to verify casing
        if (!File.Exists(absolutePath) && !Directory.Exists(absolutePath))
            return null;

        // Resolve canonical casing from disk segment by segment
        var canonical = ResolveCanonicalPath(absolutePath);
        if (canonical == null) return null;

        // Compare segment by segment
        var observedSegments = absolutePath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var canonicalSegments = canonical.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);

        if (observedSegments.Length != canonicalSegments.Length) return null;

        var mismatches = new List<object>();
        for (int i = 0; i < observedSegments.Length; i++)
        {
            if (!string.Equals(observedSegments[i], canonicalSegments[i], StringComparison.Ordinal) &&
                string.Equals(observedSegments[i], canonicalSegments[i], StringComparison.OrdinalIgnoreCase))
            {
                mismatches.Add(new
                {
                    index = i,
                    observed = observedSegments[i],
                    canonical = canonicalSegments[i]
                });
            }
        }

        if (mismatches.Count == 0) return null;

        return (canonical, mismatches);
    }

    /// <summary>
    /// Resolves the canonical (on-disk) casing for a path by walking the filesystem directory by directory.
    /// </summary>
    internal static string? ResolveCanonicalPath(string path)
    {
        try
        {
            // Normalize
            path = Path.GetFullPath(path);

            // Get the root (e.g., "C:\")
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return null;

            // Start from the root and resolve each segment
            var segments = path[root.Length..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            var currentPath = root;

            foreach (var segment in segments)
            {
                var dirInfo = new DirectoryInfo(currentPath);
                if (!dirInfo.Exists) return null;

                // Look for matching entry (case-insensitive) and get its actual name
                FileSystemInfo? match = null;

                try
                {
                    // Check directories first
                    foreach (var dir in dirInfo.GetDirectories())
                    {
                        if (string.Equals(dir.Name, segment, StringComparison.OrdinalIgnoreCase))
                        {
                            match = dir;
                            break;
                        }
                    }

                    // Then check files
                    if (match == null)
                    {
                        foreach (var file in dirInfo.GetFiles())
                        {
                            if (string.Equals(file.Name, segment, StringComparison.OrdinalIgnoreCase))
                            {
                                match = file;
                                break;
                            }
                        }
                    }
                }
                catch
                {
                    return null; // Permission denied, etc.
                }

                if (match == null) return null; // Segment doesn't exist

                currentPath = Path.Combine(currentPath, match.Name);
            }

            return currentPath;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Determines if a string looks like a filesystem path.
    /// </summary>
    private static bool LooksLikePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (value.Length < 3) return false;

        // Must contain path separators
        if (!value.Contains('\\') && !value.Contains('/')) return false;

        // Skip URLs
        if (value.Contains("://")) return false;

        // Skip very long values (unlikely to be a single path)
        if (value.Length > 500) return false;

        // Skip values with newlines (multi-line property values)
        if (value.Contains('\n') || value.Contains('\r')) return false;

        // Skip values with semicolons (item lists)
        if (value.Contains(';')) return false;

        return true;
    }

    /// <summary>
    /// Checks if a value contains unexpanded MSBuild expressions.
    /// </summary>
    private static bool ContainsMSBuildExpression(string value)
    {
        return value.Contains("$(") || value.Contains("@(") || value.Contains("%(");
    }

    /// <summary>
    /// Checks if a path is under a given root directory.
    /// </summary>
    private static bool IsUnderRoot(string path, string? root)
    {
        if (string.IsNullOrEmpty(root)) return true; // If no root, assume yes
        try
        {
            var fullPath = Path.GetFullPath(path);
            var fullRoot = Path.GetFullPath(root);
            return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Infers the repo root from the binlog's project files using the index.
    /// Walks up from the main project file looking for common repo root indicators.
    /// </summary>
    private static string? InferRepoRootFromIndex(BinlogIndex index)
    {
        string? mainProjectFile = null;
        for (long i = 0; i < index.Projects.Count; i++)
        {
            var file = index.GetString(index.Projects[i].ProjectFileId);
            if (!string.IsNullOrEmpty(file)) { mainProjectFile = file; break; }
        }

        if (string.IsNullOrEmpty(mainProjectFile)) return null;

        var dir = Path.GetDirectoryName(mainProjectFile);
        while (!string.IsNullOrEmpty(dir))
        {
            // The binlog may have been produced on another machine, so these paths need not exist here.
            if (Directory.Exists(dir) &&
                (Directory.Exists(Path.Combine(dir, ".git")) ||
                 Directory.GetFiles(dir, "*.sln").Length > 0 ||
                 Directory.GetFiles(dir, "*.slnx").Length > 0 ||
                 File.Exists(Path.Combine(dir, "Directory.Build.props"))))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }

        return Path.GetDirectoryName(mainProjectFile);
    }

    /// <summary>
    /// Checks if text contains a path that should be case-corrected.
    /// Returns the fixed text via out parameter.
    /// </summary>
    private static bool ContainsPathCaseMismatch(string text, string oldValue, out string fixedText, string newValue)
    {
        fixedText = text;

        // Find the oldValue in the text (case-insensitive match, case-sensitive check)
        var idx = text.IndexOf(oldValue, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return false;

        // Verify it's actually a case mismatch (not already correct)
        var found = text.Substring(idx, oldValue.Length);
        if (string.Equals(found, newValue, StringComparison.Ordinal))
            return false; // Already correct

        if (!string.Equals(found, oldValue, StringComparison.OrdinalIgnoreCase))
            return false; // Doesn't match

        fixedText = text[..idx] + newValue + text[(idx + oldValue.Length)..];
        return true;
    }

    /// <summary>
    /// Detects the encoding of a file, preserving BOM.
    /// </summary>
    private static System.Text.Encoding DetectEncoding(string filePath)
    {
        using var reader = new StreamReader(filePath, detectEncodingFromByteOrderMarks: true);
        reader.Read(); // Trigger encoding detection
        return reader.CurrentEncoding;
    }

    #endregion
}

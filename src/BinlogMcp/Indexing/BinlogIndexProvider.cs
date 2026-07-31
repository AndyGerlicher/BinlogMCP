namespace BinlogMcp.Indexing;

/// <summary>
/// Resolves a binlog path to a queryable <see cref="BinlogIndex"/>, building the sidecar on first use
/// and reusing it thereafter.
/// </summary>
public static class BinlogIndexProvider
{
    /// <summary>Environment variable overriding where sidecars are written.</summary>
    public const string SidecarDirectoryVariable = "BINLOG_INDEX_DIR";

    /// <summary>Environment variable that disables sidecar persistence when set to <c>false</c>.</summary>
    public const string SidecarEnabledVariable = "BINLOG_INDEX_PERSIST";

    /// <summary>
    /// Serializes index construction per binlog so concurrent callers do not each pay for, and race
    /// on, the same build.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> BuildLocks =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Opens the index for <paramref name="binlogPath"/>, building it if no valid sidecar exists.
    /// </summary>
    /// <param name="binlogPath">Path of the binlog to index.</param>
    /// <param name="progress">Optional receiver of progress updates during a build.</param>
    /// <param name="cancellationToken">Cancels an in-progress build.</param>
    public static BinlogIndex Open(
        string binlogPath,
        IProgress<IndexBuildProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(binlogPath);
        var identity = SourceIdentity.Compute(fullPath);
        var sidecarPath = GetSidecarPath(fullPath);

        var existing = BinlogIndex.TryOpen(sidecarPath, fullPath, identity);
        if (existing is not null)
            return existing;

        var buildLock = BuildLocks.GetOrAdd(fullPath, static _ => new SemaphoreSlim(1, 1));
        buildLock.Wait(cancellationToken);
        try
        {
            // Another caller may have finished the build while this one waited.
            existing = BinlogIndex.TryOpen(sidecarPath, fullPath, identity);
            if (existing is not null)
                return existing;

            var scratch = Path.Combine(
                Path.GetTempPath(),
                "BinlogMcp",
                "scratch-" + Environment.ProcessId.ToString() + "-" + Environment.CurrentManagedThreadId.ToString());

            BinlogIndexBuilder.Build(fullPath, sidecarPath, scratch, progress, cancellationToken);

            return BinlogIndex.TryOpen(sidecarPath, fullPath, identity)
                   ?? throw new InvalidOperationException($"Index was built but could not be opened: {sidecarPath}");
        }
        finally
        {
            buildLock.Release();
        }
    }

    /// <summary>
    /// Returns the sidecar path for <paramref name="binlogPath"/>, preferring a sidecar next to the
    /// binlog and falling back to a cache directory when that location is not writable.
    /// </summary>
    public static string GetSidecarPath(string binlogPath)
    {
        var fullPath = Path.GetFullPath(binlogPath);

        var configured = Environment.GetEnvironmentVariable(SidecarDirectoryVariable);
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.Combine(configured, MangleName(fullPath));

        var sidecar = fullPath + IndexFormat.SidecarExtension;
        var directory = Path.GetDirectoryName(fullPath);
        if (directory is not null && IsWritable(directory))
            return sidecar;

        var fallback = Path.Combine(Path.GetTempPath(), "BinlogMcp", "index");
        Directory.CreateDirectory(fallback);
        return Path.Combine(fallback, MangleName(fullPath));
    }

    /// <summary>Deletes the sidecar for <paramref name="binlogPath"/> if one exists.</summary>
    public static bool DeleteSidecar(string binlogPath)
    {
        var sidecarPath = GetSidecarPath(binlogPath);
        if (!File.Exists(sidecarPath))
            return false;

        File.Delete(sidecarPath);
        return true;
    }

    private static string MangleName(string fullPath)
    {
        var hash = System.IO.Hashing.XxHash3.HashToUInt64(System.Text.Encoding.UTF8.GetBytes(fullPath.ToLowerInvariant()));
        return Path.GetFileName(fullPath) + "-" + hash.ToString("x16") + IndexFormat.SidecarExtension;
    }

    private static bool IsWritable(string directory)
    {
        if (string.Equals(Environment.GetEnvironmentVariable(SidecarEnabledVariable), "false", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var probe = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

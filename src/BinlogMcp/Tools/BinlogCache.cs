using BinlogMcp.Indexing;
using System.Collections.Concurrent;

namespace BinlogMcp.Tools;

/// <summary>
/// Thread-safe cache of parsed binlog indexes, keyed by file path and invalidated when the underlying
/// binlog changes. Uses LRU eviction when capacity is reached.
/// </summary>
/// <remarks>
/// Entries are memory-mapped sidecar views rather than object trees, so a cached binlog costs a file
/// mapping and a few small arrays instead of tens of gigabytes of managed objects. That makes the
/// cache size limit a matter of handle hygiene rather than a defence against running out of memory.
/// </remarks>
public static class BinlogCache
{
    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new();
    private static readonly Lock EvictionLock = new();

    /// <summary>
    /// Maximum number of binlogs to cache. Default is 10.
    /// Can be configured via BINLOG_CACHE_SIZE environment variable.
    /// </summary>
    public static int MaxCacheSize { get; set; } = GetConfiguredCacheSize();

    /// <summary>
    /// Whether caching is enabled. Default is true.
    /// Can be disabled via BINLOG_CACHE_ENABLED=false environment variable.
    /// </summary>
    public static bool IsEnabled { get; set; } = GetCacheEnabled();

    private static int GetConfiguredCacheSize()
    {
        var envValue = Environment.GetEnvironmentVariable("BINLOG_CACHE_SIZE");
        if (int.TryParse(envValue, out var size) && size > 0)
            return size;
        return 10;
    }

    private static bool GetCacheEnabled()
    {
        var envValue = Environment.GetEnvironmentVariable("BINLOG_CACHE_ENABLED");
        return !string.Equals(envValue, "false", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns the index for <paramref name="binlogPath"/>, building the sidecar on first use.
    /// </summary>
    /// <remarks>
    /// The returned instance is owned by the cache. Callers that must guarantee the mapping outlives a
    /// concurrent eviction should use <see cref="Acquire"/> instead.
    /// </remarks>
    public static BinlogIndex GetOrLoad(
        string binlogPath,
        IProgress<IndexBuildProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedPath = Path.GetFullPath(binlogPath);
        var fileInfo = new FileInfo(normalizedPath);

        if (!fileInfo.Exists)
            throw new FileNotFoundException($"Binlog file not found: {binlogPath}");

        if (!IsEnabled)
            return BinlogIndexProvider.Open(normalizedPath, progress, cancellationToken);

        var cacheKey = normalizedPath.ToLowerInvariant();
        var fileLastModified = fileInfo.LastWriteTimeUtc;

        if (Cache.TryGetValue(cacheKey, out var entry))
        {
            if (entry.LastModified == fileLastModified)
            {
                entry.LastAccessed = DateTime.UtcNow;
                return entry.Index;
            }

            if (Cache.TryRemove(cacheKey, out var stale))
                stale.Index.Release();
        }

        var index = BinlogIndexProvider.Open(normalizedPath, progress, cancellationToken);
        AddToCache(cacheKey, new CacheEntry(index, fileLastModified));
        return index;
    }

    /// <summary>
    /// Returns a leased index whose mapping is guaranteed to stay valid until the lease is disposed.
    /// </summary>
    public static IndexLease Acquire(
        string binlogPath,
        IProgress<IndexBuildProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => new(GetOrLoad(binlogPath, progress, cancellationToken).AddRef());

    private static void AddToCache(string key, CacheEntry entry)
    {
        lock (EvictionLock)
        {
            while (Cache.Count >= MaxCacheSize)
            {
                if (!EvictLeastRecentlyUsed())
                    break;
            }

            if (Cache.TryRemove(key, out var previous))
                previous.Index.Release();

            Cache[key] = entry;
        }
    }

    private static bool EvictLeastRecentlyUsed()
    {
        var lruKey = Cache
            .OrderBy(kvp => kvp.Value.LastAccessed)
            .Select(kvp => kvp.Key)
            .FirstOrDefault();

        if (lruKey is null || !Cache.TryRemove(lruKey, out var evicted))
            return false;

        evicted.Index.Release();
        return true;
    }

    /// <summary>Gets the current number of cached binlogs.</summary>
    public static int Count => Cache.Count;

    /// <summary>Clears all cached binlogs.</summary>
    public static void Clear()
    {
        foreach (var key in Cache.Keys.ToArray())
        {
            if (Cache.TryRemove(key, out var entry))
                entry.Index.Release();
        }
    }

    /// <summary>Removes a specific binlog from the cache.</summary>
    public static bool Remove(string binlogPath)
    {
        var normalizedPath = Path.GetFullPath(binlogPath).ToLowerInvariant();
        if (!Cache.TryRemove(normalizedPath, out var entry))
            return false;

        entry.Index.Release();
        return true;
    }

    /// <summary>Gets cache statistics for monitoring.</summary>
    public static CacheStats GetStats()
    {
        var entries = Cache.ToArray();

        return new CacheStats
        {
            CachedCount = entries.Length,
            MaxSize = MaxCacheSize,
            IsEnabled = IsEnabled,
            EstimatedMemoryMB = entries.Sum(e => EstimateMemoryUsage(e.Value.Index)) / 1024.0 / 1024.0,
            CachedFiles = entries.Select(e => new CachedFileInfo
            {
                Path = e.Key,
                LastModified = e.Value.LastModified,
                LastAccessed = e.Value.LastAccessed
            }).ToList()
        };
    }

    /// <summary>
    /// Estimates the resident cost of a cached index.
    /// </summary>
    /// <remarks>
    /// Only the small, always-touched tables are counted. The bulk sections are paged in on demand by
    /// the OS, so charging their full on-disk size to the process would be misleading.
    /// </remarks>
    private static long EstimateMemoryUsage(BinlogIndex index)
        => (index.Projects.Count * ProjectRecord.Size)
           + (index.Evaluations.Count * EvaluationRecord.Size)
           + (index.Targets.Count * TargetRecord.Size)
           + (index.Tasks.Count * TaskRecord.Size)
           + (index.Diagnostics.Count * DiagnosticRecord.Size)
           + (index.StringOffsets.Count * sizeof(long))
           + 4096;

    private sealed class CacheEntry(BinlogIndex index, DateTime lastModified)
    {
        public BinlogIndex Index { get; } = index;
        public DateTime LastModified { get; } = lastModified;
        public DateTime LastAccessed { get; set; } = DateTime.UtcNow;
    }

    /// <summary>Aggregate statistics describing the cache's contents.</summary>
    public sealed class CacheStats
    {
        /// <summary>Number of binlogs currently cached.</summary>
        public int CachedCount { get; init; }

        /// <summary>Configured maximum number of cached binlogs.</summary>
        public int MaxSize { get; init; }

        /// <summary>Whether caching is enabled.</summary>
        public bool IsEnabled { get; init; }

        /// <summary>Approximate resident size of the cached indexes.</summary>
        public double EstimatedMemoryMB { get; init; }

        /// <summary>Details of each cached binlog.</summary>
        public List<CachedFileInfo> CachedFiles { get; init; } = [];
    }

    /// <summary>Describes one cached binlog.</summary>
    public sealed class CachedFileInfo
    {
        /// <summary>Normalized path of the binlog.</summary>
        public required string Path { get; init; }

        /// <summary>Last write time of the binlog when it was indexed.</summary>
        public DateTime LastModified { get; init; }

        /// <summary>When the entry was last read from the cache.</summary>
        public DateTime LastAccessed { get; init; }
    }
}

/// <summary>
/// Keeps a cached index's memory mapping alive for the duration of a query.
/// </summary>
public readonly struct IndexLease : IDisposable
{
    internal IndexLease(BinlogIndex index) => Index = index;

    /// <summary>The leased index.</summary>
    public BinlogIndex Index { get; }

    /// <summary>Releases the lease.</summary>
    public void Dispose() => Index.Release();
}

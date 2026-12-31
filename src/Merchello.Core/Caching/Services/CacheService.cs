using System.Collections.Concurrent;
using Merchello.Core.Caching.Extensions;
using Merchello.Core.Caching.Models;
using Merchello.Core.Caching.Refreshers;
using Merchello.Core.Caching.Services.Interfaces;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Cache;

namespace Merchello.Core.Caching.Services;

/// <summary>
/// Cache service backed by Umbraco's <see cref="AppCaches"/> with async stampede coalescing,
/// bounded TTL-aware tag tracking, and distributed cache invalidation via <see cref="DistributedCache"/>.
/// </summary>
public class CacheService : ICacheService
{
    private const int DefaultMaxTrackedKeys = 50_000;
    private const string LoadingSuffix = "|loading";
    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(1);
    private static readonly IComparer<DateTime> DescendingDateTimeComparer =
        Comparer<DateTime>.Create(static (a, b) => b.CompareTo(a));

    private readonly AppCaches _appCaches;
    private readonly DistributedCache? _distributedCache;
    private readonly int _maxTrackedKeys;
    private readonly CacheOptions _options;
    private readonly object _tagLock = new();
    private readonly Dictionary<string, HashSet<string>> _tagToKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _keyToTags = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, KeyTagMeta> _keyMeta = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, KeyLockEntry> _keyLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string[]> _loadingKeyTags = new(StringComparer.Ordinal);
    private DateTime _lastPruneUtc = DateTime.UtcNow;
    private long _metaVersion;
    private long _tagRegistrationWrites;

    public CacheService(
        AppCaches appCaches,
        IOptions<CacheOptions> options,
        DistributedCache? distributedCache = null)
        : this(appCaches, options, distributedCache, DefaultMaxTrackedKeys)
    {
    }

    internal CacheService(
        AppCaches appCaches,
        IOptions<CacheOptions> options,
        DistributedCache? distributedCache,
        int maxTrackedKeys)
    {
        _appCaches = appCaches;
        _distributedCache = distributedCache;
        _options = options.Value;
        _maxTrackedKeys = Math.Max(10, maxTrackedKeys);
    }

    internal long TagRegistrationWriteCount => Volatile.Read(ref _tagRegistrationWrites);

    private sealed class KeyTagMeta(DateTime expiryUtc, string[] tags, long version)
    {
        public DateTime ExpiryUtc { get; } = expiryUtc;
        public string[] Tags { get; } = tags;
        public long Version { get; } = version;
    }

    private sealed class KeyLockEntry
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int RefCount;

        /// <summary>The latest load that was started, running or not.</summary>
        public volatile Load? Started;

        /// <summary>The latest load that gave a result. Only for the holder of the semaphore.</summary>
        public Load? Finished;
    }

    /// <summary>One run of a factory. While it runs, this object is in the cache as a marker, see LoadAsync.</summary>
    private sealed class Load(int number)
    {
        public int Number { get; } = number;
        public object? Result { get; set; }
    }

    /// <inheritdoc />
    public async Task<T> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan? ttl = null,
        IEnumerable<string>? tags = null,
        CancellationToken cancellationToken = default)
    {
        var timeout = ttl ?? TimeSpan.FromSeconds(_options.DefaultTtlSeconds);

        // Fast path: cache hit without acquiring per-key semaphore or blocking
        var existing = _appCaches.RuntimeCache.Get(key);
        if (existing is T hit)
        {
            RegisterTags(key, tags, timeout, isCacheMiss: false);
            return hit;
        }

        // Coalesce concurrent misses for the same key asynchronously (no sync-over-async)
        var lockEntry = AcquireKeyLockEntry(key);
        try
        {
            // Under constant invalidations no load is stored. So that the callers do not load one after another then, each
            // takes the result of a load that is new enough for it: the running one if nothing was invalidated since that
            // started, or else the next one. So a caller waits for two loads at most.
            var started = lockEntry.Started;
            var firstUsableLoad = started is null ? 1 : IsStillLoading(key, started) ? started.Number : started.Number + 1;

            await lockEntry.Semaphore.WaitAsync(cancellationToken);
            try
            {
                existing = _appCaches.RuntimeCache.Get(key);
                if (existing is T secondHit)
                {
                    RegisterTags(key, tags, timeout, isCacheMiss: false);
                    return secondHit;
                }

                if (lockEntry.Finished is { Result: T shared } finished && finished.Number >= firstUsableLoad)
                {
                    return shared;
                }

                return await LoadAsync(key, lockEntry, factory, timeout, tags as IReadOnlyCollection<string> ?? tags?.ToList(), cancellationToken);
            }
            finally
            {
                lockEntry.Semaphore.Release();
            }
        }
        finally
        {
            ReleaseKeyLockEntry(key, lockEntry);
        }
    }

    /// <summary>
    /// Runs the factory and stores its result, unless the entry was invalidated in the meantime: the factory may have read
    /// the data before the change that caused the invalidation.
    /// <para>
    /// A marker in the same cache shows this. Umbraco clears by the start of the key, so everything that clears the key also
    /// clears the marker: a key, a prefix, a pattern or a message from another server. Only a clear by tag needs help, see
    /// <see cref="RemoveTrackedTagKeysLocally"/>.
    /// </para>
    /// </summary>
    private async Task<T> LoadAsync<T>(
        string key,
        KeyLockEntry lockEntry,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan timeout,
        IReadOnlyCollection<string>? tags,
        CancellationToken cancellationToken)
    {
        var loadingKey = key + LoadingSuffix;
        var load = new Load((lockEntry.Started?.Number ?? 0) + 1);
        _loadingKeyTags[key] = tags?.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToArray() ?? [];
        _appCaches.RuntimeCache.Insert(loadingKey, () => load);
        lockEntry.Started = load;
        try
        {
            var created = await factory(cancellationToken);
            load.Result = created;
            lockEntry.Finished = load;
            if (created is null || !IsStillLoading(key, load))
            {
                return created;
            }

            _appCaches.RuntimeCache.Insert(key, () => created, timeout, isSliding: false);
            RegisterTags(key, tags, timeout, isCacheMiss: true);

            // Checked again after the insert: a clear before it did not see the entry, and a clear after it removes the entry.
            if (!IsStillLoading(key, load))
            {
                RemoveKeyMappings(key);
                _appCaches.RuntimeCache.Clear(key);
            }

            return created;
        }
        finally
        {
            _loadingKeyTags.TryRemove(key, out _);
            _appCaches.RuntimeCache.Clear(loadingKey);
        }
    }

    /// <summary>True while the load runs and nothing invalidated its key since it started.</summary>
    private bool IsStillLoading(string key, Load load) =>
        ReferenceEquals(_appCaches.RuntimeCache.Get(key + LoadingSuffix), load);

    /// <inheritdoc />
    public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return Task.CompletedTask;
        }

        RemoveKeyMappings(key);
        _appCaches.RuntimeCache.ClearByKey(key);
        TryBroadcastKeyClear(key);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return Task.CompletedTask;
        }

        var normalizedTag = tag.Trim();
        var keysToRemove = RemoveTrackedTagKeysLocally(normalizedTag);

        // Backward-compatible fallback for legacy key schemes that treated tags as prefixes,
        // plus explicit prefix mapping (global AND store-partitioned merchello:s:{storeId}:...).
        MerchelloCacheRefresher.ClearByTagPatterns(_appCaches.RuntimeCache, normalizedTag);

        string[]? broadcastKeys = null;
        if (keysToRemove.Count > 0)
        {
            broadcastKeys = new string[keysToRemove.Count];
            for (var i = 0; i < keysToRemove.Count; i++)
            {
                broadcastKeys[i] = keysToRemove[i];
            }
        }

        TryBroadcastTagClear(normalizedTag, broadcastKeys);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Synchronizes local tag-tracking indexes and evicts remote-only tagged entries when a
    /// distributed <see cref="MerchelloCacheRefresher"/> payload arrives on a subscriber node.
    /// </summary>
    internal void ClearLocalTrackingForDistributedPayloads(MerchelloCachePayload[] payloads)
    {
        foreach (var payload in payloads)
        {
            if (payload.ClearAll)
            {
                lock (_tagLock)
                {
                    _tagToKeys.Clear();
                    _keyToTags.Clear();
                    _keyMeta.Clear();
                }

                continue;
            }

            if (!string.IsNullOrWhiteSpace(payload.Tag))
            {
                _ = RemoveTrackedTagKeysLocally(payload.Tag.Trim());
            }

            if (!string.IsNullOrWhiteSpace(payload.Key))
            {
                RemoveKeyMappings(payload.Key);
            }

            if (payload.Keys is { Length: > 0 })
            {
                lock (_tagLock)
                {
                    foreach (var key in payload.Keys)
                    {
                        if (!string.IsNullOrWhiteSpace(key))
                        {
                            RemoveKeyMappingsLocked(key);
                        }
                    }
                }
            }
        }
    }

    private List<string> RemoveTrackedTagKeysLocally(string normalizedTag)
    {
        // Entries that are being loaded have no tags in the index yet. Must come before the index is read.
        foreach (var (key, loadingTags) in _loadingKeyTags)
        {
            if (ContainsTrimmedIgnoreCase(loadingTags, normalizedTag))
            {
                _appCaches.RuntimeCache.Clear(key + LoadingSuffix);
            }
        }

        List<(string Key, long? Version)> keysToRemove;

        lock (_tagLock)
        {
            PruneExpiredLocked(DateTime.UtcNow, force: false);

            if (!_tagToKeys.TryGetValue(normalizedTag, out var keysForTag) || keysForTag.Count == 0)
            {
                keysToRemove = [];
            }
            else
            {
                keysToRemove = new List<(string Key, long? Version)>(keysForTag.Count);
                foreach (var key in keysForTag)
                {
                    var version = _keyMeta.TryGetValue(key, out var meta) ? meta.Version : (long?)null;
                    keysToRemove.Add((key, version));
                }

                _tagToKeys.Remove(normalizedTag);
            }
        }

        foreach (var (key, _) in keysToRemove)
        {
            _appCaches.RuntimeCache.ClearByKey(key);
        }

        if (keysToRemove.Count > 0)
        {
            lock (_tagLock)
            {
                foreach (var (key, capturedVersion) in keysToRemove)
                {
                    if (!_keyMeta.TryGetValue(key, out var currentMeta) ||
                        (capturedVersion.HasValue && currentMeta.Version == capturedVersion.Value))
                    {
                        RemoveKeyMappingsLocked(key);
                    }
                }
            }
        }

        var result = new List<string>(keysToRemove.Count);
        for (var i = 0; i < keysToRemove.Count; i++)
        {
            result.Add(keysToRemove[i].Key);
        }

        return result;
    }

    private KeyLockEntry AcquireKeyLockEntry(string key)
    {
        while (true)
        {
            var entry = _keyLocks.GetOrAdd(key, static _ => new KeyLockEntry());
            lock (entry)
            {
                if (entry.RefCount >= 0)
                {
                    entry.RefCount++;
                    return entry;
                }
            }
        }
    }

    private void ReleaseKeyLockEntry(string key, KeyLockEntry entry)
    {
        var shouldDispose = false;
        lock (entry)
        {
            entry.RefCount--;
            if (entry.RefCount == 0)
            {
                entry.RefCount = -1;
                _keyLocks.TryRemove(new KeyValuePair<string, KeyLockEntry>(key, entry));
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            entry.Semaphore.Dispose();
        }
    }

    private void TryBroadcastKeyClear(string key)
    {
        if (_distributedCache == null)
        {
            return;
        }

        try
        {
            _distributedCache.ClearMerchelloCacheKey(key);
        }
        catch
        {
            // Distributed broadcast is best-effort; local cache is already cleared.
        }
    }

    private void TryBroadcastTagClear(string tag, string[]? keys)
    {
        if (_distributedCache == null)
        {
            return;
        }

        try
        {
            _distributedCache.ClearMerchelloCacheByTag(tag, keys);
        }
        catch
        {
            // Distributed broadcast is best-effort; local cache is already cleared.
        }
    }

    private void RegisterTags(string key, IEnumerable<string>? tags, TimeSpan timeout, bool isCacheMiss)
    {
        if (string.IsNullOrWhiteSpace(key) || tags == null)
        {
            return;
        }

        var now = DateTime.UtcNow;

        // Lock-free, zero-allocation fast path on cache hits when the key is already tracked with all requested tags.
        if (!isCacheMiss && tags is IReadOnlyCollection<string> && IsAlreadyTracked(key, tags, now))
        {
            return;
        }

        List<string>? normalizedTags = null;
        if (tags is IReadOnlyList<string> tagList)
        {
            for (var i = 0; i < tagList.Count; i++)
            {
                var raw = tagList[i];
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var trimmed = raw.Trim();
                normalizedTags ??= new List<string>(tagList.Count);
                if (!ContainsIgnoreCase(normalizedTags, trimmed))
                {
                    normalizedTags.Add(trimmed);
                }
            }
        }
        else
        {
            foreach (var raw in tags)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var trimmed = raw.Trim();
                normalizedTags ??= [];
                if (!ContainsIgnoreCase(normalizedTags, trimmed))
                {
                    normalizedTags.Add(trimmed);
                }
            }
        }

        if (normalizedTags == null || normalizedTags.Count == 0)
        {
            return;
        }

        if (!isCacheMiss && IsAlreadyTracked(key, normalizedTags, now))
        {
            return;
        }

        var expiryUtc = timeout > TimeSpan.Zero ? now.Add(timeout) : now;
        List<string>? evictedKeys = null;

        lock (_tagLock)
        {
            var isNewKey = !_keyMeta.ContainsKey(key);
            PruneExpiredLocked(now, force: isNewKey && _keyMeta.Count >= _maxTrackedKeys);

            if (isNewKey && _keyMeta.Count >= _maxTrackedKeys)
            {
                var targetRetained = Math.Max(1, _maxTrackedKeys * 9 / 10);
                var evictCount = Math.Max(1, _keyMeta.Count - targetRetained + 1);
                evictedKeys = EvictOldestTrackedKeysLocked(evictCount, key);
            }

            if (!_keyToTags.TryGetValue(key, out var existingTags))
            {
                existingTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _keyToTags[key] = existingTags;
            }

            for (var i = 0; i < normalizedTags.Count; i++)
            {
                var tag = normalizedTags[i];
                existingTags.Add(tag);

                if (!_tagToKeys.TryGetValue(tag, out var keysForTag))
                {
                    keysForTag = new HashSet<string>(StringComparer.Ordinal);
                    _tagToKeys[tag] = keysForTag;
                }

                keysForTag.Add(key);
            }

            var trackedArray = new string[existingTags.Count];
            existingTags.CopyTo(trackedArray);
            _keyMeta[key] = new KeyTagMeta(expiryUtc, trackedArray, ++_metaVersion);
            Interlocked.Increment(ref _tagRegistrationWrites);
        }

        // Keep RuntimeCache strictly synchronized with tag tracking so evicted keys can never become
        // orphaned from tag invalidation or trigger cascading cache-hit re-registration thrash.
        if (evictedKeys is { Count: > 0 })
        {
            for (var i = 0; i < evictedKeys.Count; i++)
            {
                _appCaches.RuntimeCache.ClearByKey(evictedKeys[i]);
            }
        }
    }

    private bool IsAlreadyTracked(string key, IEnumerable<string> tags, DateTime now)
    {
        if (!_keyMeta.TryGetValue(key, out var meta) || now >= meta.ExpiryUtc)
        {
            return false;
        }

        var tracked = meta.Tags;
        if (tags is IReadOnlyList<string> tagList)
        {
            for (var i = 0; i < tagList.Count; i++)
            {
                var raw = tagList[i];
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                if (!ContainsTrimmedIgnoreCase(tracked, raw.AsSpan().Trim()))
                {
                    return false;
                }
            }

            return true;
        }

        foreach (var raw in tags)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (!ContainsTrimmedIgnoreCase(tracked, raw.AsSpan().Trim()))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsTrimmedIgnoreCase(string[] tracked, ReadOnlySpan<char> trimmedTag)
    {
        for (var i = 0; i < tracked.Length; i++)
        {
            if (tracked[i].AsSpan().Equals(trimmedTag, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsIgnoreCase(List<string> items, string value)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i], value, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void RemoveKeyMappings(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        lock (_tagLock)
        {
            RemoveKeyMappingsLocked(key);
        }
    }

    private void RemoveKeyMappingsLocked(string key)
    {
        _keyMeta.TryRemove(key, out _);

        if (!_keyToTags.TryGetValue(key, out var tagsForKey))
        {
            return;
        }

        foreach (var tag in tagsForKey)
        {
            if (!_tagToKeys.TryGetValue(tag, out var keysForTag))
            {
                continue;
            }

            keysForTag.Remove(key);
            if (keysForTag.Count == 0)
            {
                _tagToKeys.Remove(tag);
            }
        }

        _keyToTags.Remove(key);
    }

    private void PruneExpiredLocked(DateTime now, bool force)
    {
        if (!force && now - _lastPruneUtc < PruneInterval)
        {
            return;
        }

        _lastPruneUtc = now;

        List<string>? expired = null;
        foreach (var kvp in _keyMeta)
        {
            if (now >= kvp.Value.ExpiryUtc)
            {
                expired ??= [];
                expired.Add(kvp.Key);
            }
        }

        if (expired == null)
        {
            return;
        }

        for (var i = 0; i < expired.Count; i++)
        {
            RemoveKeyMappingsLocked(expired[i]);
        }
    }

    private List<string> EvictOldestTrackedKeysLocked(int count, string keyToKeep)
    {
        if (count <= 0)
        {
            return [];
        }

        var evicted = new List<string>(Math.Min(count, _keyMeta.Count));

        // Use a bounded max-heap of size `count` to pick the `count` earliest-expiring keys in O(N log K)
        // without allocating a full sorted copy of all 50,000 tracked entries under _tagLock.
        var earliestHeap = new PriorityQueue<string, DateTime>(Math.Min(count, _keyMeta.Count) + 1, DescendingDateTimeComparer);
        foreach (var kvp in _keyMeta)
        {
            if (string.Equals(kvp.Key, keyToKeep, StringComparison.Ordinal))
            {
                continue;
            }

            if (earliestHeap.Count < count)
            {
                earliestHeap.Enqueue(kvp.Key, kvp.Value.ExpiryUtc);
            }
            else if (earliestHeap.TryPeek(out _, out var maxExpiryInHeap) && kvp.Value.ExpiryUtc < maxExpiryInHeap)
            {
                earliestHeap.EnqueueDequeue(kvp.Key, kvp.Value.ExpiryUtc);
            }
        }

        while (earliestHeap.Count > 0)
        {
            var key = earliestHeap.Dequeue();
            RemoveKeyMappingsLocked(key);
            evicted.Add(key);
        }

        return evicted;
    }
}

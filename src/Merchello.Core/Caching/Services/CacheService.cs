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
public class CacheService(
    AppCaches appCaches,
    IOptions<CacheOptions> options,
    DistributedCache? distributedCache = null) : ICacheService
{
    private const int MaxTrackedKeys = 50_000;
    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(1);

    private readonly CacheOptions _options = options.Value;
    private readonly object _tagLock = new();
    private readonly Dictionary<string, HashSet<string>> _tagToKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _keyToTags = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, KeyTagMeta> _keyMeta = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, KeyLockEntry> _keyLocks = new(StringComparer.Ordinal);
    private DateTime _lastPruneUtc = DateTime.UtcNow;
    private long _metaVersion;
    private long _tagRegistrationWrites;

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
        var existing = appCaches.RuntimeCache.Get(key);
        if (existing is T hit)
        {
            RegisterTags(key, tags, timeout, isCacheMiss: false);
            return hit;
        }

        // Coalesce concurrent misses for the same key asynchronously (no sync-over-async)
        var lockEntry = AcquireKeyLockEntry(key);
        try
        {
            await lockEntry.Semaphore.WaitAsync(cancellationToken);
            try
            {
                existing = appCaches.RuntimeCache.Get(key);
                if (existing is T secondHit)
                {
                    RegisterTags(key, tags, timeout, isCacheMiss: false);
                    return secondHit;
                }

                var created = await factory(cancellationToken);
                if (created is not null)
                {
                    appCaches.RuntimeCache.Insert(key, () => created, timeout, isSliding: false);
                    RegisterTags(key, tags, timeout, isCacheMiss: true);
                }

                return created;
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

    /// <inheritdoc />
    public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return Task.CompletedTask;
        }

        appCaches.RuntimeCache.ClearByKey(key);
        RemoveKeyMappings(key);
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
            appCaches.RuntimeCache.ClearByKey(key);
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

        // Backward-compatible fallback for legacy key schemes that treated tags as prefixes,
        // plus explicit prefix mapping (global AND store-partitioned merchello:s:{storeId}:...).
        MerchelloCacheRefresher.ClearByTagPatterns(appCaches.RuntimeCache, normalizedTag);

        string[]? broadcastKeys = null;
        if (keysToRemove.Count > 0)
        {
            broadcastKeys = new string[keysToRemove.Count];
            for (var i = 0; i < keysToRemove.Count; i++)
            {
                broadcastKeys[i] = keysToRemove[i].Key;
            }
        }

        TryBroadcastTagClear(normalizedTag, broadcastKeys);
        return Task.CompletedTask;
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
        if (distributedCache == null)
        {
            return;
        }

        try
        {
            distributedCache.ClearMerchelloCacheKey(key);
        }
        catch
        {
            // Distributed broadcast is best-effort; local cache is already cleared.
        }
    }

    private void TryBroadcastTagClear(string tag, string[]? keys)
    {
        if (distributedCache == null)
        {
            return;
        }

        try
        {
            distributedCache.ClearMerchelloCacheByTag(tag, keys);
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

        lock (_tagLock)
        {
            var isNewKey = !_keyMeta.ContainsKey(key);
            PruneExpiredLocked(now, force: isNewKey && _keyMeta.Count >= MaxTrackedKeys);

            if (isNewKey && _keyMeta.Count >= MaxTrackedKeys)
            {
                EvictOldestTrackedKeysLocked(_keyMeta.Count - (MaxTrackedKeys * 9 / 10));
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

    private void EvictOldestTrackedKeysLocked(int count)
    {
        if (count <= 0)
        {
            return;
        }

        var oldestKeys = _keyMeta
            .OrderBy(kvp => kvp.Value.ExpiryUtc)
            .Take(count)
            .Select(kvp => kvp.Key)
            .ToList();

        for (var i = 0; i < oldestKeys.Count; i++)
        {
            RemoveKeyMappingsLocked(oldestKeys[i]);
        }
    }
}

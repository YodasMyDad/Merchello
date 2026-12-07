using System.Collections.Concurrent;
using System.Text.RegularExpressions;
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
    private readonly Dictionary<string, DateTime> _keyExpiriesUtc = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, KeyLockEntry> _keyLocks = new(StringComparer.Ordinal);
    private DateTime _lastPruneUtc = DateTime.UtcNow;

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
            RegisterTags(key, tags, timeout);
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
                    RegisterTags(key, tags, timeout);
                    return secondHit;
                }

                var created = await factory(cancellationToken);
                if (created is not null)
                {
                    appCaches.RuntimeCache.Insert(key, () => created, timeout, isSliding: false);
                    RegisterTags(key, tags, timeout);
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
        List<string> keysToRemove;

        lock (_tagLock)
        {
            PruneExpiredLocked(DateTime.UtcNow, force: false);

            if (!_tagToKeys.TryGetValue(normalizedTag, out var keysForTag))
            {
                keysToRemove = [];
            }
            else
            {
                keysToRemove = keysForTag.ToList();
                _tagToKeys.Remove(normalizedTag);
            }
        }

        foreach (var key in keysToRemove)
        {
            appCaches.RuntimeCache.ClearByKey(key);
            RemoveKeyMappings(key);
        }

        // Backward-compatible fallback for legacy key schemes that treated tags as prefixes,
        // plus explicit prefix mapping for tags whose key prefix differs from the tag name.
        appCaches.RuntimeCache.ClearByRegex($"^{Regex.Escape(normalizedTag)}");
        var mappedPrefix = MerchelloCacheRefresher.ResolvePrefixForTag(normalizedTag);
        if (mappedPrefix != null)
        {
            appCaches.RuntimeCache.ClearByRegex($"^{Regex.Escape(mappedPrefix)}");
        }

        TryBroadcastTagClear(normalizedTag, keysToRemove.Count > 0 ? keysToRemove.ToArray() : null);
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

    private void RegisterTags(string key, IEnumerable<string>? tags, TimeSpan timeout)
    {
        if (string.IsNullOrWhiteSpace(key) || tags == null)
        {
            return;
        }

        var normalizedTags = tags
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalizedTags.Count == 0)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var expiryUtc = timeout > TimeSpan.Zero ? now.Add(timeout) : now;

        lock (_tagLock)
        {
            PruneExpiredLocked(now, force: _keyExpiriesUtc.Count >= MaxTrackedKeys);

            if (_keyExpiriesUtc.Count >= MaxTrackedKeys && !_keyExpiriesUtc.ContainsKey(key))
            {
                EvictOldestTrackedKeysLocked(_keyExpiriesUtc.Count - (MaxTrackedKeys * 9 / 10));
            }

            _keyExpiriesUtc[key] = expiryUtc;

            if (!_keyToTags.TryGetValue(key, out var existingTags))
            {
                existingTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _keyToTags[key] = existingTags;
            }

            foreach (var tag in normalizedTags)
            {
                existingTags.Add(tag);

                if (!_tagToKeys.TryGetValue(tag, out var keysForTag))
                {
                    keysForTag = new HashSet<string>(StringComparer.Ordinal);
                    _tagToKeys[tag] = keysForTag;
                }

                keysForTag.Add(key);
            }
        }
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
        _keyExpiriesUtc.Remove(key);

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
        foreach (var kvp in _keyExpiriesUtc)
        {
            if (now >= kvp.Value)
            {
                expired ??= [];
                expired.Add(kvp.Key);
            }
        }

        if (expired == null)
        {
            return;
        }

        foreach (var key in expired)
        {
            RemoveKeyMappingsLocked(key);
        }
    }

    private void EvictOldestTrackedKeysLocked(int count)
    {
        if (count <= 0)
        {
            return;
        }

        var oldestKeys = _keyExpiriesUtc
            .OrderBy(kvp => kvp.Value)
            .Take(count)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in oldestKeys)
        {
            RemoveKeyMappingsLocked(key);
        }
    }
}

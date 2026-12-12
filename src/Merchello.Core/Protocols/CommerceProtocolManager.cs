using Merchello.Core.Caching;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Runtime.CompilerServices;

namespace Merchello.Core.Protocols;

/// <summary>
/// Manages registration and resolution of commerce protocol adapters.
/// Uses ExtensionManager pattern for discovery.
/// </summary>
public class CommerceProtocolManager : ICommerceProtocolManager, IDisposable, IAsyncDisposable
{
    private readonly ExtensionManager? _extensionManager;
    private readonly IServiceScopeFactory? _serviceScopeFactory;
    private readonly ICacheService _cacheService;
    private readonly ILogger<CommerceProtocolManager> _logger;
    private readonly ProtocolSettings? _protocolSettings;
    private readonly IStoreContext? _storeContext;
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private volatile IReadOnlyList<ICommerceProtocolAdapter>? _cachedAdapters;
    private IServiceScope? _adapterScope;
    private volatile bool _disposed;

    /// <summary>
    /// Primary constructor for production use with ExtensionManager discovery.
    /// </summary>
    public CommerceProtocolManager(
        ExtensionManager extensionManager,
        IServiceScopeFactory serviceScopeFactory,
        ICacheService cacheService,
        ILogger<CommerceProtocolManager> logger,
        IOptions<ProtocolSettings>? protocolSettings = null,
        IStoreContext? storeContext = null)
    {
        _extensionManager = extensionManager;
        _serviceScopeFactory = serviceScopeFactory;
        _cacheService = cacheService;
        _logger = logger;
        _protocolSettings = protocolSettings?.Value;
        _storeContext = storeContext;
    }

    /// <summary>
    /// Internal constructor for testing - accepts pre-built adapter list.
    /// </summary>
    internal CommerceProtocolManager(
        IEnumerable<ICommerceProtocolAdapter> adapters,
        ICacheService cacheService,
        ILogger<CommerceProtocolManager> logger,
        IStoreContext? storeContext = null)
    {
        _extensionManager = null;
        _cacheService = cacheService;
        _logger = logger;
        _storeContext = storeContext;
        _cachedAdapters = adapters.ToList();
    }

    /// <summary>
    /// Internal constructor for testing fail-fast behavior - creates uninitialized manager.
    /// </summary>
    internal CommerceProtocolManager(
        ICacheService cacheService,
        ILogger<CommerceProtocolManager> logger,
        bool uninitialized)
    {
        _extensionManager = null;
        _cacheService = cacheService;
        _logger = logger;
        // _cachedAdapters intentionally left null to test fail-fast behavior
    }

    /// <inheritdoc />
    public IReadOnlyList<ICommerceProtocolAdapter> Adapters
    {
        get
        {
            EnsureInitialized();
            return _cachedAdapters!;
        }
    }

    /// <summary>
    /// Ensures adapters have been loaded. Throws if GetAdaptersAsync() hasn't been called.
    /// </summary>
    private void EnsureInitialized([CallerMemberName] string? caller = null)
    {
        if (_cachedAdapters == null)
        {
            throw new InvalidOperationException(
                $"Protocol adapters not initialized. Call GetAdaptersAsync() before using {caller}(). " +
                "This is a programming error - ensure async initialization completes before accessing adapters.");
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ICommerceProtocolAdapter>> GetAdaptersAsync(CancellationToken ct = default)
    {
        // Fast path - volatile read ensures we see latest value
        var cached = _cachedAdapters;
        if (cached != null)
        {
            return cached;
        }

        // Thread-safe initialization using semaphore
        await _cacheLock.WaitAsync(ct);
        try
        {
            // Double-check after acquiring lock
            cached = _cachedAdapters;
            if (cached != null)
            {
                return cached;
            }

            // Create a scope that lives as long as the cached adapters
            _adapterScope?.Dispose();
            _adapterScope = _serviceScopeFactory?.CreateScope();

            // When using internal test constructor, _extensionManager is null but _cachedAdapters is pre-populated
            // This code path only executes when _cachedAdapters is null, so _extensionManager must be set
            var adapterInstances = _extensionManager!.GetInstances<ICommerceProtocolAdapter>(
                    predicate: null,
                    useCaching: true,
                    serviceProvider: _adapterScope?.ServiceProvider)
                .Where(p => p != null)
                .Cast<ICommerceProtocolAdapter>()
                .ToList();

            List<ICommerceProtocolAdapter> registeredAdapters = [];
            HashSet<string> aliases = new(StringComparer.OrdinalIgnoreCase);

            foreach (var adapter in adapterInstances)
            {
                var metadata = adapter.Metadata;
                if (string.IsNullOrWhiteSpace(metadata.Alias))
                {
                    _logger.LogWarning("Protocol adapter {AdapterType} has an empty metadata alias and will be ignored.", adapter.GetType().FullName);
                    continue;
                }

                if (!aliases.Add(metadata.Alias))
                {
                    _logger.LogWarning("Duplicate protocol adapter alias '{Alias}' detected. Adapter {AdapterType} will be skipped.", metadata.Alias, adapter.GetType().FullName);
                    continue;
                }

                _logger.LogInformation("Registered protocol adapter: {Alias} ({DisplayName}) v{Version}",
                    metadata.Alias, metadata.DisplayName, metadata.Version);

                registeredAdapters.Add(adapter);
            }

            // Thread-safe assignment - volatile write ensures visibility
            _cachedAdapters = registeredAdapters;
            return registeredAdapters;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    /// <inheritdoc />
    public ICommerceProtocolAdapter? GetAdapter(string alias)
    {
        EnsureInitialized();

        if (string.IsNullOrWhiteSpace(alias))
        {
            return null;
        }

        return _cachedAdapters!.FirstOrDefault(a =>
            string.Equals(a.Metadata.Alias, alias, StringComparison.OrdinalIgnoreCase));
    }

    /// <inheritdoc />
    public bool IsProtocolSupported(string alias)
    {
        EnsureInitialized();
        return GetAdapter(alias)?.IsEnabled == true;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetEnabledProtocols()
    {
        EnsureInitialized();
        return _cachedAdapters!
            .Where(a => a.IsEnabled)
            .Select(a => a.Metadata.Alias)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<object?> GetCachedManifestAsync(string alias, CancellationToken ct = default)
    {
        EnsureInitialized();

        var normalizedAlias = alias.ToLowerInvariant();
        var resolvedStoreId = _storeContext?.CurrentStoreId
            ?? StoreContext.TryGetAmbientScopeFilter()?.StoreId
            ?? Guid.Empty;
        var cacheKey = StoreCacheKeyHelper.BuildKey(resolvedStoreId, "protocols:manifest", normalizedAlias);
        var cacheMinutes = _protocolSettings != null
            ? Math.Max(1, _protocolSettings.ManifestCacheDurationMinutes)
            : (int)ProtocolCacheDurations.ManifestCache.TotalMinutes;
        var cacheDuration = TimeSpan.FromMinutes(cacheMinutes);

        return await _cacheService.GetOrCreateAsync(
            cacheKey,
            async token =>
            {
                var adapter = GetAdapter(alias);
                if (adapter == null || !adapter.IsEnabled)
                {
                    return null;
                }

                return await adapter.GenerateManifestAsync(token);
            },
            cacheDuration,
            ["protocols", $"protocol:{normalizedAlias}", StoreCacheKeyHelper.BuildStoreTag(resolvedStoreId)],
            ct);
    }

    /// <inheritdoc />
    public async Task<object?> GetNegotiatedManifestAsync(
        string alias,
        AgentIdentity? agent,
        CancellationToken ct = default)
    {
        var fullManifest = await GetCachedManifestAsync(alias, ct);
        if (fullManifest == null || agent?.Capabilities == null || agent.Capabilities.Count == 0)
        {
            return fullManifest;
        }

        var adapter = GetAdapter(alias);
        if (adapter == null)
        {
            return fullManifest;
        }

        // Filter manifest to intersection of capabilities
        return await adapter.NegotiateCapabilitiesAsync(fullManifest, agent.Capabilities, ct);
    }

    /// <summary>
    /// Asynchronously clears the adapter cache, forcing rediscovery on next access.
    /// </summary>
    public async Task ClearCacheAsync(CancellationToken ct = default)
    {
        if (_disposed)
        {
            return;
        }

        await _cacheLock.WaitAsync(ct);
        try
        {
            if (_disposed)
            {
                return;
            }

            await DisposeAdaptersAsync();
            await DisposeAdapterScopeAsync();
            _cachedAdapters = null;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    /// <summary>
    /// Clears the adapter cache, forcing rediscovery on next access without blocking the calling thread
    /// if an async operation currently holds the cache lock.
    /// </summary>
    public void ClearCache()
    {
        if (_disposed)
        {
            return;
        }

        if (!_cacheLock.Wait(0))
        {
            // Force next GetAdaptersAsync() call to acquire the async lock and rebuild/dispose the old scope cleanly.
            _cachedAdapters = null;
            return;
        }

        try
        {
            if (_disposed)
            {
                return;
            }

            DisposeAdapters();
            _adapterScope?.Dispose();
            _adapterScope = null;
            _cachedAdapters = null;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    private async ValueTask DisposeAdaptersAsync()
    {
        var adapters = _cachedAdapters;
        if (adapters == null) return;

        foreach (var adapter in adapters)
        {
            try
            {
                if (adapter is IAsyncDisposable asyncDisposable)
                {
                    await asyncDisposable.DisposeAsync();
                }
                else if (adapter is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error disposing protocol adapter {Alias}", adapter.Metadata.Alias);
            }
        }
    }

    private async ValueTask DisposeAdapterScopeAsync()
    {
        var scope = _adapterScope;
        _adapterScope = null;
        if (scope == null) return;

        if (scope is IAsyncDisposable asyncScope)
        {
            await asyncScope.DisposeAsync();
        }
        else
        {
            scope.Dispose();
        }
    }

    private void DisposeAdapters()
    {
        var adapters = _cachedAdapters;
        if (adapters == null) return;

        foreach (var adapter in adapters)
        {
            if (adapter is IDisposable disposable)
            {
                try
                {
                    disposable.Dispose();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error disposing protocol adapter {Alias}", adapter.Metadata.Alias);
                }
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;

        await _cacheLock.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;

            await DisposeAdaptersAsync();
            await DisposeAdapterScopeAsync();
            _cachedAdapters = null;
        }
        finally
        {
            _cacheLock.Release();
        }

        _cacheLock.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (!_cacheLock.Wait(TimeSpan.FromSeconds(2)))
        {
            _cachedAdapters = null;
            GC.SuppressFinalize(this);
            return;
        }

        try
        {
            DisposeAdapters();
            _adapterScope?.Dispose();
            _adapterScope = null;
            _cachedAdapters = null;
        }
        finally
        {
            _cacheLock.Release();
        }

        _cacheLock.Dispose();
        GC.SuppressFinalize(this);
    }
}

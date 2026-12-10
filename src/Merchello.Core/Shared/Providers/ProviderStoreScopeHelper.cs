using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Merchello.Core.Shared.Providers;

/// <summary>
/// Centralizes multi-store scoping and isolated per-store provider cache slots across all 6 *ProviderManagers.
/// Global defaults use StoreId = null (cache key Guid.Empty); store overrides use StoreId = storeId and receive
/// dedicated provider instances so credentials are never shared across stores.
/// </summary>
internal static class ProviderStoreScopeHelper
{
    public static Guid ResolveCacheKey(IStoreContext? storeContext)
    {
        if (storeContext == null ||
            storeContext.IsDefaultStore ||
            storeContext.IsAllStoresScope ||
            storeContext.CurrentStoreId == Guid.Empty)
        {
            return Guid.Empty;
        }

        return storeContext.CurrentStoreId;
    }

    public static Guid? ResolveTargetStoreId(IStoreContext? storeContext)
    {
        var key = ResolveCacheKey(storeContext);
        return key == Guid.Empty ? null : key;
    }

    public static T? SelectEffectiveSetting<T>(
        IReadOnlyCollection<T> settings,
        string providerKey,
        Guid cacheKey) where T : ProviderConfiguration
    {
        if (cacheKey != Guid.Empty)
        {
            var storeOverride = settings.FirstOrDefault(s =>
                s.StoreId == cacheKey &&
                string.Equals(s.ProviderKey, providerKey, StringComparison.OrdinalIgnoreCase));
            if (storeOverride != null)
            {
                return storeOverride;
            }
        }

        return settings.FirstOrDefault(s =>
            !s.StoreId.HasValue &&
            string.Equals(s.ProviderKey, providerKey, StringComparison.OrdinalIgnoreCase));
    }

    public sealed class CacheSlot<TRegistered>(
        IReadOnlyCollection<TRegistered> providers,
        IServiceScope serviceScope)
    {
        public IReadOnlyCollection<TRegistered> Providers { get; } = providers;
        public IServiceScope ServiceScope { get; } = serviceScope;
    }
}

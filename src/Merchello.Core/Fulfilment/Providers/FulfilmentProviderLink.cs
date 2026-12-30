using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Fulfilment.Providers;

/// <summary>
/// The fulfilment provider that is chosen on a warehouse or supplier. All stores share those, and each store can have its
/// own account at the provider, so the link says which provider it is and never through whose account an order is sent.
/// It is stored as the global configuration when there is one. Older versions stored the one of the store that was
/// selected while saving.
/// </summary>
internal static class FulfilmentProviderLink
{
    /// <summary>
    /// The linked provider as the current store uses it, with the store's own account when it has one. Null when it is not
    /// installed. Its configuration is null when neither the store nor the site has set it up.
    /// </summary>
    public static async Task<RegisteredFulfilmentProvider?> GetLinkedProviderAsync(
        this IFulfilmentProviderManager providers,
        FulfilmentProviderConfiguration link,
        CancellationToken ct) =>
        await providers.GetConfiguredProviderAsync(link.Id, ct) ??
        await providers.GetProviderAsync(link.ProviderKey, requireEnabled: false, ct);

    /// <summary>The configuration that stands for the provider in every store.</summary>
    public static async Task<FulfilmentProviderConfiguration?> GetSharedAsync(
        MerchelloDbContext db,
        FulfilmentProviderConfiguration? link,
        CancellationToken ct) =>
        link is { StoreId: not null }
            ? await FindGlobalAsync(db, link.ProviderKey, ct) ?? link
            : link;

    /// <summary>The same for a configuration that is only known by its ID.</summary>
    public static async Task<Guid?> GetSharedIdAsync(MerchelloDbContext db, Guid? configurationId, CancellationToken ct)
    {
        if (!configurationId.HasValue)
        {
            return null;
        }

        var link = await db.ProviderConfigurations
            .OfType<FulfilmentProviderConfiguration>()
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == configurationId && c.StoreId != null, ct);
        return (await GetSharedAsync(db, link, ct))?.Id ?? configurationId;
    }

    private static Task<FulfilmentProviderConfiguration?> FindGlobalAsync(MerchelloDbContext db, string providerKey, CancellationToken ct)
    {
        var key = providerKey.ToLowerInvariant();
        return db.ProviderConfigurations
            .OfType<FulfilmentProviderConfiguration>()
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.StoreId == null && c.ProviderKey.ToLower() == key, ct);
    }
}

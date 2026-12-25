using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;

namespace Merchello.Core.Settings.Extensions;

public static class StoreSettingsReadExtensions
{
    /// <summary>
    /// For code that cannot be async. Uses the cached settings, and reads the database when there are none, for
    /// example after a save on any server. Throws when they cannot be read; do not replace them with appsettings.
    /// </summary>
    public static MerchelloStoreRuntimeSettings GetCachedOrReadRuntimeSettings(
        this IMerchelloStoreSettingsService storeSettingsService) =>
        storeSettingsService.TryGetCachedRuntimeSettings() ?? storeSettingsService.GetRuntimeSettings();

    /// <summary>
    /// Call this before money moves. Once a store's settings were read, later reads use at least those, so the work
    /// after the payment cannot fail on them. Throws when they cannot be read.
    /// </summary>
    public static Task EnsureReadableAsync(
        this IMerchelloStoreSettingsService? storeSettingsService,
        CancellationToken ct = default) =>
        storeSettingsService?.GetRuntimeSettingsAsync(ct) ?? Task.CompletedTask;

    /// <summary>Same as above, for the store that an invoice belongs to.</summary>
    public static Task EnsureReadableAsync(
        this IMerchelloStoreSettingsService? storeSettingsService,
        IStoreContext? storeContext,
        Guid? entityStoreId,
        IMerchelloMultiStoreService? multiStoreService,
        CancellationToken ct = default) =>
        storeSettingsService == null
            ? Task.CompletedTask
            : storeContext.RunInEntityStoreScopeAsync(
                entityStoreId,
                multiStoreService,
                storeSettingsService.EnsureReadableAsync,
                ct);
}

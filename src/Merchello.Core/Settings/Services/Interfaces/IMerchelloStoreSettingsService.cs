using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Settings.Services.Interfaces;

public interface IMerchelloStoreSettingsService
{
    StoreConfigurationDto GetStoreConfiguration();

    Task<StoreConfigurationDto> GetStoreConfigurationAsync(CancellationToken ct = default);

    MerchelloStoreRuntimeSettings GetRuntimeSettings();

    Task<MerchelloStoreRuntimeSettings> GetRuntimeSettingsAsync(CancellationToken ct = default);

    /// <summary>
    /// Non-blocking snapshot lookup of cached runtime settings for the active store.
    /// Returns null on a cold cache instead of blocking on EF Core I/O.
    /// </summary>
    MerchelloStoreRuntimeSettings? TryGetCachedRuntimeSettings() => null;

    Task<CrudResult<StoreConfigurationDto>> SaveStoreConfigurationAsync(
        StoreConfigurationDto configuration,
        CancellationToken ct = default);

    Task<CrudResult<StoreConfigurationDto>> SwitchStoreModeAsync(
        StoreMode targetMode,
        CancellationToken ct = default);

    Task<CrudResult<StoreConfigurationDto>> ApplySetupStateAsync(
        ApplyStoreSetupParameters parameters,
        CancellationToken ct = default);

    Task<CrudResult<StoreConfigurationDto>> MarkSetupSkippedAsync(CancellationToken ct = default);

    Task<CrudResult<bool>> SetGettingStartedDismissedAsync(bool dismissed, CancellationToken ct = default);
}

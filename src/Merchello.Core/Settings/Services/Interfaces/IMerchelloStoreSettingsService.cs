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
    /// Returns the active store's cached settings without touching the database. Returns null when there are none, for
    /// example right after a save on any server. Use <c>GetCachedOrReadRuntimeSettings()</c> to read them then.
    /// </summary>
    MerchelloStoreRuntimeSettings? TryGetCachedRuntimeSettings() => null;

    /// <summary>
    /// Replaces all settings. When <see cref="StoreConfigurationDto.Version"/> is set and the settings changed since
    /// then, nothing is saved.
    /// </summary>
    Task<CrudResult<StoreConfigurationDto>> SaveStoreConfigurationAsync(
        StoreConfigurationDto configuration,
        CancellationToken ct = default);

    /// <summary>
    /// Changes only the given settings. Nothing is saved when one of them no longer has its expected value.
    /// </summary>
    Task<CrudResult<StoreConfigurationChangeResult>> ChangeStoreConfigurationAsync(
        ChangeStoreConfigurationParameters parameters,
        CancellationToken ct = default) =>
        StoreChangesFallback.ChangeStoreConfigurationAsync(this, parameters, ct);

    Task<CrudResult<StoreConfigurationDto>> SwitchStoreModeAsync(
        StoreMode targetMode,
        CancellationToken ct = default);

    Task<CrudResult<StoreConfigurationDto>> ApplySetupStateAsync(
        ApplyStoreSetupParameters parameters,
        CancellationToken ct = default);

    Task<CrudResult<StoreConfigurationDto>> MarkSetupSkippedAsync(CancellationToken ct = default);

    Task<CrudResult<bool>> SetGettingStartedDismissedAsync(bool dismissed, CancellationToken ct = default);
}

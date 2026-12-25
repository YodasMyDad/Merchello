using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Tests.Settings;

/// <summary>
/// A settings service of a project that was written before single changes existed: it has only the members of that time.
/// </summary>
internal sealed class OldStoreSettingsService(IMerchelloStoreSettingsService inner) : IMerchelloStoreSettingsService
{
    public StoreConfigurationDto GetStoreConfiguration() =>
        inner.GetStoreConfiguration();

    public Task<StoreConfigurationDto> GetStoreConfigurationAsync(CancellationToken ct = default) =>
        inner.GetStoreConfigurationAsync(ct);

    public MerchelloStoreRuntimeSettings GetRuntimeSettings() =>
        inner.GetRuntimeSettings();

    public Task<MerchelloStoreRuntimeSettings> GetRuntimeSettingsAsync(CancellationToken ct = default) =>
        inner.GetRuntimeSettingsAsync(ct);

    public Task<CrudResult<StoreConfigurationDto>> SaveStoreConfigurationAsync(StoreConfigurationDto configuration, CancellationToken ct = default) =>
        inner.SaveStoreConfigurationAsync(configuration, ct);

    public Task<CrudResult<StoreConfigurationDto>> SwitchStoreModeAsync(StoreMode targetMode, CancellationToken ct = default) =>
        inner.SwitchStoreModeAsync(targetMode, ct);

    public Task<CrudResult<StoreConfigurationDto>> ApplySetupStateAsync(ApplyStoreSetupParameters parameters, CancellationToken ct = default) =>
        inner.ApplySetupStateAsync(parameters, ct);

    public Task<CrudResult<StoreConfigurationDto>> MarkSetupSkippedAsync(CancellationToken ct = default) =>
        inner.MarkSetupSkippedAsync(ct);

    public Task<CrudResult<bool>> SetGettingStartedDismissedAsync(bool dismissed, CancellationToken ct = default) =>
        inner.SetGettingStartedDismissedAsync(dismissed, ct);
}

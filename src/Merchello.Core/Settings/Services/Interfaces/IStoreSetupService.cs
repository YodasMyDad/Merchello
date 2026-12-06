using Merchello.Core.Settings.Dtos;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Settings.Services.Interfaces;

/// <summary>
/// Orchestrates initial backoffice store setup, Getting Started checklist progress, and optional sample data seeding.
/// </summary>
public interface IStoreSetupService
{
    Task<StoreSetupStatusDto> GetSetupStatusAsync(CancellationToken ct = default);

    Task<CrudResult<CompleteStoreSetupResultDto>> CompleteSetupAsync(
        CompleteStoreSetupDto request,
        CancellationToken ct = default);

    Task<CrudResult<StoreSettingsDto>> SkipSetupAsync(CancellationToken ct = default);

    Task<CrudResult<bool>> SetGettingStartedDismissedAsync(bool dismissed, CancellationToken ct = default);
}

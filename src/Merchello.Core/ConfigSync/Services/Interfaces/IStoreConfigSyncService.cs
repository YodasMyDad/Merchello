using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.ConfigSync.Services.Interfaces;

/// <summary>
/// Deterministic, zero-PII, zero-secret JSON export/import and dry-run diff engine for Merchello store configuration (P6.1).
/// Powers Backoffice Config Sync, <c>Umbraco.Community.Merchello.uSync</c>, and <c>Umbraco.Community.Merchello.Deploy</c>.
/// </summary>
public interface IStoreConfigSyncService
{
    Task<StoreConfigSnapshotDto> ExportAsync(CancellationToken ct = default);

    Task<ConfigSyncDiffResultDto> PreviewDiffAsync(ConfigSyncImportRequestDto request, CancellationToken ct = default);

    Task<CrudResult<ConfigSyncDiffResultDto>> ImportAsync(ConfigSyncImportRequestDto request, CancellationToken ct = default);
}

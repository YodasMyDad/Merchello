using Merchello.uSync.Models;

namespace Merchello.uSync.Services.Interfaces;

/// <summary>
/// Bridges Merchello's deterministic JSON <see cref="Core.ConfigSync.Services.Interfaces.IStoreConfigSyncService"/>
/// into folder-based <c>uSync/v18/Merchello/*</c> Git workflows (P6.1).
/// </summary>
public interface IMerchelloUSyncService
{
    Task<MerchelloUSyncRunSummary> ExportToFolderAsync(string? folderOverride = null, CancellationToken ct = default);

    Task<MerchelloUSyncRunSummary> ReportFromFolderAsync(string? folderOverride = null, CancellationToken ct = default);

    Task<MerchelloUSyncRunSummary> ImportFromFolderAsync(string? folderOverride = null, CancellationToken ct = default);
}

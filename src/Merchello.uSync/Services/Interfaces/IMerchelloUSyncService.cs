using Merchello.uSync.Models;

namespace Merchello.uSync.Services.Interfaces;

/// <summary>
/// Bridges Merchello's deterministic JSON <see cref="Core.ConfigSync.Services.Interfaces.IStoreConfigSyncService"/>
/// into folder-based <c>uSync/v18/Merchello/*</c> Git workflows (P6.1).
/// </summary>
public interface IMerchelloUSyncService
{
    Task<MerchelloUSyncRunSummary> ExportToFolderAsync(string? folderOverride = null, CancellationToken ct = default);

    /// <summary>Shows what an import would change, without changing anything.</summary>
    /// <exception cref="MerchelloUSyncException">One or more files would fail. The other files were still reported.</exception>
    Task<MerchelloUSyncRunSummary> ReportFromFolderAsync(string? folderOverride = null, CancellationToken ct = default);

    /// <summary>Imports every config file in the folder.</summary>
    /// <exception cref="MerchelloUSyncException">One or more files failed. The other files were still imported.</exception>
    Task<MerchelloUSyncRunSummary> ImportFromFolderAsync(string? folderOverride = null, CancellationToken ct = default);
}

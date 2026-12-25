using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.Shared.Models;
using Merchello.Deploy.Models;
using Umbraco.Cms.Core;

namespace Merchello.Deploy.Connectors.Interfaces;

/// <summary>
/// Artifact connector for transferring Merchello store configuration across Umbraco Cloud / Deploy environments (P6.1).
/// </summary>
public interface IMerchelloDeployConnector
{
    Task<List<GuidUdi>> ListArtifactUdisAsync(CancellationToken ct = default);

    Task<MerchelloStoreConfigArtifact?> GetArtifactAsync(GuidUdi udi, CancellationToken ct = default);

    Task<ConfigSyncDiffResultDto> ProcessDryRunAsync(MerchelloStoreConfigArtifact artifact, CancellationToken ct = default);

    Task<CrudResult<ConfigSyncDiffResultDto>> ProcessAsync(MerchelloStoreConfigArtifact artifact, CancellationToken ct = default);

    Task<string> ExportPackageJsonAsync(CancellationToken ct = default);

    /// <summary>Imports every artifact of a package, or reports what an import would change.</summary>
    /// <exception cref="MerchelloDeployImportException">One or more artifacts failed. The other artifacts were still processed.</exception>
    Task<List<ConfigSyncDiffResultDto>> ImportPackageJsonAsync(string json, bool dryRun = false, CancellationToken ct = default);
}

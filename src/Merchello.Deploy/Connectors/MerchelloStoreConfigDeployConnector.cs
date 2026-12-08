using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Deploy.Connectors.Interfaces;
using Merchello.Deploy.Models;
using Umbraco.Cms.Core;

namespace Merchello.Deploy.Connectors;

/// <summary>
/// UDI-based artifact connector for transferring zero-PII, zero-secret Merchello store configuration across environments (P6.1).
/// </summary>
public class MerchelloStoreConfigDeployConnector(
    IStoreConfigSyncService configSyncService,
    IMerchelloMultiStoreService multiStoreService,
    IStoreContext storeContext) : IMerchelloDeployConnector
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public async Task<List<GuidUdi>> ListArtifactUdisAsync(CancellationToken ct = default)
    {
        var stores = await multiStoreService.GetAllStoresAsync(includeInactive: false, ct);
        return stores
            .Select(s => new GuidUdi(MerchelloDeployConstants.StoreConfigEntityType, s.Id))
            .ToList();
    }

    public async Task<MerchelloStoreConfigArtifact?> GetArtifactAsync(GuidUdi udi, CancellationToken ct = default)
    {
        if (!string.Equals(udi.EntityType, MerchelloDeployConstants.StoreConfigEntityType, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var store = await multiStoreService.GetStoreByIdAsync(udi.Guid, ct);
        if (store == null)
        {
            return null;
        }

        StoreConfigSnapshotDto snapshot;
        using (storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault))
        {
            snapshot = await configSyncService.ExportAsync(ct);
        }

        var canonicalJson = JsonSerializer.Serialize(snapshot, JsonOptions);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson))).ToLowerInvariant();

        return new MerchelloStoreConfigArtifact
        {
            Udi = udi.ToString(),
            StoreId = store.Id,
            StoreKey = store.StoreKey,
            Name = store.DisplayName ?? store.StoreKey,
            ContentHash = hash,
            Snapshot = snapshot
        };
    }

    public async Task<ConfigSyncDiffResultDto> ProcessDryRunAsync(
        MerchelloStoreConfigArtifact artifact,
        CancellationToken ct = default)
    {
        var store = await multiStoreService.GetStoreByIdAsync(artifact.StoreId, ct)
                    ?? await multiStoreService.GetStoreByKeyAsync(artifact.StoreKey, ct);
        using var scope = store != null ? storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault) : null;
        return await configSyncService.PreviewDiffAsync(new ConfigSyncImportRequestDto
        {
            Snapshot = artifact.Snapshot,
            DryRun = true
        }, ct);
    }

    public async Task<CrudResult<ConfigSyncDiffResultDto>> ProcessAsync(
        MerchelloStoreConfigArtifact artifact,
        CancellationToken ct = default)
    {
        if (!VerifyArtifactHash(artifact))
        {
            var failed = new CrudResult<ConfigSyncDiffResultDto>();
            failed.AddErrorMessage($"Artifact content hash verification failed for store '{artifact.StoreKey}'.");
            return failed;
        }

        var store = await multiStoreService.GetStoreByIdAsync(artifact.StoreId, ct)
                    ?? await multiStoreService.GetStoreByKeyAsync(artifact.StoreKey, ct);
        using var scope = store != null ? storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault) : null;
        return await configSyncService.ImportAsync(new ConfigSyncImportRequestDto
        {
            Snapshot = artifact.Snapshot,
            DryRun = false
        }, ct);
    }

    private static bool VerifyArtifactHash(MerchelloStoreConfigArtifact artifact)
    {
        if (string.IsNullOrWhiteSpace(artifact.ContentHash))
        {
            return true;
        }

        var canonicalJson = JsonSerializer.Serialize(artifact.Snapshot, JsonOptions);
        var actualHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson))).ToLowerInvariant();
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(actualHash),
            Encoding.ASCII.GetBytes(artifact.ContentHash.Trim().ToLowerInvariant()));
    }

    public async Task<string> ExportPackageJsonAsync(CancellationToken ct = default)
    {
        var udis = await ListArtifactUdisAsync(ct);
        var artifacts = new List<MerchelloStoreConfigArtifact>();
        foreach (var udi in udis)
        {
            var artifact = await GetArtifactAsync(udi, ct);
            if (artifact != null)
            {
                artifacts.Add(artifact);
            }
        }

        return JsonSerializer.Serialize(artifacts, JsonOptions);
    }

    public async Task<List<ConfigSyncDiffResultDto>> ImportPackageJsonAsync(
        string json,
        bool dryRun = false,
        CancellationToken ct = default)
    {
        var artifacts = JsonSerializer.Deserialize<List<MerchelloStoreConfigArtifact>>(json, JsonOptions) ?? [];
        var results = new List<ConfigSyncDiffResultDto>();
        foreach (var artifact in artifacts)
        {
            if (dryRun)
            {
                results.Add(await ProcessDryRunAsync(artifact, ct));
            }
            else
            {
                var res = await ProcessAsync(artifact, ct);
                if (res.ResultObject != null)
                {
                    results.Add(res.ResultObject);
                }
            }
        }

        return results;
    }
}

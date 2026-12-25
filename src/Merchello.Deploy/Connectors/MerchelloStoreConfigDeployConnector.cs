using System.Text.Json;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Models;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Deploy.Connectors.Interfaces;
using Merchello.Deploy.Models;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;

namespace Merchello.Deploy.Connectors;

/// <summary>
/// UDI-based artifact connector for transferring zero-PII, zero-secret Merchello store configuration across environments (P6.1).
/// </summary>
public class MerchelloStoreConfigDeployConnector(
    IStoreConfigSyncService configSyncService,
    IMerchelloMultiStoreService multiStoreService,
    IStoreContext storeContext,
    ILogger<MerchelloStoreConfigDeployConnector>? logger = null) : IMerchelloDeployConnector
{
    private const int MaxImportPackageLength = 10 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n",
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

        var artifact = new MerchelloStoreConfigArtifact
        {
            Udi = udi.ToString(),
            StoreId = store.Id,
            StoreKey = store.StoreKey,
            Name = store.DisplayName ?? store.StoreKey,
            Snapshot = snapshot
        };
        artifact.ContentHash = ComputeArtifactHash(artifact, JsonSerializer.SerializeToElement(snapshot, JsonOptions));
        artifact.ContentHashVersion = MerchelloDeployConstants.ContentHashVersion;
        return artifact;
    }

    public async Task<ConfigSyncDiffResultDto> ProcessDryRunAsync(
        MerchelloStoreConfigArtifact artifact,
        CancellationToken ct = default)
    {
        var result = await ProcessAsync(artifact, dryRun: true, ct);
        return result.Success
            ? result.ResultObject ?? new ConfigSyncDiffResultDto { DryRun = true }
            : throw new InvalidOperationException(string.Join(" ", result.Messages.Select(m => m.Message)));
    }

    public Task<CrudResult<ConfigSyncDiffResultDto>> ProcessAsync(
        MerchelloStoreConfigArtifact artifact,
        CancellationToken ct = default) => ProcessAsync(artifact, dryRun: false, ct);

    private async Task<CrudResult<ConfigSyncDiffResultDto>> ProcessAsync(
        MerchelloStoreConfigArtifact artifact,
        bool dryRun,
        CancellationToken ct)
    {
        if (FindIntegrityError(artifact) is { } error)
        {
            var failed = new CrudResult<ConfigSyncDiffResultDto>();
            failed.AddErrorMessage(error);
            return failed;
        }

        var store = (artifact.StoreId != Guid.Empty
                        ? await multiStoreService.GetStoreByIdAsync(artifact.StoreId, ct)
                        : null)
                    ?? await multiStoreService.GetStoreByKeyAsync(artifact.StoreKey, ct);
        if (store == null)
        {
            var existingStores = await multiStoreService.GetAllStoresAsync(includeInactive: true, ct);
            if (existingStores.Count > 0)
            {
                var failed = new CrudResult<ConfigSyncDiffResultDto>();
                failed.AddErrorMessage($"Target store '{artifact.StoreKey}' ({artifact.StoreId}) does not exist.");
                return failed;
            }
        }

        using var scope = store != null ? storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault) : null;
        // All rights: Umbraco Deploy has its own permissions for who may deploy to this site.
        var result = await configSyncService.ImportAsync(new ConfigSyncImportRequestDto
        {
            Snapshot = artifact.Snapshot,
            DryRun = dryRun,
            Context = new ConfigSyncImportContext { Source = ConfigSyncImportSources.Deploy }
        }, ct);
        if (!dryRun)
        {
            foreach (var warning in result.ResultObject?.Warnings ?? [])
            {
                logger?.LogWarning("Merchello Deploy import for store {StoreKey}: {Warning}", artifact.StoreKey, warning);
            }
        }

        return result;
    }

    /// <summary>Returns why an artifact must be refused, or null when it is as it was exported.</summary>
    private static string? FindIntegrityError(MerchelloStoreConfigArtifact artifact)
    {
        if (artifact.ContentHashVersion > MerchelloDeployConstants.ContentHashVersion)
        {
            return $"The artifact for store '{artifact.StoreKey}' was exported by a newer version of Merchello, so it was not used. " +
                   "Update Merchello on this site, then import it again.";
        }

        if (artifact.Snapshot == null ||
            (artifact.Snapshot is ReceivedStoreConfigSnapshot received && ConfigSyncContentHash.HasDuplicateProperties(received.Json)) ||
            !GetSnapshotJson(artifact.Snapshot).Any(x => HasValidHash(artifact, x)))
        {
            return $"The artifact for store '{artifact.StoreKey}' was changed or damaged after it was exported, so it was not used. " +
                   "Export it again on the source site.";
        }

        return null;
    }

    private static bool HasValidHash(MerchelloStoreConfigArtifact artifact, JsonElement snapshot) => artifact.ContentHashVersion switch
    {
        MerchelloDeployConstants.ContentHashVersion =>
            ConfigSyncContentHash.AreEqual(ComputeArtifactHash(artifact, snapshot), artifact.ContentHash),
        0 => ConfigSyncContentHash.MatchesText(
            JsonSerializer.Serialize(CreateHashInput(artifact, snapshot), JsonOptions),
            artifact.ContentHash),
        _ => false
    };

    /// <summary>
    /// Returns the JSON whose hash can be the hash of the artifact. The received JSON comes first, because it has exactly
    /// the properties that the exporting version knew. It only counts while it still says what the snapshot says, as the
    /// snapshot is what gets imported.
    /// </summary>
    private static IEnumerable<JsonElement> GetSnapshotJson(StoreConfigSnapshotDto snapshot)
    {
        var current = JsonSerializer.SerializeToElement(snapshot, JsonOptions);
        if (snapshot is ReceivedStoreConfigSnapshot received &&
            JsonElement.DeepEquals(
                JsonSerializer.SerializeToElement(received.Json.Deserialize<StoreConfigSnapshotDto>(JsonOptions), JsonOptions),
                current))
        {
            yield return received.Json;
        }

        yield return current;
    }

    private static string ComputeArtifactHash(MerchelloStoreConfigArtifact artifact, JsonElement snapshot) =>
        ConfigSyncContentHash.Compute(JsonSerializer.SerializeToElement(
            CreateHashInput(artifact, ConfigSyncContentHash.Compute(snapshot)),
            JsonOptions));

    /// <summary>Releases up to 2.14.2 hash the text of this object, so its properties and their order must stay the same.</summary>
    private static object CreateHashInput(MerchelloStoreConfigArtifact artifact, object snapshot) => new
    {
        artifact.Udi,
        artifact.StoreId,
        StoreKey = artifact.StoreKey?.Trim().ToLowerInvariant(),
        Snapshot = snapshot
    };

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
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxImportPackageLength)
        {
            throw new ArgumentException("Deploy package JSON is empty or exceeds maximum allowed size.", nameof(json));
        }

        List<JsonElement> items;
        try
        {
            // A file that was read with its byte order mark is as good as one without.
            items = JsonSerializer.Deserialize<List<JsonElement>>(json.TrimStart('\uFEFF'), JsonOptions) ?? throw new JsonException("The value is null.");
        }
        catch (JsonException ex)
        {
            throw new JsonException(
                "The Deploy package is not valid JSON, so nothing was imported. Export it again on the source site.",
                ex.Path,
                ex.LineNumber,
                ex.BytePositionInLine,
                ex);
        }

        var results = new List<ConfigSyncDiffResultDto>();
        var errors = new List<string>();
        for (var i = 0; i < items.Count; i++)
        {
            MerchelloStoreConfigArtifact? artifact = null;
            try
            {
                artifact = ConfigSyncContentHash.HasDuplicateProperties(items[i])
                    ? throw new JsonException("The artifact has the same property twice.")
                    : items[i].Deserialize<MerchelloStoreConfigArtifact>(JsonOptions);
            }
            catch (JsonException ex)
            {
                logger?.LogError(ex, "Merchello Deploy could not read artifact {Number} of the package.", i + 1);
            }

            if (artifact == null)
            {
                errors.Add($"Artifact {i + 1} of the package is not valid, so it was not used. Export it again on the source site.");
                continue;
            }

            try
            {
                var result = await ProcessAsync(artifact, dryRun, ct);
                if (result.Success)
                {
                    results.Add(result.ResultObject ?? new ConfigSyncDiffResultDto { DryRun = dryRun });
                }
                else
                {
                    errors.Add($"Store '{artifact.StoreKey}': {string.Join(" ", result.Messages.Select(m => m.Message))}");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The text of an unknown exception can hold values from the database, so it goes to the log only.
                logger?.LogError(ex, "Merchello Deploy could not process the artifact of store {StoreKey}.", artifact.StoreKey);
                errors.Add($"Store '{artifact.StoreKey}': unexpected error ({ex.GetType().Name}). The Umbraco log has the details.");
            }
        }

        return errors.Count == 0 ? results : throw new MerchelloDeployImportException(errors, results);
    }
}

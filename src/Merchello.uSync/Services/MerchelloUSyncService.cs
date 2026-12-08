using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.uSync.Models;
using Merchello.uSync.Services.Interfaces;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Options;

namespace Merchello.uSync.Services;

/// <summary>
/// Exports and imports zero-PII, zero-secret Merchello store configurations to/from <c>uSync/v17/Merchello</c> (P6.1).
/// Emits both deterministic indented JSON (<c>{storeKey}.json</c>) and a uSync-compatible XML manifest (<c>{storeKey}.config</c>).
/// </summary>
public class MerchelloUSyncService(
    IStoreConfigSyncService configSyncService,
    IMerchelloMultiStoreService multiStoreService,
    IStoreContext storeContext,
    IWebHostEnvironment environment,
    IOptions<MerchelloUSyncOptions> options) : IMerchelloUSyncService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public async Task<MerchelloUSyncRunSummary> ExportToFolderAsync(
        string? folderOverride = null,
        CancellationToken ct = default)
    {
        var folder = ResolveFolderPath(folderOverride);
        Directory.CreateDirectory(folder);

        var summary = new MerchelloUSyncRunSummary { FolderPath = folder };
        var stores = await multiStoreService.GetAllStoresAsync(includeInactive: false, ct);

        if (stores.Count == 0)
        {
            var snapshot = await configSyncService.ExportAsync(ct);
            await WriteStoreFilesAsync(folder, snapshot, summary, ct);
            summary.StoresProcessed = 1;
            return summary;
        }

        foreach (var store in stores)
        {
            using (storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault))
            {
                var snapshot = await configSyncService.ExportAsync(ct);
                await WriteStoreFilesAsync(folder, snapshot, summary, ct);
                summary.StoresProcessed++;
            }
        }

        return summary;
    }

    public Task<MerchelloUSyncRunSummary> ReportFromFolderAsync(
        string? folderOverride = null,
        CancellationToken ct = default) =>
        SyncFromFolderInternalAsync(folderOverride, dryRun: true, ct);

    public Task<MerchelloUSyncRunSummary> ImportFromFolderAsync(
        string? folderOverride = null,
        CancellationToken ct = default) =>
        SyncFromFolderInternalAsync(folderOverride, dryRun: false, ct);

    private async Task<MerchelloUSyncRunSummary> SyncFromFolderInternalAsync(
        string? folderOverride,
        bool dryRun,
        CancellationToken ct)
    {
        var folder = ResolveFolderPath(folderOverride);
        var summary = new MerchelloUSyncRunSummary { FolderPath = folder };
        if (!Directory.Exists(folder))
        {
            return summary;
        }

        var files = Directory.GetFiles(folder, "*.json", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var file in files)
        {
            var json = await File.ReadAllTextAsync(file, ct);
            var snapshot = JsonSerializer.Deserialize<StoreConfigSnapshotDto>(json, JsonOptions);
            if (snapshot == null)
            {
                continue;
            }

            var targetStore = await multiStoreService.GetStoreByKeyAsync(snapshot.StoreKey, ct);
            using var storeScope = targetStore != null
                ? storeContext.BeginScope(targetStore.Id, targetStore.StoreKey, targetStore.IsDefault)
                : null;

            var req = new ConfigSyncImportRequestDto
            {
                Snapshot = snapshot,
                DryRun = dryRun
            };

            if (dryRun)
            {
                var diff = await configSyncService.PreviewDiffAsync(req, ct);
                summary.StoreDiffs.Add(diff);
            }
            else
            {
                var res = await configSyncService.ImportAsync(req, ct);
                if (res.ResultObject != null)
                {
                    summary.StoreDiffs.Add(res.ResultObject);
                }
            }

            summary.StoresProcessed++;
        }

        return summary;
    }

    private static async Task WriteStoreFilesAsync(
        string folder,
        StoreConfigSnapshotDto snapshot,
        MerchelloUSyncRunSummary summary,
        CancellationToken ct)
    {
        var safeKey = SanitizeFileName(string.IsNullOrWhiteSpace(snapshot.StoreKey) ? "default" : snapshot.StoreKey);
        var jsonPath = Path.Combine(folder, $"{safeKey}.json");
        var json = JsonSerializer.Serialize(snapshot, JsonOptions);
        await File.WriteAllTextAsync(jsonPath, json, Encoding.UTF8, ct);
        summary.WrittenFiles.Add(jsonPath);

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
        var configPath = Path.Combine(folder, $"{safeKey}.config");
        var xml = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement("MerchelloStoreConfig",
                new XAttribute("Alias", safeKey),
                new XAttribute("SchemaVersion", snapshot.SchemaVersion),
                new XElement("Info",
                    new XElement("StoreKey", snapshot.StoreKey),
                    new XElement("PayloadFile", $"{safeKey}.json"),
                    new XElement("Sha256", hash),
                    new XElement("TaxGroupCount", snapshot.TaxGroups.Count),
                    new XElement("MarketCount", snapshot.Markets.Count),
                    new XElement("CustomStatusCount", snapshot.CustomOrderStatuses.Count),
                    new XElement("DocumentTemplateCount", snapshot.DocumentTemplates.Count),
                    new XElement("EmailTemplateCount", snapshot.EmailTemplates.Count))));

        await File.WriteAllTextAsync(configPath, xml.ToString(), Encoding.UTF8, ct);
        summary.WrittenFiles.Add(configPath);
    }

    private string ResolveFolderPath(string? folderOverride)
    {
        if (!string.IsNullOrWhiteSpace(folderOverride))
        {
            return Path.IsPathRooted(folderOverride)
                ? folderOverride
                : Path.Combine(environment.ContentRootPath, folderOverride);
        }

        var configured = options.Value.FolderPath;
        return Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(environment.ContentRootPath, configured);
    }

    private static string SanitizeFileName(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_')
            {
                sb.Append(ch);
            }
        }
        return sb.Length > 0 ? sb.ToString() : "default";
    }
}

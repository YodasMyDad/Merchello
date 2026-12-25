using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Models;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.uSync.Models;
using Merchello.uSync.Services.Interfaces;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.uSync.Services;

/// <summary>
/// Exports and imports zero-PII, zero-secret Merchello store configurations to/from <c>uSync/v19/Merchello</c> (P6.1).
/// Emits both deterministic indented JSON (<c>{storeKey}.json</c>) and a uSync-compatible XML manifest (<c>{storeKey}.config</c>).
/// An import refuses a JSON file that does not match the hash in its manifest (see <see cref="ConfigSyncContentHash"/>).
/// </summary>
public class MerchelloUSyncService(
    IStoreConfigSyncService configSyncService,
    IMerchelloMultiStoreService multiStoreService,
    IStoreContext storeContext,
    IWebHostEnvironment environment,
    IOptions<MerchelloUSyncOptions> options,
    ILogger<MerchelloUSyncService>? logger = null) : IMerchelloUSyncService
{
    private const long MaxConfigFileSizeBytes = 10L * 1024 * 1024;
    private const long MaxManifestFileSizeBytes = 1024 * 1024;
    private const string ManifestRootElement = "MerchelloStoreConfig";
    private const string TextHashElement = "Sha256";
    private const string ContentHashElement = "ContentSha256";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n",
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

        // A manifest without its .json file is a store whose configuration went missing, so it is reported as well.
        var missingFiles = Directory.GetFiles(folder, "*.config", SearchOption.TopDirectoryOnly)
            .Where(x => !File.Exists(Path.ChangeExtension(x, ".json")) && IsStoreManifest(x))
            .Select(x => Path.ChangeExtension(x, ".json"));
        var files = Directory.GetFiles(folder, "*.json", SearchOption.TopDirectoryOnly)
            .Concat(missingFiles)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var file in files)
        {
            var result = new MerchelloUSyncFileResult { FileName = Path.GetFileName(file) };
            summary.Files.Add(result);
            try
            {
                await SyncFileAsync(file, result, dryRun, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The text of an unknown exception can hold values from the database, so it goes to the log only.
                logger?.LogError(ex, "Merchello uSync could not process {File}.", result.FileName);
                result.Error = $"'{result.FileName}' failed with an unexpected error ({ex.GetType().Name}). The Umbraco log has the details.";
            }

            if (result.Diff != null)
            {
                summary.StoreDiffs.Add(result.Diff);
                summary.StoresProcessed++;
            }
        }

        return summary.Files.All(x => x.Success) ? summary : throw new MerchelloUSyncException(summary);
    }

    private async Task SyncFileAsync(string file, MerchelloUSyncFileResult result, bool dryRun, CancellationToken ct)
    {
        var (snapshot, error) = await ReadSnapshotAsync(file, ct);
        if (snapshot == null)
        {
            result.Error = error;
            return;
        }

        result.StoreKey = snapshot.StoreKey;
        var targetStore = await multiStoreService.GetStoreByKeyAsync(snapshot.StoreKey, ct);
        if (targetStore == null && (await multiStoreService.GetAllStoresAsync(includeInactive: true, ct)).Count > 0)
        {
            result.Error = $"'{result.FileName}' is for the store '{snapshot.StoreKey}', which does not exist on this site. " +
                           "Create the store with that key, then import again.";
            return;
        }

        using var storeScope = targetStore != null
            ? storeContext.BeginScope(targetStore.Id, targetStore.StoreKey, targetStore.IsDefault)
            : null;

        // All rights, whoever clicked: the person who can put files on the server and may use uSync decides what they say.
        var import = await configSyncService.ImportAsync(
            new ConfigSyncImportRequestDto
            {
                Snapshot = snapshot,
                DryRun = dryRun,
                Context = new ConfigSyncImportContext { Source = ConfigSyncImportSources.USync }
            },
            ct);
        if (!import.Success)
        {
            result.Error = $"'{result.FileName}' is not valid for the store '{snapshot.StoreKey}': " +
                           string.Join(" ", import.Messages.Select(m => m.Message));
            return;
        }

        result.Diff = import.ResultObject ?? new ConfigSyncDiffResultDto { DryRun = dryRun };
    }

    /// <summary>Reads a config file and checks it against its manifest. Returns either the snapshot or the reason why it is refused.</summary>
    private static async Task<(StoreConfigSnapshotDto? Snapshot, string? Error)> ReadSnapshotAsync(string file, CancellationToken ct)
    {
        const string exportAgain = "Export it again on the source site and copy both files.";
        var fileName = Path.GetFileName(file);
        var manifestFile = Path.ChangeExtension(file, ".config");
        var manifestName = Path.GetFileName(manifestFile);

        if (!File.Exists(file))
        {
            return (null, $"'{fileName}' is missing, but its manifest '{manifestName}' is there. Copy both files from the source site.");
        }

        if (!File.Exists(manifestFile))
        {
            return (null, $"'{fileName}' was not used because its manifest '{manifestName}' is missing. Copy both files from the source site.");
        }

        if (new FileInfo(file).Length > MaxConfigFileSizeBytes)
        {
            return (null, $"'{fileName}' is larger than the maximum of {MaxConfigFileSizeBytes} bytes. {exportAgain}");
        }

        if (new FileInfo(manifestFile).Length > MaxManifestFileSizeBytes)
        {
            return (null, $"'{manifestName}' is larger than the maximum of {MaxManifestFileSizeBytes} bytes. {exportAgain}");
        }

        XElement? info;
        try
        {
            info = ParseManifest(await File.ReadAllTextAsync(manifestFile, ct)).Root?.Element("Info");
        }
        catch (XmlException ex)
        {
            return (null, $"'{manifestName}' is not valid XML (line {ex.LineNumber}). {exportAgain}");
        }

        var json = await File.ReadAllTextAsync(file, ct);
        StoreConfigSnapshotDto? snapshot;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (ConfigSyncContentHash.HasDuplicateProperties(document.RootElement))
            {
                return (null, $"'{fileName}' was changed or damaged after it was exported: it has the same property twice. {exportAgain}");
            }

            // Releases up to 2.14.2 only wrote the hash of the text. It is used only when there is no content hash, so a
            // damaged new file cannot pass by the older rule.
            var contentHash = info?.Element(ContentHashElement);
            var textHash = info?.Element(TextHashElement)?.Value;
            if (contentHash == null && string.IsNullOrWhiteSpace(textHash))
            {
                return (null, $"'{manifestName}' has no hash, so '{fileName}' cannot be checked. {exportAgain}");
            }

            var isIntact = contentHash != null
                ? ConfigSyncContentHash.AreEqual(ConfigSyncContentHash.Compute(document.RootElement), contentHash.Value)
                : ConfigSyncContentHash.MatchesText(json, textHash!.Trim());
            if (!isIntact)
            {
                return (null, $"'{fileName}' was changed or damaged after it was exported: it does not match '{manifestName}'. {exportAgain}");
            }

            snapshot = document.Deserialize<StoreConfigSnapshotDto>(JsonOptions);
        }
        catch (JsonException ex)
        {
            return (null, $"'{fileName}' is not a valid config file (line {ex.LineNumber + 1}). {exportAgain}");
        }

        if (snapshot == null)
        {
            return (null, $"'{fileName}' is empty. {exportAgain}");
        }

        var manifestStoreKey = info?.Element("StoreKey")?.Value.Trim();
        return string.IsNullOrWhiteSpace(manifestStoreKey) ||
               string.Equals(manifestStoreKey, snapshot.StoreKey, StringComparison.OrdinalIgnoreCase)
            ? (snapshot, null)
            : (null, $"'{manifestName}' is for the store '{manifestStoreKey}', but '{fileName}' is for the store '{snapshot.StoreKey}'. {exportAgain}");
    }

    /// <summary>The folder can hold <c>.config</c> files of uSync itself when the site changed <c>FolderPath</c>.</summary>
    private static bool IsStoreManifest(string file)
    {
        try
        {
            return new FileInfo(file).Length <= MaxManifestFileSizeBytes &&
                   ParseManifest(File.ReadAllText(file)).Root?.Name.LocalName == ManifestRootElement;
        }
        catch (XmlException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It may be a store manifest, so it is reported like one. The other files still go on.
            return true;
        }
    }

    private static XDocument ParseManifest(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = MaxManifestFileSizeBytes
        });
        return XDocument.Load(reader);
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

        var contentHash = ConfigSyncContentHash.Compute(JsonSerializer.SerializeToElement(snapshot, JsonOptions));
        var configPath = Path.Combine(folder, $"{safeKey}.config");
        var xml = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(ManifestRootElement,
                new XAttribute("Alias", safeKey),
                new XAttribute("SchemaVersion", snapshot.SchemaVersion),
                new XElement("Info",
                    new XElement("StoreKey", snapshot.StoreKey),
                    new XElement("PayloadFile", $"{safeKey}.json"),
                    // Releases up to 2.14.2 read this one and ignore the content hash.
                    new XElement(TextHashElement, ConfigSyncContentHash.ComputeFromText(json)),
                    new XElement(ContentHashElement, contentHash),
                    new XElement("TaxGroupCount", snapshot.TaxGroups.Count),
                    new XElement("MarketCount", snapshot.Markets.Count),
                    new XElement("CustomStatusCount", snapshot.CustomOrderStatuses.Count),
                    new XElement("DocumentTemplateCount", snapshot.DocumentTemplates.Count),
                    new XElement("EmailTemplateCount", snapshot.EmailTemplates.Count))));

        await File.WriteAllTextAsync(configPath, xml.ToString().ReplaceLineEndings("\n"), Encoding.UTF8, ct);
        summary.WrittenFiles.Add(configPath);
    }

    private string ResolveFolderPath(string? folderOverride)
    {
        var rawPath = !string.IsNullOrWhiteSpace(folderOverride)
            ? folderOverride.Trim()
            : options.Value.FolderPath;

        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Contains('\0'))
        {
            throw new ArgumentException("Invalid uSync folder path.", nameof(folderOverride));
        }

        var rootFull = Path.GetFullPath(environment.ContentRootPath);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
        {
            rootFull += Path.DirectorySeparatorChar;
        }

        var combined = Path.IsPathRooted(rawPath)
            ? Path.GetFullPath(rawPath)
            : Path.GetFullPath(Path.Combine(rootFull, rawPath));

        // When a caller-supplied folderOverride is passed, enforce strict subdirectory containment inside ContentRootPath
        // so path traversal ("../../etc") or targeting the content root itself (".") cannot read/overwrite host files.
        if (!string.IsNullOrWhiteSpace(folderOverride))
        {
            var pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var normalizedCompare = combined.EndsWith(Path.DirectorySeparatorChar)
                ? combined
                : combined + Path.DirectorySeparatorChar;
            if (!normalizedCompare.StartsWith(rootFull, pathComparison) ||
                normalizedCompare.Equals(rootFull, pathComparison))
            {
                throw new ArgumentException(
                    "uSync folder override must be a subdirectory within the application content root.",
                    nameof(folderOverride));
            }
        }

        return combined;
    }

    private static string SanitizeFileName(string input)
    {
        var normalized = input.Trim().ToLowerInvariant();
        var sb = new StringBuilder(normalized.Length);
        var stripped = false;
        foreach (var ch in normalized)
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_')
            {
                sb.Append(ch);
            }
            else
            {
                stripped = true;
            }
        }

        var baseName = sb.Length > 0 ? sb.ToString() : "default";
        if (stripped)
        {
            var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..8].ToLowerInvariant();
            return $"{baseName}-{suffix}";
        }

        return baseName;
    }
}

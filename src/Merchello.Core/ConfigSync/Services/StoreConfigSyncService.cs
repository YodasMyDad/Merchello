using Merchello.Core.Accounting.Factories;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services.Interfaces;
using Merchello.Core.Auditing.Services.Parameters;
using Merchello.Core.Caching;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Models;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Markets.Factories;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.TaxGroup;
using Merchello.Core.Returns.Factories;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.ConfigSync.Services;

/// <summary>
/// Deterministic JSON export/import and dry-run diff engine for Merchello store configuration (P6.1).
/// Strictly excludes customer PII, orders/invoices/payments, and encrypted provider secrets.
/// </summary>
public class StoreConfigSyncService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IStoreContext? storeContext = null,
    ICacheService? cacheService = null,
    TaxGroupFactory? taxGroupFactory = null,
    MerchelloStoreFactory? storeFactory = null,
    MarketFactory? marketFactory = null,
    CustomOrderStatusFactory? customOrderStatusFactory = null,
    DocumentTemplateFactory? documentTemplateFactory = null,
    ReturnFactory? returnFactory = null,
    IEmailAttachmentResolver? emailAttachmentResolver = null,
    IEmailTemplateDiscoveryService? emailTemplateDiscoveryService = null,
    IAuditTrailService? auditTrailService = null,
    ILogger<StoreConfigSyncService>? logger = null,
    IMerchelloNotificationPublisher? notificationPublisher = null) : IStoreConfigSyncService
{
    /// <summary>An audit entry is read by a person. The counts in its description are complete.</summary>
    private const int MaxAuditedChanges = 500;

    public async Task<StoreConfigSnapshotDto> ExportAsync(CancellationToken ct = default)
    {
        var activeStoreId = storeContext?.CurrentStoreId is { } sid && sid != Guid.Empty ? sid : (Guid?)null;

        using var scope = efCoreScopeProvider.CreateScope();
        var snapshot = await scope.ExecuteWithContextAsync(async db =>
        {
            var store = activeStoreId.HasValue
                ? await db.MerchelloStores.AsNoTracking().FirstOrDefaultAsync(s => s.Id == activeStoreId.Value, ct)
                  ?? await db.MerchelloStores.AsNoTracking().FirstOrDefaultAsync(s => s.IsDefault, ct)
                  ?? await FirstStoreAsync(db, ct)
                : await db.MerchelloStores.AsNoTracking().FirstOrDefaultAsync(s => s.IsDefault, ct)
                  ?? await FirstStoreAsync(db, ct);

            var targetStoreId = store?.Id;
            var isDefault = store?.IsDefault ?? true;

            var taxGroups = await db.TaxGroups
                .AsNoTracking()
                .Include(tg => tg.Rates)
                .ToListAsync(ct);

            var markets = await db.Markets
                .AsNoTracking()
                .Include(m => m.Countries)
                .Where(m => !targetStoreId.HasValue || m.StoreId == targetStoreId || (isDefault && m.StoreId == null))
                .ToListAsync(ct);

            var customStatuses = await db.CustomOrderStatuses
                .AsNoTracking()
                .Where(c => !targetStoreId.HasValue || c.StoreId == targetStoreId || (isDefault && c.StoreId == null))
                .ToListAsync(ct);

            var returnReasons = await db.ReturnReasons
                .AsNoTracking()
                .Where(r => !targetStoreId.HasValue || r.StoreId == targetStoreId || (isDefault && r.StoreId == null))
                .ToListAsync(ct);

            var documentTemplates = await db.DocumentTemplates
                .AsNoTracking()
                .Where(d => !targetStoreId.HasValue || d.StoreId == targetStoreId || (isDefault && d.StoreId == null))
                .ToListAsync(ct);

            var emailTemplates = await db.EmailConfigurations
                .AsNoTracking()
                .Where(e => !targetStoreId.HasValue || e.StoreId == targetStoreId || (isDefault && e.StoreId == null))
                .ToListAsync(ct);

            // Non-secret provider metadata only — SettingsJson is NEVER read or exported!
            var providers = await db.ProviderConfigurations
                .AsNoTracking()
                .Where(p => !targetStoreId.HasValue || p.StoreId == targetStoreId || (isDefault && p.StoreId == null))
                .ToListAsync(ct);

            return new StoreConfigSnapshotDto
            {
                SchemaVersion = "1.0",
                ExportedAtUtc = DateTime.UtcNow,
                StoreKey = store?.StoreKey ?? "default",
                StoreSettings = ConfigSyncMapper.ToDto(store),
                TaxGroups = ConfigSyncMapper.Sort(taxGroups).Select(ConfigSyncMapper.ToDto).ToList(),
                Markets = ConfigSyncMapper.Sort(markets).Select(ConfigSyncMapper.ToDto).ToList(),
                CustomOrderStatuses = ConfigSyncMapper.Sort(customStatuses).Select(ConfigSyncMapper.ToDto).ToList(),
                ReturnReasons = ConfigSyncMapper.Sort(returnReasons).Select(ConfigSyncMapper.ToDto).ToList(),
                DocumentTemplates = ConfigSyncMapper.Sort(documentTemplates).Select(ConfigSyncMapper.ToDto).ToList(),
                EmailTemplates = ConfigSyncMapper.Sort(emailTemplates).Select(ConfigSyncMapper.ToDto).ToList(),
                ProviderMetadata = ConfigSyncMapper.Sort(providers).Select(ConfigSyncMapper.ToDto).ToList()
            };
        });
        scope.Complete();
        return snapshot;
    }

    public async Task<ConfigSyncDiffResultDto> PreviewDiffAsync(
        ConfigSyncImportRequestDto request,
        CancellationToken ct = default)
    {
        var (result, importer) = await RunAsync(ToDryRun(request), ct);
        var diff = importer?.Report ?? new ConfigSyncDiffResultDto { DryRun = true };
        diff.Errors = GetErrors(result);
        return diff;
    }

    public async Task<CrudResult<ConfigSyncDiffResultDto>> ImportAsync(
        ConfigSyncImportRequestDto request,
        CancellationToken ct = default)
    {
        if (request.DryRun)
        {
            return (await RunAsync(request, ct)).Result;
        }

        CrudResult<ConfigSyncDiffResultDto> result;
        ConfigSyncImporter? importer;
        try
        {
            (result, importer) = await RunAsync(request, ct);
        }
        catch (Exception ex)
        {
            await AuditAsync(request, importer: null, [$"An unexpected error happened ({ex.GetType().Name})."]);
            throw;
        }

        try
        {
            if (result.Success && importer != null)
            {
                await ClearCachesAsync(importer);
                await PublishAsync(importer);
                LogWarnings(request, importer);
            }
        }
        finally
        {
            await AuditAsync(request, importer, GetErrors(result));
        }

        return result;
    }

    /// <summary>
    /// The one path of a preview and an import. They differ in one thing: the import saves. When there is an error nothing
    /// is saved, not even the parts of the file without one.
    /// </summary>
    private async Task<(CrudResult<ConfigSyncDiffResultDto> Result, ConfigSyncImporter? Importer)> RunAsync(
        ConfigSyncImportRequestDto request,
        CancellationToken ct)
    {
        var result = new CrudResult<ConfigSyncDiffResultDto>();
        if (request.Snapshot == null)
        {
            result.AddErrorMessage("Snapshot payload is required.");
            return (result, null);
        }

        if (storeContext is { IsAllStoresScope: true })
        {
            result.AddErrorMessage("Cannot import store configuration while 'All Stores' is selected. Select a specific store first.");
            return (result, null);
        }

        var activeStoreId = storeContext?.CurrentStoreId is { } id && id != Guid.Empty ? id : (Guid?)null;
        ConfigSyncImporter? importer = null;
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            if (request.DryRun)
            {
                importer = await scope.ExecuteWithContextAsync(db => ApplyAsync(db, request, activeStoreId, ct));
            }
            else
            {
                await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    importer = await ApplyAsync(db, request, activeStoreId, ct);
                    if (importer.Errors.Count == 0)
                    {
                        await db.SaveChangesAsync(ct);
                    }
                }, ct);
            }

            // A preview has nothing to undo. Without this, a scope around it would be rolled back.
            if (request.DryRun || importer is { Errors.Count: 0 })
            {
                scope.Complete();
            }
        }
        catch (DbUpdateException ex)
        {
            logger?.LogError(ex, "The database refused the Merchello configuration import for store {StoreKey}.", importer?.StoreKey);
            result.AddErrorMessage("The database refused the import, so nothing was changed. The Umbraco log has the details.");
        }

        result.Messages.AddRange(importer?.Errors ?? []);
        if (result.Success)
        {
            result.ResultObject = importer?.Report;
        }

        return (result, importer);
    }

    private async Task<ConfigSyncImporter> ApplyAsync(
        MerchelloDbContext db,
        ConfigSyncImportRequestDto request,
        Guid? activeStoreId,
        CancellationToken ct)
    {
        var importer = new ConfigSyncImporter(
            db,
            request,
            new ConfigSyncFactories(
                taxGroupFactory ?? new TaxGroupFactory(),
                storeFactory ?? new MerchelloStoreFactory(),
                marketFactory ?? new MarketFactory(),
                customOrderStatusFactory ?? new CustomOrderStatusFactory(),
                documentTemplateFactory ?? new DocumentTemplateFactory(),
                returnFactory ?? new ReturnFactory()),
            emailAttachmentResolver,
            emailTemplateDiscoveryService,
            ct);
        await importer.RunAsync(activeStoreId);
        if (request.DryRun || importer.Errors.Count > 0)
        {
            // Otherwise a scope around this one could save what was only tried out.
            db.ChangeTracker.Clear();
        }

        return importer;
    }

    /// <summary>
    /// Runs after the commit, so it no longer stops when the caller goes away: other servers would keep the old settings.
    /// </summary>
    private async Task ClearCachesAsync(ConfigSyncImporter importer)
    {
        MerchelloStoreSettingsService.ClearRuntimeSnapshotCache(importer.StoreKey);
        if (cacheService == null)
        {
            return;
        }

        List<string> tags =
        [
            Constants.CacheTags.StoreSettings,
            Constants.CacheTags.StoreDirectory,
            Constants.CacheTags.Markets,
            Constants.CacheTags.Tax,
            Constants.CacheTags.Catalog,
            Constants.CacheTags.Reviews
        ];
        if (importer.HasStoreSettingsChange)
        {
            tags.Add("protocols");
        }

        if (importer.HasCurrencyChange)
        {
            tags.Add(Constants.CacheTags.ExchangeRates);
        }

        if (importer.StoreId is { } storeId && storeId != Guid.Empty)
        {
            tags.Add(StoreCacheKeyHelper.BuildStoreTag(storeId));
        }

        foreach (var tag in tags)
        {
            await cacheService.RemoveByTagAsync(tag, CancellationToken.None);
        }
    }

    /// <summary>
    /// Announces changed tax groups as a save by hand does. The cancelable notifications before a save are left out: a
    /// preview cannot ask handlers whether they would refuse, so it could not show that error.
    /// </summary>
    private async Task PublishAsync(ConfigSyncImporter importer)
    {
        if (notificationPublisher == null)
        {
            return;
        }

        foreach (var (group, isNew) in importer.ChangedTaxGroups)
        {
            try
            {
                await (isNew
                    ? notificationPublisher.PublishAsync(new TaxGroupCreatedNotification(group), CancellationToken.None)
                    : notificationPublisher.PublishAsync(new TaxGroupSavedNotification(group), CancellationToken.None));
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "A handler failed after the Merchello configuration import changed tax group {TaxGroupId}.", group.Id);
            }
        }
    }

    /// <summary>uSync and Deploy log the warnings themselves, with the name of the file or store.</summary>
    private void LogWarnings(ConfigSyncImportRequestDto request, ConfigSyncImporter importer)
    {
        if (request.Context?.Source is ConfigSyncImportSources.USync or ConfigSyncImportSources.Deploy)
        {
            return;
        }

        foreach (var warning in importer.Report.Warnings)
        {
            logger?.LogWarning("Merchello configuration import for store {StoreKey}: {Warning}", importer.StoreKey, warning);
        }
    }

    /// <summary>Writes one entry per import, also when it failed or changed nothing. The import itself never fails on this.</summary>
    private async Task AuditAsync(ConfigSyncImportRequestDto request, ConfigSyncImporter? importer, List<string> errors)
    {
        if (auditTrailService == null)
        {
            return;
        }

        var succeeded = errors.Count == 0;
        var changes = succeeded ? importer?.Changes ?? [] : [];
        var storeId = importer?.StoreId ?? storeContext?.CurrentStoreId;
        try
        {
            await auditTrailService.LogAsync(
                new LogAuditEntryParameters
                {
                    StoreId = storeId,
                    EntityType = "StoreConfiguration",
                    EntityId = storeId ?? Guid.Empty,
                    EntityReference = importer?.StoreKey ?? storeContext?.CurrentStoreKey ?? request.Snapshot?.StoreKey,
                    Action = changes.Count > 0 ? AuditAction.Updated : AuditAction.Custom,
                    ActionDescription = succeeded
                        ? $"Configuration import succeeded: {importer?.Report.CreateCount ?? 0} created, " +
                          $"{importer?.Report.UpdateCount ?? 0} updated, {importer?.Report.UnchangedCount ?? 0} unchanged."
                        : $"Configuration import failed, nothing was changed: {string.Join(" ", errors)}",
                    Changes = changes.Take(MaxAuditedChanges).ToList(),
                    Source = request.Context?.Source
                },
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "The Merchello configuration import could not be written to the audit trail.");
        }
    }

    private static List<string> GetErrors(CrudResult<ConfigSyncDiffResultDto> result) =>
        result.Messages.Select(m => m.Message ?? string.Empty).ToList();

    private static ConfigSyncImportRequestDto ToDryRun(ConfigSyncImportRequestDto request) => new()
    {
        Snapshot = request.Snapshot,
        DryRun = true,
        IncludeStoreSettings = request.IncludeStoreSettings,
        IncludeTaxGroups = request.IncludeTaxGroups,
        IncludeMarkets = request.IncludeMarkets,
        IncludeCustomOrderStatuses = request.IncludeCustomOrderStatuses,
        IncludeReturnReasons = request.IncludeReturnReasons,
        IncludeDocumentTemplates = request.IncludeDocumentTemplates,
        IncludeEmailTemplates = request.IncludeEmailTemplates,
        Context = request.Context
    };

    private static Task<MerchelloStore?> FirstStoreAsync(MerchelloDbContext db, CancellationToken ct) => db.MerchelloStores
        .AsNoTracking()
        .OrderBy(s => s.SortOrder)
        .ThenBy(s => s.StoreKey)
        .FirstOrDefaultAsync(ct);
}

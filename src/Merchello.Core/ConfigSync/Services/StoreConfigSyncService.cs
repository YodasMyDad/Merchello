using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Caching;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Markets.Factories;
using Merchello.Core.Markets.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Returns.Factories;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.ConfigSync.Services;

/// <summary>
/// Deterministic JSON export/import and dry-run diff engine for Merchello store configuration (P6.1).
/// Strictly excludes customer PII, orders/invoices/payments, and encrypted provider secrets.
/// </summary>
public partial class StoreConfigSyncService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IStoreContext? storeContext = null,
    ICacheService? cacheService = null,
    TaxGroupFactory? taxGroupFactory = null,
    MerchelloStoreFactory? storeFactory = null,
    MarketFactory? marketFactory = null,
    CustomOrderStatusFactory? customOrderStatusFactory = null,
    DocumentTemplateFactory? documentTemplateFactory = null,
    ReturnFactory? returnFactory = null) : IStoreConfigSyncService
{
    [GeneratedRegex(@"^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$", RegexOptions.Compiled)]
    private static partial Regex HexColorRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9\s,'-]+$", RegexOptions.Compiled)]
    private static partial Regex SafeFontFamilyRegex();
    public async Task<StoreConfigSnapshotDto> ExportAsync(CancellationToken ct = default)
    {
        var activeStoreId = storeContext?.CurrentStoreId is { } sid && sid != Guid.Empty ? sid : (Guid?)null;

        using var scope = efCoreScopeProvider.CreateScope();
        var snapshot = await scope.ExecuteWithContextAsync(async db =>
        {
            var store = activeStoreId.HasValue
                ? await db.MerchelloStores.AsNoTracking().FirstOrDefaultAsync(s => s.Id == activeStoreId.Value, ct)
                  ?? await db.MerchelloStores.AsNoTracking().FirstOrDefaultAsync(s => s.IsDefault, ct)
                  ?? await db.MerchelloStores.AsNoTracking().FirstOrDefaultAsync(ct)
                : await db.MerchelloStores.AsNoTracking().FirstOrDefaultAsync(s => s.IsDefault, ct)
                  ?? await db.MerchelloStores.AsNoTracking().FirstOrDefaultAsync(ct);

            var targetStoreId = store?.Id;
            var isDefault = store?.IsDefault ?? true;

            var taxGroups = await db.TaxGroups
                .AsNoTracking()
                .Include(tg => tg.Rates)
                .OrderBy(tg => tg.Name)
                .ThenBy(tg => tg.Id)
                .ToListAsync(ct);

            var markets = await db.Markets
                .AsNoTracking()
                .Include(m => m.Countries)
                .Where(m => !targetStoreId.HasValue || m.StoreId == targetStoreId || (isDefault && m.StoreId == null))
                .OrderBy(m => m.SortOrder)
                .ThenBy(m => m.Alias)
                .ToListAsync(ct);

            var customStatuses = await db.CustomOrderStatuses
                .AsNoTracking()
                .Where(c => !targetStoreId.HasValue || c.StoreId == targetStoreId || (isDefault && c.StoreId == null))
                .OrderBy(c => c.SortOrder)
                .ThenBy(c => c.Alias)
                .ToListAsync(ct);

            var returnReasons = await db.ReturnReasons
                .AsNoTracking()
                .Where(r => !targetStoreId.HasValue || r.StoreId == targetStoreId || (isDefault && r.StoreId == null))
                .OrderBy(r => r.SortOrder)
                .ThenBy(r => r.Name)
                .ToListAsync(ct);

            var documentTemplates = await db.DocumentTemplates
                .AsNoTracking()
                .Where(d => !targetStoreId.HasValue || d.StoreId == targetStoreId || (isDefault && d.StoreId == null))
                .OrderBy(d => d.SortOrder)
                .ThenBy(d => d.Alias)
                .ToListAsync(ct);

            var emailTemplates = await db.EmailConfigurations
                .AsNoTracking()
                .Where(e => !targetStoreId.HasValue || e.StoreId == targetStoreId || (isDefault && e.StoreId == null))
                .OrderBy(e => e.Topic)
                .ThenBy(e => e.Name)
                .ToListAsync(ct);

            // Non-secret provider metadata only — SettingsJson is NEVER read or exported!
            var providers = await db.ProviderConfigurations
                .AsNoTracking()
                .Where(p => !targetStoreId.HasValue || p.StoreId == targetStoreId || (isDefault && p.StoreId == null))
                .OrderBy(p => p.SortOrder)
                .ThenBy(p => p.ProviderKey)
                .ToListAsync(ct);

            return new StoreConfigSnapshotDto
            {
                SchemaVersion = "1.0",
                ExportedAtUtc = DateTime.UtcNow,
                StoreKey = store?.StoreKey ?? "default",
                StoreSettings = new StoreConfigSettingsSnapshotDto
                {
                    StoreKey = store?.StoreKey ?? "default",
                    DisplayName = store?.DisplayName,
                    StoreCurrencyCode = store?.StoreCurrencyCode ?? "USD",
                    DefaultShippingCountry = store?.DefaultShippingCountry ?? "US",
                    DisplayPricesIncTax = store?.DisplayPricesIncTax ?? false,
                    PricesIncludeTax = store?.PricesIncludeTax ?? false,
                    ShippingPricesIncludeTax = store?.ShippingPricesIncludeTax ?? false,
                    FreezeBasketPrices = store?.FreezeBasketPrices ?? false,
                    PriceFreezeDurationMinutes = store?.PriceFreezeDurationMinutes ?? 1440,
                    EnableCrossBorderDynamicVat = store?.EnableCrossBorderDynamicVat ?? false,
                    HomeTaxCountryCode = store?.HomeTaxCountryCode,
                    ShowStockLevels = store?.ShowStockLevels ?? false,
                    LowStockThreshold = store?.LowStockThreshold ?? 5,
                    InvoiceNumberPrefix = store?.InvoiceNumberPrefix ?? "INV-",
                    InvoiceNumberTemplate = store?.InvoiceNumberTemplate,
                    OrderRoundingMode = (store?.OrderRoundingMode ?? OrderRoundingMode.Default).ToString(),
                    DiscountSelectionMode = (store?.DiscountSelectionMode ?? DiscountSelectionMode.Priority).ToString(),
                    TaxCalculationSource = (store?.TaxCalculationSource ?? TaxCalculationSource.Destination).ToString(),
                    MeasurementSystem = (store?.MeasurementSystem ?? MeasurementSystem.Metric).ToString(),
                    StoreMode = (store?.StoreMode ?? StoreMode.Simple).ToString(),
                    HeadlessCatalogRequireApiKey = store?.HeadlessCatalogRequireApiKey ?? false,
                    Checkout = NormalizeCheckoutSettings(store?.Checkout),
                    Policies = NormalizePoliciesSettings(store?.Policies),
                    AbandonedCheckout = NormalizeAbandonedCheckoutSettings(store?.AbandonedCheckout),
                    InvoiceReminders = NormalizeInvoiceRemindersSettings(store?.InvoiceReminders),
                    Reviews = store?.Reviews ?? new MerchelloStoreReviewsSettings(),
                    Returns = store?.Returns ?? new MerchelloStoreReturnsSettings(),
                    BackInStock = store?.BackInStock ?? new MerchelloStoreBackInStockSettings(),
                    EmailBranding = BuildEmailBrandingSnapshot(store?.Email)
                },
                TaxGroups = taxGroups.Select(tg => new ConfigSyncTaxGroupDto
                {
                    Id = tg.Id,
                    Name = tg.Name ?? string.Empty,
                    TaxPercentage = tg.TaxPercentage,
                    Rates = tg.Rates
                        .OrderBy(r => r.CountryCode)
                        .ThenBy(r => r.RegionCode)
                        .Select(r => new ConfigSyncTaxGroupRateDto
                        {
                            Id = r.Id,
                            CountryCode = r.CountryCode,
                            RegionCode = r.RegionCode,
                            TaxPercentage = r.TaxPercentage
                        })
                        .ToList()
                }).ToList(),
                Markets = markets.Select(m => new ConfigSyncMarketDto
                {
                    Id = m.Id,
                    Alias = m.Alias,
                    Name = m.Name,
                    CountryCodes = m.Countries.Select(c => c.CountryCode).OrderBy(c => c).ToList(),
                    CurrencyCode = m.CurrencyCode,
                    DefaultCulture = m.DefaultCulture,
                    PriceAdjustmentPercent = m.PercentageAdjustment,
                    RoundingRule = m.RoundingRule.ToString(),
                    PricesIncludeTax = m.PricesIncludeTax,
                    IsDefault = m.IsDefault,
                    IsActive = m.IsActive,
                    SortOrder = m.SortOrder
                }).ToList(),
                CustomOrderStatuses = customStatuses.Select(c => new ConfigSyncCustomOrderStatusDto
                {
                    Id = c.Id,
                    Alias = c.Alias,
                    Name = c.Name,
                    ColorHex = c.ColorHex,
                    MappedOrderStatus = c.MappedOrderStatus.ToString(),
                    SortOrder = c.SortOrder,
                    IsActive = c.IsActive,
                    TriggerEmailTopic = c.TriggerEmailTopic,
                    TriggerWebhookTopic = c.TriggerWebhookTopic
                }).ToList(),
                ReturnReasons = returnReasons.Select(r => new ConfigSyncReturnReasonDto
                {
                    Id = r.Id,
                    Name = r.Name,
                    Description = r.Description,
                    RequiresCustomerComment = r.RequiresCustomerComment,
                    IsActive = r.IsActive,
                    SortOrder = r.SortOrder
                }).ToList(),
                DocumentTemplates = documentTemplates.Select(d => new ConfigSyncDocumentTemplateDto
                {
                    Id = d.Id,
                    Alias = d.Alias,
                    Name = d.Name,
                    Description = d.Description,
                    TemplateType = d.TemplateType.ToString(),
                    EntityType = d.EntityType.ToString(),
                    OutputFormat = d.OutputFormat.ToString(),
                    ViewPath = d.ViewPath,
                    TemplateContent = d.TemplateContent,
                    PdfSettings = d.PdfSettings,
                    IsDefault = d.IsDefault,
                    IsEnabled = d.IsEnabled,
                    SortOrder = d.SortOrder
                }).ToList(),
                EmailTemplates = emailTemplates.Select(e => new ConfigSyncEmailTemplateDto
                {
                    Id = e.Id,
                    Name = e.Name,
                    Topic = e.Topic,
                    Enabled = e.Enabled,
                    TemplatePath = e.TemplatePath,
                    ToExpression = e.ToExpression,
                    CcExpression = e.CcExpression,
                    BccExpression = e.BccExpression,
                    FromExpression = e.FromExpression,
                    ReplyToExpression = e.ReplyToExpression,
                    SubjectExpression = e.SubjectExpression,
                    Description = e.Description,
                    UseCustomCopy = e.UseCustomCopy,
                    HeadingExpression = e.HeadingExpression,
                    BodyContent = e.BodyContent,
                    CtaLabelExpression = e.CtaLabelExpression,
                    CtaUrlExpression = e.CtaUrlExpression,
                    FooterCopyExpression = e.FooterCopyExpression,
                    IncludeOrderSummary = e.IncludeOrderSummary
                }).ToList(),
                ProviderMetadata = providers.Select(p => new ConfigSyncProviderMetadataDto
                {
                    ProviderType = p.GetType().Name,
                    ProviderKey = p.ProviderKey,
                    DisplayName = p.DisplayName ?? p.ProviderKey,
                    IsEnabled = p.IsEnabled,
                    IsTestMode = p is PaymentProviderSetting pps && pps.IsTestMode,
                    SortOrder = p.SortOrder
                }).ToList()
            };
        });
        scope.Complete();
        return snapshot;
    }

    public async Task<ConfigSyncDiffResultDto> PreviewDiffAsync(
        ConfigSyncImportRequestDto request,
        CancellationToken ct = default)
    {
        var dryRequest = new ConfigSyncImportRequestDto
        {
            Snapshot = request.Snapshot,
            DryRun = true,
            IncludeStoreSettings = request.IncludeStoreSettings,
            IncludeTaxGroups = request.IncludeTaxGroups,
            IncludeMarkets = request.IncludeMarkets,
            IncludeCustomOrderStatuses = request.IncludeCustomOrderStatuses,
            IncludeReturnReasons = request.IncludeReturnReasons,
            IncludeDocumentTemplates = request.IncludeDocumentTemplates,
            IncludeEmailTemplates = request.IncludeEmailTemplates
        };

        var result = await ExecuteSyncAsync(dryRequest, persist: false, ct);
        return result.ResultObject ?? new ConfigSyncDiffResultDto { DryRun = true };
    }

    public Task<CrudResult<ConfigSyncDiffResultDto>> ImportAsync(
        ConfigSyncImportRequestDto request,
        CancellationToken ct = default)
    {
        return ExecuteSyncAsync(request, persist: !request.DryRun, ct);
    }

    private async Task<CrudResult<ConfigSyncDiffResultDto>> ExecuteSyncAsync(
        ConfigSyncImportRequestDto request,
        bool persist,
        CancellationToken ct)
    {
        var crud = new CrudResult<ConfigSyncDiffResultDto>();
        if (request.Snapshot == null)
        {
            crud.AddErrorMessage("Snapshot payload is required.");
            return crud;
        }

        var snapshot = request.Snapshot;

        // Validate security-sensitive paths and numeric bounds before opening a write scope
        if (request.IncludeTaxGroups && snapshot.TaxGroups is { Count: > 0 })
        {
            foreach (var tg in snapshot.TaxGroups)
            {
                if (tg.TaxPercentage < 0m || tg.TaxPercentage > 100m ||
                    tg.Rates.Any(r => r.TaxPercentage < 0m || r.TaxPercentage > 100m))
                {
                    crud.AddErrorMessage($"Invalid tax percentage in tax group '{tg.Name}'. Values must be between 0 and 100.");
                    return crud;
                }
            }
        }

        if (request.IncludeDocumentTemplates && snapshot.DocumentTemplates is { Count: > 0 })
        {
            foreach (var dDto in snapshot.DocumentTemplates)
            {
                if (string.IsNullOrWhiteSpace(dDto.Alias) || dDto.Alias.Trim().Length > 100 ||
                    !dDto.Alias.Trim().All(c => char.IsLetterOrDigit(c) || c is '-' or '_'))
                {
                    crud.AddErrorMessage($"Invalid DocumentTemplate alias '{dDto.Alias}'. Aliases may contain only letters, digits, hyphens, and underscores.");
                    return crud;
                }

                if (!Enum.TryParse<DocumentTemplateType>(dDto.TemplateType, true, out var parsedType))
                {
                    crud.AddErrorMessage($"Invalid DocumentTemplate TemplateType '{dDto.TemplateType}' for template '{dDto.Alias}'.");
                    return crud;
                }

                if (!Enum.TryParse<DocumentOutputFormat>(dDto.OutputFormat, true, out var parsedFormat))
                {
                    crud.AddErrorMessage($"Invalid DocumentTemplate OutputFormat '{dDto.OutputFormat}' for template '{dDto.Alias}'.");
                    return crud;
                }

                if (!DocumentTemplateService.ValidateTemplateFields(
                        parsedType,
                        parsedFormat,
                        dDto.ViewPath,
                        dDto.TemplateContent,
                        dDto.PdfSettings,
                        msg => crud.AddErrorMessage($"DocumentTemplate '{dDto.Alias}': {msg}")))
                {
                    return crud;
                }
            }
        }

        if (request.IncludeEmailTemplates && snapshot.EmailTemplates is { Count: > 0 })
        {
            foreach (var eDto in snapshot.EmailTemplates)
            {
                if (!IsSafeEmailTemplatePath(eDto.TemplatePath))
                {
                    crud.AddErrorMessage($"Unsafe EmailTemplate TemplatePath '{eDto.TemplatePath}' for template '{eDto.Name}'.");
                    return crud;
                }

                if (!EmailConfigurationService.ValidateCustomCopyFieldLimits(
                        eDto.HeadingExpression,
                        eDto.BodyContent,
                        eDto.CtaLabelExpression,
                        eDto.CtaUrlExpression,
                        eDto.FooterCopyExpression,
                        msg => crud.AddErrorMessage($"EmailTemplate '{eDto.Name}': {msg}")))
                {
                    return crud;
                }
            }
        }

        if (persist && storeContext is { IsAllStoresScope: true })
        {
            crud.AddErrorMessage("Cannot import store configuration while 'All Stores' is selected. Select a specific store first.");
            return crud;
        }

        var activeStoreId = storeContext?.CurrentStoreId is { } sid && sid != Guid.Empty ? sid : (Guid?)null;
        Guid? syncedStoreId = null;
        var currencyChanged = false;
        var storeSettingsChanged = false;
        string? syncedStoreKey = null;
        ConfigSyncDiffResultDto diff;

        async Task<ConfigSyncDiffResultDto> EvaluateAndStageAsync(MerchelloDbContext db)
        {
                var report = new ConfigSyncDiffResultDto { DryRun = !persist };

                MerchelloStore? store;
                if (activeStoreId.HasValue)
                {
                    store = await db.MerchelloStores.FirstOrDefaultAsync(s => s.Id == activeStoreId.Value, ct);
                    if (store == null)
                    {
                        crud.AddErrorMessage($"Active store '{activeStoreId.Value}' was not found.");
                        return report;
                    }
                }
                else
                {
                    store = await db.MerchelloStores.FirstOrDefaultAsync(s => s.IsDefault, ct)
                        ?? await db.MerchelloStores.FirstOrDefaultAsync(ct);
                }

                var scopedStoreId = store?.Id;
                var scopedStoreIsDefault = store?.IsDefault ?? true;
                syncedStoreId = scopedStoreId;
                syncedStoreKey = store?.StoreKey;

                if (store != null)
                {
                    var normalizedActiveKey = string.IsNullOrWhiteSpace(store.StoreKey) ? "default" : store.StoreKey.Trim();
                    if (!string.IsNullOrWhiteSpace(snapshot.StoreKey) &&
                        !string.Equals(snapshot.StoreKey.Trim(), normalizedActiveKey, StringComparison.OrdinalIgnoreCase))
                    {
                        crud.AddErrorMessage(
                            $"Configuration snapshot targets store '{snapshot.StoreKey.Trim()}', which does not match active store '{normalizedActiveKey}'.");
                        return report;
                    }

                    if (request.IncludeStoreSettings &&
                        snapshot.StoreSettings != null &&
                        !string.IsNullOrWhiteSpace(snapshot.StoreSettings.StoreKey) &&
                        !string.Equals(snapshot.StoreSettings.StoreKey.Trim(), normalizedActiveKey, StringComparison.OrdinalIgnoreCase))
                    {
                        crud.AddErrorMessage(
                            $"Store settings snapshot targets store '{snapshot.StoreSettings.StoreKey.Trim()}', which does not match active store '{normalizedActiveKey}'.");
                        return report;
                    }
                }

                // 1. Store settings
                if (request.IncludeStoreSettings && snapshot.StoreSettings != null)
                {
                    var sDto = snapshot.StoreSettings;
                    var allowedStoreHosts = await ResolveAllowedStoreHostsAsync(db, store, ct);
                    if (!ValidateStoreSettingsSnapshot(sDto, allowedStoreHosts, crud))
                    {
                        return report;
                    }

                    if (store == null)
                    {
                        report.Items.Add(new ConfigSyncDiffItemDto
                        {
                            EntityType = "StoreSettings",
                            EntityKey = sDto.StoreKey,
                            DisplayName = sDto.DisplayName ?? sDto.StoreKey,
                            ChangeType = "Create",
                            Summary = $"Create store '{sDto.StoreKey}' ({sDto.StoreCurrencyCode})"
                        });

                        if (persist)
                        {
                            var effectiveStoreFactory = storeFactory ?? new MerchelloStoreFactory();
                            var storeKey = string.IsNullOrWhiteSpace(sDto.StoreKey) ? "default" : sDto.StoreKey.Trim();
                            store = effectiveStoreFactory.CreateStore(
                                storeKey: storeKey,
                                displayName: sDto.DisplayName ?? storeKey,
                                storeCurrencyCode: sDto.StoreCurrencyCode,
                                defaultShippingCountry: sDto.DefaultShippingCountry,
                                isDefault: true);
                            ApplyStoreSettings(store, sDto);
                            db.MerchelloStores.Add(store);
                            scopedStoreId = store.Id;
                            syncedStoreKey = store.StoreKey;
                            storeSettingsChanged = true;
                            currencyChanged = true;
                        }
                    }
                    else
                    {
                        var incomingCurrency = string.IsNullOrWhiteSpace(sDto.StoreCurrencyCode)
                            ? store.StoreCurrencyCode
                            : sDto.StoreCurrencyCode.Trim().ToUpperInvariant();
                        var isCurrencyChanging = !string.Equals(
                            store.StoreCurrencyCode,
                            incomingCurrency,
                            StringComparison.OrdinalIgnoreCase);

                        if (isCurrencyChanging)
                        {
                            var hasInvoices = store.IsDefault
                                ? await db.Invoices.AsNoTracking().AnyAsync(i => i.StoreId == null || i.StoreId == store.Id, ct)
                                : await db.Invoices.AsNoTracking().AnyAsync(i => i.StoreId == store.Id, ct);

                            if (hasInvoices)
                            {
                                crud.AddErrorMessage("Store currency cannot be changed after orders have been created.");
                                return report;
                            }
                        }

                        var changed = IsStoreSettingsChanged(store, sDto);
                        report.Items.Add(new ConfigSyncDiffItemDto
                        {
                            EntityType = "StoreSettings",
                            EntityKey = store.StoreKey,
                            DisplayName = sDto.DisplayName ?? store.StoreKey,
                            ChangeType = changed ? "Update" : "Unchanged",
                            Summary = changed ? "Update store calculation/display settings" : "No changes"
                        });

                        if (persist && changed)
                        {
                            ApplyStoreSettings(store, sDto);
                            store.DateUpdatedUtc = DateTime.UtcNow;
                            syncedStoreKey = store.StoreKey;
                            storeSettingsChanged = true;
                            if (isCurrencyChanging)
                            {
                                currencyChanged = true;
                            }
                        }
                    }
                }

                // 2. Tax Groups + Rates
                if (request.IncludeTaxGroups && snapshot.TaxGroups is { Count: > 0 })
                {
                    var existingGroups = await db.TaxGroups.Include(tg => tg.Rates).ToListAsync(ct);
                    foreach (var tgDto in snapshot.TaxGroups)
                    {
                        var existing = existingGroups.FirstOrDefault(g =>
                            g.Id == tgDto.Id ||
                            (!string.IsNullOrWhiteSpace(tgDto.Name) &&
                             string.Equals(g.Name, tgDto.Name, StringComparison.OrdinalIgnoreCase)));

                        if (existing == null)
                        {
                            report.Items.Add(new ConfigSyncDiffItemDto
                            {
                                EntityType = "TaxGroup",
                                EntityKey = tgDto.Id != Guid.Empty ? tgDto.Id.ToString() : tgDto.Name,
                                DisplayName = tgDto.Name,
                                ChangeType = "Create",
                                Summary = $"Default rate {tgDto.TaxPercentage}%, {tgDto.Rates.Count} regional rate(s)"
                            });

                            if (persist)
                            {
                                var created = (taxGroupFactory ?? new TaxGroupFactory()).Create(tgDto.Name, tgDto.TaxPercentage);
                                created.Id = tgDto.Id != Guid.Empty && !await db.TaxGroups.AnyAsync(g => g.Id == tgDto.Id, ct)
                                    ? tgDto.Id
                                    : GuidExtensions.NewSequentialGuid;
                                var allocatedRateIds = new HashSet<Guid>();
                                var createdRates = new List<TaxGroupRate>(tgDto.Rates.Count);
                                foreach (var r in tgDto.Rates)
                                {
                                    var candidateRateId = r.Id != Guid.Empty &&
                                                          allocatedRateIds.Add(r.Id) &&
                                                          !await db.TaxGroupRates.AnyAsync(existingRate => existingRate.Id == r.Id, ct)
                                        ? r.Id
                                        : GuidExtensions.NewSequentialGuid;
                                    allocatedRateIds.Add(candidateRateId);
                                    createdRates.Add(new TaxGroupRate
                                    {
                                        Id = candidateRateId,
                                        TaxGroupId = created.Id,
                                        CountryCode = r.CountryCode.ToUpperInvariant(),
                                        RegionCode = r.RegionCode,
                                        TaxPercentage = r.TaxPercentage
                                    });
                                }

                                created.Rates = createdRates;
                                db.TaxGroups.Add(created);
                                existingGroups.Add(created);
                            }
                        }
                        else
                        {
                            var ratesChanged = AreTaxGroupRatesChanged(existing.Rates, tgDto.Rates);
                            var changed = existing.TaxPercentage != tgDto.TaxPercentage ||
                                          !string.Equals(existing.Name, tgDto.Name, StringComparison.Ordinal) ||
                                          ratesChanged;
                            report.Items.Add(new ConfigSyncDiffItemDto
                            {
                                EntityType = "TaxGroup",
                                EntityKey = existing.Id.ToString(),
                                DisplayName = tgDto.Name,
                                ChangeType = changed ? "Update" : "Unchanged",
                                Summary = changed ? $"Update rate to {tgDto.TaxPercentage}% ({tgDto.Rates.Count} regional rate(s))" : "No changes"
                            });

                            if (persist && changed)
                            {
                                existing.Name = tgDto.Name;
                                existing.TaxPercentage = tgDto.TaxPercentage;
                                existing.DateUpdated = DateTime.UtcNow;

                                var incomingKeys = tgDto.Rates
                                    .Select(r => $"{r.CountryCode.ToUpperInvariant()}|{(r.RegionCode ?? string.Empty).ToUpperInvariant()}")
                                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                                var removedRates = existing.Rates
                                    .Where(r => !incomingKeys.Contains($"{r.CountryCode.ToUpperInvariant()}|{(r.RegionCode ?? string.Empty).ToUpperInvariant()}"))
                                    .ToList();
                                foreach (var removed in removedRates)
                                {
                                    existing.Rates.Remove(removed);
                                    db.TaxGroupRates.Remove(removed);
                                }

                                foreach (var rDto in tgDto.Rates)
                                {
                                    var matchRate = existing.Rates.FirstOrDefault(r =>
                                        string.Equals(r.CountryCode, rDto.CountryCode, StringComparison.OrdinalIgnoreCase) &&
                                        string.Equals(r.RegionCode ?? string.Empty, rDto.RegionCode ?? string.Empty, StringComparison.OrdinalIgnoreCase));
                                    if (matchRate != null)
                                    {
                                        matchRate.TaxPercentage = rDto.TaxPercentage;
                                        matchRate.DateUpdated = DateTime.UtcNow;
                                    }
                                    else
                                    {
                                        var candidateRateId = rDto.Id != Guid.Empty && !await db.TaxGroupRates.AnyAsync(r => r.Id == rDto.Id, ct)
                                            ? rDto.Id
                                            : GuidExtensions.NewSequentialGuid;
                                        existing.Rates.Add(new TaxGroupRate
                                        {
                                            Id = candidateRateId,
                                            TaxGroupId = existing.Id,
                                            CountryCode = rDto.CountryCode.ToUpperInvariant(),
                                            RegionCode = rDto.RegionCode,
                                            TaxPercentage = rDto.TaxPercentage
                                        });
                                    }
                                }
                            }
                        }
                    }
                }

                // 3. Markets (strictly scoped to the target store so importing Store B never overwrites Store A)
                if (request.IncludeMarkets && snapshot.Markets is { Count: > 0 })
                {
                    var existingMarkets = await db.Markets
                        .Include(m => m.Countries)
                        .Where(m => !scopedStoreId.HasValue || m.StoreId == scopedStoreId || (scopedStoreIsDefault && m.StoreId == null))
                        .ToListAsync(ct);
                    foreach (var mDto in snapshot.Markets)
                    {
                        var existing = existingMarkets.FirstOrDefault(m =>
                            m.Id == mDto.Id ||
                            string.Equals(m.Alias, mDto.Alias, StringComparison.OrdinalIgnoreCase));

                        var parsedRounding = Enum.TryParse<MarketRoundingRule>(mDto.RoundingRule, true, out var rr)
                            ? rr
                            : MarketRoundingRule.None;

                        var normalizedCountries = mDto.CountryCodes
                            .Where(c => !string.IsNullOrWhiteSpace(c))
                            .Select(c => c.Trim().ToUpperInvariant())
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .OrderBy(c => c)
                            .ToList();

                        if (existing == null)
                        {
                            report.Items.Add(new ConfigSyncDiffItemDto
                            {
                                EntityType = "Market",
                                EntityKey = mDto.Alias,
                                DisplayName = mDto.Name,
                                ChangeType = "Create",
                                Summary = $"{mDto.CurrencyCode} ({normalizedCountries.Count} countries)"
                            });

                            if (persist)
                            {
                                var effectiveMarketFactory = marketFactory ?? new MarketFactory();
                                var marketId = mDto.Id != Guid.Empty && !await db.Markets.AnyAsync(m => m.Id == mDto.Id, ct)
                                    ? mDto.Id
                                    : GuidExtensions.NewSequentialGuid;
                                var created = effectiveMarketFactory.CreateMarket(
                                    name: mDto.Name,
                                    alias: mDto.Alias,
                                    currencyCode: mDto.CurrencyCode,
                                    storeId: scopedStoreId,
                                    defaultCulture: mDto.DefaultCulture,
                                    pricesIncludeTax: mDto.PricesIncludeTax,
                                    percentageAdjustment: mDto.PriceAdjustmentPercent,
                                    roundingRule: parsedRounding,
                                    isDefault: mDto.IsDefault,
                                    isActive: mDto.IsActive,
                                    sortOrder: mDto.SortOrder);
                                created.Id = marketId;
                                created.Alias = mDto.Alias;
                                created.Countries = normalizedCountries
                                    .Select(code => effectiveMarketFactory.CreateMarketCountry(marketId, code))
                                    .ToList();
                                db.Markets.Add(created);
                                existingMarkets.Add(created);
                            }
                        }
                        else
                        {
                            var existingCountries = existing.Countries
                                .Select(c => c.CountryCode.ToUpperInvariant())
                                .OrderBy(c => c)
                                .ToList();

                            var changed = existing.Name != mDto.Name ||
                                          !string.Equals(existing.CurrencyCode, mDto.CurrencyCode, StringComparison.OrdinalIgnoreCase) ||
                                          existing.DefaultCulture != mDto.DefaultCulture ||
                                          existing.PercentageAdjustment != mDto.PriceAdjustmentPercent ||
                                          existing.RoundingRule != parsedRounding ||
                                          existing.PricesIncludeTax != mDto.PricesIncludeTax ||
                                          existing.IsDefault != mDto.IsDefault ||
                                          existing.IsActive != mDto.IsActive ||
                                          existing.SortOrder != mDto.SortOrder ||
                                          !existingCountries.SequenceEqual(normalizedCountries);

                            report.Items.Add(new ConfigSyncDiffItemDto
                            {
                                EntityType = "Market",
                                EntityKey = existing.Alias,
                                DisplayName = mDto.Name,
                                ChangeType = changed ? "Update" : "Unchanged"
                            });

                            if (persist && changed)
                            {
                                existing.Name = mDto.Name;
                                existing.CurrencyCode = mDto.CurrencyCode.ToUpperInvariant();
                                existing.DefaultCulture = mDto.DefaultCulture;
                                existing.PercentageAdjustment = mDto.PriceAdjustmentPercent;
                                existing.RoundingRule = parsedRounding;
                                existing.PricesIncludeTax = mDto.PricesIncludeTax;
                                existing.IsDefault = mDto.IsDefault;
                                existing.IsActive = mDto.IsActive;
                                existing.SortOrder = mDto.SortOrder;
                                existing.DateUpdatedUtc = DateTime.UtcNow;

                                existing.Countries.Clear();
                                foreach (var code in normalizedCountries)
                                {
                                    existing.Countries.Add(new MarketCountry
                                    {
                                        MarketId = existing.Id,
                                        CountryCode = code
                                    });
                                }
                            }
                        }
                    }
                }

                // 4. Custom Order Statuses (strictly scoped to the target store)
                if (request.IncludeCustomOrderStatuses && snapshot.CustomOrderStatuses is { Count: > 0 })
                {
                    var existingStatuses = await db.CustomOrderStatuses
                        .Where(s => !scopedStoreId.HasValue || s.StoreId == scopedStoreId || (scopedStoreIsDefault && s.StoreId == null))
                        .ToListAsync(ct);
                    foreach (var sDto in snapshot.CustomOrderStatuses)
                    {
                        var existing = existingStatuses.FirstOrDefault(s =>
                            s.Id == sDto.Id ||
                            string.Equals(s.Alias, sDto.Alias, StringComparison.OrdinalIgnoreCase));
                        var mapped = Enum.TryParse<OrderStatus>(sDto.MappedOrderStatus, true, out var mos)
                            ? mos
                            : OrderStatus.Pending;

                        if (existing == null)
                        {
                            report.Items.Add(new ConfigSyncDiffItemDto
                            {
                                EntityType = "CustomOrderStatus",
                                EntityKey = sDto.Alias,
                                DisplayName = sDto.Name,
                                ChangeType = "Create"
                            });

                            if (persist)
                            {
                                var effectiveStatusFactory = customOrderStatusFactory ?? new CustomOrderStatusFactory();
                                var statusId = sDto.Id != Guid.Empty && !await db.CustomOrderStatuses.AnyAsync(s => s.Id == sDto.Id, ct)
                                    ? sDto.Id
                                    : GuidExtensions.NewSequentialGuid;
                                var created = effectiveStatusFactory.Create(
                                    alias: sDto.Alias,
                                    name: sDto.Name,
                                    colorHex: sDto.ColorHex,
                                    mappedOrderStatus: mapped,
                                    sortOrder: sDto.SortOrder,
                                    isActive: sDto.IsActive,
                                    triggerEmailTopic: sDto.TriggerEmailTopic,
                                    triggerWebhookTopic: sDto.TriggerWebhookTopic);
                                created.Id = statusId;
                                created.StoreId = scopedStoreId;
                                created.Alias = sDto.Alias;
                                created.ColorHex = sDto.ColorHex;
                                db.CustomOrderStatuses.Add(created);
                                existingStatuses.Add(created);
                            }
                        }
                        else
                        {
                            var changed = existing.Name != sDto.Name ||
                                          existing.ColorHex != sDto.ColorHex ||
                                          existing.MappedOrderStatus != mapped ||
                                          existing.SortOrder != sDto.SortOrder ||
                                          existing.IsActive != sDto.IsActive ||
                                          existing.TriggerEmailTopic != sDto.TriggerEmailTopic ||
                                          existing.TriggerWebhookTopic != sDto.TriggerWebhookTopic;
                            report.Items.Add(new ConfigSyncDiffItemDto
                            {
                                EntityType = "CustomOrderStatus",
                                EntityKey = existing.Alias,
                                DisplayName = sDto.Name,
                                ChangeType = changed ? "Update" : "Unchanged"
                            });

                            if (persist && changed)
                            {
                                existing.Name = sDto.Name;
                                existing.ColorHex = sDto.ColorHex;
                                existing.MappedOrderStatus = mapped;
                                existing.SortOrder = sDto.SortOrder;
                                existing.IsActive = sDto.IsActive;
                                existing.TriggerEmailTopic = sDto.TriggerEmailTopic;
                                existing.TriggerWebhookTopic = sDto.TriggerWebhookTopic;
                                existing.DateUpdated = DateTime.UtcNow;
                            }
                        }
                    }
                }

                // 5. Document Templates (strictly scoped to the target store)
                if (request.IncludeDocumentTemplates && snapshot.DocumentTemplates is { Count: > 0 })
                {
                    var existingTemplates = await db.DocumentTemplates
                        .Where(d => !scopedStoreId.HasValue || d.StoreId == scopedStoreId || (scopedStoreIsDefault && d.StoreId == null))
                        .ToListAsync(ct);
                    foreach (var dDto in snapshot.DocumentTemplates)
                    {
                        var existing = existingTemplates.FirstOrDefault(d =>
                            d.Id == dDto.Id ||
                            string.Equals(d.Alias, dDto.Alias, StringComparison.OrdinalIgnoreCase));
                        var tmplType = Enum.TryParse<DocumentTemplateType>(dDto.TemplateType, true, out var tt) ? tt : DocumentTemplateType.Print;
                        var entType = Enum.TryParse<DocumentEntityType>(dDto.EntityType, true, out var et) ? et : DocumentEntityType.Invoice;
                        var fmt = Enum.TryParse<DocumentOutputFormat>(dDto.OutputFormat, true, out var of) ? of : DocumentOutputFormat.Pdf;

                        if (existing == null)
                        {
                            report.Items.Add(new ConfigSyncDiffItemDto
                            {
                                EntityType = "DocumentTemplate",
                                EntityKey = dDto.Alias,
                                DisplayName = dDto.Name,
                                ChangeType = "Create"
                            });

                            if (persist)
                            {
                                var templateId = dDto.Id != Guid.Empty && !await db.DocumentTemplates.AnyAsync(d => d.Id == dDto.Id, ct)
                                    ? dDto.Id
                                    : GuidExtensions.NewSequentialGuid;
                                var normalizedAlias = dDto.Alias.Trim().ToLowerInvariant();
                                if (dDto.IsDefault)
                                {
                                    foreach (var sibling in existingTemplates.Where(t => t.TemplateType == tmplType && t.EntityType == entType && t.IsDefault))
                                    {
                                        sibling.IsDefault = false;
                                        sibling.DateUpdated = DateTime.UtcNow;
                                    }
                                }

                                var effectiveTemplateFactory = documentTemplateFactory ?? new DocumentTemplateFactory();
                                var created = effectiveTemplateFactory.Create(
                                    alias: normalizedAlias,
                                    name: dDto.Name,
                                    templateType: tmplType,
                                    entityType: entType,
                                    outputFormat: fmt,
                                    description: dDto.Description,
                                    viewPath: dDto.ViewPath,
                                    templateContent: dDto.TemplateContent,
                                    isDefault: dDto.IsDefault,
                                    isEnabled: dDto.IsEnabled,
                                    sortOrder: dDto.SortOrder,
                                    pdfSettings: DocumentTemplateService.NormalizePdfSettings(dDto.PdfSettings));
                                created.Id = templateId;
                                created.StoreId = scopedStoreId;
                                db.DocumentTemplates.Add(created);
                                existingTemplates.Add(created);
                            }
                        }
                        else
                        {
                            var changed = existing.Name != dDto.Name ||
                                          existing.Description != dDto.Description ||
                                          existing.TemplateType != tmplType ||
                                          existing.EntityType != entType ||
                                          existing.OutputFormat != fmt ||
                                          existing.TemplateContent != dDto.TemplateContent ||
                                          existing.ViewPath != dDto.ViewPath ||
                                          JsonSerializer.Serialize(existing.PdfSettings) != JsonSerializer.Serialize(dDto.PdfSettings) ||
                                          existing.IsDefault != dDto.IsDefault ||
                                          existing.IsEnabled != dDto.IsEnabled ||
                                          existing.SortOrder != dDto.SortOrder;
                            report.Items.Add(new ConfigSyncDiffItemDto
                            {
                                EntityType = "DocumentTemplate",
                                EntityKey = existing.Alias,
                                DisplayName = dDto.Name,
                                ChangeType = changed ? "Update" : "Unchanged"
                            });

                            if (persist && changed)
                            {
                                if (dDto.IsDefault)
                                {
                                    foreach (var sibling in existingTemplates.Where(t => t.Id != existing.Id && t.TemplateType == tmplType && t.EntityType == entType && t.IsDefault))
                                    {
                                        sibling.IsDefault = false;
                                        sibling.DateUpdated = DateTime.UtcNow;
                                    }
                                }

                                existing.Name = dDto.Name;
                                existing.Description = dDto.Description;
                                existing.TemplateType = tmplType;
                                existing.EntityType = entType;
                                existing.OutputFormat = fmt;
                                existing.ViewPath = dDto.ViewPath;
                                existing.TemplateContent = dDto.TemplateContent;
                                existing.PdfSettings = DocumentTemplateService.NormalizePdfSettings(dDto.PdfSettings);
                                existing.IsDefault = dDto.IsDefault;
                                existing.IsEnabled = dDto.IsEnabled;
                                existing.SortOrder = dDto.SortOrder;
                                existing.DateUpdated = DateTime.UtcNow;
                            }
                        }
                    }
                }

                // 6. Email Templates (strictly scoped to the target store)
                if (request.IncludeEmailTemplates && snapshot.EmailTemplates is { Count: > 0 })
                {
                    var existingEmails = await db.EmailConfigurations
                        .Where(e => !scopedStoreId.HasValue || e.StoreId == scopedStoreId || (scopedStoreIsDefault && e.StoreId == null))
                        .ToListAsync(ct);
                    foreach (var eDto in snapshot.EmailTemplates)
                    {
                        var existing = existingEmails.FirstOrDefault(e =>
                            e.Id == eDto.Id ||
                            (string.Equals(e.Topic, eDto.Topic, StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(e.Name, eDto.Name, StringComparison.OrdinalIgnoreCase)));

                        if (existing == null)
                        {
                            report.Items.Add(new ConfigSyncDiffItemDto
                            {
                                EntityType = "EmailTemplate",
                                EntityKey = $"{eDto.Topic}:{eDto.Name}",
                                DisplayName = eDto.Name,
                                ChangeType = "Create"
                            });

                            if (persist)
                            {
                                var emailId = eDto.Id != Guid.Empty && !await db.EmailConfigurations.AnyAsync(e => e.Id == eDto.Id, ct)
                                    ? eDto.Id
                                    : GuidExtensions.NewSequentialGuid;
                                var created = new EmailConfiguration
                                {
                                    Id = emailId,
                                    StoreId = scopedStoreId,
                                    Name = eDto.Name,
                                    Topic = eDto.Topic,
                                    Enabled = eDto.Enabled,
                                    TemplatePath = eDto.TemplatePath,
                                    ToExpression = eDto.ToExpression,
                                    CcExpression = eDto.CcExpression,
                                    BccExpression = eDto.BccExpression,
                                    FromExpression = eDto.FromExpression,
                                    ReplyToExpression = eDto.ReplyToExpression,
                                    SubjectExpression = eDto.SubjectExpression,
                                    Description = eDto.Description,
                                    UseCustomCopy = eDto.UseCustomCopy,
                                    HeadingExpression = eDto.HeadingExpression,
                                    BodyContent = eDto.BodyContent,
                                    CtaLabelExpression = eDto.CtaLabelExpression,
                                    CtaUrlExpression = eDto.CtaUrlExpression,
                                    FooterCopyExpression = eDto.FooterCopyExpression,
                                    IncludeOrderSummary = eDto.IncludeOrderSummary
                                };
                                db.EmailConfigurations.Add(created);
                                existingEmails.Add(created);
                            }
                        }
                        else
                        {
                            var changed = existing.Name != eDto.Name ||
                                          existing.Topic != eDto.Topic ||
                                          existing.SubjectExpression != eDto.SubjectExpression ||
                                          existing.TemplatePath != eDto.TemplatePath ||
                                          existing.Enabled != eDto.Enabled ||
                                          existing.ToExpression != eDto.ToExpression ||
                                          existing.CcExpression != eDto.CcExpression ||
                                          existing.BccExpression != eDto.BccExpression ||
                                          existing.FromExpression != eDto.FromExpression ||
                                          existing.ReplyToExpression != eDto.ReplyToExpression ||
                                          existing.Description != eDto.Description ||
                                          existing.UseCustomCopy != eDto.UseCustomCopy ||
                                          existing.HeadingExpression != eDto.HeadingExpression ||
                                          existing.BodyContent != eDto.BodyContent ||
                                          existing.CtaLabelExpression != eDto.CtaLabelExpression ||
                                          existing.CtaUrlExpression != eDto.CtaUrlExpression ||
                                          existing.FooterCopyExpression != eDto.FooterCopyExpression ||
                                          existing.IncludeOrderSummary != eDto.IncludeOrderSummary;
                            report.Items.Add(new ConfigSyncDiffItemDto
                            {
                                EntityType = "EmailTemplate",
                                EntityKey = existing.Id.ToString(),
                                DisplayName = eDto.Name,
                                ChangeType = changed ? "Update" : "Unchanged"
                            });

                            if (persist && changed)
                            {
                                existing.Name = eDto.Name;
                                existing.Topic = eDto.Topic;
                                existing.Enabled = eDto.Enabled;
                                existing.TemplatePath = eDto.TemplatePath;
                                existing.ToExpression = eDto.ToExpression;
                                existing.CcExpression = eDto.CcExpression;
                                existing.BccExpression = eDto.BccExpression;
                                existing.FromExpression = eDto.FromExpression;
                                existing.ReplyToExpression = eDto.ReplyToExpression;
                                existing.SubjectExpression = eDto.SubjectExpression;
                                existing.Description = eDto.Description;
                                existing.UseCustomCopy = eDto.UseCustomCopy;
                                existing.HeadingExpression = eDto.HeadingExpression;
                                existing.BodyContent = eDto.BodyContent;
                                existing.CtaLabelExpression = eDto.CtaLabelExpression;
                                existing.CtaUrlExpression = eDto.CtaUrlExpression;
                                existing.FooterCopyExpression = eDto.FooterCopyExpression;
                                existing.IncludeOrderSummary = eDto.IncludeOrderSummary;
                                existing.DateModified = DateTime.UtcNow;
                            }
                        }
                    }
                }

                // 7. Return Reasons (strictly scoped to the target store)
                if (request.IncludeReturnReasons && snapshot.ReturnReasons is { Count: > 0 })
                {
                    var existingReasons = await db.ReturnReasons
                        .Where(r => !scopedStoreId.HasValue || r.StoreId == scopedStoreId || (scopedStoreIsDefault && r.StoreId == null))
                        .ToListAsync(ct);
                    foreach (var rDto in snapshot.ReturnReasons)
                    {
                        if (string.IsNullOrWhiteSpace(rDto.Name))
                        {
                            continue;
                        }

                        var trimmedName = rDto.Name.Trim();
                        var existing = existingReasons.FirstOrDefault(r =>
                            r.Id == rDto.Id ||
                            string.Equals(r.Name, trimmedName, StringComparison.OrdinalIgnoreCase));

                        if (existing == null)
                        {
                            report.Items.Add(new ConfigSyncDiffItemDto
                            {
                                EntityType = "ReturnReason",
                                EntityKey = trimmedName,
                                DisplayName = trimmedName,
                                ChangeType = "Create"
                            });

                            if (persist)
                            {
                                var effectiveReturnFactory = returnFactory ?? new ReturnFactory();
                                var reasonId = rDto.Id != Guid.Empty && !await db.ReturnReasons.AnyAsync(r => r.Id == rDto.Id, ct)
                                    ? rDto.Id
                                    : GuidExtensions.NewSequentialGuid;
                                var created = effectiveReturnFactory.CreateReturnReason(
                                    name: trimmedName,
                                    description: rDto.Description,
                                    requiresCustomerComment: rDto.RequiresCustomerComment,
                                    isActive: rDto.IsActive,
                                    sortOrder: rDto.SortOrder,
                                    storeId: scopedStoreId);
                                created.Id = reasonId;
                                db.ReturnReasons.Add(created);
                                existingReasons.Add(created);
                            }
                        }
                        else
                        {
                            var changed = existing.Name != trimmedName ||
                                          existing.Description != rDto.Description ||
                                          existing.RequiresCustomerComment != rDto.RequiresCustomerComment ||
                                          existing.IsActive != rDto.IsActive ||
                                          existing.SortOrder != rDto.SortOrder;
                            report.Items.Add(new ConfigSyncDiffItemDto
                            {
                                EntityType = "ReturnReason",
                                EntityKey = existing.Name,
                                DisplayName = trimmedName,
                                ChangeType = changed ? "Update" : "Unchanged"
                            });

                            if (persist && changed)
                            {
                                existing.Name = trimmedName.Length <= 200 ? trimmedName : trimmedName[..200];
                                existing.Description = rDto.Description;
                                existing.RequiresCustomerComment = rDto.RequiresCustomerComment;
                                existing.IsActive = rDto.IsActive;
                                existing.SortOrder = rDto.SortOrder;
                            }
                        }
                    }
                }

                report.CreateCount = report.Items.Count(i => i.ChangeType == "Create");
                report.UpdateCount = report.Items.Count(i => i.ChangeType == "Update");
                report.UnchangedCount = report.Items.Count(i => i.ChangeType == "Unchanged");
                return report;
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            if (persist)
            {
                diff = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var report = await EvaluateAndStageAsync(db);
                    if (crud.Success)
                    {
                        await db.SaveChangesAsync(ct);
                    }

                    return report;
                }, ct);
            }
            else
            {
                diff = await scope.ExecuteWithContextAsync(EvaluateAndStageAsync);
            }

            if (!crud.Success)
            {
                return crud;
            }

            scope.Complete();
        }

        if (persist)
        {
            Merchello.Core.Settings.Services.MerchelloStoreSettingsService.ClearRuntimeSnapshotCache(syncedStoreKey);

            if (cacheService != null)
            {
                await cacheService.RemoveByTagAsync(Constants.CacheTags.StoreSettings, ct);
                await cacheService.RemoveByTagAsync(Constants.CacheTags.StoreDirectory, ct);
                await cacheService.RemoveByTagAsync(Constants.CacheTags.Markets, ct);
                await cacheService.RemoveByTagAsync(Constants.CacheTags.Tax, ct);
                await cacheService.RemoveByTagAsync(Constants.CacheTags.Catalog, ct);
                await cacheService.RemoveByTagAsync(Constants.CacheTags.Reviews, ct);
                if (storeSettingsChanged)
                {
                    await cacheService.RemoveByTagAsync("protocols", ct);
                }

                if (currencyChanged)
                {
                    await cacheService.RemoveByTagAsync(Constants.CacheTags.ExchangeRates, ct);
                }

                if (syncedStoreId.HasValue && syncedStoreId.Value != Guid.Empty)
                {
                    await cacheService.RemoveByTagAsync(StoreCacheKeyHelper.BuildStoreTag(syncedStoreId.Value), ct);
                }
            }
        }

        crud.ResultObject = diff;
        return crud;
    }

    private static async Task<HashSet<string>> ResolveAllowedStoreHostsAsync(
        MerchelloDbContext db,
        MerchelloStore? store,
        CancellationToken ct)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (store != null)
        {
            if (!string.IsNullOrWhiteSpace(store.StoreWebsiteUrl) &&
                Uri.TryCreate(store.StoreWebsiteUrl.Trim(), UriKind.Absolute, out var websiteUri) &&
                !string.IsNullOrWhiteSpace(websiteUri.Host))
            {
                hosts.Add(websiteUri.Host);
            }

            if (store.Id != Guid.Empty)
            {
                var domainHosts = await db.MerchelloStoreDomains
                    .AsNoTracking()
                    .Where(d => d.StoreId == store.Id)
                    .Select(d => d.Hostname)
                    .ToListAsync(ct);

                foreach (var host in domainHosts)
                {
                    var trimmed = host?.Trim();
                    if (!string.IsNullOrEmpty(trimmed))
                    {
                        hosts.Add(trimmed);
                    }
                }
            }
        }

        return hosts;
    }

    private static bool ValidateStoreSettingsSnapshot(
        StoreConfigSettingsSnapshotDto dto,
        HashSet<string> allowedStoreHosts,
        CrudResult<ConfigSyncDiffResultDto> crud)
    {
        var isValid = true;

        if (!string.IsNullOrWhiteSpace(dto.StoreCurrencyCode))
        {
            var code = dto.StoreCurrencyCode.Trim();
            if (code.Length != 3 || !code.All(char.IsAsciiLetter))
            {
                crud.AddErrorMessage("Store currency code must be a valid 3-letter ISO 4217 code.");
                isValid = false;
            }
        }

        if (!string.IsNullOrWhiteSpace(dto.DefaultShippingCountry))
        {
            var country = dto.DefaultShippingCountry.Trim();
            if (country.Length != 2 || !country.All(char.IsAsciiLetter))
            {
                crud.AddErrorMessage("Default shipping country must be a valid 2-letter ISO country code.");
                isValid = false;
            }
        }

        if (!string.IsNullOrWhiteSpace(dto.InvoiceNumberPrefix) && dto.InvoiceNumberPrefix.Trim().Length > 20)
        {
            crud.AddErrorMessage("Invoice number prefix must be 20 characters or fewer.");
            isValid = false;
        }

        if (!string.IsNullOrWhiteSpace(dto.InvoiceNumberTemplate) && dto.InvoiceNumberTemplate.Trim().Length > 100)
        {
            crud.AddErrorMessage("Invoice number template must be 100 characters or fewer.");
            isValid = false;
        }

        if (!string.IsNullOrWhiteSpace(dto.DiscountSelectionMode) &&
            !Enum.TryParse<DiscountSelectionMode>(dto.DiscountSelectionMode.Trim(), ignoreCase: true, out _))
        {
            crud.AddErrorMessage($"Invalid discount selection mode '{dto.DiscountSelectionMode}'.");
            isValid = false;
        }

        if (dto.PriceFreezeDurationMinutes is < 1 or > 43200)
        {
            crud.AddErrorMessage("Price freeze duration must be between 1 and 43,200 minutes.");
            isValid = false;
        }

        if (!string.IsNullOrWhiteSpace(dto.HomeTaxCountryCode))
        {
            var homeCountry = dto.HomeTaxCountryCode.Trim();
            if (homeCountry.Length != 2 || !homeCountry.All(char.IsAsciiLetter))
            {
                crud.AddErrorMessage("Home tax country code must be a valid 2-letter ISO country code.");
                isValid = false;
            }
        }

        if (!string.IsNullOrWhiteSpace(dto.StoreMode) &&
            !Enum.TryParse<StoreMode>(dto.StoreMode.Trim(), ignoreCase: true, out _))
        {
            crud.AddErrorMessage($"Invalid store mode '{dto.StoreMode}'.");
            isValid = false;
        }

        if (dto.Checkout != null)
        {
            var checkout = dto.Checkout;
            foreach (var (label, color) in new[]
            {
                ("Checkout header background color", checkout.HeaderBackgroundColor),
                ("Checkout primary color", checkout.PrimaryColor),
                ("Checkout accent color", checkout.AccentColor),
                ("Checkout background color", checkout.BackgroundColor),
                ("Checkout text color", checkout.TextColor),
                ("Checkout error color", checkout.ErrorColor)
            })
            {
                if (!string.IsNullOrWhiteSpace(color) && !HexColorRegex().IsMatch(color.Trim()))
                {
                    crud.AddErrorMessage($"{label} must be a valid hex color (e.g., #1f2937).");
                    isValid = false;
                }
            }

            if (checkout.LogoMaxWidth is < 1 or > 1000)
            {
                crud.AddErrorMessage("Checkout logo max width must be between 1 and 1,000 pixels.");
                isValid = false;
            }

            foreach (var (label, font) in new[]
            {
                ("Checkout heading font family", checkout.HeadingFontFamily),
                ("Checkout body font family", checkout.BodyFontFamily)
            })
            {
                if (!string.IsNullOrWhiteSpace(font))
                {
                    var trimmedFont = font.Trim();
                    if (trimmedFont.Length > 200 || !SafeFontFamilyRegex().IsMatch(trimmedFont))
                    {
                        crud.AddErrorMessage($"{label} contains invalid characters or exceeds 200 characters.");
                        isValid = false;
                    }
                }
            }

            if (!Enum.IsDefined(checkout.LogoPosition))
            {
                crud.AddErrorMessage("Invalid checkout logo position.");
                isValid = false;
            }

            if (!Enum.IsDefined(checkout.ExpressCheckoutLayout))
            {
                crud.AddErrorMessage("Invalid express checkout layout.");
                isValid = false;
            }

            if (!Enum.IsDefined(checkout.GuestCheckoutPolicy))
            {
                crud.AddErrorMessage("Invalid guest checkout policy.");
                isValid = false;
            }

            if (!Enum.IsDefined(checkout.CompanyFieldMode))
            {
                crud.AddErrorMessage("Invalid checkout company field mode.");
                isValid = false;
            }

            if (!string.IsNullOrWhiteSpace(checkout.ConfirmationRedirectUrl) &&
                !MerchelloStoreSettingsService.IsAllowedCheckoutUrl(
                    checkout.ConfirmationRedirectUrl.Trim(),
                    allowedStoreHosts,
                    requireHttpsForAbsolute: false))
            {
                crud.AddErrorMessage("Confirmation redirect URL must be a same-origin relative path starting with '/' or a URL on a configured store domain.");
                isValid = false;
            }

            if (!string.IsNullOrWhiteSpace(checkout.CustomScriptUrl) &&
                !MerchelloStoreSettingsService.IsAllowedCheckoutUrl(
                    checkout.CustomScriptUrl.Trim(),
                    allowedStoreHosts,
                    requireHttpsForAbsolute: true))
            {
                crud.AddErrorMessage("Custom script URL must be a same-origin relative path starting with '/' or an HTTPS URL on a configured store domain.");
                isValid = false;
            }
        }

        if (dto.Policies != null)
        {
            foreach (var (label, url) in new[]
            {
                ("Terms URL", dto.Policies.TermsUrl),
                ("Privacy URL", dto.Policies.PrivacyUrl),
                ("Refund Policy URL", dto.Policies.RefundPolicyUrl),
                ("Shipping Policy URL", dto.Policies.ShippingPolicyUrl)
            })
            {
                if (!string.IsNullOrWhiteSpace(url) &&
                    !IsSafeHttpOrRelativeUrl(url.Trim(), requireHttpsForAbsolute: false))
                {
                    crud.AddErrorMessage($"{label} must be a valid relative path starting with '/' or an HTTP/HTTPS URL.");
                    isValid = false;
                }
            }

            if (!string.IsNullOrWhiteSpace(dto.Policies.TaxRegistrationNumber) &&
                dto.Policies.TaxRegistrationNumber.Trim().Length > 100)
            {
                crud.AddErrorMessage("VAT / Tax registration number must be 100 characters or fewer.");
                isValid = false;
            }

            if (!string.IsNullOrEmpty(dto.Policies.DocumentFooterNotes) &&
                dto.Policies.DocumentFooterNotes.Length > 1000)
            {
                crud.AddErrorMessage("PDF document footer notes must be 1,000 characters or fewer.");
                isValid = false;
            }
        }

        if (dto.AbandonedCheckout != null)
        {
            if (dto.AbandonedCheckout.AbandonmentThresholdHours is < 0.5 or > 720)
            {
                crud.AddErrorMessage("Abandoned checkout threshold must be between 0.5 and 720 hours.");
                isValid = false;
            }

            if (dto.AbandonedCheckout.RecoveryExpiryDays is < 1 or > 365)
            {
                crud.AddErrorMessage("Abandoned checkout recovery expiry must be between 1 and 365 days.");
                isValid = false;
            }

            if (dto.AbandonedCheckout.CheckIntervalMinutes is < 5 or > 1440)
            {
                crud.AddErrorMessage("Abandoned checkout check interval must be between 5 and 1,440 minutes.");
                isValid = false;
            }

            if (dto.AbandonedCheckout.FirstEmailDelayHours is < 0 or > 720 ||
                dto.AbandonedCheckout.ReminderEmailDelayHours is < 0 or > 720 ||
                dto.AbandonedCheckout.FinalEmailDelayHours is < 0 or > 720)
            {
                crud.AddErrorMessage("Abandoned checkout email delays must be between 0 and 720 hours.");
                isValid = false;
            }

            if (dto.AbandonedCheckout.MaxRecoveryEmails is < 0 or > 3)
            {
                crud.AddErrorMessage("Abandoned checkout max recovery emails must be between 0 and 3.");
                isValid = false;
            }
        }

        if (dto.InvoiceReminders != null)
        {
            if (dto.InvoiceReminders.ReminderDaysBeforeDue is < 0 or > 365)
            {
                crud.AddErrorMessage("Invoice reminder days before due must be between 0 and 365.");
                isValid = false;
            }

            if (dto.InvoiceReminders.OverdueReminderIntervalDays is < 1 or > 365)
            {
                crud.AddErrorMessage("Overdue invoice reminder interval must be between 1 and 365 days.");
                isValid = false;
            }

            if (dto.InvoiceReminders.MaxOverdueReminders is < 0 or > 50)
            {
                crud.AddErrorMessage("Max overdue invoice reminders must be between 0 and 50.");
                isValid = false;
            }

            if (dto.InvoiceReminders.CheckIntervalHours is < 1 or > 720)
            {
                crud.AddErrorMessage("Invoice reminder check interval must be between 1 and 720 hours.");
                isValid = false;
            }
        }

        if (dto.BackInStock != null)
        {
            if (dto.BackInStock.MinimumAvailableStock is < 1 or > 10000)
            {
                crud.AddErrorMessage("Back-in-stock minimum available stock must be between 1 and 10,000.");
                isValid = false;
            }

            if (dto.BackInStock.NotificationBatchSize is < 1 or > 1000)
            {
                crud.AddErrorMessage("Back-in-stock notification batch size must be between 1 and 1,000.");
                isValid = false;
            }

            if (dto.BackInStock.MaxNotificationsPerRun is < 1 or > 5000)
            {
                crud.AddErrorMessage("Back-in-stock max notifications per run must be between 1 and 5,000.");
                isValid = false;
            }

            if (dto.BackInStock.ExpireAfterDays is < 0 or > 3650)
            {
                crud.AddErrorMessage("Back-in-stock expiry days must be between 0 and 3,650.");
                isValid = false;
            }
        }

        if (dto.Returns != null)
        {
            if (dto.Returns.ReturnWindowDays is < 0 or > 3650)
            {
                crud.AddErrorMessage("Return window must be between 0 and 3,650 days (0 = unlimited).");
                isValid = false;
            }

            if (dto.Returns.DefaultRestockingFeePercentage is < 0m or > 100m)
            {
                crud.AddErrorMessage("Default restocking fee percentage must be between 0 and 100.");
                isValid = false;
            }

            if (dto.Returns.EnableCustomerSelfServiceReturns &&
                !dto.Returns.AllowRefundResolution &&
                !dto.Returns.AllowStoreCreditResolution &&
                !dto.Returns.AllowExchangeResolution)
            {
                crud.AddErrorMessage("Enable at least one return resolution type (Refund, Store Credit, or Exchange) when customer self-service returns are enabled.");
                isValid = false;
            }

            if (!string.IsNullOrEmpty(dto.Returns.ReturnAddressOverride) && dto.Returns.ReturnAddressOverride.Trim().Length > 2000)
            {
                crud.AddErrorMessage("Return address override cannot exceed 2,000 characters.");
                isValid = false;
            }
        }

        if (dto.EmailBranding != null)
        {
            var branding = dto.EmailBranding;
            if (!string.IsNullOrWhiteSpace(branding.HeaderBackgroundColor) &&
                !HexColorRegex().IsMatch(branding.HeaderBackgroundColor.Trim()))
            {
                crud.AddErrorMessage("Email header background color must be a valid hex color (e.g., #1f2937).");
                isValid = false;
            }

            if (branding.LogoMaxWidth != 0 && branding.LogoMaxWidth is < 40 or > 400)
            {
                crud.AddErrorMessage("Email logo max width must be between 40 and 400 pixels.");
                isValid = false;
            }

            if (!string.IsNullOrWhiteSpace(branding.DefaultFooterText) && branding.DefaultFooterText.Trim().Length > 1000)
            {
                crud.AddErrorMessage("Email default footer text must be 1,000 characters or fewer.");
                isValid = false;
            }

            if (branding.SocialLinks is { Count: > 10 })
            {
                crud.AddErrorMessage("Email social links cannot exceed 10 entries.");
                isValid = false;
            }
            else if (branding.SocialLinks != null)
            {
                foreach (var link in branding.SocialLinks)
                {
                    if (!string.IsNullOrWhiteSpace(link.Label) && link.Label.Trim().Length > 60)
                    {
                        crud.AddErrorMessage("Email social link label must be 60 characters or fewer.");
                        isValid = false;
                    }

                    if (!string.IsNullOrWhiteSpace(link.Url))
                    {
                        var trimmedUrl = link.Url.Trim();
                        if (trimmedUrl.Length > 500 ||
                            trimmedUrl.Contains('\r') ||
                            trimmedUrl.Contains('\n') ||
                            !Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri) ||
                            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                        {
                            crud.AddErrorMessage($"Invalid email social link URL '{trimmedUrl}'. Only http:// and https:// URLs up to 500 characters are permitted.");
                            isValid = false;
                        }
                    }
                }
            }

            if (branding.Theme != null)
            {
                foreach (var (colorName, colorVal) in new[]
                {
                    ("PrimaryColor", branding.Theme.PrimaryColor),
                    ("TextColor", branding.Theme.TextColor),
                    ("BackgroundColor", branding.Theme.BackgroundColor),
                    ("SecondaryTextColor", branding.Theme.SecondaryTextColor),
                    ("ContentBackgroundColor", branding.Theme.ContentBackgroundColor)
                })
                {
                    if (!string.IsNullOrWhiteSpace(colorVal) && !HexColorRegex().IsMatch(colorVal.Trim()))
                    {
                        crud.AddErrorMessage($"Email theme {colorName} must be a valid hex color.");
                        isValid = false;
                    }
                }

                if (!string.IsNullOrWhiteSpace(branding.Theme.FontFamily))
                {
                    var font = branding.Theme.FontFamily.Trim();
                    if (font.Length > 200 || !SafeFontFamilyRegex().IsMatch(font))
                    {
                        crud.AddErrorMessage("Email theme font family contains invalid characters or exceeds 200 characters.");
                        isValid = false;
                    }
                }
            }
        }

        return isValid;
    }

    private static bool IsSafeEmailTemplatePath(string? templatePath)
    {
        if (string.IsNullOrWhiteSpace(templatePath))
        {
            return true;
        }

        var trimmed = templatePath.Trim();
        if (trimmed.Contains('\0') ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('\\') ||
            trimmed.Contains(':') ||
            trimmed.StartsWith("/", StringComparison.Ordinal) ||
            trimmed.StartsWith("~", StringComparison.Ordinal))
        {
            return false;
        }

        return trimmed.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStoreSettingsChanged(MerchelloStore store, StoreConfigSettingsSnapshotDto dto)
    {
        var parsedRounding = Enum.TryParse<OrderRoundingMode>(dto.OrderRoundingMode, true, out var orm)
            ? orm
            : store.OrderRoundingMode;
        var parsedTaxSource = Enum.TryParse<TaxCalculationSource>(dto.TaxCalculationSource, true, out var tcs)
            ? tcs
            : store.TaxCalculationSource;
        var parsedMeasurement = Enum.TryParse<MeasurementSystem>(dto.MeasurementSystem, true, out var ms)
            ? ms
            : store.MeasurementSystem;

        var displayNameChanged = !string.IsNullOrWhiteSpace(dto.DisplayName) &&
                                 !string.Equals(store.DisplayName, dto.DisplayName.Trim(), StringComparison.Ordinal);

        return displayNameChanged ||
               store.StoreCurrencyCode != dto.StoreCurrencyCode ||
               store.DefaultShippingCountry != dto.DefaultShippingCountry ||
               store.DisplayPricesIncTax != dto.DisplayPricesIncTax ||
               store.PricesIncludeTax != dto.PricesIncludeTax ||
               store.ShippingPricesIncludeTax != dto.ShippingPricesIncludeTax ||
               store.FreezeBasketPrices != dto.FreezeBasketPrices ||
               (dto.PriceFreezeDurationMinutes.HasValue &&
                store.PriceFreezeDurationMinutes != Math.Clamp(dto.PriceFreezeDurationMinutes.Value, 1, 43200)) ||
               (dto.EnableCrossBorderDynamicVat.HasValue &&
                store.EnableCrossBorderDynamicVat != dto.EnableCrossBorderDynamicVat.Value) ||
               (dto.HomeTaxCountryCode != null &&
                !string.Equals(
                    store.HomeTaxCountryCode ?? string.Empty,
                    string.IsNullOrWhiteSpace(dto.HomeTaxCountryCode) ? string.Empty : dto.HomeTaxCountryCode.Trim().ToUpperInvariant(),
                    StringComparison.OrdinalIgnoreCase)) ||
               store.ShowStockLevels != dto.ShowStockLevels ||
               store.LowStockThreshold != dto.LowStockThreshold ||
               store.InvoiceNumberPrefix != dto.InvoiceNumberPrefix ||
               store.InvoiceNumberTemplate != dto.InvoiceNumberTemplate ||
               store.OrderRoundingMode != parsedRounding ||
                (!string.IsNullOrWhiteSpace(dto.DiscountSelectionMode) &&
                 Enum.TryParse<DiscountSelectionMode>(dto.DiscountSelectionMode, true, out var parsedDiscountMode) &&
                 store.DiscountSelectionMode != parsedDiscountMode) ||
                store.TaxCalculationSource != parsedTaxSource ||
                store.MeasurementSystem != parsedMeasurement ||
                (!string.IsNullOrWhiteSpace(dto.StoreMode) &&
                 Enum.TryParse<StoreMode>(dto.StoreMode.Trim(), true, out var parsedStoreMode) &&
                 store.StoreMode != parsedStoreMode) ||
                (dto.HeadlessCatalogRequireApiKey.HasValue && store.HeadlessCatalogRequireApiKey != dto.HeadlessCatalogRequireApiKey.Value) ||
                (dto.Checkout != null && !string.Equals(
                    JsonSerializer.Serialize(NormalizeCheckoutSettings(store.Checkout)),
                    JsonSerializer.Serialize(NormalizeCheckoutSettings(dto.Checkout)),
                    StringComparison.Ordinal)) ||
                (dto.Policies != null && !string.Equals(
                    JsonSerializer.Serialize(NormalizePoliciesSettings(store.Policies)),
                    JsonSerializer.Serialize(NormalizePoliciesSettings(dto.Policies)),
                    StringComparison.Ordinal)) ||
                (dto.AbandonedCheckout != null && !string.Equals(
                    JsonSerializer.Serialize(NormalizeAbandonedCheckoutSettings(store.AbandonedCheckout)),
                    JsonSerializer.Serialize(NormalizeAbandonedCheckoutSettings(dto.AbandonedCheckout)),
                    StringComparison.Ordinal)) ||
                (dto.InvoiceReminders != null && !string.Equals(
                    JsonSerializer.Serialize(NormalizeInvoiceRemindersSettings(store.InvoiceReminders)),
                    JsonSerializer.Serialize(NormalizeInvoiceRemindersSettings(dto.InvoiceReminders)),
                    StringComparison.Ordinal)) ||
                (dto.Reviews != null && !string.Equals(
                    System.Text.Json.JsonSerializer.Serialize(store.Reviews ?? new MerchelloStoreReviewsSettings()),
                    System.Text.Json.JsonSerializer.Serialize(dto.Reviews),
                    StringComparison.Ordinal)) ||
                (dto.Returns != null && !string.Equals(
                    System.Text.Json.JsonSerializer.Serialize(store.Returns ?? new MerchelloStoreReturnsSettings()),
                    System.Text.Json.JsonSerializer.Serialize(dto.Returns),
                    StringComparison.Ordinal)) ||
                (dto.BackInStock != null && !string.Equals(
                    System.Text.Json.JsonSerializer.Serialize(store.BackInStock ?? new MerchelloStoreBackInStockSettings()),
                    System.Text.Json.JsonSerializer.Serialize(dto.BackInStock),
                    StringComparison.Ordinal)) ||
                (dto.EmailBranding != null && !string.Equals(
                    JsonSerializer.Serialize(BuildEmailBrandingSnapshot(store.Email)),
                    JsonSerializer.Serialize(NormalizeEmailBrandingSnapshot(dto.EmailBranding)),
                    StringComparison.Ordinal));
    }

    private static bool AreTaxGroupRatesChanged(
        ICollection<TaxGroupRate> existingRates,
        List<ConfigSyncTaxGroupRateDto> incomingRates)
    {
        if (existingRates.Count != incomingRates.Count)
        {
            return true;
        }

        foreach (var incoming in incomingRates)
        {
            var match = existingRates.FirstOrDefault(r =>
                string.Equals(r.CountryCode, incoming.CountryCode, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.RegionCode ?? string.Empty, incoming.RegionCode ?? string.Empty, StringComparison.OrdinalIgnoreCase));
            if (match == null || match.TaxPercentage != incoming.TaxPercentage)
            {
                return true;
            }
        }

        return false;
    }

    private static void ApplyStoreSettings(MerchelloStore store, StoreConfigSettingsSnapshotDto dto)
    {
        if (!string.IsNullOrWhiteSpace(dto.DisplayName)) store.DisplayName = dto.DisplayName.Trim();
        if (!string.IsNullOrWhiteSpace(dto.StoreCurrencyCode)) store.StoreCurrencyCode = dto.StoreCurrencyCode.Trim().ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(dto.DefaultShippingCountry)) store.DefaultShippingCountry = dto.DefaultShippingCountry.Trim().ToUpperInvariant();
        store.DisplayPricesIncTax = dto.DisplayPricesIncTax;
        store.PricesIncludeTax = dto.PricesIncludeTax;
        store.ShippingPricesIncludeTax = dto.ShippingPricesIncludeTax;
        store.FreezeBasketPrices = dto.FreezeBasketPrices;
        if (dto.PriceFreezeDurationMinutes.HasValue)
        {
            store.PriceFreezeDurationMinutes = Math.Clamp(dto.PriceFreezeDurationMinutes.Value, 1, 43200);
        }

        if (dto.EnableCrossBorderDynamicVat.HasValue)
        {
            store.EnableCrossBorderDynamicVat = dto.EnableCrossBorderDynamicVat.Value;
        }

        if (dto.HomeTaxCountryCode != null)
        {
            store.HomeTaxCountryCode = string.IsNullOrWhiteSpace(dto.HomeTaxCountryCode)
                ? null
                : dto.HomeTaxCountryCode.Trim().ToUpperInvariant();
        }

        store.ShowStockLevels = dto.ShowStockLevels;
        store.LowStockThreshold = Math.Max(0, dto.LowStockThreshold);
        if (!string.IsNullOrWhiteSpace(dto.InvoiceNumberPrefix)) store.InvoiceNumberPrefix = dto.InvoiceNumberPrefix.Trim();
        store.InvoiceNumberTemplate = dto.InvoiceNumberTemplate;
        if (Enum.TryParse<OrderRoundingMode>(dto.OrderRoundingMode, true, out var orm)) store.OrderRoundingMode = orm;
        if (!string.IsNullOrWhiteSpace(dto.DiscountSelectionMode) &&
            Enum.TryParse<DiscountSelectionMode>(dto.DiscountSelectionMode, true, out var dsm))
        {
            store.DiscountSelectionMode = dsm;
        }
        if (Enum.TryParse<TaxCalculationSource>(dto.TaxCalculationSource, true, out var tcs)) store.TaxCalculationSource = tcs;
        if (Enum.TryParse<MeasurementSystem>(dto.MeasurementSystem, true, out var ms)) store.MeasurementSystem = ms;
        if (!string.IsNullOrWhiteSpace(dto.StoreMode) &&
            Enum.TryParse<StoreMode>(dto.StoreMode.Trim(), true, out var parsedMode))
        {
            store.StoreMode = parsedMode;
        }
        if (dto.HeadlessCatalogRequireApiKey.HasValue)
        {
            store.HeadlessCatalogRequireApiKey = dto.HeadlessCatalogRequireApiKey.Value;
        }

        if (dto.Checkout != null)
        {
            store.Checkout = NormalizeCheckoutSettings(dto.Checkout);
        }

        if (dto.Policies != null)
        {
            store.Policies = NormalizePoliciesSettings(dto.Policies);
        }

        if (dto.AbandonedCheckout != null)
        {
            store.AbandonedCheckout = NormalizeAbandonedCheckoutSettings(dto.AbandonedCheckout);
        }

        if (dto.InvoiceReminders != null)
        {
            store.InvoiceReminders = NormalizeInvoiceRemindersSettings(dto.InvoiceReminders);
        }

        if (dto.Reviews != null)
        {
            store.Reviews = new MerchelloStoreReviewsSettings
            {
                Enabled = dto.Reviews.Enabled,
                AutoApproveVerified = dto.Reviews.AutoApproveVerified,
                AutoApproveUnverified = dto.Reviews.AutoApproveUnverified,
                AllowGuestReviews = dto.Reviews.AllowGuestReviews,
                RequireVerifiedToReview = dto.Reviews.RequireVerifiedToReview,
                AllowPhotoUploads = dto.Reviews.AllowPhotoUploads,
                MaxPhotosPerReview = Math.Clamp(dto.Reviews.MaxPhotosPerReview, 0, 10),
                MaxPhotoSizeMb = Math.Clamp(dto.Reviews.MaxPhotoSizeMb, 1, 20),
                EnableReviewInvitations = dto.Reviews.EnableReviewInvitations,
                InvitationTrigger = dto.Reviews.InvitationTrigger,
                InvitationDelayDays = Math.Clamp(dto.Reviews.InvitationDelayDays, 0, 90),
                SendReminderEmail = dto.Reviews.SendReminderEmail,
                ReminderDelayDays = Math.Clamp(dto.Reviews.ReminderDelayDays, 1, 90),
                RequireMarketingConsent = dto.Reviews.RequireMarketingConsent,
                DefaultSort = dto.Reviews.DefaultSort
            };
        }

        if (dto.Returns != null)
        {
            store.Returns = new MerchelloStoreReturnsSettings
            {
                EnableCustomerSelfServiceReturns = dto.Returns.EnableCustomerSelfServiceReturns,
                ReturnWindowDays = Math.Clamp(dto.Returns.ReturnWindowDays, 0, 3650),
                RequireShippedForSelfService = dto.Returns.RequireShippedForSelfService,
                DefaultRestockingFeePercentage = Math.Clamp(dto.Returns.DefaultRestockingFeePercentage, 0m, 100m),
                AllowRefundResolution = dto.Returns.AllowRefundResolution,
                AllowStoreCreditResolution = dto.Returns.AllowStoreCreditResolution,
                AllowExchangeResolution = dto.Returns.AllowExchangeResolution,
                AutoRestockResellableByDefault = dto.Returns.AutoRestockResellableByDefault,
                ReturnAddressOverride = string.IsNullOrWhiteSpace(dto.Returns.ReturnAddressOverride)
                    ? null
                    : dto.Returns.ReturnAddressOverride.Trim()
            };
        }

        if (dto.BackInStock != null)
        {
            store.BackInStock = new MerchelloStoreBackInStockSettings
            {
                Enabled = dto.BackInStock.Enabled,
                MinimumAvailableStock = Math.Clamp(dto.BackInStock.MinimumAvailableStock, 1, 10000),
                NotificationBatchSize = Math.Clamp(dto.BackInStock.NotificationBatchSize, 1, 1000),
                MaxNotificationsPerRun = Math.Clamp(dto.BackInStock.MaxNotificationsPerRun, 1, 5000),
                ExpireAfterDays = Math.Clamp(dto.BackInStock.ExpireAfterDays, 0, 3650)
            };
        }

        if (dto.EmailBranding != null)
        {
            var normalized = NormalizeEmailBrandingSnapshot(dto.EmailBranding);
            var existingEmail = store.Email ?? new MerchelloStoreEmailSettings();
            store.Email = new MerchelloStoreEmailSettings
            {
                DefaultFromAddress = existingEmail.DefaultFromAddress,
                DefaultFromName = existingEmail.DefaultFromName,
                DefaultReplyToAddress = existingEmail.DefaultReplyToAddress,
                HeaderLogoMediaKey = normalized.HeaderLogoMediaKey,
                HeaderBackgroundColor = normalized.HeaderBackgroundColor,
                LogoMaxWidth = normalized.LogoMaxWidth,
                DefaultFooterText = normalized.DefaultFooterText,
                SocialLinks = normalized.SocialLinks,
                Theme = normalized.Theme
            };
        }
    }

    private static StoreConfigEmailBrandingSnapshotDto BuildEmailBrandingSnapshot(MerchelloStoreEmailSettings? email)
    {
        var source = email ?? new MerchelloStoreEmailSettings();
        var theme = source.Theme ?? new MerchelloStoreEmailThemeSettings();
        return new StoreConfigEmailBrandingSnapshotDto
        {
            HeaderLogoMediaKey = source.HeaderLogoMediaKey is { } key && key != Guid.Empty ? key : null,
            HeaderBackgroundColor = string.IsNullOrWhiteSpace(source.HeaderBackgroundColor) ? null : source.HeaderBackgroundColor.Trim(),
            LogoMaxWidth = source.LogoMaxWidth > 0 ? Math.Clamp(source.LogoMaxWidth, 40, 400) : 150,
            DefaultFooterText = string.IsNullOrWhiteSpace(source.DefaultFooterText) ? null : source.DefaultFooterText.Trim(),
            SocialLinks = (source.SocialLinks ?? [])
                .Where(s => !string.IsNullOrWhiteSpace(s.Url))
                .Take(10)
                .Select(s => new EmailSocialLink
                {
                    Platform = s.Platform?.Trim() ?? string.Empty,
                    Label = string.IsNullOrWhiteSpace(s.Label) ? null : s.Label.Trim(),
                    Url = s.Url.Trim()
                })
                .ToList(),
            Theme = new MerchelloStoreEmailThemeSettings
            {
                PrimaryColor = string.IsNullOrWhiteSpace(theme.PrimaryColor) ? "#000000" : theme.PrimaryColor.Trim(),
                TextColor = string.IsNullOrWhiteSpace(theme.TextColor) ? "#333333" : theme.TextColor.Trim(),
                BackgroundColor = string.IsNullOrWhiteSpace(theme.BackgroundColor) ? "#f4f4f4" : theme.BackgroundColor.Trim(),
                FontFamily = string.IsNullOrWhiteSpace(theme.FontFamily) ? "Arial, Helvetica, sans-serif" : theme.FontFamily.Trim(),
                SecondaryTextColor = string.IsNullOrWhiteSpace(theme.SecondaryTextColor) ? "#666666" : theme.SecondaryTextColor.Trim(),
                ContentBackgroundColor = string.IsNullOrWhiteSpace(theme.ContentBackgroundColor) ? "#ffffff" : theme.ContentBackgroundColor.Trim()
            }
        };
    }

    private static StoreConfigEmailBrandingSnapshotDto NormalizeEmailBrandingSnapshot(StoreConfigEmailBrandingSnapshotDto branding)
    {
        var theme = branding.Theme ?? new MerchelloStoreEmailThemeSettings();
        return new StoreConfigEmailBrandingSnapshotDto
        {
            HeaderLogoMediaKey = branding.HeaderLogoMediaKey is { } key && key != Guid.Empty ? key : null,
            HeaderBackgroundColor = string.IsNullOrWhiteSpace(branding.HeaderBackgroundColor) ? null : branding.HeaderBackgroundColor.Trim(),
            LogoMaxWidth = branding.LogoMaxWidth > 0 ? Math.Clamp(branding.LogoMaxWidth, 40, 400) : 150,
            DefaultFooterText = string.IsNullOrWhiteSpace(branding.DefaultFooterText) ? null : branding.DefaultFooterText.Trim(),
            SocialLinks = (branding.SocialLinks ?? [])
                .Where(s => !string.IsNullOrWhiteSpace(s.Url))
                .Take(10)
                .Select(s => new EmailSocialLink
                {
                    Platform = s.Platform?.Trim() ?? string.Empty,
                    Label = string.IsNullOrWhiteSpace(s.Label) ? null : s.Label.Trim(),
                    Url = s.Url.Trim()
                })
                .ToList(),
            Theme = new MerchelloStoreEmailThemeSettings
            {
                PrimaryColor = string.IsNullOrWhiteSpace(theme.PrimaryColor) ? "#000000" : theme.PrimaryColor.Trim(),
                TextColor = string.IsNullOrWhiteSpace(theme.TextColor) ? "#333333" : theme.TextColor.Trim(),
                BackgroundColor = string.IsNullOrWhiteSpace(theme.BackgroundColor) ? "#f4f4f4" : theme.BackgroundColor.Trim(),
                FontFamily = string.IsNullOrWhiteSpace(theme.FontFamily) ? "Arial, Helvetica, sans-serif" : theme.FontFamily.Trim(),
                SecondaryTextColor = string.IsNullOrWhiteSpace(theme.SecondaryTextColor) ? "#666666" : theme.SecondaryTextColor.Trim(),
                ContentBackgroundColor = string.IsNullOrWhiteSpace(theme.ContentBackgroundColor) ? "#ffffff" : theme.ContentBackgroundColor.Trim()
            }
        };
    }

    private static bool IsSafeHttpOrRelativeUrl(string value, bool requireHttpsForAbsolute)
    {
        if (value.Length > 500 || value.Contains('\r') || value.Contains('\n'))
        {
            return false;
        }

        if (value.StartsWith('/'))
        {
            if (value.StartsWith("//", StringComparison.Ordinal) ||
                value.StartsWith("/\\", StringComparison.Ordinal))
            {
                return false;
            }

            return Uri.TryCreate(value, UriKind.Relative, out _);
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        if (requireHttpsForAbsolute)
        {
            return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        }

        return uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
               uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    private static MerchelloStoreCheckoutSettings NormalizeCheckoutSettings(MerchelloStoreCheckoutSettings? source)
    {
        var checkout = source ?? new MerchelloStoreCheckoutSettings();
        var terms = checkout.OrderTerms ?? new OrderTermsSettings();
        return new MerchelloStoreCheckoutSettings
        {
            HeaderBackgroundImageMediaKey = checkout.HeaderBackgroundImageMediaKey is { } key && key != Guid.Empty ? key : null,
            HeaderBackgroundColor = string.IsNullOrWhiteSpace(checkout.HeaderBackgroundColor) ? null : checkout.HeaderBackgroundColor.Trim(),
            LogoPosition = Enum.IsDefined(checkout.LogoPosition) ? checkout.LogoPosition : LogoPosition.Left,
            LogoMaxWidth = Math.Clamp(checkout.LogoMaxWidth > 0 ? checkout.LogoMaxWidth : 200, 1, 1000),
            ExpressCheckoutLayout = Enum.IsDefined(checkout.ExpressCheckoutLayout) ? checkout.ExpressCheckoutLayout : ExpressCheckoutLayout.Auto,
            PrimaryColor = string.IsNullOrWhiteSpace(checkout.PrimaryColor) ? "#000000" : checkout.PrimaryColor.Trim(),
            AccentColor = string.IsNullOrWhiteSpace(checkout.AccentColor) ? "#0066FF" : checkout.AccentColor.Trim(),
            BackgroundColor = string.IsNullOrWhiteSpace(checkout.BackgroundColor) ? "#FFFFFF" : checkout.BackgroundColor.Trim(),
            TextColor = string.IsNullOrWhiteSpace(checkout.TextColor) ? "#333333" : checkout.TextColor.Trim(),
            ErrorColor = string.IsNullOrWhiteSpace(checkout.ErrorColor) ? "#DC2626" : checkout.ErrorColor.Trim(),
            HeadingFontFamily = string.IsNullOrWhiteSpace(checkout.HeadingFontFamily) ? "system-ui" : checkout.HeadingFontFamily.Trim(),
            BodyFontFamily = string.IsNullOrWhiteSpace(checkout.BodyFontFamily) ? "system-ui" : checkout.BodyFontFamily.Trim(),
            BillingPhoneRequired = checkout.BillingPhoneRequired,
            RequireMarketingDoubleOptIn = checkout.RequireMarketingDoubleOptIn,
            GuestCheckoutPolicy = Enum.IsDefined(checkout.GuestCheckoutPolicy) ? checkout.GuestCheckoutPolicy : GuestCheckoutPolicy.AllowGuest,
            CompanyFieldMode = Enum.IsDefined(checkout.CompanyFieldMode) ? checkout.CompanyFieldMode : CheckoutFieldRequirement.Optional,
            ShowAddressTwoField = checkout.ShowAddressTwoField,
            ShowMarketingOptIn = checkout.ShowMarketingOptIn,
            DefaultMarketingOptIn = checkout.DefaultMarketingOptIn,
            HideGiftCardInputWhenUnused = checkout.HideGiftCardInputWhenUnused,
            ShowOrderNotes = checkout.ShowOrderNotes,
            ShowDeliveryInstructions = checkout.ShowDeliveryInstructions,
            ShowGiftOptions = checkout.ShowGiftOptions,
            ConfirmationRedirectUrl = string.IsNullOrWhiteSpace(checkout.ConfirmationRedirectUrl) ? null : checkout.ConfirmationRedirectUrl.Trim(),
            CustomScriptUrl = string.IsNullOrWhiteSpace(checkout.CustomScriptUrl) ? null : checkout.CustomScriptUrl.Trim(),
            OrderTerms = new OrderTermsSettings
            {
                ShowCheckbox = terms.ShowCheckbox,
                CheckboxText = string.IsNullOrWhiteSpace(terms.CheckboxText)
                    ? "I agree to the {terms:Terms & Conditions} and {privacy:Privacy Policy}"
                    : terms.CheckboxText,
                CheckboxRequired = terms.CheckboxRequired
            }
        };
    }

    private static MerchelloStorePoliciesSettings NormalizePoliciesSettings(MerchelloStorePoliciesSettings? source)
    {
        var policies = source ?? new MerchelloStorePoliciesSettings();
        return new MerchelloStorePoliciesSettings
        {
            TermsContent = policies.TermsContent,
            PrivacyContent = policies.PrivacyContent,
            TermsUrl = string.IsNullOrWhiteSpace(policies.TermsUrl) ? null : policies.TermsUrl.Trim(),
            PrivacyUrl = string.IsNullOrWhiteSpace(policies.PrivacyUrl) ? null : policies.PrivacyUrl.Trim(),
            RefundPolicyContent = policies.RefundPolicyContent,
            ShippingPolicyContent = policies.ShippingPolicyContent,
            RefundPolicyUrl = string.IsNullOrWhiteSpace(policies.RefundPolicyUrl) ? null : policies.RefundPolicyUrl.Trim(),
            ShippingPolicyUrl = string.IsNullOrWhiteSpace(policies.ShippingPolicyUrl) ? null : policies.ShippingPolicyUrl.Trim(),
            TaxRegistrationNumber = string.IsNullOrWhiteSpace(policies.TaxRegistrationNumber) ? null : policies.TaxRegistrationNumber.Trim(),
            DocumentFooterNotes = string.IsNullOrWhiteSpace(policies.DocumentFooterNotes) ? null : policies.DocumentFooterNotes.Trim()
        };
    }

    private static MerchelloStoreAbandonedCheckoutSettings NormalizeAbandonedCheckoutSettings(MerchelloStoreAbandonedCheckoutSettings? source)
    {
        var abandoned = source ?? new MerchelloStoreAbandonedCheckoutSettings();
        return new MerchelloStoreAbandonedCheckoutSettings
        {
            Enabled = abandoned.Enabled,
            RequireMarketingConsent = abandoned.RequireMarketingConsent,
            AbandonmentThresholdHours = Math.Clamp(abandoned.AbandonmentThresholdHours, 0.5, 720.0),
            RecoveryExpiryDays = Math.Clamp(abandoned.RecoveryExpiryDays, 1, 365),
            CheckIntervalMinutes = Math.Clamp(abandoned.CheckIntervalMinutes, 5, 1440),
            FirstEmailDelayHours = Math.Clamp(abandoned.FirstEmailDelayHours, 0, 720),
            ReminderEmailDelayHours = Math.Clamp(abandoned.ReminderEmailDelayHours, 0, 720),
            FinalEmailDelayHours = Math.Clamp(abandoned.FinalEmailDelayHours, 0, 720),
            MaxRecoveryEmails = Math.Clamp(abandoned.MaxRecoveryEmails, 0, 3)
        };
    }

    private static MerchelloStoreInvoiceRemindersSettings NormalizeInvoiceRemindersSettings(MerchelloStoreInvoiceRemindersSettings? source)
    {
        var reminders = source ?? new MerchelloStoreInvoiceRemindersSettings();
        return new MerchelloStoreInvoiceRemindersSettings
        {
            ReminderDaysBeforeDue = Math.Clamp(reminders.ReminderDaysBeforeDue, 0, 365),
            OverdueReminderIntervalDays = Math.Clamp(reminders.OverdueReminderIntervalDays, 1, 365),
            MaxOverdueReminders = Math.Clamp(reminders.MaxOverdueReminders, 0, 50),
            CheckIntervalHours = Math.Clamp(reminders.CheckIntervalHours, 1, 720)
        };
    }
}

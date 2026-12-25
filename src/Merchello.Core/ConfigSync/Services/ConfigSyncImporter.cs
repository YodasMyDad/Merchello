using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Authorization;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Models;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services;
using Merchello.Core.Payments.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.ConfigSync.Services;

/// <summary>
/// Applies one config file to the tracked entities of a <see cref="MerchelloDbContext"/>. It never saves: an import saves
/// afterwards, and a preview throws the context away. So a preview reports exactly what the import does, and both find the
/// same errors. All errors are collected instead of stopping at the first.
/// </summary>
internal sealed class ConfigSyncImporter(
    MerchelloDbContext db,
    ConfigSyncImportRequestDto request,
    ConfigSyncFactories factories,
    IEmailAttachmentResolver? emailAttachments,
    IEmailTemplateDiscoveryService? emailTemplateFiles,
    CancellationToken ct)
{
    private const string Created = "Create";
    private const string Updated = "Update";
    private const string Unchanged = "Unchanged";

    private readonly Dictionary<Type, HashSet<Guid>> _takenIds = [];
    private readonly ConfigSyncImportContext _context = request.Context ?? new ConfigSyncImportContext();
    private Guid? _storeId;
    private bool _isDefaultStore = true;

    public ConfigSyncDiffResultDto Report { get; } = new() { DryRun = request.DryRun };

    public List<ResultMessage> Errors { get; } = [];

    /// <summary>What changes, for the audit trail.</summary>
    public List<FieldChange> Changes { get; } = [];

    /// <summary>What a save by hand would announce. Changed regional rates are not announced by hand either.</summary>
    public List<(TaxGroup Group, bool IsNew)> ChangedTaxGroups { get; } = [];

    public Guid? StoreId => _storeId;

    public string? StoreKey { get; private set; }

    public bool HasStoreSettingsChange { get; private set; }

    public bool HasCurrencyChange { get; private set; }

    public async Task RunAsync(Guid? activeStoreId)
    {
        if (!request.DryRun)
        {
            await DefaultMarketRule.LockAsync(db, ct);
        }

        var store = activeStoreId.HasValue
            ? await db.MerchelloStores.FirstOrDefaultAsync(s => s.Id == activeStoreId.Value, ct)
            : await db.MerchelloStores.FirstOrDefaultAsync(s => s.IsDefault, ct)
              ?? await db.MerchelloStores.OrderBy(s => s.SortOrder).ThenBy(s => s.StoreKey).FirstOrDefaultAsync(ct);
        if (store == null && activeStoreId.HasValue)
        {
            AddError($"Active store '{activeStoreId.Value}' was not found.");
            return;
        }

        _storeId = store?.Id;
        _isDefaultStore = store?.IsDefault ?? true;
        StoreKey = store?.StoreKey;
        if (store != null && !IsForStore(store))
        {
            return;
        }

        await ImportStoreSettingsAsync(store);
        await ImportTaxGroupsAsync();
        await ImportMarketsAsync();
        await ImportOrderStatusesAsync();
        await ImportDocumentTemplatesAsync();
        await ImportEmailsAsync();
        await ImportReturnReasonsAsync();
        CheckColumnLengths();
        CheckPermissions();
        if (request.Snapshot.LeftOut is { Count: > 0 } leftOut)
        {
            Report.Warnings.Add($"The file is not complete. The person who exported it may not see: {string.Join(", ", leftOut)}.");
        }

        Report.CreateCount = Report.Items.Count(i => i.ChangeType == Created);
        Report.UpdateCount = Report.Items.Count(i => i.ChangeType == Updated);
        Report.UnchangedCount = Report.Items.Count(i => i.ChangeType == Unchanged);
    }

    private bool IsForStore(MerchelloStore store)
    {
        var activeKey = string.IsNullOrWhiteSpace(store.StoreKey) ? "default" : store.StoreKey.Trim();
        var snapshotKey = request.Snapshot.StoreKey?.Trim();
        if (!string.IsNullOrEmpty(snapshotKey) && !IsSame(snapshotKey, activeKey))
        {
            AddError($"Configuration snapshot targets store '{snapshotKey}', which does not match active store '{activeKey}'.");
            return false;
        }

        var settingsKey = request.IncludeStoreSettings ? request.Snapshot.StoreSettings?.StoreKey?.Trim() : null;
        if (!string.IsNullOrEmpty(settingsKey) && !IsSame(settingsKey, activeKey))
        {
            AddError($"Store settings snapshot targets store '{settingsKey}', which does not match active store '{activeKey}'.");
            return false;
        }

        return true;
    }

    private async Task ImportStoreSettingsAsync(MerchelloStore? store)
    {
        var dto = request.Snapshot.StoreSettings;
        if (!request.IncludeStoreSettings || dto == null)
        {
            return;
        }

        var before = store == null ? null : ConfigSyncFieldDiff.Read(ConfigSyncMapper.ToDto(store));
        if (store != null)
        {
            dto = ConfigSyncMerge.Complete(dto, ConfigSyncMapper.ToDto(store));
        }

        // What the store has already is never refused, so a store can always import its own export.
        var wanted = before == null ? null : ConfigSyncFieldDiff.Compare(before, ConfigSyncFieldDiff.Read(dto));
        var errorCount = Errors.Count;
        ConfigSyncStoreSettingsValidator.Validate(dto, await GetStoreHostsAsync(store), new ConfigSyncFieldErrors(AddError, wanted));
        if (Errors.Count > errorCount)
        {
            return;
        }

        if (store == null || before == null)
        {
            var storeKey = string.IsNullOrWhiteSpace(dto.StoreKey) ? "default" : dto.StoreKey.Trim();
            store = factories.Stores.CreateStore(
                storeKey,
                dto.DisplayName ?? storeKey,
                dto.StoreCurrencyCode ?? string.Empty,
                dto.DefaultShippingCountry,
                isDefault: true);
            ApplyStoreSettings(store, dto);
            await WarnAboutSimpleModeAsync(store);
            db.MerchelloStores.Add(store);
            _storeId = store.Id;
            StoreKey = store.StoreKey;
            HasStoreSettingsChange = true;
            HasCurrencyChange = true;
            AddItem("StoreSettings", dto.StoreKey, dto.DisplayName ?? dto.StoreKey, Created, $"Create store '{dto.StoreKey}' ({store.StoreCurrencyCode})");
            Changes.Add(new FieldChange($"Store '{storeKey}'", null, "Created"));
            if (store.Checkout.CustomScriptUrl != null)
            {
                RequireAdministrator();
            }

            return;
        }

        var currency = store.StoreCurrencyCode;
        var mode = store.StoreMode;
        ApplyStoreSettings(store, dto);
        if (mode != StoreMode.Simple && store.StoreMode == StoreMode.Simple)
        {
            var warehouseIds = await StoreModeRule.GetWarehouseIdsAsync(db, store, ct);
            if (StoreModeRule.GetSimpleModeError(warehouseIds.Count) is { } modeError)
            {
                AddError(modeError);
            }
            else if (await StoreModeRule.UseSingleWarehouseAsync(db, store, warehouseIds, ct) is > 0 and var linkedProducts)
            {
                Report.Warnings.Add(
                    $"The store switches to Simple Mode, so {linkedProducts} product(s) without a warehouse are linked to its only warehouse.");
            }
        }

        if (!IsSame(currency, store.StoreCurrencyCode))
        {
            var hasInvoices = store.IsDefault
                ? await db.Invoices.AsNoTracking().AnyAsync(i => i.StoreId == null || i.StoreId == store.Id, ct)
                : await db.Invoices.AsNoTracking().AnyAsync(i => i.StoreId == store.Id, ct);
            if (hasInvoices)
            {
                AddError("Store currency cannot be changed after orders have been created.");
            }

            HasCurrencyChange = true;
        }

        var changes = ConfigSyncFieldDiff.Compare(before, ConfigSyncFieldDiff.Read(ConfigSyncMapper.ToDto(store)));
        HasStoreSettingsChange = changes.Count > 0;
        if (HasStoreSettingsChange)
        {
            store.DateUpdatedUtc = DateTime.UtcNow;
        }

        AddResult("StoreSettings", store.StoreKey, dto.DisplayName ?? store.StoreKey, store, changes);
        if (changes.Any(c => c.FieldName == "checkout.customScriptUrl"))
        {
            RequireAdministrator();
        }
    }

    /// <summary>
    /// A site without store settings runs in Simple Mode already, so creating them in that mode switches nothing. It is no
    /// error, because the site must be able to import its own export.
    /// </summary>
    private async Task WarnAboutSimpleModeAsync(MerchelloStore store)
    {
        var count = store.StoreMode == StoreMode.Simple ? (await StoreModeRule.GetWarehouseIdsAsync(db, store, ct)).Count : 0;
        if (count > 1)
        {
            Report.Warnings.Add(
                $"This site has {count} warehouses, but the store is in Simple Mode, which is made for one. To manage all of them, " +
                "switch to Advanced Mode in Merchello > Configuration > Store Settings.");
        }
    }

    private Task ImportTaxGroupsAsync() => ImportSectionAsync(
        new Section<TaxGroup, ConfigSyncTaxGroupDto>
        {
            EntityType = "TaxGroup",
            Label = "Tax group",
            Incoming = request.IncludeTaxGroups ? request.Snapshot.TaxGroups : null,
            Rows = db.TaxGroups.Include(g => g.Rates),
            Sort = ConfigSyncMapper.Sort,
            IdOf = dto => dto.Id,
            KeyOf = dto => dto.Name?.Trim(),
            RowId = row => row.Id,
            RowKey = row => row.Name,
            CreateKey = dto => dto.Id != Guid.Empty ? dto.Id.ToString() : dto.Name,
            UpdateKey = row => row.Id.ToString(),
            NameOf = dto => dto.Name,
            CreateSummary = dto => $"Default rate {dto.TaxPercentage}%, {dto.Rates?.Count ?? 0} regional rate(s)",
            Prepare = FindTaxPercentages,
            Validate = ValidateTaxGroup,
            Create = dto => factories.TaxGroups.Create(dto.Name.Trim(), dto.TaxPercentage),
            Apply = ApplyTaxGroupAsync,
            ToDto = ConfigSyncMapper.ToDto,
            Touch = row => row.DateUpdated = DateTime.UtcNow,
            OnChanged = (group, changes) =>
            {
                if (changes == null || changes.Any(c => c.FieldName is "name" or "taxPercentage"))
                {
                    ChangedTaxGroups.Add((group, IsNew: changes == null));
                }
            }
        });

    /// <summary>
    /// A percentage that the file does not have comes from the target. Nothing else may fill the gap: 0% is a real tax rate.
    /// </summary>
    private ConfigSyncTaxGroupDto FindTaxPercentages(ConfigSyncTaxGroupDto dto, TaxGroup? group)
    {
        var name = string.IsNullOrWhiteSpace(dto.Name) ? group?.Name : dto.Name;
        if (group == null && !dto.IsInFile("taxPercentage"))
        {
            AddError($"The new tax group '{name}' has no tax percentage. Add its 'taxPercentage' to the file.");
        }

        if (dto.Rates == null || dto.Rates.All(r => r == null || r.IsInFile("taxPercentage")))
        {
            return dto;
        }

        // A copy, because the file still belongs to the caller.
        var current = (group?.Rates ?? []).ToLookup(r => RateKey(r.CountryCode, r.RegionCode), StringComparer.Ordinal);
        var result = (ConfigSyncTaxGroupDto)dto.Copy();
        result.Rates = [];
        foreach (var rate in dto.Rates)
        {
            var complete = rate;
            if (rate != null && !rate.IsInFile("taxPercentage"))
            {
                complete = (ConfigSyncTaxGroupRateDto)rate.Copy();
                if (current[RateKey(rate.CountryCode, rate.RegionCode)].FirstOrDefault() is { } existing)
                {
                    complete.TaxPercentage = existing.TaxPercentage;
                }
                else
                {
                    AddError(
                        $"Tax group '{name}' has the new regional rate '{RateKey(rate.CountryCode, rate.RegionCode).Replace('|', '-').TrimEnd('-')}' " +
                        "without a tax percentage. Add its 'taxPercentage' to the file.");
                }
            }

            result.Rates.Add(complete!);
        }

        return result;
    }

    private static void ValidateTaxGroup(ConfigSyncTaxGroupDto dto, ConfigSyncFieldErrors errors)
    {
        var rates = dto.Rates ?? [];
        if (rates.Any(r => r == null))
        {
            errors.Add($"Tax group '{dto.Name}' has an empty regional rate.", "rates");
            return;
        }

        var isWrong = dto.TaxPercentage is < 0m or > 100m;
        var hasWrongRate = rates.Any(r => r.TaxPercentage is < 0m or > 100m);
        if (isWrong || hasWrongRate)
        {
            errors.Add(
                $"Invalid tax percentage in tax group '{dto.Name}'. Values must be between 0 and 100.",
                [.. isWrong ? ["taxPercentage"] : Array.Empty<string>(), .. hasWrongRate ? ["rates"] : Array.Empty<string>()]);
        }

        foreach (var rate in rates.Where(r => !IsCountryCode(r.CountryCode)))
        {
            errors.Add($"Tax group '{dto.Name}' has a regional rate with the invalid country code '{rate.CountryCode}'.", "rates");
        }

        foreach (var duplicate in rates.GroupBy(r => RateKey(r.CountryCode, r.RegionCode)).Where(g => g.Count() > 1))
        {
            errors.Add($"Tax group '{dto.Name}' has more than one regional rate for '{duplicate.Key.TrimEnd('|')}'.", "rates");
        }
    }

    private async Task ApplyTaxGroupAsync(TaxGroup group, ConfigSyncTaxGroupDto dto)
    {
        group.Name = dto.Name.Trim();
        group.TaxPercentage = ToColumn<TaxGroup>(dto.TaxPercentage, nameof(TaxGroup.TaxPercentage), $"Tax group '{dto.Name}'");
        if (dto.Rates == null)
        {
            return;
        }

        var incoming = dto.Rates.Select(r => RateKey(r.CountryCode, r.RegionCode)).ToHashSet(StringComparer.Ordinal);
        foreach (var removed in group.Rates.Where(r => !incoming.Contains(RateKey(r.CountryCode, r.RegionCode))).ToList())
        {
            group.Rates.Remove(removed);
            db.TaxGroupRates.Remove(removed);
        }

        var current = group.Rates.ToLookup(r => RateKey(r.CountryCode, r.RegionCode), StringComparer.Ordinal);
        foreach (var rateDto in dto.Rates)
        {
            var countryCode = rateDto.CountryCode.Trim().ToUpperInvariant();
            var regionCode = ConfigSyncMapper.NullIfBlank(rateDto.RegionCode)?.ToUpperInvariant();
            var percentage = ToColumn<TaxGroupRate>(
                rateDto.TaxPercentage,
                nameof(TaxGroupRate.TaxPercentage),
                $"Tax group '{dto.Name}', rate for {countryCode}");
            var existing = current[RateKey(countryCode, regionCode)].FirstOrDefault();
            if (existing == null)
            {
                // Added through the set, not through the group: EF takes a new row with an ID for one that already exists,
                // tries to update it and fails.
                db.TaxGroupRates.Add(new TaxGroupRate
                {
                    Id = await GetFreeIdAsync<TaxGroupRate>(rateDto.Id),
                    TaxGroupId = group.Id,
                    CountryCode = countryCode,
                    RegionCode = regionCode,
                    TaxPercentage = percentage
                });
            }
            else if (existing.TaxPercentage != percentage || existing.CountryCode != countryCode || existing.RegionCode != regionCode)
            {
                existing.TaxPercentage = percentage;
                existing.CountryCode = countryCode;
                existing.RegionCode = regionCode;
                existing.DateUpdated = DateTime.UtcNow;
            }
        }
    }

    private async Task ImportMarketsAsync()
    {
        var rows = db.Markets.Where(m => !_storeId.HasValue || m.StoreId == _storeId || (_isDefaultStore && m.StoreId == null));
        List<Guid> currentDefaults = request.IncludeMarkets && request.Snapshot.Markets is { Count: > 0 }
            ? await DefaultMarketRule.DefaultsInCheckoutOrder(rows).Select(m => m.Id).ToListAsync(ct)
            : [];
        await ImportSectionAsync(new Section<Market, ConfigSyncMarketDto>
        {
            EntityType = "Market",
            Label = "Market",
            Incoming = request.IncludeMarkets ? request.Snapshot.Markets : null,
            Rows = rows.Include(m => m.Countries),
            Sort = ConfigSyncMapper.Sort,
            HasUniqueKey = true,
            IdOf = dto => dto.Id,
            KeyOf = dto => dto.Alias?.Trim(),
            RowId = row => row.Id,
            RowKey = row => row.Alias,
            CreateKey = dto => dto.Alias,
            UpdateKey = row => row.Alias,
            NameOf = dto => dto.Name,
            CreateSummary = dto => $"{dto.CurrencyCode} ({dto.CountryCodes?.Count ?? 0} countries)",
            Validate = ValidateMarket,
            Create = dto => factories.Markets.CreateMarket(dto.Name, dto.Alias, dto.CurrencyCode, _storeId),
            Apply = ApplyMarketAsync,
            AfterApply = (pairs, all) => KeepOneDefaultMarket(pairs, all, currentDefaults),
            ToDto = ConfigSyncMapper.ToDto,
            Touch = row => row.DateUpdatedUtc = DateTime.UtcNow
        });
    }

    private static void ValidateMarket(ConfigSyncMarketDto dto, ConfigSyncFieldErrors errors)
    {
        if (dto.CurrencyCode?.Trim() is not { Length: 3 } currency || !currency.All(char.IsAsciiLetter))
        {
            errors.Add($"Market '{dto.Name}' has the invalid currency code '{dto.CurrencyCode}'.", "currencyCode");
        }

        if (IsUnknownChoice<MarketRoundingRule>(dto.RoundingRule))
        {
            errors.Add($"Market '{dto.Name}' has the invalid rounding rule '{dto.RoundingRule}'.", "roundingRule");
        }

        if (!string.IsNullOrWhiteSpace(dto.ShippingTaxMode) && ParseTaxMode(dto.ShippingTaxMode) == null)
        {
            errors.Add(
                $"Market '{dto.Name}' has the invalid shipping tax mode '{dto.ShippingTaxMode}'. Use " +
                $"{ConfigSyncMapper.TaxModeInherit}, {ConfigSyncMapper.TaxModeIncluded} or {ConfigSyncMapper.TaxModeExcluded}.",
                "shippingTaxMode");
        }

        foreach (var code in (dto.CountryCodes ?? []).Where(c => !string.IsNullOrWhiteSpace(c) && !IsCountryCode(c)))
        {
            errors.Add($"Market '{dto.Name}' has the invalid country code '{code}'.", "countryCodes");
        }
    }

    private Task ApplyMarketAsync(Market market, ConfigSyncMarketDto dto)
    {
        market.Name = dto.Name.Trim();
        market.Alias = Rename(market.Alias, dto.Alias);
        market.CurrencyCode = dto.CurrencyCode.Trim().ToUpperInvariant();
        market.DefaultCulture = ConfigSyncMapper.NullIfBlank(dto.DefaultCulture);
        market.PercentageAdjustment = ToColumn<Market>(
            dto.PriceAdjustmentPercent,
            nameof(Market.PercentageAdjustment),
            $"Market '{dto.Name}'");
        market.RoundingRule = ConfigSyncMapper.ParseChoice<MarketRoundingRule>(dto.RoundingRule) ?? MarketRoundingRule.None;
        market.PricesIncludeTax = dto.PricesIncludeTax;
        if (ParseTaxMode(dto.ShippingTaxMode) is { } mode)
        {
            market.ShippingPricesIncludeTax = mode == ConfigSyncMapper.TaxModeInherit
                ? null
                : mode == ConfigSyncMapper.TaxModeIncluded;
        }

        market.IsDefault = dto.IsDefault;
        market.IsActive = dto.IsActive;
        market.SortOrder = dto.SortOrder;
        if (dto.CountryCodes == null)
        {
            return Task.CompletedTask;
        }

        var incoming = dto.CountryCodes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim().ToUpperInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var removed in market.Countries.Where(c => !incoming.Contains(c.CountryCode)).ToList())
        {
            market.Countries.Remove(removed);
            db.MarketCountries.Remove(removed);
        }

        foreach (var code in incoming.Where(c => !market.Countries.Any(x => IsSame(x.CountryCode, c))).Order(StringComparer.Ordinal))
        {
            db.MarketCountries.Add(factories.Markets.CreateMarketCountry(market.Id, code));
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// The default of the file wins. Without one in the file, or with several, the store keeps the default that checkout uses
    /// now when that is possible, so that prices do not change.
    /// </summary>
    private void KeepOneDefaultMarket(
        IReadOnlyList<(ConfigSyncMarketDto Dto, Market Row)> pairs,
        IReadOnlyList<Market> all,
        List<Guid> currentDefaults)
    {
        var fromFile = pairs.Where(p => p.Dto.IsDefault && p.Dto.IsInFile("isDefault")).Select(p => p.Row).ToList();
        var candidates = fromFile.Count > 0 ? fromFile : all.Where(m => m.IsDefault).ToList();
        if (candidates.Count == 0)
        {
            return;
        }

        var kept = candidates
            .OrderByDescending(m => m.IsActive)
            .ThenBy(m => currentDefaults.IndexOf(m.Id) is var index && index < 0 ? int.MaxValue : index)
            .ThenBy(m => m.SortOrder)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .ThenBy(m => m.Id)
            .First();
        foreach (var market in all.Where(m => m.IsDefault && m != kept))
        {
            market.IsDefault = false;
        }

        if (!kept.IsActive && pairs.Any(p => p.Row == kept))
        {
            Report.Warnings.Add(
                $"The default market '{kept.Name}' is not active. Checkout then has no default market: shoppers from countries that " +
                "no market lists get the prices of the store. Turn the market on, or choose another default.");
        }

        if (candidates.Count > 1)
        {
            Report.Warnings.Add(
                $"More than one market is marked as the default ({string.Join(", ", candidates.Select(m => $"'{m.Name}'"))}). " +
                $"A store has one default market, so only '{kept.Name}' is kept as the default.");
        }
    }

    private Task ImportOrderStatusesAsync() => ImportSectionAsync(
        new Section<CustomOrderStatus, ConfigSyncCustomOrderStatusDto>
        {
            EntityType = "CustomOrderStatus",
            Label = "Order status",
            Incoming = request.IncludeCustomOrderStatuses ? request.Snapshot.CustomOrderStatuses : null,
            Rows = db.CustomOrderStatuses.Where(s => !_storeId.HasValue || s.StoreId == _storeId || (_isDefaultStore && s.StoreId == null)),
            Sort = ConfigSyncMapper.Sort,
            HasUniqueKey = true,
            IdOf = dto => dto.Id,
            KeyOf = dto => dto.Alias?.Trim(),
            RowId = row => row.Id,
            RowKey = row => row.Alias,
            CreateKey = dto => dto.Alias,
            UpdateKey = row => row.Alias,
            NameOf = dto => dto.Name,
            Validate = (dto, errors) =>
            {
                if (IsUnknownChoice<OrderStatus>(dto.MappedOrderStatus))
                {
                    errors.Add($"Order status '{dto.Name}' has the invalid mapped order status '{dto.MappedOrderStatus}'.", "mappedOrderStatus");
                }
            },
            Create = dto =>
            {
                var status = factories.OrderStatuses.Create(dto.Alias, dto.Name, dto.ColorHex, OrderStatus.Pending);
                status.StoreId = _storeId;
                return status;
            },
            Apply = (status, dto) =>
            {
                status.Alias = Rename(status.Alias, dto.Alias);
                status.Name = dto.Name.Trim();
                status.ColorHex = CustomOrderStatusFactory.NormalizeColorHex(dto.ColorHex);
                status.MappedOrderStatus = ConfigSyncMapper.ParseChoice<OrderStatus>(dto.MappedOrderStatus) ?? OrderStatus.Pending;
                status.SortOrder = dto.SortOrder;
                status.IsActive = dto.IsActive;
                status.TriggerEmailTopic = ConfigSyncMapper.NullIfBlank(dto.TriggerEmailTopic);
                status.TriggerWebhookTopic = ConfigSyncMapper.NullIfBlank(dto.TriggerWebhookTopic);
                return Task.CompletedTask;
            },
            ToDto = ConfigSyncMapper.ToDto,
            Touch = row => row.DateUpdated = DateTime.UtcNow
        });

    private Task ImportDocumentTemplatesAsync() => ImportSectionAsync(
        new Section<DocumentTemplate, ConfigSyncDocumentTemplateDto>
        {
            EntityType = "DocumentTemplate",
            Label = "Document template",
            Incoming = request.IncludeDocumentTemplates ? request.Snapshot.DocumentTemplates : null,
            Rows = db.DocumentTemplates.Where(d => !_storeId.HasValue || d.StoreId == _storeId || (_isDefaultStore && d.StoreId == null)),
            Sort = ConfigSyncMapper.Sort,
            HasUniqueKey = true,
            IdOf = dto => dto.Id,
            KeyOf = dto => dto.Alias?.Trim(),
            RowId = row => row.Id,
            RowKey = row => row.Alias,
            CreateKey = dto => dto.Alias,
            UpdateKey = row => row.Alias,
            NameOf = dto => dto.Name,
            Validate = ValidateDocumentTemplate,
            Create = dto =>
            {
                var template = factories.DocumentTemplates.Create(
                    dto.Alias,
                    dto.Name,
                    DocumentTemplateType.Print,
                    DocumentEntityType.Invoice,
                    DocumentOutputFormat.Pdf);
                template.StoreId = _storeId;
                return template;
            },
            Apply = (template, dto) =>
            {
                template.Alias = Rename(template.Alias, dto.Alias);
                template.Name = dto.Name.Trim();
                template.Description = ConfigSyncMapper.NullIfBlank(dto.Description);
                template.TemplateType = ConfigSyncMapper.ParseChoice<DocumentTemplateType>(dto.TemplateType) ?? DocumentTemplateType.Print;
                template.EntityType = ConfigSyncMapper.ParseChoice<DocumentEntityType>(dto.EntityType) ?? DocumentEntityType.Invoice;
                template.OutputFormat = ConfigSyncMapper.ParseChoice<DocumentOutputFormat>(dto.OutputFormat) ?? DocumentOutputFormat.Pdf;
                template.ViewPath = ConfigSyncMapper.NullIfBlank(dto.ViewPath);
                template.TemplateContent = string.IsNullOrWhiteSpace(dto.TemplateContent) ? null : dto.TemplateContent;
                template.PdfSettings = DocumentTemplateService.NormalizePdfSettings(dto.PdfSettings);
                template.IsDefault = dto.IsDefault;
                template.IsEnabled = dto.IsEnabled;
                template.SortOrder = dto.SortOrder;
                return Task.CompletedTask;
            },
            AfterApply = KeepOneDefaultDocumentPerKind,
            ToDto = ConfigSyncMapper.ToDto,
            Touch = row => row.DateUpdated = DateTime.UtcNow
        });

    private static void ValidateDocumentTemplate(ConfigSyncDocumentTemplateDto dto, ConfigSyncFieldErrors errors)
    {
        if (string.IsNullOrWhiteSpace(dto.Alias) || dto.Alias.Trim().Length > 100 ||
            !dto.Alias.Trim().All(c => char.IsLetterOrDigit(c) || c is '-' or '_'))
        {
            errors.Add($"Invalid DocumentTemplate alias '{dto.Alias}'. Aliases may contain only letters, digits, hyphens, and underscores.", "alias");
        }

        if (IsUnknownChoice<DocumentEntityType>(dto.EntityType))
        {
            errors.Add($"Invalid DocumentTemplate EntityType '{dto.EntityType}' for template '{dto.Alias}'.", "entityType");
        }

        var templateType = ConfigSyncMapper.ParseChoice<DocumentTemplateType>(dto.TemplateType);
        if (templateType == null)
        {
            errors.Add($"Invalid DocumentTemplate TemplateType '{dto.TemplateType}' for template '{dto.Alias}'.", "templateType");
        }

        var outputFormat = ConfigSyncMapper.ParseChoice<DocumentOutputFormat>(dto.OutputFormat);
        if (outputFormat == null)
        {
            errors.Add($"Invalid DocumentTemplate OutputFormat '{dto.OutputFormat}' for template '{dto.Alias}'.", "outputFormat");
        }

        if (templateType != null && outputFormat != null)
        {
            DocumentTemplateService.ValidateTemplateFields(
                templateType.Value,
                outputFormat.Value,
                dto.ViewPath,
                dto.TemplateContent,
                dto.PdfSettings,
                (message, fields) => errors.Add($"DocumentTemplate '{dto.Alias}': {message}", fields));
        }
    }

    /// <summary>
    /// The default of the file replaces the one that the target has for the same kind of document. A template that is the
    /// default only because the target says so gives way to one that the file marks.
    /// </summary>
    private void KeepOneDefaultDocumentPerKind(
        IReadOnlyList<(ConfigSyncDocumentTemplateDto Dto, DocumentTemplate Row)> pairs,
        IReadOnlyList<DocumentTemplate> all)
    {
        foreach (var kind in pairs.Where(p => p.Dto.IsDefault).GroupBy(p => (p.Row.TemplateType, p.Row.EntityType)))
        {
            var fromFile = kind.Where(p => p.Dto.IsInFile("isDefault")).Select(p => p.Row).ToList();
            var candidates = fromFile.Count > 0 ? fromFile : kind.Select(p => p.Row).ToList();
            var kept = candidates
                .OrderByDescending(t => t.IsEnabled)
                .ThenBy(t => t.SortOrder)
                .ThenBy(t => t.Alias, StringComparer.Ordinal)
                .First();
            var others = all.Where(t => t != kept && t.IsDefault && (t.TemplateType, t.EntityType) == kind.Key).ToList();
            foreach (var template in others)
            {
                template.IsDefault = false;
            }

            // One default in the file replaces the old one, as asked. In every other case somebody has to know.
            if (candidates.Count > 1 || (fromFile.Count == 0 && others.Count > 0))
            {
                Report.Warnings.Add(
                    $"More than one document template is marked as the default for {kind.Key.TemplateType} of {kind.Key.EntityType}. " +
                    $"Only '{kept.Name}' is kept as the default.");
            }
        }
    }

    private Task ImportEmailsAsync() => ImportSectionAsync(
        new Section<EmailConfiguration, ConfigSyncEmailTemplateDto>
        {
            EntityType = "EmailTemplate",
            Label = "Email",
            Incoming = request.IncludeEmailTemplates ? request.Snapshot.EmailTemplates : null,
            Rows = db.EmailConfigurations.Where(e => !_storeId.HasValue || e.StoreId == _storeId || (_isDefaultStore && e.StoreId == null)),
            Sort = ConfigSyncMapper.Sort,
            IdOf = dto => dto.Id,
            KeyOf = dto => string.IsNullOrWhiteSpace(dto.Topic) ? null : $"{dto.Topic.Trim()}\n{dto.Name?.Trim()}",
            RowId = row => row.Id,
            RowKey = row => $"{row.Topic}\n{row.Name}",
            CreateKey = dto => $"{dto.Topic}:{dto.Name}",
            UpdateKey = row => row.Id.ToString(),
            NameOf = dto => dto.Name,
            Validate = ValidateEmail,
            Create = _ => new EmailConfiguration { StoreId = _storeId },
            Apply = (email, dto) =>
            {
                email.Name = dto.Name.Trim();
                email.Topic = dto.Topic.Trim();
                email.Enabled = dto.Enabled;
                email.TemplatePath = dto.TemplatePath?.Trim() ?? string.Empty;
                email.ToExpression = dto.ToExpression ?? string.Empty;
                email.CcExpression = dto.CcExpression;
                email.BccExpression = dto.BccExpression;
                email.FromExpression = dto.FromExpression;
                email.ReplyToExpression = dto.ReplyToExpression;
                email.SubjectExpression = dto.SubjectExpression ?? string.Empty;
                email.Description = dto.Description;
                email.UseCustomCopy = dto.UseCustomCopy;
                email.HeadingExpression = dto.HeadingExpression;
                email.BodyContent = dto.BodyContent;
                email.CtaLabelExpression = dto.CtaLabelExpression;
                email.CtaUrlExpression = dto.CtaUrlExpression;
                email.FooterCopyExpression = dto.FooterCopyExpression;
                email.IncludeOrderSummary = dto.IncludeOrderSummary;
                if (dto.AttachmentAliases != null)
                {
                    email.AttachmentAliases = dto.AttachmentAliases
                        .Where(a => !string.IsNullOrWhiteSpace(a))
                        .Select(a => a.Trim())
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                }

                return Task.CompletedTask;
            },
            Check = WarnAboutMissingFiles,
            ToDto = ConfigSyncMapper.ToDto,
            Touch = row => row.DateModified = DateTime.UtcNow
        });

    private static void ValidateEmail(ConfigSyncEmailTemplateDto dto, ConfigSyncFieldErrors errors)
    {
        if (!IsSafeEmailTemplatePath(dto.TemplatePath))
        {
            errors.Add($"Unsafe EmailTemplate TemplatePath '{dto.TemplatePath}' for template '{dto.Name}'.", "templatePath");
        }

        EmailConfigurationService.ValidateCustomCopyFieldLimits(
            dto.HeadingExpression,
            dto.BodyContent,
            dto.CtaLabelExpression,
            dto.CtaUrlExpression,
            dto.FooterCopyExpression,
            (message, fields) => errors.Add($"EmailTemplate '{dto.Name}': {message}", fields));
    }

    /// <summary>The config file has the names of these files, not the files: they are part of the code of the site.</summary>
    private void WarnAboutMissingFiles(EmailConfiguration email)
    {
        if (email.TemplatePath.Length > 0 && emailTemplateFiles?.TemplateExists(email.TemplatePath) == false)
        {
            Report.Warnings.Add(
                $"Email '{email.Name}': the template file '{email.TemplatePath}' does not exist on this site. " +
                "The email cannot be sent until you add the file.");
        }

        var missing = email.AttachmentAliases.Count > 0
            ? emailAttachments?.ValidateAliases(email.AttachmentAliases, email.Topic) ?? []
            : [];
        if (missing.Count > 0)
        {
            Report.Warnings.Add(
                $"Email '{email.Name}': this site has no attachment {string.Join(", ", missing.Select(x => $"'{x}'"))} for this email. " +
                "The email is sent without it until you add the code that creates the attachment.");
        }
    }

    private Task ImportReturnReasonsAsync() => ImportSectionAsync(
        new Section<ReturnReason, ConfigSyncReturnReasonDto>
        {
            EntityType = "ReturnReason",
            Label = "Return reason",
            Incoming = request.IncludeReturnReasons ? request.Snapshot.ReturnReasons : null,
            Rows = db.ReturnReasons.Where(r => !_storeId.HasValue || r.StoreId == _storeId || (_isDefaultStore && r.StoreId == null)),
            Sort = ConfigSyncMapper.Sort,
            HasUniqueKey = true,
            IdOf = dto => dto.Id,
            KeyOf = dto => dto.Name?.Trim(),
            RowId = row => row.Id,
            RowKey = row => row.Name,
            CreateKey = dto => dto.Name.Trim(),
            UpdateKey = row => row.Name,
            NameOf = dto => dto.Name?.Trim(),
            Validate = (_, _) => { },
            Create = dto => factories.Returns.CreateReturnReason(dto.Name, storeId: _storeId),
            Apply = (reason, dto) =>
            {
                reason.Name = dto.Name.Trim();
                reason.Description = ConfigSyncMapper.NullIfBlank(dto.Description);
                reason.RequiresCustomerComment = dto.RequiresCustomerComment;
                reason.IsActive = dto.IsActive;
                reason.SortOrder = dto.SortOrder;
                return Task.CompletedTask;
            },
            ToDto = ConfigSyncMapper.ToDto,
            Touch = _ => { }
        });

    /// <summary>
    /// Imports one list of the file: match each item with what the store has, apply it, and report the difference. Rows that
    /// are not in the file stay, but are reported when the import changes them as well.
    /// </summary>
    private async Task ImportSectionAsync<TRow, TDto>(Section<TRow, TDto> section)
        where TRow : class
        where TDto : ConfigSyncSectionDto
    {
        if (section.Incoming is not { Count: > 0 })
        {
            return;
        }

        var rows = section.Sort(await section.Rows.ToListAsync(ct)).ToList();
        var before = new Dictionary<object, Dictionary<string, List<string?>>>(ReferenceEqualityComparer.Instance);
        foreach (var row in rows)
        {
            before[row] = ConfigSyncFieldDiff.Read(section.ToDto(row));
        }

        var matches = Validate(section, Match(section, rows), before);
        CheckRenames(section, rows, matches);

        var pairs = new List<(TDto Dto, TRow Row)>();
        foreach (var (dto, existing, isUnchanged) in matches)
        {
            var row = existing;
            if (row == null)
            {
                row = section.Create(dto);
                db.Entry(row).Property("Id").CurrentValue = await GetFreeIdAsync<TRow>(section.IdOf(dto));
                db.Add(row);
            }

            if (!isUnchanged)
            {
                await section.Apply(row, dto);
            }

            section.Check?.Invoke(row);
            pairs.Add((dto, row));
        }

        section.AfterApply?.Invoke(pairs, [.. rows, .. pairs.Select(p => p.Row).Where(r => !before.ContainsKey(r))]);

        foreach (var (dto, row) in pairs)
        {
            if (before.TryGetValue(row, out var state))
            {
                Finish(section, row, section.NameOf(dto), state);
            }
            else
            {
                AddItem(section.EntityType, section.CreateKey(dto), section.NameOf(dto), Created, section.CreateSummary?.Invoke(dto));
                Changes.Add(new FieldChange($"{section.Label} '{section.NameOf(dto)}'", null, "Created"));
                section.OnChanged?.Invoke(row, null);
            }
        }

        var touched = pairs.Select(p => p.Row).ToHashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var row in rows.Where(r => !touched.Contains(r)))
        {
            var changes = ConfigSyncFieldDiff.Compare(before[row], ConfigSyncFieldDiff.Read(section.ToDto(row)));
            if (changes.Count > 0)
            {
                Finish(section, row, section.RowKey(row), before[row]);
            }
        }
    }

    private void Finish<TRow, TDto>(
        Section<TRow, TDto> section,
        TRow row,
        string? displayName,
        Dictionary<string, List<string?>> before)
        where TRow : class
        where TDto : ConfigSyncSectionDto
    {
        var changes = ConfigSyncFieldDiff.Compare(before, ConfigSyncFieldDiff.Read(section.ToDto(row)));
        if (changes.Count > 0)
        {
            section.Touch(row);
            section.OnChanged?.Invoke(row, changes);
        }

        AddResult(section.EntityType, section.UpdateKey(row), displayName, row, changes, section.Label);
    }

    /// <summary>
    /// Returns the items without an error. A setting that the row has already is never refused: a store must be able to import
    /// its own export, also when it has old data that the Backoffice would not accept today.
    /// </summary>
    private List<(TDto Dto, TRow? Row, bool IsUnchanged)> Validate<TRow, TDto>(
        Section<TRow, TDto> section,
        List<(TDto Dto, TRow? Row)> matches,
        Dictionary<object, Dictionary<string, List<string?>>> before)
        where TRow : class
        where TDto : ConfigSyncSectionDto
    {
        var valid = new List<(TDto, TRow?, bool)>();
        var ids = new HashSet<Guid>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (dto, row) in matches)
        {
            var errorCount = Errors.Count;
            var key = section.KeyOf(dto);
            var id = section.IdOf(dto);
            if (id != Guid.Empty && !ids.Add(id))
            {
                AddError($"{section.Label} '{section.NameOf(dto)}' has the same ID as another one in the file.");
            }

            var changes = row == null ? null : ConfigSyncFieldDiff.Compare(before[row], ConfigSyncFieldDiff.Read(dto));
            var isUnchanged = changes?.Count == 0;
            if (!string.IsNullOrWhiteSpace(key) && section.HasUniqueKey && !keys.Add(key) && !KeepsKey(section, dto, row))
            {
                AddError($"{section.Label} '{key}' is in the file more than once. Rename or delete one of them on the source site.");
            }

            if (!isUnchanged)
            {
                var errors = new ConfigSyncFieldErrors(AddError, changes);
                if (string.IsNullOrWhiteSpace(section.NameOf(dto)))
                {
                    errors.Add($"{section.Label} '{key}' has no name.", "name");
                }

                section.Validate(dto, errors);

                // The document template check already names a missing alias.
                if (string.IsNullOrWhiteSpace(key) && Errors.Count == errorCount)
                {
                    var keyField = typeof(TDto) == typeof(ConfigSyncEmailTemplateDto) ? "topic" : "alias";
                    errors.Add($"{section.Label} '{section.NameOf(dto)}' has no {keyField}.", keyField);
                }
            }

            if (Errors.Count == errorCount)
            {
                valid.Add((dto, row, isUnchanged));
            }
        }

        return valid;
    }

    /// <summary>
    /// Matches by ID first and then by alias or name, and never gives one row to two items. Doing it per item would let an
    /// earlier item take, by its name, the row that a later item has the ID of. Settings that the file does not have come from
    /// the row.
    /// </summary>
    private List<(TDto Dto, TRow? Row)> Match<TRow, TDto>(Section<TRow, TDto> section, List<TRow> rows)
        where TRow : class
        where TDto : ConfigSyncSectionDto
    {
        var incoming = new List<TDto>();
        foreach (var dto in section.Incoming!)
        {
            if (dto == null)
            {
                AddError($"{section.Label}: the file has an empty item.");
            }
            else
            {
                incoming.Add(dto);
            }
        }

        var rowsById = rows.ToDictionary(section.RowId);
        var rowsByKey = rows.ToLookup(r => section.RowKey(r)?.Trim(), StringComparer.OrdinalIgnoreCase);
        var taken = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var byId = new Dictionary<object, TRow>(ReferenceEqualityComparer.Instance);
        foreach (var dto in incoming)
        {
            if (rowsById.TryGetValue(section.IdOf(dto), out var row) && taken.Add(row))
            {
                byId[dto] = row;
            }
        }

        var matches = new List<(TDto Dto, TRow? Row)>();
        foreach (var dto in incoming)
        {
            if (!byId.TryGetValue(dto, out var row) && section.KeyOf(dto) is { } key)
            {
                row = rowsByKey[key].FirstOrDefault(r => !taken.Contains(r));
                if (row != null)
                {
                    taken.Add(row);
                }
            }

            var prepared = section.Prepare?.Invoke(dto, row) ?? dto;
            matches.Add((row == null ? prepared : ConfigSyncMerge.Complete(prepared, section.ToDto(row)), row));
        }

        return matches;
    }

    /// <summary>The database allows an alias once per store, also while the import is halfway through.</summary>
    private void CheckRenames<TRow, TDto>(
        Section<TRow, TDto> section,
        List<TRow> rows,
        List<(TDto Dto, TRow? Row, bool IsUnchanged)> matches)
        where TRow : class
        where TDto : ConfigSyncSectionDto
    {
        if (!section.HasUniqueKey)
        {
            return;
        }

        var keys = rows.Select(r => section.RowKey(r)?.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (dto, row, _) in matches)
        {
            if (!KeepsKey(section, dto, row) && keys.Contains(section.KeyOf(dto)))
            {
                AddError(
                    $"{section.Label} '{section.NameOf(dto)}' cannot be called '{section.KeyOf(dto)}', because another one on this site " +
                    "has that name. Rename or delete that one first.");
            }
        }
    }

    /// <summary>
    /// A store that was upgraded from version 1 can have an alias twice: on a row of the store and on one without a store.
    /// Rows that keep their alias cannot cause a new conflict.
    /// </summary>
    private static bool KeepsKey<TRow, TDto>(Section<TRow, TDto> section, TDto dto, TRow? row)
        where TRow : class
        where TDto : ConfigSyncSectionDto =>
        row != null && IsSame(section.RowKey(row)?.Trim(), section.KeyOf(dto));

    /// <summary>Returns the ID of the file, or a new one when any row, also of another store, has it already.</summary>
    private async Task<Guid> GetFreeIdAsync<TRow>(Guid wanted) where TRow : class
    {
        if (wanted != Guid.Empty)
        {
            // One query for all rows: a query per row made large files very slow while other saves had to wait.
            if (!_takenIds.TryGetValue(typeof(TRow), out var taken))
            {
                taken = [.. await db.Set<TRow>().Select(x => EF.Property<Guid>(x, "Id")).ToListAsync(ct)];
                _takenIds[typeof(TRow)] = taken;
            }

            if (taken.Add(wanted))
            {
                return wanted;
            }
        }

        return GuidExtensions.NewSequentialGuid;
    }

    /// <summary>
    /// SQL Server rounds to the decimals of the column without saying so. Rounding here keeps the preview true, and stops the
    /// next import from finding the same difference again. SQLite keeps every decimal.
    /// </summary>
    private decimal ToColumn<TRow>(decimal value, string propertyName, string label)
    {
        var column = db.Model.FindEntityType(typeof(TRow))?.FindProperty(propertyName);
        if (column?.GetPrecision() is not { } precision || column.GetScale() is not { } scale)
        {
            return value;
        }

        var limit = 1m;
        for (var i = 0; i < precision - scale; i++)
        {
            limit *= 10m;
        }

        var rounded = Math.Round(value, scale, MidpointRounding.AwayFromZero);
        if (Math.Abs(rounded) >= limit)
        {
            AddError($"{label}: {ConfigSyncFieldDiff.ToText(value)} is too large.");
            return value;
        }

        if (rounded == value || db.Database.IsSqlite())
        {
            return value;
        }

        Report.Warnings.Add($"{label}: {ConfigSyncFieldDiff.ToText(value)} is stored as {ConfigSyncFieldDiff.ToText(rounded)}, because this database keeps {scale} decimals.");
        return rounded;
    }

    /// <summary>SQL Server refuses text that is too long for its column and SQLite does not, so both are checked here.</summary>
    private void CheckColumnLengths()
    {
        foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            foreach (var property in entry.Properties.Where(p => p.IsModified || entry.State == EntityState.Added))
            {
                if (property.Metadata.GetMaxLength() is not { } maxLength)
                {
                    continue;
                }

                var converter = property.Metadata.GetTypeMapping().Converter;
                var value = converter == null ? property.CurrentValue : converter.ConvertToProvider(property.CurrentValue);
                if (value is string text && text.Length > maxLength)
                {
                    AddError($"{Describe(entry.Entity)}: {property.Metadata.Name} is {text.Length} characters long. The maximum is {maxLength}.");
                }
            }
        }
    }

    private static string Describe(object entity) => entity switch
    {
        MerchelloStore => "Store settings",
        TaxGroup x => $"Tax group '{Shorten(x.Name)}'",
        TaxGroupRate x => $"Regional tax rate {x.CountryCode}",
        Market x => $"Market '{Shorten(x.Name)}'",
        CustomOrderStatus x => $"Order status '{Shorten(x.Name)}'",
        DocumentTemplate x => $"Document template '{Shorten(x.Name)}'",
        EmailConfiguration x => $"Email '{Shorten(x.Name)}'",
        ReturnReason x => $"Return reason '{Shorten(x.Name)}'",
        _ => entity.GetType().Name
    };

    private static string? Shorten(string? value) => value is { Length: > 60 } ? $"{value[..60]}…" : value;

    private void CheckPermissions()
    {
        var changed = Report.Items.Where(i => i.ChangeType != Unchanged).Select(i => i.EntityType).ToHashSet(StringComparer.Ordinal);
        if (changed.Contains("Market") && !_context.CanChangeMarkets)
        {
            RefuseForPermission($"This import changes markets. That needs the permission '{MerchelloPermissions.Catalog.Write}'.");
        }

        if (changed.Contains("TaxGroup") && !_context.CanChangeTaxGroups)
        {
            RefuseForPermission("This import changes tax groups, which all stores share. That needs access to all stores.");
        }

        if (changed.Any(x => x != "Market") && !_context.CanChangeSettings)
        {
            RefuseForPermission($"This import changes settings. That needs the permission '{MerchelloPermissions.Settings.Write}'.");
        }
    }

    private void RequireAdministrator()
    {
        if (!_context.CanChangeAdministratorSettings)
        {
            RefuseForPermission("This import changes the custom checkout script. Only an Administrator can do that.");
        }
    }

    /// <summary>A preview is allowed without the permission to import, so there it is a warning.</summary>
    private void RefuseForPermission(string message)
    {
        if (request.DryRun)
        {
            Report.Warnings.Add(message);
        }
        else
        {
            Errors.Add(new ConfigSyncPermissionMessage { ResultMessageType = ResultMessageType.Error, Message = message });
        }
    }

    private async Task<HashSet<string>> GetStoreHostsAsync(MerchelloStore? store)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (store == null)
        {
            return hosts;
        }

        if (Uri.TryCreate(store.StoreWebsiteUrl?.Trim(), UriKind.Absolute, out var website) && website.Host.Length > 0)
        {
            hosts.Add(website.Host);
        }

        var domains = await db.MerchelloStoreDomains
            .AsNoTracking()
            .Where(d => d.StoreId == store.Id && d.Hostname != null)
            .Select(d => d.Hostname!)
            .ToListAsync(ct);
        hosts.UnionWith(domains.Select(d => d.Trim()).Where(d => d.Length > 0));
        return hosts;
    }

    private static void ApplyStoreSettings(MerchelloStore store, StoreConfigSettingsSnapshotDto dto)
    {
        store.DisplayName = ConfigSyncMapper.NullIfBlank(dto.DisplayName) ?? store.DisplayName;
        store.StoreCurrencyCode = ConfigSyncMapper.NullIfBlank(dto.StoreCurrencyCode)?.ToUpperInvariant() ?? store.StoreCurrencyCode;
        store.DefaultShippingCountry = ConfigSyncMapper.NullIfBlank(dto.DefaultShippingCountry)?.ToUpperInvariant() ?? store.DefaultShippingCountry;
        store.DisplayPricesIncTax = dto.DisplayPricesIncTax;
        store.PricesIncludeTax = dto.PricesIncludeTax;
        store.ShippingPricesIncludeTax = dto.ShippingPricesIncludeTax;
        store.FreezeBasketPrices = dto.FreezeBasketPrices;
        store.PriceFreezeDurationMinutes = dto.PriceFreezeDurationMinutes ?? store.PriceFreezeDurationMinutes;
        store.EnableCrossBorderDynamicVat = dto.EnableCrossBorderDynamicVat ?? store.EnableCrossBorderDynamicVat;
        if (dto.HomeTaxCountryCode != null)
        {
            store.HomeTaxCountryCode = ConfigSyncMapper.NullIfBlank(dto.HomeTaxCountryCode)?.ToUpperInvariant();
        }

        store.ShowStockLevels = dto.ShowStockLevels;
        store.LowStockThreshold = Math.Max(0, dto.LowStockThreshold);
        store.InvoiceNumberPrefix = ConfigSyncMapper.NullIfBlank(dto.InvoiceNumberPrefix) ?? store.InvoiceNumberPrefix;
        store.InvoiceNumberTemplate = ConfigSyncMapper.NullIfBlank(dto.InvoiceNumberTemplate);
        store.OrderRoundingMode = ConfigSyncMapper.ParseChoice<OrderRoundingMode>(dto.OrderRoundingMode) ?? store.OrderRoundingMode;
        store.DiscountSelectionMode = ConfigSyncMapper.ParseChoice<DiscountSelectionMode>(dto.DiscountSelectionMode) ?? store.DiscountSelectionMode;
        store.TaxCalculationSource = ConfigSyncMapper.ParseChoice<TaxCalculationSource>(dto.TaxCalculationSource) ?? store.TaxCalculationSource;
        store.MeasurementSystem = ConfigSyncMapper.ParseChoice<MeasurementSystem>(dto.MeasurementSystem) ?? store.MeasurementSystem;
        store.StoreMode = ConfigSyncMapper.ParseChoice<StoreMode>(dto.StoreMode) ?? store.StoreMode;
        store.HeadlessCatalogRequireApiKey = dto.HeadlessCatalogRequireApiKey ?? store.HeadlessCatalogRequireApiKey;
        store.Checkout = dto.Checkout == null ? store.Checkout : ConfigSyncMapper.NormalizeCheckoutSettings(dto.Checkout);
        store.Policies = dto.Policies == null ? store.Policies : ConfigSyncMapper.NormalizePoliciesSettings(dto.Policies);
        store.AbandonedCheckout = dto.AbandonedCheckout == null
            ? store.AbandonedCheckout
            : ConfigSyncMapper.NormalizeAbandonedCheckoutSettings(dto.AbandonedCheckout);
        store.InvoiceReminders = dto.InvoiceReminders == null
            ? store.InvoiceReminders
            : ConfigSyncMapper.NormalizeInvoiceRemindersSettings(dto.InvoiceReminders);
        store.Reviews = dto.Reviews == null ? store.Reviews : ConfigSyncMapper.NormalizeReviewsSettings(dto.Reviews);
        store.Returns = dto.Returns == null ? store.Returns : ConfigSyncMapper.NormalizeReturnsSettings(dto.Returns);
        store.BackInStock = dto.BackInStock == null ? store.BackInStock : ConfigSyncMapper.NormalizeBackInStockSettings(dto.BackInStock);
        store.Email = dto.EmailBranding == null ? store.Email : ConfigSyncMapper.ToSettings(dto.EmailBranding, store.Email);
    }

    private void AddResult(
        string entityType,
        string? key,
        string? displayName,
        object row,
        List<FieldChange> changes,
        string label = "Store")
    {
        if (changes.Count == 0)
        {
            // Cleaning up a value, such as removing spaces, is not a change that is worth writing.
            var values = db.Entry(row);
            values.CurrentValues.SetValues(values.OriginalValues);
            AddItem(entityType, key, displayName, Unchanged, "No changes");
            return;
        }

        var canSee = entityType != "Market" || _context.CanSeeMarkets;
        AddItem(entityType, key, displayName, Updated, canSee
            ? ConfigSyncFieldDiff.Describe(changes)
            : $"You need the permission '{MerchelloPermissions.Catalog.Read}' to see the changes.");
        Changes.AddRange(changes.Select(c => c with { FieldName = $"{label} '{displayName}': {c.FieldName}" }));
    }

    private void AddItem(string entityType, string? key, string? displayName, string changeType, string? summary) =>
        Report.Items.Add(new ConfigSyncDiffItemDto
        {
            EntityType = entityType,
            EntityKey = key ?? string.Empty,
            DisplayName = displayName ?? string.Empty,
            ChangeType = changeType,
            Summary = summary
        });

    private void AddError(string message) =>
        Errors.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = message });

    /// <summary>A row that was matched by its alias keeps the upper and lower case that it has.</summary>
    private static string Rename(string current, string alias) =>
        IsSame(current, alias.Trim()) ? current : alias.Trim().ToLowerInvariant();

    private static string RateKey(string? countryCode, string? regionCode) =>
        $"{countryCode?.Trim().ToUpperInvariant()}|{regionCode?.Trim().ToUpperInvariant()}";

    private static bool IsCountryCode(string? code) => code?.Trim() is { Length: 2 } trimmed && trimmed.All(char.IsAsciiLetter);

    private static bool IsUnknownChoice<T>(string? value) where T : struct, Enum =>
        !string.IsNullOrWhiteSpace(value) && ConfigSyncMapper.ParseChoice<T>(value) == null;

    private static string? ParseTaxMode(string? value) =>
        new[] { ConfigSyncMapper.TaxModeInherit, ConfigSyncMapper.TaxModeIncluded, ConfigSyncMapper.TaxModeExcluded }
            .FirstOrDefault(mode => IsSame(mode, value?.Trim()));

    private static bool IsSame(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool IsSafeEmailTemplatePath(string? templatePath)
    {
        if (string.IsNullOrWhiteSpace(templatePath))
        {
            return true;
        }

        var trimmed = templatePath.Trim();
        return !trimmed.Contains('\0') &&
               !trimmed.Contains("..", StringComparison.Ordinal) &&
               !trimmed.Contains('\\') &&
               !trimmed.Contains(':') &&
               !trimmed.StartsWith('/') &&
               !trimmed.StartsWith('~') &&
               trimmed.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What <see cref="ImportSectionAsync"/> must know about one list of the file.</summary>
    private sealed class Section<TRow, TDto> where TDto : ConfigSyncSectionDto
    {
        public required string EntityType { get; init; }
        public required string Label { get; init; }
        public required List<TDto>? Incoming { get; init; }
        public required IQueryable<TRow> Rows { get; init; }
        public required Func<IEnumerable<TRow>, IEnumerable<TRow>> Sort { get; init; }
        public bool HasUniqueKey { get; init; }
        public required Func<TDto, Guid> IdOf { get; init; }
        public required Func<TDto, string?> KeyOf { get; init; }
        public required Func<TRow, Guid> RowId { get; init; }
        public required Func<TRow, string?> RowKey { get; init; }
        public required Func<TDto, string> CreateKey { get; init; }
        public required Func<TRow, string> UpdateKey { get; init; }
        public required Func<TDto, string?> NameOf { get; init; }
        public Func<TDto, string>? CreateSummary { get; init; }

        /// <summary>Completes an item where the general rule for missing settings is not enough.</summary>
        public Func<TDto, TRow?, TDto>? Prepare { get; init; }

        public required Action<TDto, ConfigSyncFieldErrors> Validate { get; init; }
        public required Func<TDto, TRow> Create { get; init; }
        public required Func<TRow, TDto, Task> Apply { get; init; }
        public Action<IReadOnlyList<(TDto Dto, TRow Row)>, IReadOnlyList<TRow>>? AfterApply { get; init; }
        public required Func<TRow, object> ToDto { get; init; }
        public required Action<TRow> Touch { get; init; }

        /// <summary>Warns about a row of the file, also when nothing changes.</summary>
        public Action<TRow>? Check { get; init; }

        /// <summary>Called for each row that is new (<c>null</c>) or that changes.</summary>
        public Action<TRow, List<FieldChange>?>? OnChanged { get; init; }
    }
}

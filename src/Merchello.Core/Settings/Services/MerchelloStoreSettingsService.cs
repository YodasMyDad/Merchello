using Merchello.Core.Accounting;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Settings.Services;

public class MerchelloStoreSettingsService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ICacheService cacheService,
    IOptionsMonitor<MerchelloSettings> merchelloOptions,
    IOptionsMonitor<CheckoutSettings> checkoutOptions,
    IOptionsMonitor<AbandonedCheckoutSettings> abandonedCheckoutOptions,
    IOptionsMonitor<InvoiceReminderSettings> invoiceReminderOptions,
    IOptionsMonitor<EmailSettings> emailOptions,
    IHttpContextAccessor httpContextAccessor,
    IMediaUrlResolver mediaUrlResolver,
    ILogger<MerchelloStoreSettingsService> logger) : IMerchelloStoreSettingsService
{
    private const string DefaultStoreKey = "default";
    private const string ProtocolsCacheTag = "protocols";

    private const int MaxInvoiceNumberPrefixLength = 20;
    private const int MaxStoreNameLength = 200;
    private const int MaxStoreEmailLength = 254;
    private const int MaxStorePhoneLength = 50;
    private const int MaxStoreWebsiteUrlLength = 500;
    private const int MaxStoreAddressLength = 2000;
    private const int MinWebhookTimeoutSeconds = 1;
    private const int MaxWebhookTimeoutSeconds = 300;

    public StoreConfigurationDto GetStoreConfiguration() =>
        GetStoreConfigurationAsync().GetAwaiter().GetResult();

    public async Task<StoreConfigurationDto> GetStoreConfigurationAsync(CancellationToken ct = default)
    {
        var store = await ResolveStoreAsync(DefaultStoreKey, ct);
        var isCurrencyLocked = await HasAnyInvoicesAsync(ct);
        return MapToConfigurationDto(store, isCurrencyLocked);
    }

    public MerchelloStoreRuntimeSettings GetRuntimeSettings() =>
        GetRuntimeSettingsAsync().GetAwaiter().GetResult();

    public async Task<MerchelloStoreRuntimeSettings> GetRuntimeSettingsAsync(CancellationToken ct = default)
    {
        var store = await ResolveStoreAsync(DefaultStoreKey, ct);

        var checkoutSection = store.Checkout ?? new MerchelloStoreCheckoutSettings();
        var orderTermsSection = checkoutSection.OrderTerms ?? new OrderTermsSettings();
        var abandonedSection = store.AbandonedCheckout ?? new MerchelloStoreAbandonedCheckoutSettings();
        var remindersSection = store.InvoiceReminders ?? new MerchelloStoreInvoiceRemindersSettings();
        var emailSection = store.Email ?? new MerchelloStoreEmailSettings();
        var emailThemeSection = emailSection.Theme ?? new MerchelloStoreEmailThemeSettings();
        var policiesSection = store.Policies ?? new MerchelloStorePoliciesSettings();
        var ucpSection = store.Ucp ?? new MerchelloStoreUcpSettings();

        var merchello = CloneMerchelloSettings(merchelloOptions.CurrentValue);
        merchello.StoreCurrencyCode = ResolveCurrencyCode(store.StoreCurrencyCode);
        merchello.DefaultShippingCountry = ResolveDefaultShippingCountry(store.DefaultShippingCountry);
        merchello.InvoiceNumberPrefix = store.InvoiceNumberPrefix;
        merchello.DisplayPricesIncTax = store.DisplayPricesIncTax;
        merchello.ShowStockLevels = store.ShowStockLevels;
        merchello.LowStockThreshold = store.LowStockThreshold;
        merchello.Store.Name = store.StoreName;
        merchello.Store.Email = store.StoreEmail;
        merchello.Store.Phone = store.StorePhone;
        merchello.Store.LogoUrl = mediaUrlResolver.ResolveMediaUrl(store.StoreLogoMediaKey);
        merchello.Store.WebsiteUrl = ResolveWebsiteUrl(store.StoreWebsiteUrl, merchello.Store.WebsiteUrl);
        merchello.Store.Address = store.StoreAddress;
        merchello.Store.TermsUrl = ucpSection.TermsUrl;
        merchello.Store.PrivacyUrl = ucpSection.PrivacyUrl;

        var checkout = CloneCheckoutSettings(checkoutOptions.CurrentValue);
        checkout.HeaderBackgroundImageUrl = mediaUrlResolver.ResolveMediaUrl(checkoutSection.HeaderBackgroundImageMediaKey);
        checkout.HeaderBackgroundColor = checkoutSection.HeaderBackgroundColor;
        checkout.LogoPosition = checkoutSection.LogoPosition;
        checkout.LogoMaxWidth = checkoutSection.LogoMaxWidth;
        checkout.PrimaryColor = checkoutSection.PrimaryColor;
        checkout.AccentColor = checkoutSection.AccentColor;
        checkout.BackgroundColor = checkoutSection.BackgroundColor;
        checkout.TextColor = checkoutSection.TextColor;
        checkout.ErrorColor = checkoutSection.ErrorColor;
        checkout.HeadingFontFamily = checkoutSection.HeadingFontFamily;
        checkout.BodyFontFamily = checkoutSection.BodyFontFamily;
        checkout.BillingPhoneRequired = checkoutSection.BillingPhoneRequired;
        checkout.ConfirmationRedirectUrl = checkoutSection.ConfirmationRedirectUrl;
        checkout.CustomScriptUrl = checkoutSection.CustomScriptUrl;
        checkout.OrderTerms ??= new OrderTermsSettings();
        checkout.OrderTerms.ShowCheckbox = orderTermsSection.ShowCheckbox;
        checkout.OrderTerms.CheckboxText = orderTermsSection.CheckboxText;
        checkout.OrderTerms.CheckboxRequired = orderTermsSection.CheckboxRequired;

        var abandonedCheckout = CloneAbandonedCheckoutSettings(abandonedCheckoutOptions.CurrentValue);
        abandonedCheckout.AbandonmentThresholdHours = abandonedSection.AbandonmentThresholdHours;
        abandonedCheckout.RecoveryExpiryDays = abandonedSection.RecoveryExpiryDays;
        abandonedCheckout.CheckIntervalMinutes = abandonedSection.CheckIntervalMinutes;
        abandonedCheckout.FirstEmailDelayHours = abandonedSection.FirstEmailDelayHours;
        abandonedCheckout.ReminderEmailDelayHours = abandonedSection.ReminderEmailDelayHours;
        abandonedCheckout.FinalEmailDelayHours = abandonedSection.FinalEmailDelayHours;
        abandonedCheckout.MaxRecoveryEmails = abandonedSection.MaxRecoveryEmails;

        var invoiceReminders = CloneInvoiceReminderSettings(invoiceReminderOptions.CurrentValue);
        invoiceReminders.ReminderDaysBeforeDue = remindersSection.ReminderDaysBeforeDue;
        invoiceReminders.OverdueReminderIntervalDays = remindersSection.OverdueReminderIntervalDays;
        invoiceReminders.MaxOverdueReminders = remindersSection.MaxOverdueReminders;
        invoiceReminders.CheckIntervalHours = remindersSection.CheckIntervalHours;

        var email = CloneEmailSettings(emailOptions.CurrentValue);
        email.DefaultFromAddress = emailSection.DefaultFromAddress;
        email.DefaultFromName = emailSection.DefaultFromName;
        email.Theme.PrimaryColor = emailThemeSection.PrimaryColor;
        email.Theme.TextColor = emailThemeSection.TextColor;
        email.Theme.BackgroundColor = emailThemeSection.BackgroundColor;
        email.Theme.FontFamily = emailThemeSection.FontFamily;
        email.Theme.SecondaryTextColor = emailThemeSection.SecondaryTextColor;
        email.Theme.ContentBackgroundColor = emailThemeSection.ContentBackgroundColor;

        return new MerchelloStoreRuntimeSettings
        {
            StoreMode = store.StoreMode,
            DefaultWarehouseId = store.DefaultWarehouseId,
            SetupCompleted = store.SetupCompleted,
            SetupCompletedUtc = store.SetupCompletedUtc,
            GettingStartedDismissed = store.GettingStartedDismissed,
            Merchello = merchello,
            Checkout = checkout,
            AbandonedCheckout = abandonedCheckout,
            InvoiceReminders = invoiceReminders,
            Email = email,
            Policies = ClonePoliciesSettings(policiesSection),
            Ucp = CloneUcpSettings(ucpSection)
        };
    }

    public async Task<CrudResult<StoreConfigurationDto>> SaveStoreConfigurationAsync(
        StoreConfigurationDto configuration,
        CancellationToken ct = default)
    {
        var result = new CrudResult<StoreConfigurationDto>();
        if (configuration == null)
        {
            result.AddErrorMessage("Configuration is required.");
            return result;
        }

        ValidateConfiguration(configuration, result);
        if (!result.Success)
        {
            return result;
        }

        var existingStore = await ResolveStoreAsync(DefaultStoreKey, ct);
        var currentCurrency = ResolveCurrencyCode(existingStore.StoreCurrencyCode);
        var requestedCurrency = NormalizeCurrencyCode(configuration.Store?.StoreCurrencyCode);
        var isCurrencyChanging = requestedCurrency != null &&
            !string.Equals(requestedCurrency, currentCurrency, StringComparison.OrdinalIgnoreCase);

        var hasInvoices = await HasAnyInvoicesAsync(ct);
        if (isCurrencyChanging && hasInvoices)
        {
            result.AddErrorMessage("Store currency cannot be changed after orders have been created.");
            return result;
        }

        // Single-store configuration always persists under the canonical default key
        // so client payloads cannot create unreachable orphan rows.
        const string normalizedStoreKey = DefaultStoreKey;

        var persisted = await PersistStoreConfigurationAsync(configuration, normalizedStoreKey, existingStore, ct);
        EnsureStoreSections(persisted);

        await cacheService.RemoveByTagAsync(Constants.CacheTags.StoreSettings, ct);
        await cacheService.RemoveByTagAsync(ProtocolsCacheTag, ct);
        if (isCurrencyChanging)
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.ExchangeRates, ct);
        }

        logger.LogInformation("Saved store configuration for key {StoreKey}", normalizedStoreKey);
        result.ResultObject = MapToConfigurationDto(persisted, hasInvoices);
        return result;
    }

    public async Task<CrudResult<StoreConfigurationDto>> SwitchStoreModeAsync(
        StoreMode targetMode,
        CancellationToken ct = default)
    {
        var result = new CrudResult<StoreConfigurationDto>();
        const string normalizedStoreKey = DefaultStoreKey;

        using var scope = efCoreScopeProvider.CreateScope();
        var outcome = await scope.ExecuteWithContextAsync(async db =>
        {
            var warehouseIds = await db.Warehouses
                .AsNoTracking()
                .OrderBy(w => w.DateCreated)
                .Select(w => w.Id)
                .ToListAsync(ct);

            if (targetMode == StoreMode.Simple && warehouseIds.Count > 1)
            {
                result.AddErrorMessage(
                    $"Cannot switch to Simple Mode while {warehouseIds.Count} warehouses exist. Consolidate to a single warehouse first.");
                return (Store: (MerchelloStore?)null, HasInvoices: false);
            }

            var store = await db.MerchelloStores
                .FirstOrDefaultAsync(x => x.StoreKey == normalizedStoreKey, ct);
            if (store == null)
            {
                store = CreateDefaultStore(normalizedStoreKey);
                store.DateCreatedUtc = DateTime.UtcNow;
                db.MerchelloStores.Add(store);
            }

            var now = DateTime.UtcNow;
            store.StoreMode = targetMode;
            store.SetupCompleted = true;
            store.SetupCompletedUtc ??= now;
            if (targetMode == StoreMode.Simple && warehouseIds.Count == 1)
            {
                var singleWarehouseId = warehouseIds[0];
                store.DefaultWarehouseId = singleWarehouseId;

                // Ensure any physical products missing a warehouse link are attached to the managed default warehouse.
                var unlinkedRoots = await db.RootProducts
                    .Where(pr => !pr.IsDigitalProduct && !pr.ProductRootWarehouses.Any())
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.ProductWarehouses)
                    .ToListAsync(ct);

                foreach (var root in unlinkedRoots)
                {
                    db.ProductRootWarehouses.Add(new ProductRootWarehouse
                    {
                        ProductRootId = root.Id,
                        WarehouseId = singleWarehouseId,
                        PriorityOrder = 1
                    });

                    foreach (var variant in root.Products)
                    {
                        if (!variant.ProductWarehouses.Any(pw => pw.WarehouseId == singleWarehouseId))
                        {
                            db.ProductWarehouses.Add(new ProductWarehouse
                            {
                                ProductId = variant.Id,
                                WarehouseId = singleWarehouseId,
                                TrackStock = false
                            });
                        }
                    }
                }
            }

            store.DateUpdatedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            var hasInvoices = await db.Invoices.AsNoTracking().AnyAsync(ct);
            return (Store: store, HasInvoices: hasInvoices);
        });

        if (!result.Success || outcome.Store == null)
        {
            return result;
        }

        scope.Complete();
        EnsureStoreSections(outcome.Store);
        await cacheService.RemoveByTagAsync(Constants.CacheTags.StoreSettings, ct);

        logger.LogInformation("Switched store mode to {StoreMode}", targetMode);
        result.ResultObject = MapToConfigurationDto(outcome.Store, outcome.HasInvoices);
        return result;
    }

    public async Task<CrudResult<StoreConfigurationDto>> ApplySetupStateAsync(
        ApplyStoreSetupParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<StoreConfigurationDto>();
        if (parameters == null)
        {
            result.AddErrorMessage("Setup parameters are required.");
            return result;
        }

        var normalizedCurrency = NormalizeCurrencyCode(parameters.StoreCurrencyCode);
        if (normalizedCurrency == null)
        {
            result.AddErrorMessage("A valid 3-letter ISO currency code is required.");
            return result;
        }

        var normalizedCountry = NormalizeCountryCode(parameters.DefaultShippingCountry);
        if (!string.IsNullOrWhiteSpace(parameters.DefaultShippingCountry) && normalizedCountry == null)
        {
            result.AddErrorMessage("Default shipping country must be a valid 2-letter ISO country code.");
            return result;
        }

        var existingStore = await ResolveStoreAsync(DefaultStoreKey, ct);
        var currentCurrency = ResolveCurrencyCode(existingStore.StoreCurrencyCode);
        var isCurrencyChanging = !string.Equals(normalizedCurrency, currentCurrency, StringComparison.OrdinalIgnoreCase);
        var hasInvoices = await HasAnyInvoicesAsync(ct);
        if (isCurrencyChanging && hasInvoices)
        {
            result.AddErrorMessage("Store currency cannot be changed after orders have been created.");
            return result;
        }

        const string normalizedStoreKey = DefaultStoreKey;
        var now = DateTime.UtcNow;

        using var scope = efCoreScopeProvider.CreateScope();
        var persisted = await scope.ExecuteWithContextAsync(async db =>
        {
            var store = await db.MerchelloStores
                .FirstOrDefaultAsync(x => x.StoreKey == normalizedStoreKey, ct);
            if (store == null)
            {
                store = CreateDefaultStore(normalizedStoreKey);
                store.DateCreatedUtc = now;
                db.MerchelloStores.Add(store);
            }

            store.StoreMode = parameters.StoreMode;
            if (parameters.DefaultWarehouseId.HasValue)
            {
                store.DefaultWarehouseId = parameters.DefaultWarehouseId;
            }

            store.SetupCompleted = true;
            store.SetupCompletedUtc ??= now;
            store.StoreCurrencyCode = normalizedCurrency;
            store.DefaultShippingCountry = normalizedCountry;
            store.StoreName = string.IsNullOrWhiteSpace(parameters.StoreName) ? "Acme Store" : parameters.StoreName.Trim();
            store.StoreEmail = NullIfWhiteSpace(parameters.StoreEmail);
            store.StorePhone = NullIfWhiteSpace(parameters.StorePhone);
            store.StoreWebsiteUrl = NullIfWhiteSpace(parameters.StoreWebsiteUrl);
            if (!string.IsNullOrWhiteSpace(parameters.StoreAddress))
            {
                store.StoreAddress = parameters.StoreAddress.Trim();
            }

            store.DisplayPricesIncTax = parameters.DisplayPricesIncTax;
            store.ShowStockLevels = parameters.ShowStockLevels;
            store.LowStockThreshold = Math.Max(0, parameters.LowStockThreshold);
            if (!string.IsNullOrWhiteSpace(parameters.InvoiceNumberPrefix))
            {
                store.InvoiceNumberPrefix = parameters.InvoiceNumberPrefix.Trim();
            }

            store.DateUpdatedUtc = now;
            await db.SaveChangesAsync(ct);
            return store;
        });
        scope.Complete();

        EnsureStoreSections(persisted);
        await cacheService.RemoveByTagAsync(Constants.CacheTags.StoreSettings, ct);
        await cacheService.RemoveByTagAsync(ProtocolsCacheTag, ct);
        if (isCurrencyChanging)
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.ExchangeRates, ct);
        }

        logger.LogInformation(
            "Applied initial store setup: Mode={StoreMode}, Currency={Currency}, Country={Country}, DefaultWarehouseId={WarehouseId}",
            persisted.StoreMode,
            persisted.StoreCurrencyCode,
            persisted.DefaultShippingCountry,
            persisted.DefaultWarehouseId);

        result.ResultObject = MapToConfigurationDto(persisted, hasInvoices);
        return result;
    }

    public async Task<CrudResult<StoreConfigurationDto>> MarkSetupSkippedAsync(CancellationToken ct = default)
    {
        var result = new CrudResult<StoreConfigurationDto>();
        const string normalizedStoreKey = DefaultStoreKey;
        var now = DateTime.UtcNow;

        using var scope = efCoreScopeProvider.CreateScope();
        var outcome = await scope.ExecuteWithContextAsync(async db =>
        {
            var store = await db.MerchelloStores
                .FirstOrDefaultAsync(x => x.StoreKey == normalizedStoreKey, ct);
            if (store == null)
            {
                store = CreateDefaultStore(normalizedStoreKey);
                store.DateCreatedUtc = now;
                db.MerchelloStores.Add(store);
            }

            store.SetupCompleted = true;
            store.SetupCompletedUtc ??= now;

            if (!store.DefaultWarehouseId.HasValue)
            {
                var warehouseIds = await db.Warehouses
                    .AsNoTracking()
                    .OrderBy(w => w.DateCreated)
                    .Select(w => w.Id)
                    .Take(2)
                    .ToListAsync(ct);
                if (warehouseIds.Count == 1)
                {
                    store.DefaultWarehouseId = warehouseIds[0];
                }
                else if (warehouseIds.Count > 1)
                {
                    store.StoreMode = StoreMode.Advanced;
                    store.DefaultWarehouseId = warehouseIds[0];
                }
            }

            store.DateUpdatedUtc = now;
            await db.SaveChangesAsync(ct);
            var hasInvoices = await db.Invoices.AsNoTracking().AnyAsync(ct);
            return (Store: store, HasInvoices: hasInvoices);
        });
        scope.Complete();

        EnsureStoreSections(outcome.Store);
        await cacheService.RemoveByTagAsync(Constants.CacheTags.StoreSettings, ct);
        result.ResultObject = MapToConfigurationDto(outcome.Store, outcome.HasInvoices);
        return result;
    }

    public async Task<CrudResult<bool>> SetGettingStartedDismissedAsync(bool dismissed, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        const string normalizedStoreKey = DefaultStoreKey;
        var now = DateTime.UtcNow;

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync(async db =>
        {
            var store = await db.MerchelloStores
                .FirstOrDefaultAsync(x => x.StoreKey == normalizedStoreKey, ct);
            if (store == null)
            {
                store = CreateDefaultStore(normalizedStoreKey);
                store.DateCreatedUtc = now;
                db.MerchelloStores.Add(store);
            }

            store.GettingStartedDismissed = dismissed;
            store.DateUpdatedUtc = now;
            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();

        await cacheService.RemoveByTagAsync(Constants.CacheTags.StoreSettings, ct);
        result.ResultObject = dismissed;
        return result;
    }

    private async Task<MerchelloStore> PersistStoreConfigurationAsync(
        StoreConfigurationDto configuration,
        string normalizedStoreKey,
        MerchelloStore resolvedStore,
        CancellationToken ct)
    {
        var isNew = false;

        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var persisted = await scope.ExecuteWithContextAsync(async db =>
            {
                var store = await db.MerchelloStores
                    .FirstOrDefaultAsync(x => x.StoreKey == normalizedStoreKey, ct);
                if (store == null)
                {
                    isNew = true;
                    store = new MerchelloStore
                    {
                        StoreKey = normalizedStoreKey,
                        DateCreatedUtc = DateTime.UtcNow
                    };
                    db.MerchelloStores.Add(store);
                }

                // Preserve upgraded store mode/setup detection when persisting settings for a pre-v2 store.
                if (!store.SetupCompleted && resolvedStore.SetupCompleted)
                {
                    store.StoreMode = resolvedStore.StoreMode;
                    store.SetupCompleted = true;
                    store.SetupCompletedUtc ??= DateTime.UtcNow;
                    store.DefaultWarehouseId ??= resolvedStore.DefaultWarehouseId;
                }

                ApplyConfiguration(configuration, store);
                store.StoreKey = normalizedStoreKey;
                store.DateUpdatedUtc = DateTime.UtcNow;

                await db.SaveChangesAsync(ct);
                return store;
            });
            scope.Complete();
            return persisted;
        }
        catch (DbUpdateException ex) when (isNew)
        {
            logger.LogWarning(
                ex,
                "Concurrent initial store settings save detected for key {StoreKey}. Retrying update against existing row.",
                normalizedStoreKey);

            using var retryScope = efCoreScopeProvider.CreateScope();
            var persisted = await retryScope.ExecuteWithContextAsync(async db =>
            {
                var store = await db.MerchelloStores
                    .FirstOrDefaultAsync(x => x.StoreKey == normalizedStoreKey, ct)
                    ?? throw new InvalidOperationException(
                        $"Store configuration for key '{normalizedStoreKey}' could not be loaded after concurrent insert.",
                        ex);

                if (!store.SetupCompleted && resolvedStore.SetupCompleted)
                {
                    store.StoreMode = resolvedStore.StoreMode;
                    store.SetupCompleted = true;
                    store.SetupCompletedUtc ??= DateTime.UtcNow;
                    store.DefaultWarehouseId ??= resolvedStore.DefaultWarehouseId;
                }

                ApplyConfiguration(configuration, store);
                store.StoreKey = normalizedStoreKey;
                store.DateUpdatedUtc = DateTime.UtcNow;

                await db.SaveChangesAsync(ct);
                return store;
            });
            retryScope.Complete();
            return persisted;
        }
    }

    private async Task<MerchelloStore?> GetCachedStoreAsync(string storeKey, CancellationToken ct)
    {
        var normalized = NormalizeStoreKey(storeKey);
        var cacheKey = $"{Constants.CacheKeys.StoreSettingsPrefix}{normalized}";

        return await cacheService.GetOrCreateAsync(
            cacheKey,
            async token =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var store = await scope.ExecuteWithContextAsync(async db =>
                {
                    var existing = await db.MerchelloStores
                        .AsNoTracking()
                        .FirstOrDefaultAsync(x => x.StoreKey == normalized, token);

                    // Auto-detect existing upgraded/seeded stores when setup hasn't explicitly completed.
                    if (existing == null || !existing.SetupCompleted)
                    {
                        var warehouseIds = await db.Warehouses
                            .AsNoTracking()
                            .OrderBy(w => w.DateCreated)
                            .Select(w => w.Id)
                            .Take(2)
                            .ToListAsync(token);

                        var hasProducts = await db.RootProducts
                            .AsNoTracking()
                            .AnyAsync(token);

                        if (warehouseIds.Count > 1)
                        {
                            existing ??= CreateDefaultStore(normalized);
                            existing.StoreMode = StoreMode.Advanced;
                            existing.SetupCompleted = true;
                            existing.DefaultWarehouseId ??= warehouseIds[0];
                        }
                        else if (hasProducts ||
                                 (warehouseIds.Count == 1 && await db.Suppliers.AsNoTracking().AnyAsync(token)))
                        {
                            // Existing v1.x stores (single-warehouse, digital-only, or with suppliers)
                            // pre-date Simple Mode — keep them in Advanced Mode so Warehouses,
                            // Suppliers, and Fulfilment Providers remain visible after upgrading.
                            existing ??= CreateDefaultStore(normalized);
                            existing.StoreMode = StoreMode.Advanced;
                            existing.SetupCompleted = true;
                            if (warehouseIds.Count == 1)
                            {
                                existing.DefaultWarehouseId ??= warehouseIds[0];
                            }
                        }
                        else if (warehouseIds.Count == 1 &&
                                 existing != null &&
                                 existing.StoreMode == StoreMode.Simple &&
                                 !existing.DefaultWarehouseId.HasValue)
                        {
                            existing.DefaultWarehouseId = warehouseIds[0];
                        }
                    }

                    return existing;
                });
                scope.Complete();

                if (store != null)
                {
                    // Initialize nested sections once before storing in cache so concurrent
                    // readers never mutate the shared cached entity.
                    EnsureStoreSections(store);
                }

                return store;
            },
            TimeSpan.FromMinutes(30),
            [Constants.CacheTags.StoreSettings],
            ct);
    }

    private async Task<MerchelloStore> ResolveStoreAsync(string storeKey, CancellationToken ct)
    {
        var normalizedStoreKey = NormalizeStoreKey(storeKey);

        try
        {
            return await GetCachedStoreAsync(normalizedStoreKey, ct) ?? CreateDefaultStore(normalizedStoreKey);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Failed to resolve DB-backed store settings for key {StoreKey}. Falling back to in-memory defaults.",
                normalizedStoreKey);
            return CreateDefaultStore(normalizedStoreKey);
        }
    }

    private async Task<bool> HasAnyInvoicesAsync(CancellationToken ct)
    {
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var task = scope.ExecuteWithContextAsync(async db =>
                await db.Invoices.AsNoTracking().AnyAsync(ct));
            var hasInvoices = task != null && await task;
            scope.Complete();
            return hasInvoices;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to check invoice existence for currency lock.");
            return false;
        }
    }

    private StoreConfigurationDto MapToConfigurationDto(MerchelloStore store, bool isCurrencyLocked = false)
    {
        var reminders = store.InvoiceReminders ?? new MerchelloStoreInvoiceRemindersSettings();
        var policies = store.Policies ?? new MerchelloStorePoliciesSettings();
        var checkout = store.Checkout ?? new MerchelloStoreCheckoutSettings();
        var orderTerms = checkout.OrderTerms ?? new OrderTermsSettings();
        var abandoned = store.AbandonedCheckout ?? new MerchelloStoreAbandonedCheckoutSettings();
        var email = store.Email ?? new MerchelloStoreEmailSettings();
        var theme = email.Theme ?? new MerchelloStoreEmailThemeSettings();
        var ucp = store.Ucp;

        return new StoreConfigurationDto
        {
            StoreKey = store.StoreKey,
            Store = new StoreConfigurationStorePanelDto
            {
                InvoiceNumberPrefix = store.InvoiceNumberPrefix,
                Name = store.StoreName,
                Email = store.StoreEmail,
                Phone = store.StorePhone,
                WebsiteUrl = ResolveWebsiteUrl(store.StoreWebsiteUrl, merchelloOptions.CurrentValue.Store?.WebsiteUrl),
                Address = store.StoreAddress,
                LogoMediaKey = store.StoreLogoMediaKey,
                LogoUrl = mediaUrlResolver.ResolveMediaUrl(store.StoreLogoMediaKey),
                DisplayPricesIncTax = store.DisplayPricesIncTax,
                ShowStockLevels = store.ShowStockLevels,
                LowStockThreshold = store.LowStockThreshold,
                StoreCurrencyCode = ResolveCurrencyCode(store.StoreCurrencyCode),
                DefaultShippingCountry = ResolveDefaultShippingCountry(store.DefaultShippingCountry),
                IsCurrencyLocked = isCurrencyLocked,
                StoreMode = FormatStoreMode(store.StoreMode),
                DefaultWarehouseId = store.DefaultWarehouseId,
                SetupCompleted = store.SetupCompleted
            },
            InvoiceReminders = new StoreConfigurationInvoiceRemindersDto
            {
                ReminderDaysBeforeDue = reminders.ReminderDaysBeforeDue,
                OverdueReminderIntervalDays = reminders.OverdueReminderIntervalDays,
                MaxOverdueReminders = reminders.MaxOverdueReminders,
                CheckIntervalHours = reminders.CheckIntervalHours
            },
            Policies = new StoreConfigurationPoliciesDto
            {
                TermsContent = policies.TermsContent,
                PrivacyContent = policies.PrivacyContent
            },
            Checkout = new StoreConfigurationCheckoutDto
            {
                HeaderBackgroundImageMediaKey = checkout.HeaderBackgroundImageMediaKey,
                HeaderBackgroundImageUrl = mediaUrlResolver.ResolveMediaUrl(checkout.HeaderBackgroundImageMediaKey),
                HeaderBackgroundColor = checkout.HeaderBackgroundColor,
                LogoPosition = checkout.LogoPosition.ToString(),
                LogoMaxWidth = checkout.LogoMaxWidth,
                PrimaryColor = checkout.PrimaryColor,
                AccentColor = checkout.AccentColor,
                BackgroundColor = checkout.BackgroundColor,
                TextColor = checkout.TextColor,
                ErrorColor = checkout.ErrorColor,
                HeadingFontFamily = checkout.HeadingFontFamily,
                BodyFontFamily = checkout.BodyFontFamily,
                BillingPhoneRequired = checkout.BillingPhoneRequired,
                ConfirmationRedirectUrl = checkout.ConfirmationRedirectUrl,
                CustomScriptUrl = checkout.CustomScriptUrl,
                OrderTerms = new StoreConfigurationOrderTermsDto
                {
                    ShowCheckbox = orderTerms.ShowCheckbox,
                    CheckboxText = orderTerms.CheckboxText ?? string.Empty,
                    CheckboxRequired = orderTerms.CheckboxRequired
                }
            },
            AbandonedCheckout = new StoreConfigurationAbandonedCheckoutDto
            {
                AbandonmentThresholdHours = abandoned.AbandonmentThresholdHours,
                RecoveryExpiryDays = abandoned.RecoveryExpiryDays,
                CheckIntervalMinutes = abandoned.CheckIntervalMinutes,
                FirstEmailDelayHours = abandoned.FirstEmailDelayHours,
                ReminderEmailDelayHours = abandoned.ReminderEmailDelayHours,
                FinalEmailDelayHours = abandoned.FinalEmailDelayHours,
                MaxRecoveryEmails = abandoned.MaxRecoveryEmails
            },
            Email = new StoreConfigurationEmailDto
            {
                DefaultFromAddress = email.DefaultFromAddress,
                DefaultFromName = email.DefaultFromName,
                Theme = new StoreConfigurationEmailThemeDto
                {
                    PrimaryColor = theme.PrimaryColor,
                    TextColor = theme.TextColor,
                    BackgroundColor = theme.BackgroundColor,
                    FontFamily = theme.FontFamily,
                    SecondaryTextColor = theme.SecondaryTextColor,
                    ContentBackgroundColor = theme.ContentBackgroundColor
                }
            },
            Ucp = new StoreConfigurationUcpDto
            {
                TermsUrl = ucp?.TermsUrl,
                PrivacyUrl = ucp?.PrivacyUrl,
                PublicBaseUrl = ucp?.PublicBaseUrl,
                AllowedAgents = ucp?.AllowedAgents != null ? [.. ucp.AllowedAgents] : null,
                CapabilityCheckout = ucp?.CapabilityCheckout,
                CapabilityOrder = ucp?.CapabilityOrder,
                CapabilityIdentityLinking = ucp?.CapabilityIdentityLinking,
                CapabilityCart = ucp?.CapabilityCart,
                CapabilityCatalogSearch = ucp?.CapabilityCatalogSearch,
                CapabilityCatalogLookup = ucp?.CapabilityCatalogLookup,
                ExtensionDiscount = ucp?.ExtensionDiscount,
                ExtensionFulfillment = ucp?.ExtensionFulfillment,
                ExtensionBuyerConsent = ucp?.ExtensionBuyerConsent,
                ExtensionAp2Mandates = ucp?.ExtensionAp2Mandates,
                WebhookTimeoutSeconds = ucp?.WebhookTimeoutSeconds
            }
        };
    }

    private static void ValidateConfiguration(
        StoreConfigurationDto configuration,
        CrudResult<StoreConfigurationDto> result)
    {
        var storePanel = configuration.Store;
        if (storePanel != null)
        {
            var invoicePrefix = NullIfWhiteSpace(storePanel.InvoiceNumberPrefix);
            if (invoicePrefix != null && invoicePrefix.Length > MaxInvoiceNumberPrefixLength)
            {
                result.AddErrorMessage($"Invoice number prefix must be {MaxInvoiceNumberPrefixLength} characters or fewer.");
            }

            var storeName = NullIfWhiteSpace(storePanel.Name);
            if (storeName != null && storeName.Length > MaxStoreNameLength)
            {
                result.AddErrorMessage($"Store name must be {MaxStoreNameLength} characters or fewer.");
            }

            var storeEmail = NullIfWhiteSpace(storePanel.Email);
            if (storeEmail != null && storeEmail.Length > MaxStoreEmailLength)
            {
                result.AddErrorMessage($"Store email must be {MaxStoreEmailLength} characters or fewer.");
            }

            var storePhone = NullIfWhiteSpace(storePanel.Phone);
            if (storePhone != null && storePhone.Length > MaxStorePhoneLength)
            {
                result.AddErrorMessage($"Store phone must be {MaxStorePhoneLength} characters or fewer.");
            }

            var websiteUrl = NullIfWhiteSpace(storePanel.WebsiteUrl);
            if (websiteUrl != null)
            {
                if (websiteUrl.Length > MaxStoreWebsiteUrlLength)
                {
                    result.AddErrorMessage($"Store website URL must be {MaxStoreWebsiteUrlLength} characters or fewer.");
                }
                else if (!IsValidAbsoluteHttpUrl(websiteUrl))
                {
                    result.AddErrorMessage("Store website URL must be a valid HTTP or HTTPS URL.");
                }
            }

            if (storePanel.Address != null && storePanel.Address.Length > MaxStoreAddressLength)
            {
                result.AddErrorMessage($"Store address must be {MaxStoreAddressLength} characters or fewer.");
            }

            if (!string.IsNullOrWhiteSpace(storePanel.StoreCurrencyCode) &&
                NormalizeCurrencyCode(storePanel.StoreCurrencyCode) == null)
            {
                result.AddErrorMessage("Store currency code must be a valid 3-letter ISO 4217 code (e.g., USD, GBP, EUR).");
            }

            if (!string.IsNullOrWhiteSpace(storePanel.DefaultShippingCountry) &&
                NormalizeCountryCode(storePanel.DefaultShippingCountry) == null)
            {
                result.AddErrorMessage("Default shipping country must be a valid 2-letter ISO country code (e.g., US, GB).");
            }
        }

        var checkout = configuration.Checkout;
        if (checkout != null)
        {
            var confirmationRedirectUrl = NullIfWhiteSpace(checkout.ConfirmationRedirectUrl);
            if (confirmationRedirectUrl != null && !IsValidHttpOrRelativeUrl(confirmationRedirectUrl))
            {
                result.AddErrorMessage("Confirmation redirect URL must be a valid HTTP/HTTPS URL or a relative path starting with '/'.");
            }

            var customScriptUrl = NullIfWhiteSpace(checkout.CustomScriptUrl);
            if (customScriptUrl != null && !IsValidHttpOrRelativeUrl(customScriptUrl))
            {
                result.AddErrorMessage("Custom script URL must be a valid HTTP/HTTPS URL or a relative path starting with '/'.");
            }
        }

        var ucp = configuration.Ucp;
        if (ucp != null)
        {
            var termsUrl = NullIfWhiteSpace(ucp.TermsUrl);
            if (termsUrl != null && !IsValidHttpOrRelativeUrl(termsUrl))
            {
                result.AddErrorMessage("UCP terms URL must be a valid HTTP/HTTPS URL or a relative path starting with '/'.");
            }

            var privacyUrl = NullIfWhiteSpace(ucp.PrivacyUrl);
            if (privacyUrl != null && !IsValidHttpOrRelativeUrl(privacyUrl))
            {
                result.AddErrorMessage("UCP privacy URL must be a valid HTTP/HTTPS URL or a relative path starting with '/'.");
            }

            var publicBaseUrl = NullIfWhiteSpace(ucp.PublicBaseUrl);
            if (publicBaseUrl != null && !IsValidAbsoluteHttpUrl(publicBaseUrl))
            {
                result.AddErrorMessage("UCP public base URL must be a valid HTTP or HTTPS URL.");
            }

            if (ucp.AllowedAgents != null)
            {
                foreach (var entry in ucp.AllowedAgents)
                {
                    var trimmed = NullIfWhiteSpace(entry);
                    if (trimmed == null || trimmed == "*")
                    {
                        continue;
                    }

                    if (!IsValidAbsoluteHttpUrl(trimmed))
                    {
                        result.AddErrorMessage($"Allowed agent entry '{trimmed}' must be '*' or a valid HTTP/HTTPS URL.");
                    }
                }
            }

            if (ucp.WebhookTimeoutSeconds is < MinWebhookTimeoutSeconds or > MaxWebhookTimeoutSeconds)
            {
                result.AddErrorMessage($"UCP webhook timeout must be between {MinWebhookTimeoutSeconds} and {MaxWebhookTimeoutSeconds} seconds.");
            }
        }
    }

    private static bool IsValidAbsoluteHttpUrl(string value)
    {
        if (value.Contains('\r') || value.Contains('\n'))
        {
            return false;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
               (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsValidHttpOrRelativeUrl(string value)
    {
        if (value.Contains('\r') || value.Contains('\n'))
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

        return IsValidAbsoluteHttpUrl(value);
    }

    private static void ApplyConfiguration(StoreConfigurationDto configuration, MerchelloStore store)
    {
        var storePanel = configuration.Store ?? new StoreConfigurationStorePanelDto();
        var reminders = configuration.InvoiceReminders ?? new StoreConfigurationInvoiceRemindersDto();
        var policies = configuration.Policies ?? new StoreConfigurationPoliciesDto();
        var checkout = configuration.Checkout ?? new StoreConfigurationCheckoutDto();
        var orderTerms = checkout.OrderTerms ?? new StoreConfigurationOrderTermsDto();
        var abandoned = configuration.AbandonedCheckout ?? new StoreConfigurationAbandonedCheckoutDto();
        var email = configuration.Email ?? new StoreConfigurationEmailDto();
        var theme = email.Theme ?? new StoreConfigurationEmailThemeDto();
        var ucp = configuration.Ucp ?? new StoreConfigurationUcpDto();

        var sanitizedAllowedAgents = ucp.AllowedAgents?
            .Select(NullIfWhiteSpace)
            .Where(x => x != null)
            .Cast<string>()
            .ToList();

        store.InvoiceNumberPrefix = string.IsNullOrWhiteSpace(storePanel.InvoiceNumberPrefix)
            ? "INV-"
            : storePanel.InvoiceNumberPrefix.Trim();
        store.DisplayPricesIncTax = storePanel.DisplayPricesIncTax;
        store.ShowStockLevels = storePanel.ShowStockLevels;
        store.LowStockThreshold = Math.Max(0, storePanel.LowStockThreshold);
        store.StoreName = string.IsNullOrWhiteSpace(storePanel.Name)
            ? "Acme Store"
            : storePanel.Name.Trim();
        store.StoreEmail = NullIfWhiteSpace(storePanel.Email);
        store.StorePhone = NullIfWhiteSpace(storePanel.Phone);
        store.StoreWebsiteUrl = NullIfWhiteSpace(storePanel.WebsiteUrl);
        store.StoreAddress = string.IsNullOrWhiteSpace(storePanel.Address)
            ? "123 Commerce Street\nNew York, NY 10001\nUnited States"
            : storePanel.Address;
        store.StoreLogoMediaKey = storePanel.LogoMediaKey;
        var normalizedCurrency = NormalizeCurrencyCode(storePanel.StoreCurrencyCode);
        if (normalizedCurrency != null)
        {
            store.StoreCurrencyCode = normalizedCurrency;
        }

        if (storePanel.DefaultShippingCountry != null)
        {
            store.DefaultShippingCountry = NormalizeCountryCode(storePanel.DefaultShippingCountry);
        }
        store.Ucp = new MerchelloStoreUcpSettings
        {
            TermsUrl = NullIfWhiteSpace(ucp.TermsUrl),
            PrivacyUrl = NullIfWhiteSpace(ucp.PrivacyUrl),
            PublicBaseUrl = NullIfWhiteSpace(ucp.PublicBaseUrl),
            AllowedAgents = sanitizedAllowedAgents is { Count: > 0 } ? sanitizedAllowedAgents : null,
            CapabilityCheckout = ucp.CapabilityCheckout,
            CapabilityOrder = ucp.CapabilityOrder,
            CapabilityIdentityLinking = ucp.CapabilityIdentityLinking,
            CapabilityCart = ucp.CapabilityCart,
            CapabilityCatalogSearch = ucp.CapabilityCatalogSearch,
            CapabilityCatalogLookup = ucp.CapabilityCatalogLookup,
            ExtensionDiscount = ucp.ExtensionDiscount,
            ExtensionFulfillment = ucp.ExtensionFulfillment,
            ExtensionBuyerConsent = ucp.ExtensionBuyerConsent,
            ExtensionAp2Mandates = ucp.ExtensionAp2Mandates,
            WebhookTimeoutSeconds = ucp.WebhookTimeoutSeconds
        };

        store.InvoiceReminders = new MerchelloStoreInvoiceRemindersSettings
        {
            ReminderDaysBeforeDue = Math.Max(0, reminders.ReminderDaysBeforeDue),
            OverdueReminderIntervalDays = Math.Max(1, reminders.OverdueReminderIntervalDays),
            MaxOverdueReminders = Math.Max(0, reminders.MaxOverdueReminders),
            CheckIntervalHours = Math.Max(1, reminders.CheckIntervalHours)
        };

        store.Policies = new MerchelloStorePoliciesSettings
        {
            TermsContent = policies.TermsContent,
            PrivacyContent = policies.PrivacyContent
        };

        store.Checkout = new MerchelloStoreCheckoutSettings
        {
            HeaderBackgroundImageMediaKey = checkout.HeaderBackgroundImageMediaKey,
            HeaderBackgroundColor = NullIfWhiteSpace(checkout.HeaderBackgroundColor),
            LogoPosition = ParseLogoPosition(checkout.LogoPosition),
            LogoMaxWidth = Math.Max(1, checkout.LogoMaxWidth),
            PrimaryColor = string.IsNullOrWhiteSpace(checkout.PrimaryColor) ? "#000000" : checkout.PrimaryColor,
            AccentColor = string.IsNullOrWhiteSpace(checkout.AccentColor) ? "#0066FF" : checkout.AccentColor,
            BackgroundColor = string.IsNullOrWhiteSpace(checkout.BackgroundColor) ? "#FFFFFF" : checkout.BackgroundColor,
            TextColor = string.IsNullOrWhiteSpace(checkout.TextColor) ? "#333333" : checkout.TextColor,
            ErrorColor = string.IsNullOrWhiteSpace(checkout.ErrorColor) ? "#DC2626" : checkout.ErrorColor,
            HeadingFontFamily = string.IsNullOrWhiteSpace(checkout.HeadingFontFamily) ? "system-ui" : checkout.HeadingFontFamily,
            BodyFontFamily = string.IsNullOrWhiteSpace(checkout.BodyFontFamily) ? "system-ui" : checkout.BodyFontFamily,
            BillingPhoneRequired = checkout.BillingPhoneRequired,
            ConfirmationRedirectUrl = NullIfWhiteSpace(checkout.ConfirmationRedirectUrl),
            CustomScriptUrl = NullIfWhiteSpace(checkout.CustomScriptUrl),
            OrderTerms = new OrderTermsSettings
            {
                ShowCheckbox = orderTerms.ShowCheckbox,
                CheckboxText = string.IsNullOrWhiteSpace(orderTerms.CheckboxText)
                    ? "I agree to the {terms:Terms & Conditions} and {privacy:Privacy Policy}"
                    : orderTerms.CheckboxText,
                CheckboxRequired = orderTerms.CheckboxRequired
            }
        };

        store.AbandonedCheckout = new MerchelloStoreAbandonedCheckoutSettings
        {
            AbandonmentThresholdHours = Math.Max(0.5, abandoned.AbandonmentThresholdHours),
            RecoveryExpiryDays = Math.Max(1, abandoned.RecoveryExpiryDays),
            CheckIntervalMinutes = Math.Max(5, abandoned.CheckIntervalMinutes),
            FirstEmailDelayHours = Math.Max(0, abandoned.FirstEmailDelayHours),
            ReminderEmailDelayHours = Math.Max(0, abandoned.ReminderEmailDelayHours),
            FinalEmailDelayHours = Math.Max(0, abandoned.FinalEmailDelayHours),
            MaxRecoveryEmails = Math.Max(0, abandoned.MaxRecoveryEmails)
        };

        store.Email = new MerchelloStoreEmailSettings
        {
            DefaultFromAddress = NullIfWhiteSpace(email.DefaultFromAddress),
            DefaultFromName = NullIfWhiteSpace(email.DefaultFromName),
            Theme = new MerchelloStoreEmailThemeSettings
            {
                PrimaryColor = string.IsNullOrWhiteSpace(theme.PrimaryColor) ? "#007bff" : theme.PrimaryColor,
                TextColor = string.IsNullOrWhiteSpace(theme.TextColor) ? "#333333" : theme.TextColor,
                BackgroundColor = string.IsNullOrWhiteSpace(theme.BackgroundColor) ? "#f4f4f4" : theme.BackgroundColor,
                FontFamily = string.IsNullOrWhiteSpace(theme.FontFamily) ? "'Helvetica Neue', Helvetica, Arial, sans-serif" : theme.FontFamily,
                SecondaryTextColor = string.IsNullOrWhiteSpace(theme.SecondaryTextColor) ? "#666666" : theme.SecondaryTextColor,
                ContentBackgroundColor = string.IsNullOrWhiteSpace(theme.ContentBackgroundColor) ? "#ffffff" : theme.ContentBackgroundColor
            }
        };
    }

    private static LogoPosition ParseLogoPosition(string? value)
    {
        return Enum.TryParse<LogoPosition>(value, true, out var parsed)
            ? parsed
            : LogoPosition.Left;
    }

    private static MerchelloSettings CloneMerchelloSettings(MerchelloSettings? source)
    {
        if (source == null)
        {
            return new MerchelloSettings();
        }

        return new MerchelloSettings
        {
            EnableCheckout = source.EnableCheckout,
            EnableProductRendering = source.EnableProductRendering,
            InstallSeedData = source.InstallSeedData,
            InvoiceNumberPrefix = source.InvoiceNumberPrefix,
            Store = source.Store == null
                ? new StoreSettings()
                : new StoreSettings
                {
                    Name = source.Store.Name,
                    Email = source.Store.Email,
                    Phone = source.Store.Phone,
                    LogoUrl = source.Store.LogoUrl,
                    WebsiteUrl = source.Store.WebsiteUrl,
                    Address = source.Store.Address,
                    TermsUrl = source.Store.TermsUrl,
                    PrivacyUrl = source.Store.PrivacyUrl
                },
            Cookies = source.Cookies == null
                ? new StorefrontCookieSettings()
                : new StorefrontCookieSettings
                {
                    SameSite = source.Cookies.SameSite,
                    Domain = source.Cookies.Domain,
                    Path = source.Cookies.Path
                },
            StoreCurrencyCode = source.StoreCurrencyCode,
            DefaultShippingCountry = source.DefaultShippingCountry,
            DisplayPricesIncTax = source.DisplayPricesIncTax,
            ShowStockLevels = source.ShowStockLevels,
            DefaultRounding = source.DefaultRounding,
            OrderGroupingStrategy = source.OrderGroupingStrategy,
            ShippingAutoSelectStrategy = source.ShippingAutoSelectStrategy,
            OptionTypeAliases = source.OptionTypeAliases != null ? [.. source.OptionTypeAliases] : [],
            OptionUiAliases = source.OptionUiAliases != null ? [.. source.OptionUiAliases] : [],
            MaxProductOptions = source.MaxProductOptions,
            MaxOptionValuesPerOption = source.MaxOptionValuesPerOption,
            LowStockThreshold = source.LowStockThreshold,
            ProductDescriptionDataTypeKey = source.ProductDescriptionDataTypeKey,
            ProductViewLocations = source.ProductViewLocations != null ? [.. source.ProductViewLocations] : [],
            DefaultMemberGroup = source.DefaultMemberGroup,
            DefaultMemberTypeAlias = source.DefaultMemberTypeAlias,
            DownloadTokenSecret = source.DownloadTokenSecret,
            DefaultDownloadLinkExpiryDays = source.DefaultDownloadLinkExpiryDays,
            DefaultMaxDownloadsPerLink = source.DefaultMaxDownloadsPerLink
        };
    }

    private static CheckoutSettings CloneCheckoutSettings(CheckoutSettings? source)
    {
        if (source == null)
        {
            return new CheckoutSettings();
        }

        return new CheckoutSettings
        {
            HeaderBackgroundImageUrl = source.HeaderBackgroundImageUrl,
            HeaderBackgroundColor = source.HeaderBackgroundColor,
            LogoPosition = source.LogoPosition,
            LogoMaxWidth = source.LogoMaxWidth,
            PrimaryColor = source.PrimaryColor,
            AccentColor = source.AccentColor,
            BackgroundColor = source.BackgroundColor,
            TextColor = source.TextColor,
            ErrorColor = source.ErrorColor,
            HeadingFontFamily = source.HeadingFontFamily,
            BodyFontFamily = source.BodyFontFamily,
            BillingPhoneRequired = source.BillingPhoneRequired,
            ConfirmationRedirectUrl = source.ConfirmationRedirectUrl,
            OrderTerms = source.OrderTerms == null
                ? null
                : new OrderTermsSettings
                {
                    ShowCheckbox = source.OrderTerms.ShowCheckbox,
                    CheckboxText = source.OrderTerms.CheckboxText,
                    CheckboxRequired = source.OrderTerms.CheckboxRequired
                },
            SessionSlidingTimeoutMinutes = source.SessionSlidingTimeoutMinutes,
            SessionAbsoluteTimeoutMinutes = source.SessionAbsoluteTimeoutMinutes,
            LogSessionExpirations = source.LogSessionExpirations,
            CustomScriptUrl = source.CustomScriptUrl
        };
    }

    private static AbandonedCheckoutSettings CloneAbandonedCheckoutSettings(AbandonedCheckoutSettings? source)
    {
        if (source == null)
        {
            return new AbandonedCheckoutSettings();
        }

        return new AbandonedCheckoutSettings
        {
            AbandonmentThresholdHours = source.AbandonmentThresholdHours,
            RecoveryExpiryDays = source.RecoveryExpiryDays,
            CheckIntervalMinutes = source.CheckIntervalMinutes,
            RecoveryUrlBase = source.RecoveryUrlBase,
            FirstEmailDelayHours = source.FirstEmailDelayHours,
            ReminderEmailDelayHours = source.ReminderEmailDelayHours,
            FinalEmailDelayHours = source.FinalEmailDelayHours,
            MaxRecoveryEmails = source.MaxRecoveryEmails
        };
    }

    private static InvoiceReminderSettings CloneInvoiceReminderSettings(InvoiceReminderSettings? source)
    {
        if (source == null)
        {
            return new InvoiceReminderSettings();
        }

        return new InvoiceReminderSettings
        {
            ReminderDaysBeforeDue = source.ReminderDaysBeforeDue,
            OverdueReminderIntervalDays = source.OverdueReminderIntervalDays,
            MaxOverdueReminders = source.MaxOverdueReminders,
            CheckIntervalHours = source.CheckIntervalHours
        };
    }

    private static EmailSettings CloneEmailSettings(EmailSettings? source)
    {
        if (source == null)
        {
            return new EmailSettings();
        }

        return new EmailSettings
        {
            TemplateViewLocations = source.TemplateViewLocations != null ? [.. source.TemplateViewLocations] : [],
            DefaultFromAddress = source.DefaultFromAddress,
            DefaultFromName = source.DefaultFromName,
            MaxRetries = source.MaxRetries,
            RetryDelaysSeconds = source.RetryDelaysSeconds != null ? [.. source.RetryDelaysSeconds] : [],
            DeliveryRetentionDays = source.DeliveryRetentionDays,
            Theme = source.Theme == null
                ? new EmailThemeSettings()
                : new EmailThemeSettings
                {
                    PrimaryColor = source.Theme.PrimaryColor,
                    TextColor = source.Theme.TextColor,
                    BackgroundColor = source.Theme.BackgroundColor,
                    FontFamily = source.Theme.FontFamily,
                    SecondaryTextColor = source.Theme.SecondaryTextColor,
                    ContentBackgroundColor = source.Theme.ContentBackgroundColor
                },
            MaxAttachmentSizeBytes = source.MaxAttachmentSizeBytes,
            MaxTotalAttachmentSizeBytes = source.MaxTotalAttachmentSizeBytes,
            AttachmentStoragePath = source.AttachmentStoragePath,
            AttachmentRetentionHours = source.AttachmentRetentionHours
        };
    }

    private static MerchelloStorePoliciesSettings ClonePoliciesSettings(MerchelloStorePoliciesSettings? source)
    {
        if (source == null)
        {
            return new MerchelloStorePoliciesSettings();
        }

        return new MerchelloStorePoliciesSettings
        {
            TermsContent = source.TermsContent,
            PrivacyContent = source.PrivacyContent
        };
    }

    private static MerchelloStoreUcpSettings CloneUcpSettings(MerchelloStoreUcpSettings? source)
    {
        if (source == null)
        {
            return new MerchelloStoreUcpSettings();
        }

        return new MerchelloStoreUcpSettings
        {
            TermsUrl = source.TermsUrl,
            PrivacyUrl = source.PrivacyUrl,
            PublicBaseUrl = source.PublicBaseUrl,
            AllowedAgents = source.AllowedAgents != null ? [.. source.AllowedAgents] : null,
            CapabilityCheckout = source.CapabilityCheckout,
            CapabilityOrder = source.CapabilityOrder,
            CapabilityIdentityLinking = source.CapabilityIdentityLinking,
            CapabilityCart = source.CapabilityCart,
            CapabilityCatalogSearch = source.CapabilityCatalogSearch,
            CapabilityCatalogLookup = source.CapabilityCatalogLookup,
            ExtensionDiscount = source.ExtensionDiscount,
            ExtensionFulfillment = source.ExtensionFulfillment,
            ExtensionBuyerConsent = source.ExtensionBuyerConsent,
            ExtensionAp2Mandates = source.ExtensionAp2Mandates,
            WebhookTimeoutSeconds = source.WebhookTimeoutSeconds
        };
    }

    private static void EnsureStoreSections(MerchelloStore store)
    {
        store.Ucp ??= new MerchelloStoreUcpSettings();
        store.InvoiceReminders ??= new MerchelloStoreInvoiceRemindersSettings();
        store.Policies ??= new MerchelloStorePoliciesSettings();
        store.Checkout ??= new MerchelloStoreCheckoutSettings();
        store.Checkout.OrderTerms ??= new OrderTermsSettings();
        store.AbandonedCheckout ??= new MerchelloStoreAbandonedCheckoutSettings();
        store.Email ??= new MerchelloStoreEmailSettings();
        store.Email.Theme ??= new MerchelloStoreEmailThemeSettings();
    }

    private string? ResolveWebsiteUrl(string? configuredWebsiteUrl, string? fallbackWebsiteUrl)
    {
        var normalizedConfigured = NullIfWhiteSpace(configuredWebsiteUrl);
        if (!string.IsNullOrWhiteSpace(normalizedConfigured))
        {
            return normalizedConfigured;
        }

        var normalizedFallback = NullIfWhiteSpace(fallbackWebsiteUrl);
        if (!string.IsNullOrWhiteSpace(normalizedFallback))
        {
            return normalizedFallback;
        }

        var request = httpContextAccessor.HttpContext?.Request;
        if (request?.Host.HasValue == true)
        {
            var pathBase = request.PathBase.HasValue
                ? request.PathBase.Value?.TrimEnd('/')
                : string.Empty;
            return $"{request.Scheme}://{request.Host.Value}{pathBase}";
        }

        return null;
    }

    private string ResolveCurrencyCode(string? configuredCurrencyCode) =>
        NormalizeCurrencyCode(configuredCurrencyCode)
        ?? NormalizeCurrencyCode(merchelloOptions.CurrentValue.StoreCurrencyCode)
        ?? "USD";

    private string? ResolveDefaultShippingCountry(string? configuredCountryCode) =>
        NormalizeCountryCode(configuredCountryCode)
        ?? NormalizeCountryCode(merchelloOptions.CurrentValue.DefaultShippingCountry);

    private static string? NormalizeCurrencyCode(string? value)
    {
        var trimmed = NullIfWhiteSpace(value);
        if (trimmed == null || trimmed.Length != 3 || !trimmed.All(char.IsAsciiLetter))
        {
            return null;
        }

        return trimmed.ToUpperInvariant();
    }

    private static string? NormalizeCountryCode(string? value)
    {
        var trimmed = NullIfWhiteSpace(value);
        if (trimmed == null || trimmed.Length != 2 || !trimmed.All(char.IsAsciiLetter))
        {
            return null;
        }

        return trimmed.ToUpperInvariant();
    }

    private static string FormatStoreMode(StoreMode mode) =>
        mode == StoreMode.Advanced ? "advanced" : "simple";

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string NormalizeStoreKey(string? storeKey) =>
        string.IsNullOrWhiteSpace(storeKey)
            ? DefaultStoreKey
            : storeKey.Trim().ToLowerInvariant();

    private static MerchelloStore CreateDefaultStore(string storeKey)
    {
        var store = new MerchelloStore
        {
            StoreKey = NormalizeStoreKey(storeKey)
        };
        EnsureStoreSections(store);
        return store;
    }
}

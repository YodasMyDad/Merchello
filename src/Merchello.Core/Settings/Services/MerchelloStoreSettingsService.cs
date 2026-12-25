using System.Collections.Concurrent;
using System.Net.Mail;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core.Accounting;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Email;
using Merchello.Core.Email.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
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
    ILogger<MerchelloStoreSettingsService> logger,
    IOptionsMonitor<ProtocolSettings>? protocolOptions = null,
    IStoreContext? storeContext = null) : IMerchelloStoreSettingsService
{
    private const string DefaultStoreKey = "default";
    private const string ProtocolsCacheTag = "protocols";
    private const int MaxReadAttempts = 3;
    private const int MaxSaveAttempts = 5;
    private static readonly TimeSpan RuntimeSnapshotTtl = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, (MerchelloStoreRuntimeSettings Settings, DateTime ExpiresAtUtc)> RuntimeSnapshotCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Settings that were read or saved before, per site (each site has one cache service). They outlive the cache and
    /// are used only when the database cannot be read.
    /// </summary>
    private static readonly ConditionalWeakTable<ICacheService, ConcurrentDictionary<string, MerchelloStore>> LastGoodStores = new();

    /// <summary>
    /// Goes up when settings change on any server. A read that began before the change must not stay in a cache.
    /// </summary>
    private static long _settingsGeneration;

    private ConcurrentDictionary<string, MerchelloStore> LastGood =>
        LastGoodStores.GetValue(cacheService, static _ => new(StringComparer.OrdinalIgnoreCase));

    internal static void ClearRuntimeSnapshotCache(string? storeKey = null)
    {
        Interlocked.Increment(ref _settingsGeneration);
        if (string.IsNullOrWhiteSpace(storeKey))
        {
            RuntimeSnapshotCache.Clear();
            return;
        }

        RuntimeSnapshotCache.TryRemove(NormalizeStoreKey(storeKey), out _);
    }

    private string GetActiveStoreKey() => NormalizeStoreKey(storeContext?.CurrentStoreKey);
    private const string DefaultOrderTermsCheckboxText =
        "I agree to the {terms:Terms & Conditions} and {privacy:Privacy Policy}";

    private const int MaxInvoiceNumberPrefixLength = 20;
    private const int MaxStoreNameLength = 200;
    private const int MaxStoreEmailLength = 254;
    private const int MaxStorePhoneLength = 50;
    private const int MaxStoreWebsiteUrlLength = 500;
    private const int MaxStoreAddressLength = 2000;
    private const int MaxTaxRegistrationNumberLength = 100;
    private const int MaxDocumentFooterNotesLength = 1000;
    private const int MaxEmailFromNameLength = 200;
    private const int MaxEmailFooterTextLength = 1000;
    private const int MaxEmailSocialLinks = 10;
    private const int MaxSocialLabelLength = 60;
    private const int MaxSocialUrlLength = 500;
    private const int MinEmailLogoMaxWidth = 40;
    private const int MaxEmailLogoMaxWidth = 400;
    private const int MaxFontFamilyLength = 200;
    private const int MinWebhookTimeoutSeconds = 1;
    private const int MaxWebhookTimeoutSeconds = 300;
    private static readonly Regex HexColorRegex = new(@"^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$", RegexOptions.Compiled);
    private static readonly Regex SafeFontFamilyRegex = new(@"^[a-zA-Z0-9\s,'-]+$", RegexOptions.Compiled);
    private static readonly Regex HtmlTagRegex = new(@"<[^>]+>", RegexOptions.Compiled);

    public StoreConfigurationDto GetStoreConfiguration() =>
        GetStoreConfigurationAsync().GetAwaiter().GetResult();

    public async Task<StoreConfigurationDto> GetStoreConfigurationAsync(CancellationToken ct = default)
    {
        // Editors compare with these values, so another server's save must show at once: do not use the cache
        var store = (await ResolveStoreWithStatusAsync(GetActiveStoreKey(), ct, useCache: false)).Store;
        var isCurrencyLocked = await HasAnyInvoicesAsync(store, ct);
        return MapToConfigurationDto(store, isCurrencyLocked);
    }

    public MerchelloStoreRuntimeSettings GetRuntimeSettings() =>
        GetRuntimeSettingsAsync().GetAwaiter().GetResult();

    public MerchelloStoreRuntimeSettings? TryGetCachedRuntimeSettings()
    {
        var storeKey = GetActiveStoreKey();
        if (RuntimeSnapshotCache.TryGetValue(storeKey, out var entry) &&
            entry.ExpiresAtUtc > DateTime.UtcNow)
        {
            return entry.Settings;
        }

        // Not the last good settings: they may be older than a save on another server. Only a failed read uses those.
        return null;
    }

    public async Task<MerchelloStoreRuntimeSettings> GetRuntimeSettingsAsync(CancellationToken ct = default)
    {
        var activeStoreKey = GetActiveStoreKey();
        var generation = Interlocked.Read(ref _settingsGeneration);
        var (store, canCache) = await ResolveStoreWithStatusAsync(activeStoreKey, ct);
        var runtimeSettings = BuildRuntimeSettings(store, isErrorFallback: !canCache && !store.IsPersistedInDatabase);
        if (canCache)
        {
            RuntimeSnapshotCache[activeStoreKey] = (runtimeSettings, DateTime.UtcNow.Add(RuntimeSnapshotTtl));
            if (Interlocked.Read(ref _settingsGeneration) != generation)
            {
                RuntimeSnapshotCache.TryRemove(activeStoreKey, out _);
            }
        }

        return runtimeSettings;
    }

    private MerchelloStoreRuntimeSettings BuildRuntimeSettings(MerchelloStore store, bool isErrorFallback)
    {
        var existsInDb = store.IsPersistedInDatabase;

        var checkoutSection = store.Checkout ?? new MerchelloStoreCheckoutSettings();
        var orderTermsSection = checkoutSection.OrderTerms ?? new OrderTermsSettings();
        var abandonedSection = store.AbandonedCheckout ?? new MerchelloStoreAbandonedCheckoutSettings();
        var remindersSection = store.InvoiceReminders ?? new MerchelloStoreInvoiceRemindersSettings();
        var emailSection = store.Email ?? new MerchelloStoreEmailSettings();
        var emailThemeSection = emailSection.Theme ?? new MerchelloStoreEmailThemeSettings();
        var policiesSection = store.Policies ?? new MerchelloStorePoliciesSettings();
        var ucpSection = store.Ucp ?? new MerchelloStoreUcpSettings();
        var mcpSection = store.Mcp ?? new MerchelloStoreMcpSettings();
        var reviewsSection = store.Reviews ?? new MerchelloStoreReviewsSettings();
        var returnsSection = store.Returns ?? new MerchelloStoreReturnsSettings();
        var backInStockSection = store.BackInStock ?? new MerchelloStoreBackInStockSettings();

        var effectiveTermsUrl = ResolveEffectivePolicyUrl(
            policiesSection.TermsUrl,
            ucpSection.TermsUrl,
            existsInDb ? null : merchelloOptions.CurrentValue.Store?.TermsUrl);
        var effectivePrivacyUrl = ResolveEffectivePolicyUrl(
            policiesSection.PrivacyUrl,
            ucpSection.PrivacyUrl,
            existsInDb ? null : merchelloOptions.CurrentValue.Store?.PrivacyUrl);
        var effectiveRefundPolicyUrl = NullIfWhiteSpace(policiesSection.RefundPolicyUrl)
            ?? (!existsInDb ? NullIfWhiteSpace(merchelloOptions.CurrentValue.Store?.RefundPolicyUrl) : null)
            ?? (HasPolicyContent(policiesSection.RefundPolicyContent) ? "/checkout/refund-policy" : null);
        var effectiveShippingPolicyUrl = NullIfWhiteSpace(policiesSection.ShippingPolicyUrl)
            ?? (!existsInDb ? NullIfWhiteSpace(merchelloOptions.CurrentValue.Store?.ShippingPolicyUrl) : null)
            ?? (HasPolicyContent(policiesSection.ShippingPolicyContent) ? "/checkout/shipping-policy" : null);

        var merchello = CloneMerchelloSettings(merchelloOptions.CurrentValue);
        merchello.StoreCurrencyCode = ResolveCurrencyCode(store.StoreCurrencyCode);
        merchello.DefaultShippingCountry = ResolveDefaultShippingCountry(store.DefaultShippingCountry, existsInDb);
        merchello.InvoiceNumberPrefix = store.InvoiceNumberPrefix;
        merchello.InvoiceNumberTemplate = NullIfWhiteSpace(store.InvoiceNumberTemplate);
        merchello.OrderRoundingMode = store.OrderRoundingMode;
        merchello.DiscountSelectionMode = store.DiscountSelectionMode;
        merchello.TaxCalculationSource = store.TaxCalculationSource;
        merchello.MeasurementSystem = store.MeasurementSystem;
        merchello.FreezeBasketPrices = store.FreezeBasketPrices;
        merchello.PriceFreezeDurationMinutes = store.PriceFreezeDurationMinutes > 0 ? store.PriceFreezeDurationMinutes : 1440;
        merchello.DisplayPricesIncTax = store.DisplayPricesIncTax;
        merchello.PricesIncludeTax = store.PricesIncludeTax;
        merchello.ShippingPricesIncludeTax = store.ShippingPricesIncludeTax;
        merchello.EnableCrossBorderDynamicVat = store.EnableCrossBorderDynamicVat;
        merchello.HomeTaxCountryCode = NullIfWhiteSpace(store.HomeTaxCountryCode)?.ToUpperInvariant();
        merchello.ShowStockLevels = store.ShowStockLevels;
        merchello.LowStockThreshold = store.LowStockThreshold;
        merchello.Store.Name = store.StoreName;
        merchello.Store.Email = store.StoreEmail;
        merchello.Store.Phone = store.StorePhone;
        merchello.Store.LogoMediaKey = store.StoreLogoMediaKey;
        merchello.Store.LogoUrl = mediaUrlResolver.ResolveMediaUrl(store.StoreLogoMediaKey)
            ?? (!existsInDb ? NullIfWhiteSpace(merchello.Store.LogoUrl) : null);
        merchello.Store.WebsiteUrl = ResolveRuntimeWebsiteUrl(
            store.StoreWebsiteUrl,
            !existsInDb ? merchello.Store.WebsiteUrl : null);
        merchello.Store.Address = store.StoreAddress;
        merchello.Store.TaxRegistrationNumber = NullIfWhiteSpace(policiesSection.TaxRegistrationNumber)
            ?? (!existsInDb ? NullIfWhiteSpace(merchello.Store.TaxRegistrationNumber) : null);
        merchello.Store.DocumentFooterNotes = NullIfWhiteSpace(policiesSection.DocumentFooterNotes)
            ?? (!existsInDb ? NullIfWhiteSpace(merchello.Store.DocumentFooterNotes) : null);
        merchello.Store.TermsUrl = effectiveTermsUrl;
        merchello.Store.PrivacyUrl = effectivePrivacyUrl;
        merchello.Store.RefundPolicyUrl = effectiveRefundPolicyUrl;
        merchello.Store.ShippingPolicyUrl = effectiveShippingPolicyUrl;

        var checkout = CloneCheckoutSettings(checkoutOptions.CurrentValue);
        checkout.HeaderBackgroundImageUrl = mediaUrlResolver.ResolveMediaUrl(checkoutSection.HeaderBackgroundImageMediaKey)
            ?? (!existsInDb ? NullIfWhiteSpace(checkout.HeaderBackgroundImageUrl) : null);
        checkout.HeaderBackgroundColor = checkoutSection.HeaderBackgroundColor;
        checkout.LogoPosition = checkoutSection.LogoPosition;
        checkout.LogoMaxWidth = checkoutSection.LogoMaxWidth;
        checkout.ExpressCheckoutLayout = checkoutSection.ExpressCheckoutLayout;
        checkout.PrimaryColor = checkoutSection.PrimaryColor;
        checkout.AccentColor = checkoutSection.AccentColor;
        checkout.BackgroundColor = checkoutSection.BackgroundColor;
        checkout.TextColor = checkoutSection.TextColor;
        checkout.ErrorColor = checkoutSection.ErrorColor;
        checkout.HeadingFontFamily = checkoutSection.HeadingFontFamily;
        checkout.BodyFontFamily = checkoutSection.BodyFontFamily;
        checkout.BillingPhoneRequired = checkoutSection.BillingPhoneRequired;
        checkout.RequireMarketingDoubleOptIn = checkoutSection.RequireMarketingDoubleOptIn;
        checkout.GuestCheckoutPolicy = checkoutSection.GuestCheckoutPolicy;
        checkout.CompanyFieldMode = checkoutSection.CompanyFieldMode;
        checkout.ShowAddressTwoField = checkoutSection.ShowAddressTwoField;
        checkout.ShowMarketingOptIn = checkoutSection.ShowMarketingOptIn;
        checkout.DefaultMarketingOptIn = checkoutSection.DefaultMarketingOptIn;
        checkout.HideGiftCardInputWhenUnused = checkoutSection.HideGiftCardInputWhenUnused;
        checkout.ShowOrderNotes = checkoutSection.ShowOrderNotes;
        checkout.ShowDeliveryInstructions = checkoutSection.ShowDeliveryInstructions;
        checkout.ShowGiftOptions = checkoutSection.ShowGiftOptions;
        checkout.ConfirmationRedirectUrl = checkoutSection.ConfirmationRedirectUrl;
        checkout.CustomScriptUrl = checkoutSection.CustomScriptUrl;
        checkout.OrderTerms ??= new OrderTermsSettings();
        checkout.OrderTerms.ShowCheckbox = orderTermsSection.ShowCheckbox;
        checkout.OrderTerms.CheckboxText = orderTermsSection.CheckboxText;
        checkout.OrderTerms.CheckboxRequired = orderTermsSection.CheckboxRequired;

        var abandonedCheckout = CloneAbandonedCheckoutSettings(abandonedCheckoutOptions.CurrentValue);
        abandonedCheckout.Enabled = abandonedSection.Enabled;
        abandonedCheckout.RequireMarketingConsent = abandonedSection.RequireMarketingConsent;
        abandonedCheckout.AbandonmentThresholdHours = abandonedSection.AbandonmentThresholdHours;
        abandonedCheckout.RecoveryExpiryDays = abandonedSection.RecoveryExpiryDays;
        abandonedCheckout.CheckIntervalMinutes = abandonedSection.CheckIntervalMinutes;
        abandonedCheckout.FirstEmailDelayHours = abandonedSection.FirstEmailDelayHours;
        abandonedCheckout.ReminderEmailDelayHours = abandonedSection.ReminderEmailDelayHours;
        abandonedCheckout.FinalEmailDelayHours = abandonedSection.FinalEmailDelayHours;
        abandonedCheckout.MaxRecoveryEmails = Math.Clamp(abandonedSection.MaxRecoveryEmails, 0, 3);

        var invoiceReminders = CloneInvoiceReminderSettings(invoiceReminderOptions.CurrentValue);
        invoiceReminders.ReminderDaysBeforeDue = remindersSection.ReminderDaysBeforeDue;
        invoiceReminders.OverdueReminderIntervalDays = remindersSection.OverdueReminderIntervalDays;
        invoiceReminders.MaxOverdueReminders = remindersSection.MaxOverdueReminders;
        invoiceReminders.CheckIntervalHours = remindersSection.CheckIntervalHours;

        var email = CloneEmailSettings(emailOptions.CurrentValue);
        email.DefaultFromAddress = emailSection.DefaultFromAddress;
        email.DefaultFromName = emailSection.DefaultFromName;
        email.DefaultReplyToAddress = emailSection.DefaultReplyToAddress;
        email.HeaderLogoMediaKey = emailSection.HeaderLogoMediaKey;
        email.HeaderLogoUrl = mediaUrlResolver.ResolveMediaUrl(emailSection.HeaderLogoMediaKey)
            ?? (!existsInDb ? NullIfWhiteSpace(email.HeaderLogoUrl) : null);
        email.HeaderBackgroundColor = NullIfWhiteSpace(emailSection.HeaderBackgroundColor);
        email.LogoMaxWidth = emailSection.LogoMaxWidth > 0
            ? Math.Clamp(emailSection.LogoMaxWidth, MinEmailLogoMaxWidth, MaxEmailLogoMaxWidth)
            : 150;
        email.DefaultFooterText = NullIfWhiteSpace(emailSection.DefaultFooterText);
        email.SocialLinks = (emailSection.SocialLinks ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s.Url))
            .Select(s => new EmailSocialLink
            {
                Platform = s.Platform?.Trim() ?? string.Empty,
                Label = NullIfWhiteSpace(s.Label),
                Url = s.Url.Trim()
            })
            .ToList();
        email.Theme.PrimaryColor = emailThemeSection.PrimaryColor;
        email.Theme.TextColor = emailThemeSection.TextColor;
        email.Theme.BackgroundColor = emailThemeSection.BackgroundColor;
        email.Theme.FontFamily = emailThemeSection.FontFamily;
        email.Theme.SecondaryTextColor = emailThemeSection.SecondaryTextColor;
        email.Theme.ContentBackgroundColor = emailThemeSection.ContentBackgroundColor;

        var effectiveProtocols = BuildEffectiveProtocolSettings(protocolOptions?.CurrentValue, ucpSection);
        var runtimePolicies = ClonePoliciesSettings(policiesSection);
        runtimePolicies.TermsUrl = effectiveTermsUrl;
        runtimePolicies.PrivacyUrl = effectivePrivacyUrl;
        runtimePolicies.RefundPolicyUrl = effectiveRefundPolicyUrl;
        runtimePolicies.ShippingPolicyUrl = effectiveShippingPolicyUrl;

        var runtimeUcp = CloneUcpSettings(ucpSection);
        runtimeUcp.TermsUrl = effectiveTermsUrl;
        runtimeUcp.PrivacyUrl = effectivePrivacyUrl;
        if (isErrorFallback)
        {
            // Fail closed until migrations have created the settings table, instead of allowing every agent
            runtimeUcp.AllowedAgents = [];
            effectiveProtocols.Ucp.AllowedAgents = [];
        }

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
            Protocols = effectiveProtocols,
            Policies = runtimePolicies,
            Ucp = runtimeUcp,
            Mcp = CloneMcpSettings(mcpSection),
            Reviews = CloneReviewsSettings(reviewsSection),
            Returns = CloneReturnsSettings(returnsSection),
            BackInStock = CloneBackInStockSettings(backInStockSection)
        };
    }

    public async Task<CrudResult<StoreConfigurationDto>> SaveStoreConfigurationAsync(
        StoreConfigurationDto configuration,
        CancellationToken ct = default)
    {
        var result = new CrudResult<StoreConfigurationDto>();
        if (!EnsureNotAllStoresScope(result))
        {
            return result;
        }

        if (configuration == null)
        {
            result.AddErrorMessage("Configuration is required.");
            return result;
        }

        var saved = await SaveConfigurationAsync(
            configuration.StoreKey,
            (current, errors) =>
            {
                if (configuration.Version != null && configuration.Version != current.Version)
                {
                    // Sending the same settings again, for example after a lost response, changes nothing
                    if (StoreConfigurationChanges.GetVersion(configuration) == current.Version)
                    {
                        return configuration;
                    }

                    errors.AddErrorMessage(
                        "Store configuration conflict: these settings were changed after they were loaded, and saving them all would undo that. Nothing was saved. Reload the settings and make your change again. API callers can leave out 'version' to replace all settings.");
                    return null;
                }

                return configuration;
            },
            canChangeAdministratorSettings: true,
            ct);

        CopyMessages(saved, result);
        if (saved.ResultObject != null)
        {
            // Callers in code often change the same object again and save it once more
            configuration.Version = saved.ResultObject.Current.Version;
            result.ResultObject = saved.ResultObject.Current;
        }

        return result;
    }

    public async Task<CrudResult<StoreConfigurationChangeResult>> ChangeStoreConfigurationAsync(
        ChangeStoreConfigurationParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<StoreConfigurationChangeResult>();
        if (!EnsureNotAllStoresScope(result))
        {
            return result;
        }

        if (parameters.Changes.Count == 0)
        {
            result.AddErrorMessage("At least one changed setting is required.");
            return result;
        }

        return await SaveConfigurationAsync(
            parameters.StoreKey,
            (current, errors) => StoreConfigurationChanges.Apply(current, parameters.Changes, errors),
            parameters.CanChangeAdministratorSettings,
            ct);
    }

    /// <summary>
    /// Reads the settings, lets <paramref name="getTarget"/> decide what they become, checks that, and saves it only if
    /// nobody saved in between. Otherwise it starts again with the newer settings.
    /// </summary>
    private async Task<CrudResult<StoreConfigurationChangeResult>> SaveConfigurationAsync(
        string? requestedStoreKey,
        Func<StoreConfigurationDto, CrudResult<StoreConfigurationChangeResult>, StoreConfigurationDto?> getTarget,
        bool canChangeAdministratorSettings,
        CancellationToken ct)
    {
        var normalizedStoreKey = GetActiveStoreKey();
        for (var attempt = 1; ; attempt++)
        {
            var result = new CrudResult<StoreConfigurationChangeResult>();
            if (!string.IsNullOrWhiteSpace(requestedStoreKey) &&
                !string.Equals(NormalizeStoreKey(requestedStoreKey), normalizedStoreKey, StringComparison.OrdinalIgnoreCase))
            {
                result.AddErrorMessage(
                    $"Store configuration conflict: payload targets store '{NormalizeStoreKey(requestedStoreKey)}', but active store is '{normalizedStoreKey}'. Reload settings and try again.");
                return result;
            }

            var existingStore = ToEffectiveStore(await ReadStoreWithRetryAsync(normalizedStoreKey, useCache: false, ct), normalizedStoreKey);
            var current = MapToConfigurationDto(existingStore);
            var target = getTarget(current, result);
            if (target == null || !result.Success)
            {
                return result;
            }

            if (!canChangeAdministratorSettings && StoreConfigurationChanges.ChangesAdministratorSettings(current, target))
            {
                result.Messages.Add(StoreConfigurationChanges.CreateAdministratorRequiredMessage());
                return result;
            }

            await ValidateBeforeSaveAsync(target, existingStore, result, ct);
            if (!result.Success)
            {
                return result;
            }

            var isCurrencyChanging = NormalizeCurrencyCode(target.Store?.StoreCurrencyCode) is { } requestedCurrency &&
                                     requestedCurrency != ResolveCurrencyCode(existingStore.StoreCurrencyCode);
            var hasInvoices = await HasAnyInvoicesAsync(existingStore, ct);
            if (isCurrencyChanging && hasInvoices)
            {
                result.AddErrorMessage("Store currency cannot be changed after orders have been created.");
                return result;
            }

            var saved = await PersistStoreConfigurationAsync(target, normalizedStoreKey, existingStore, current.Version!, ct);
            if (saved == null)
            {
                if (attempt < MaxSaveAttempts)
                {
                    continue;
                }

                result.AddErrorMessage(
                    "Store configuration conflict: other people are saving these settings at the same time. Nothing was saved. Try again.");
                return result;
            }

            await OnStoreSavedAsync(saved, normalizedStoreKey, ct);
            if (!string.Equals(NullIfWhiteSpace(existingStore.StoreWebsiteUrl), NullIfWhiteSpace(saved.StoreWebsiteUrl), StringComparison.OrdinalIgnoreCase))
            {
                await cacheService.RemoveByTagAsync(Constants.CacheTags.Sitemap, ct);
            }

            if (isCurrencyChanging)
            {
                await cacheService.RemoveByTagAsync(Constants.CacheTags.ExchangeRates, ct);
            }

            logger.LogInformation("Saved store configuration for key {StoreKey}", normalizedStoreKey);
            result.ResultObject = new StoreConfigurationChangeResult
            {
                Previous = current,
                Current = MapToConfigurationDto(saved, hasInvoices)
            };
            return result;
        }
    }

    private async Task ValidateBeforeSaveAsync(
        StoreConfigurationDto configuration,
        MerchelloStore existingStore,
        CrudResult<StoreConfigurationChangeResult> result,
        CancellationToken ct)
    {
        var validation = new CrudResult<StoreConfigurationDto>();
        ValidateConfiguration(configuration, validation);
        if (validation.Success)
        {
            var allowedStoreHosts = HasAbsoluteCheckoutSecurityUrl(configuration.Checkout)
                ? await ResolveAllowedStoreHostsAsync(existingStore, configuration.Store?.WebsiteUrl, ct)
                : [];
            ValidateCheckoutSecurityUrls(configuration.Checkout, allowedStoreHosts, validation);
        }

        CopyMessages(validation, result);
    }

    private static void CopyMessages<TFrom, TTo>(CrudResult<TFrom> from, CrudResult<TTo> to)
    {
        foreach (var message in from.Messages)
        {
            to.Messages.Add(message);
        }
    }

    /// <summary>
    /// Makes saved settings visible at once: here, in the other caches that hold them, and on every other server.
    /// </summary>
    private async Task OnStoreSavedAsync(MerchelloStore store, string normalizedStoreKey, CancellationToken ct)
    {
        EnsureStoreSections(store);
        store.IsPersistedInDatabase = true;
        LastGood[normalizedStoreKey] = store;
        ClearRuntimeSnapshotCache(normalizedStoreKey);
        await cacheService.RemoveAsync($"{Constants.CacheKeys.StoreSettingsPrefix}{normalizedStoreKey}", ct);
        await cacheService.RemoveByTagAsync(Constants.CacheTags.StoreSettings, ct);
        await cacheService.RemoveByTagAsync(Constants.CacheTags.StoreDirectory, ct);
        await cacheService.RemoveByTagAsync(ProtocolsCacheTag, ct);
    }

    public async Task<CrudResult<StoreConfigurationDto>> SwitchStoreModeAsync(
        StoreMode targetMode,
        CancellationToken ct = default)
    {
        var result = new CrudResult<StoreConfigurationDto>();
        if (!EnsureNotAllStoresScope(result))
        {
            return result;
        }

        var normalizedStoreKey = GetActiveStoreKey();

        var outcome = await ExecuteStoreTupleWriteWithRetryAsync(
            normalizedStoreKey,
            async (db, store) =>
            {
                var warehouseIds = await StoreModeRule.GetWarehouseIdsAsync(db, store, ct);
                if (targetMode == StoreMode.Simple && StoreModeRule.GetSimpleModeError(warehouseIds.Count) is { } modeError)
                {
                    result.AddErrorMessage(modeError);
                    return (Store: (MerchelloStore?)null, HasInvoices: false, ShouldSave: false);
                }

                var now = DateTime.UtcNow;
                store.StoreMode = targetMode;
                store.SetupCompleted = true;
                store.SetupCompletedUtc ??= now;

                if (targetMode == StoreMode.Simple)
                {
                    if (warehouseIds.Count == 0)
                    {
                        store.DefaultWarehouseId = null;
                    }
                    else if (warehouseIds.Count == 1)
                    {
                        var singleWarehouseId = warehouseIds[0];
                        store.DefaultWarehouseId = singleWarehouseId;

                        // Ensure any physical products in this store missing a warehouse link are attached to the managed default warehouse.
                        var rootQuery = db.RootProducts
                            .AsNoTracking()
                            .AsSplitQuery()
                            .Where(pr => !pr.IsDigitalProduct && !pr.ProductRootWarehouses.Any());

                        if (store.RestrictCatalogToAssignedProducts)
                        {
                            var assignedProductRootIds = await db.MerchelloStoreProducts
                                .AsNoTracking()
                                .Where(sp => sp.StoreId == store.Id)
                                .Select(sp => sp.ProductRootId)
                                .ToListAsync(ct);
                            rootQuery = rootQuery.Where(pr => assignedProductRootIds.Contains(pr.Id));
                        }

                        var unlinkedRoots = await rootQuery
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
                                        // A variant tracked elsewhere starts empty here, so a sold-out one stays sold out
                                        TrackStock = variant.ProductWarehouses.Any(pw => pw.TrackStock)
                                    });
                                }
                            }
                        }
                    }
                }

                store.DateUpdatedUtc = now;
                var isDefaultStore = store.IsDefault || string.Equals(store.StoreKey, DefaultStoreKey, StringComparison.OrdinalIgnoreCase);
                var hasInvoices = await db.Invoices
                    .AsNoTracking()
                    .Where(i => isDefaultStore ? (i.StoreId == null || i.StoreId == store.Id) : i.StoreId == store.Id)
                    .AnyAsync(ct);
                return (Store: (MerchelloStore?)store, HasInvoices: hasInvoices, ShouldSave: true);
            },
            ct);

        if (!result.Success || outcome.Store == null)
        {
            return result;
        }

        await OnStoreSavedAsync(outcome.Store, normalizedStoreKey, ct);

        logger.LogInformation("Switched store mode to {StoreMode}", targetMode);
        result.ResultObject = MapToConfigurationDto(outcome.Store, outcome.HasInvoices);
        return result;
    }

    public async Task<CrudResult<StoreConfigurationDto>> ApplySetupStateAsync(
        ApplyStoreSetupParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<StoreConfigurationDto>();
        if (!EnsureNotAllStoresScope(result))
        {
            return result;
        }

        if (parameters == null)
        {
            result.AddErrorMessage("Setup parameters are required.");
            return result;
        }

        ValidateSetupParameters(parameters, result);
        if (!result.Success)
        {
            return result;
        }

        var normalizedCurrency = NormalizeCurrencyCode(parameters.StoreCurrencyCode)!;
        var normalizedCountry = NormalizeCountryCode(parameters.DefaultShippingCountry);

        var normalizedStoreKey = GetActiveStoreKey();
        var existingStore = await ResolveStoreAsync(normalizedStoreKey, ct);
        var currentCurrency = ResolveCurrencyCode(existingStore.StoreCurrencyCode);
        var isCurrencyChanging = !string.Equals(normalizedCurrency, currentCurrency, StringComparison.OrdinalIgnoreCase);
        var hasInvoices = await HasAnyInvoicesAsync(existingStore, ct);
        if (isCurrencyChanging && hasInvoices)
        {
            result.AddErrorMessage("Store currency cannot be changed after orders have been created.");
            return result;
        }

        var now = DateTime.UtcNow;

        var persisted = await ExecuteStoreWriteWithRetryAsync(
            normalizedStoreKey,
            (_, store) =>
            {
                store.StoreMode = parameters.StoreMode;
                if (parameters.DefaultWarehouseId.HasValue)
                {
                    store.DefaultWarehouseId = parameters.DefaultWarehouseId;
                }

                store.SetupCompleted = true;
                store.SetupCompletedUtc ??= now;
                store.StoreCurrencyCode = normalizedCurrency;
                store.DefaultShippingCountry = normalizedCountry;
                store.StoreName = NullIfWhiteSpace(parameters.StoreName) ?? string.Empty;
                store.StoreEmail = NullIfWhiteSpace(parameters.StoreEmail);
                store.StorePhone = NullIfWhiteSpace(parameters.StorePhone);
                if (!string.IsNullOrWhiteSpace(parameters.StoreWebsiteUrl))
                {
                    store.StoreWebsiteUrl = parameters.StoreWebsiteUrl.Trim();
                }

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
                return Task.CompletedTask;
            },
            ct);

        await OnStoreSavedAsync(persisted, normalizedStoreKey, ct);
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
        if (!EnsureNotAllStoresScope(result))
        {
            return result;
        }

        var normalizedStoreKey = GetActiveStoreKey();
        var now = DateTime.UtcNow;

        var outcome = await ExecuteStoreTupleWriteWithRetryAsync(
            normalizedStoreKey,
            async (db, store) =>
            {
                store.SetupCompleted = true;
                store.SetupCompletedUtc ??= now;

                if (!store.DefaultWarehouseId.HasValue)
                {
                    var warehouseQuery = db.Warehouses.AsNoTracking().AsQueryable();
                    if (store.RestrictWarehousesToAssigned)
                    {
                        var assignedWarehouseIds = await db.MerchelloStoreWarehouses
                            .AsNoTracking()
                            .Where(sw => sw.StoreId == store.Id)
                            .Select(sw => sw.WarehouseId)
                            .ToListAsync(ct);
                        warehouseQuery = warehouseQuery.Where(w => assignedWarehouseIds.Contains(w.Id));
                    }

                    var warehouseIds = await warehouseQuery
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
                var isDefaultStore = store.IsDefault || string.Equals(store.StoreKey, DefaultStoreKey, StringComparison.OrdinalIgnoreCase);
                var hasInvoices = await db.Invoices
                    .AsNoTracking()
                    .Where(i => isDefaultStore ? (i.StoreId == null || i.StoreId == store.Id) : i.StoreId == store.Id)
                    .AnyAsync(ct);
                return (Store: (MerchelloStore?)store, HasInvoices: hasInvoices, ShouldSave: true);
            },
            ct);

        await OnStoreSavedAsync(outcome.Store!, normalizedStoreKey, ct);
        result.ResultObject = MapToConfigurationDto(outcome.Store!, outcome.HasInvoices);
        return result;
    }

    public async Task<CrudResult<bool>> SetGettingStartedDismissedAsync(bool dismissed, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        if (!EnsureNotAllStoresScope(result))
        {
            return result;
        }

        var normalizedStoreKey = GetActiveStoreKey();
        var resolvedStore = await ResolveStoreAsync(normalizedStoreKey, ct);
        var now = DateTime.UtcNow;

        var saved = await ExecuteStoreWriteWithRetryAsync(
            normalizedStoreKey,
            (_, store) =>
            {
                PreserveAutoDetectedStoreState(store, resolvedStore, now);
                store.GettingStartedDismissed = dismissed;
                store.DateUpdatedUtc = now;
                return Task.CompletedTask;
            },
            ct);

        await OnStoreSavedAsync(saved, normalizedStoreKey, ct);
        result.ResultObject = dismissed;
        return result;
    }

    private bool EnsureNotAllStoresScope<T>(CrudResult<T> result)
    {
        if (storeContext is { IsAllStoresScope: true })
        {
            result.AddErrorMessage(
                "Store configuration conflict: cannot modify store settings while 'All Stores' is selected. Select a specific store first.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Returns null, and saves nothing, when the settings are no longer those of <paramref name="expectedVersion"/>.
    /// </summary>
    private async Task<MerchelloStore?> PersistStoreConfigurationAsync(
        StoreConfigurationDto configuration,
        string normalizedStoreKey,
        MerchelloStore resolvedStore,
        string expectedVersion,
        CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        try
        {
            var outcome = await ExecuteStoreTupleWriteWithRetryAsync(
                normalizedStoreKey,
                (db, store) =>
                {
                    store.IsPersistedInDatabase = db.Entry(store).State != EntityState.Detached;
                    EnsureStoreSections(store);
                    if (MapToConfigurationDto(store).Version != expectedVersion)
                    {
                        return Task.FromResult((Store: (MerchelloStore?)null, HasInvoices: false, ShouldSave: false));
                    }

                    PreserveAutoDetectedStoreState(store, resolvedStore, now);
                    ApplyConfiguration(configuration, store);
                    store.StoreKey = normalizedStoreKey;
                    if (string.Equals(normalizedStoreKey, DefaultStoreKey, StringComparison.OrdinalIgnoreCase))
                    {
                        store.IsDefault = true;
                    }

                    if (string.IsNullOrWhiteSpace(store.DisplayName))
                    {
                        store.DisplayName = string.IsNullOrWhiteSpace(store.StoreName) ? normalizedStoreKey : store.StoreName;
                    }

                    store.DateUpdatedUtc = now;
                    return Task.FromResult((Store: (MerchelloStore?)store, HasInvoices: false, ShouldSave: true));
                },
                ct);
            return outcome.Store;
        }
        catch (Exception ex) when (TransientDatabaseRetry.IsTransient(ex))
        {
            logger.LogWarning(ex, "Saving the settings of store {StoreKey} lost to another database write.", normalizedStoreKey);
            return null;
        }
    }

    private Task<MerchelloStore> ExecuteStoreWriteWithRetryAsync(
        string normalizedStoreKey,
        Func<MerchelloDbContext, MerchelloStore, Task> mutateAsync,
        CancellationToken ct) =>
        RetryDeadlockAsync(() => ExecuteStoreWriteAsync(normalizedStoreKey, mutateAsync, ct), ct);

    private Task<(MerchelloStore? Store, bool HasInvoices)> ExecuteStoreTupleWriteWithRetryAsync(
        string normalizedStoreKey,
        Func<MerchelloDbContext, MerchelloStore, Task<(MerchelloStore? Store, bool HasInvoices, bool ShouldSave)>> mutateAsync,
        CancellationToken ct) =>
        RetryDeadlockAsync(() => ExecuteStoreTupleWriteAsync(normalizedStoreKey, mutateAsync, ct), ct);

    /// <summary>
    /// Does the whole read and write again after a deadlock on SQL Server, so <paramref name="saveAsync"/> can run more
    /// than once.
    /// </summary>
    private async Task<T> RetryDeadlockAsync<T>(Func<Task<T>> saveAsync, CancellationToken ct)
    {
        T saved = default!;
        await TransientDatabaseRetry.ExecuteAsync(
            async () => saved = await saveAsync(),
            logger,
            "Saving store settings",
            ct,
            retriesSqliteLocks: false);
        return saved;
    }

    private async Task<MerchelloStore> ExecuteStoreWriteAsync(
        string normalizedStoreKey,
        Func<MerchelloDbContext, MerchelloStore, Task> mutateAsync,
        CancellationToken ct)
    {
        var isNew = false;

        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var persisted = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                await StoreRowLock.LockAsync(db, x => x.StoreKey == normalizedStoreKey, ct);
                var store = await db.MerchelloStores
                    .FirstOrDefaultAsync(x => x.StoreKey == normalizedStoreKey, ct);
                if (store == null)
                {
                    isNew = true;
                    store = CreateDefaultStore(normalizedStoreKey);
                    store.DateCreatedUtc = DateTime.UtcNow;
                    db.MerchelloStores.Add(store);
                }
                else if (string.Equals(normalizedStoreKey, DefaultStoreKey, StringComparison.OrdinalIgnoreCase) &&
                         !store.IsDefault &&
                         !await db.MerchelloStores.AnyAsync(x => x.IsDefault, ct))
                {
                    store.IsDefault = true;
                }

                await mutateAsync(db, store);
                await db.SaveChangesAsync(ct);
                return store;
            });
            scope.Complete();
            return persisted;
        }
        catch (DbUpdateException ex) when (isNew && IsUniqueConstraintViolation(ex))
        {
            logger.LogWarning(
                ex,
                "Concurrent initial store settings write detected for key {StoreKey}. Retrying update against existing row.",
                normalizedStoreKey);

            using var retryScope = efCoreScopeProvider.CreateScope();
            var persisted = await retryScope.ExecuteWriteWithContextAsync(async db =>
            {
                await StoreRowLock.LockAsync(db, x => x.StoreKey == normalizedStoreKey, ct);
                var store = await db.MerchelloStores
                    .FirstOrDefaultAsync(x => x.StoreKey == normalizedStoreKey, ct)
                    ?? throw new InvalidOperationException(
                        $"Store configuration for key '{normalizedStoreKey}' could not be loaded after concurrent insert.",
                        ex);

                await mutateAsync(db, store);
                await db.SaveChangesAsync(ct);
                return store;
            });
            retryScope.Complete();
            return persisted;
        }
    }

    private async Task<(MerchelloStore? Store, bool HasInvoices)> ExecuteStoreTupleWriteAsync(
        string normalizedStoreKey,
        Func<MerchelloDbContext, MerchelloStore, Task<(MerchelloStore? Store, bool HasInvoices, bool ShouldSave)>> mutateAsync,
        CancellationToken ct)
    {
        var isNew = false;

        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var outcome = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                await StoreRowLock.LockAsync(db, x => x.StoreKey == normalizedStoreKey, ct);
                var store = await db.MerchelloStores
                    .FirstOrDefaultAsync(x => x.StoreKey == normalizedStoreKey, ct);
                if (store == null)
                {
                    isNew = true;
                    store = CreateDefaultStore(normalizedStoreKey);
                    store.DateCreatedUtc = DateTime.UtcNow;
                }
                else if (string.Equals(normalizedStoreKey, DefaultStoreKey, StringComparison.OrdinalIgnoreCase) &&
                         !store.IsDefault &&
                         !await db.MerchelloStores.AnyAsync(x => x.IsDefault, ct))
                {
                    store.IsDefault = true;
                }

                var step = await mutateAsync(db, store);
                if (!step.ShouldSave)
                {
                    return (Store: step.Store, HasInvoices: step.HasInvoices);
                }

                if (isNew)
                {
                    db.MerchelloStores.Add(store);
                }

                await db.SaveChangesAsync(ct);
                return (Store: step.Store, HasInvoices: step.HasInvoices);
            });

            scope.Complete();
            return outcome;
        }
        catch (DbUpdateException ex) when (isNew && IsUniqueConstraintViolation(ex))
        {
            logger.LogWarning(
                ex,
                "Concurrent initial store settings write detected for key {StoreKey}. Retrying update against existing row.",
                normalizedStoreKey);

            using var retryScope = efCoreScopeProvider.CreateScope();
            var outcome = await retryScope.ExecuteWriteWithContextAsync(async db =>
            {
                await StoreRowLock.LockAsync(db, x => x.StoreKey == normalizedStoreKey, ct);
                var store = await db.MerchelloStores
                    .FirstOrDefaultAsync(x => x.StoreKey == normalizedStoreKey, ct)
                    ?? throw new InvalidOperationException(
                        $"Store configuration for key '{normalizedStoreKey}' could not be loaded after concurrent insert.",
                        ex);

                var step = await mutateAsync(db, store);
                if (!step.ShouldSave)
                {
                    return (Store: step.Store, HasInvoices: step.HasInvoices);
                }

                await db.SaveChangesAsync(ct);
                return (Store: step.Store, HasInvoices: step.HasInvoices);
            });

            retryScope.Complete();
            return outcome;
        }
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
    {
        for (Exception? current = ex.InnerException; current != null; current = current.InnerException)
        {
            if (current is SqliteException sqliteEx &&
                (sqliteEx.SqliteErrorCode == 19 ||
                 sqliteEx.SqliteExtendedErrorCode is 1555 or 2067))
            {
                return true;
            }

            if (current is SqlException sqlEx && sqlEx.Number is 2601 or 2627)
            {
                return true;
            }
        }

        return false;
    }

    private static void PreserveAutoDetectedStoreState(MerchelloStore store, MerchelloStore resolvedStore, DateTime now)
    {
        if (!store.SetupCompleted && resolvedStore.SetupCompleted)
        {
            store.StoreMode = resolvedStore.StoreMode;
            store.SetupCompleted = true;
            store.SetupCompletedUtc ??= now;
            store.DefaultWarehouseId ??= resolvedStore.DefaultWarehouseId;
        }
    }

    private async Task<MerchelloStore?> GetCachedStoreAsync(string normalized, CancellationToken ct)
    {
        var cacheKey = $"{Constants.CacheKeys.StoreSettingsPrefix}{normalized}";
        var store = await ReadThroughCacheAsync();
        if (store == null || store.CacheGeneration == Interlocked.Read(ref _settingsGeneration))
        {
            return store;
        }

        // The settings may have changed while this copy was being read
        await cacheService.RemoveAsync(cacheKey, ct);
        return await ReadThroughCacheAsync();

        Task<MerchelloStore?> ReadThroughCacheAsync() => cacheService.GetOrCreateAsync(
            cacheKey,
            async token =>
            {
                var generation = Interlocked.Read(ref _settingsGeneration);
                var loaded = await LoadStoreAsync(normalized, token);
                if (loaded != null)
                {
                    loaded.CacheGeneration = generation;
                }

                return loaded;
            },
            TimeSpan.FromMinutes(30),
            [Constants.CacheTags.StoreSettings],
            ct);
    }

    private async Task<MerchelloStore?> LoadStoreAsync(string normalized, CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var store = await scope.ExecuteWithContextAsync(async db =>
        {
            var existing = await db.MerchelloStores
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.StoreKey == normalized, ct);
            if (existing == null && Guid.TryParse(normalized, out var parsedStoreId))
            {
                existing = await db.MerchelloStores
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Id == parsedStoreId, ct);
            }

            var existsInDb = existing != null;
            if (existing != null)
            {
                existing.IsPersistedInDatabase = true;
            }

            // Auto-detect existing upgraded/seeded stores ONLY for the default store when setup hasn't explicitly completed.
            if (string.Equals(normalized, DefaultStoreKey, StringComparison.OrdinalIgnoreCase) &&
                (existing == null || !existing.SetupCompleted))
            {
                var warehouseIds = await db.Warehouses
                    .AsNoTracking()
                    .OrderBy(w => w.DateCreated)
                    .Select(w => w.Id)
                    .Take(2)
                    .ToListAsync(ct);

                var hasProducts = await db.RootProducts
                    .AsNoTracking()
                    .AnyAsync(ct);

                if (warehouseIds.Count > 1)
                {
                    existing ??= CreateUnpersistedPlaceholder(normalized);
                    existing.StoreMode = StoreMode.Advanced;
                    existing.SetupCompleted = true;
                    existing.DefaultWarehouseId ??= warehouseIds[0];
                }
                else if (hasProducts ||
                         (warehouseIds.Count == 1 && await db.Suppliers.AsNoTracking().AnyAsync(ct)))
                {
                    // Existing v1.x stores (single-warehouse, digital-only, or with suppliers)
                    // pre-date Simple Mode — keep them in Advanced Mode so Warehouses,
                    // Suppliers, and Fulfilment Providers remain visible after upgrading.
                    existing ??= CreateUnpersistedPlaceholder(normalized);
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

            // Always return a non-null marker when no DB row exists so CacheService
            // caches the negative lookup instead of querying 3 tables on every request.
            if (existing == null)
            {
                existing = CreateUnpersistedPlaceholder(normalized);
            }
            else
            {
                existing.IsPersistedInDatabase = existsInDb;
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
    }

    private async Task<MerchelloStore> ResolveStoreAsync(string storeKey, CancellationToken ct) =>
        (await ResolveStoreWithStatusAsync(storeKey, ct)).Store;

    /// <summary>
    /// Returns the store's settings. A store without saved settings gets the defaults from appsettings. When the
    /// settings cannot be read, it returns the last ones that could, and otherwise throws.
    /// </summary>
    private async Task<(MerchelloStore Store, bool CanCache)> ResolveStoreWithStatusAsync(
        string storeKey,
        CancellationToken ct,
        bool useCache = true)
    {
        var normalizedStoreKey = NormalizeStoreKey(storeKey);
        try
        {
            var store = await ReadStoreWithRetryAsync(normalizedStoreKey, useCache, ct);
            var effectiveStore = ToEffectiveStore(store, normalizedStoreKey);
            // Also when nothing is saved yet, so that a store that could be read once never fails later on.
            LastGood[normalizedStoreKey] = effectiveStore;
            return (effectiveStore, true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (LastGood.TryGetValue(normalizedStoreKey, out var lastGood))
            {
                logger.LogError(ex,
                    "Could not read the settings of store {StoreKey}. Using the last settings that could be read.",
                    normalizedStoreKey);
                return (lastGood, false);
            }

            if (IsSettingsTableMissing(ex))
            {
                logger.LogInformation(
                    "The store settings table does not exist yet. Using the defaults from appsettings for store {StoreKey}.",
                    normalizedStoreKey);
                return (CreateDefaultStore(normalizedStoreKey), false);
            }

            throw new StoreSettingsUnavailableException(normalizedStoreKey, ex);
        }
    }

    /// <summary>
    /// Tries again after a short database lock. A lock in this read says nothing about the settings.
    /// </summary>
    private async Task<MerchelloStore?> ReadStoreWithRetryAsync(string normalizedStoreKey, bool useCache, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return useCache
                    ? await GetCachedStoreAsync(normalizedStoreKey, ct)
                    : await LoadStoreAsync(normalizedStoreKey, ct);
            }
            catch (Exception ex) when (attempt < MaxReadAttempts && TransientDatabaseRetry.IsTransient(ex))
            {
                logger.LogWarning(ex, "The settings of store {StoreKey} were locked. Trying again.", normalizedStoreKey);
                await Task.Delay(100 * attempt, ct);
            }
        }
    }

    private static bool IsSettingsTableMissing(Exception exception) =>
        StartupStepGuard.IsMissingTableException(exception) &&
        exception.GetBaseException().Message.Contains("merchelloStores", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Fills in the defaults from appsettings when no settings were saved yet, and keeps what was detected from data.
    /// </summary>
    private MerchelloStore ToEffectiveStore(MerchelloStore? store, string normalizedStoreKey)
    {
        if (store is { IsPersistedInDatabase: true })
        {
            return store;
        }

        var defaults = CreateDefaultStore(normalizedStoreKey);
        if (store != null)
        {
            defaults.StoreMode = store.StoreMode;
            defaults.SetupCompleted = store.SetupCompleted;
            defaults.SetupCompletedUtc = store.SetupCompletedUtc;
            defaults.DefaultWarehouseId = store.DefaultWarehouseId;
        }

        return defaults;
    }

    /// <summary>
    /// Used to lock the store's currency. When the check fails, the answer is yes, so the currency cannot change.
    /// </summary>
    private async Task<bool> HasAnyInvoicesAsync(MerchelloStore? store, CancellationToken ct)
    {
        try
        {
            var isDefault = store == null ||
                            store.IsDefault ||
                            string.Equals(store.StoreKey, DefaultStoreKey, StringComparison.OrdinalIgnoreCase);
            var storeId = store?.Id ?? Guid.Empty;

            using var scope = efCoreScopeProvider.CreateScope();
            var task = scope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .AsNoTracking()
                    .Where(i => isDefault
                        ? (i.StoreId == null || i.StoreId == storeId)
                        : i.StoreId == storeId)
                    .AnyAsync(ct));
            var hasInvoices = task != null && await task;
            scope.Complete();
            return hasInvoices;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not check whether the store has invoices. Its currency stays locked.");
            return true;
        }
    }

    private StoreConfigurationDto MapToConfigurationDto(MerchelloStore store, bool isCurrencyLocked = false)
    {
        var existsInDb = store.IsPersistedInDatabase;
        var reminders = store.InvoiceReminders ?? new MerchelloStoreInvoiceRemindersSettings();
        var policies = store.Policies ?? new MerchelloStorePoliciesSettings();
        var checkout = store.Checkout ?? new MerchelloStoreCheckoutSettings();
        var orderTerms = checkout.OrderTerms ?? new OrderTermsSettings();
        var abandoned = store.AbandonedCheckout ?? new MerchelloStoreAbandonedCheckoutSettings();
        var email = store.Email ?? new MerchelloStoreEmailSettings();
        var theme = email.Theme ?? new MerchelloStoreEmailThemeSettings();
        var ucp = store.Ucp;
        var mcp = store.Mcp ?? new MerchelloStoreMcpSettings();
        var reviews = store.Reviews ?? new MerchelloStoreReviewsSettings();
        var returns = store.Returns ?? new MerchelloStoreReturnsSettings();
        var backInStock = store.BackInStock ?? new MerchelloStoreBackInStockSettings();
        var effectiveProtocols = BuildEffectiveProtocolSettings(protocolOptions?.CurrentValue, ucp);

        var effectiveTermsUrl = ResolveEffectivePolicyUrl(
            policies.TermsUrl,
            ucp?.TermsUrl,
            existsInDb ? null : merchelloOptions.CurrentValue.Store?.TermsUrl);
        var effectivePrivacyUrl = ResolveEffectivePolicyUrl(
            policies.PrivacyUrl,
            ucp?.PrivacyUrl,
            existsInDb ? null : merchelloOptions.CurrentValue.Store?.PrivacyUrl);

        // Never fall back to HttpContext.Request in the editable backoffice DTO, otherwise saving
        // any setting from localhost or an internal admin host permanently bakes that host into DB.
        var configuredWebsiteUrl = NullIfWhiteSpace(store.StoreWebsiteUrl)
            ?? (!existsInDb ? NullIfWhiteSpace(merchelloOptions.CurrentValue.Store?.WebsiteUrl) : null);

        var configuration = new StoreConfigurationDto
        {
            StoreKey = store.StoreKey,
            Store = new StoreConfigurationStorePanelDto
            {
                InvoiceNumberPrefix = store.InvoiceNumberPrefix,
                InvoiceNumberTemplate = NullIfWhiteSpace(store.InvoiceNumberTemplate),
                OrderRoundingMode = store.OrderRoundingMode,
                DiscountSelectionMode = store.DiscountSelectionMode,
                TaxCalculationSource = store.TaxCalculationSource,
                MeasurementSystem = store.MeasurementSystem,
                FreezeBasketPrices = store.FreezeBasketPrices,
                PriceFreezeDurationMinutes = store.PriceFreezeDurationMinutes > 0 ? store.PriceFreezeDurationMinutes : 1440,
                Name = store.StoreName,
                Email = store.StoreEmail,
                Phone = store.StorePhone,
                WebsiteUrl = configuredWebsiteUrl,
                Address = store.StoreAddress,
                TaxRegistrationNumber = NullIfWhiteSpace(policies.TaxRegistrationNumber)
                    ?? (!existsInDb ? NullIfWhiteSpace(merchelloOptions.CurrentValue.Store?.TaxRegistrationNumber) : null),
                DocumentFooterNotes = NullIfWhiteSpace(policies.DocumentFooterNotes)
                    ?? (!existsInDb ? NullIfWhiteSpace(merchelloOptions.CurrentValue.Store?.DocumentFooterNotes) : null),
                LogoMediaKey = store.StoreLogoMediaKey,
                LogoUrl = mediaUrlResolver.ResolveMediaUrl(store.StoreLogoMediaKey)
                    ?? (!existsInDb ? NullIfWhiteSpace(merchelloOptions.CurrentValue.Store?.LogoUrl) : null),
                DisplayPricesIncTax = store.DisplayPricesIncTax,
                PricesIncludeTax = store.PricesIncludeTax,
                ShippingPricesIncludeTax = store.ShippingPricesIncludeTax,
                EnableCrossBorderDynamicVat = store.EnableCrossBorderDynamicVat,
                HomeTaxCountryCode = NullIfWhiteSpace(store.HomeTaxCountryCode)?.ToUpperInvariant(),
                ShowStockLevels = store.ShowStockLevels,
                LowStockThreshold = store.LowStockThreshold,
                StoreCurrencyCode = ResolveCurrencyCode(store.StoreCurrencyCode),
                DefaultShippingCountry = ResolveDefaultShippingCountry(store.DefaultShippingCountry, existsInDb),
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
                PrivacyContent = policies.PrivacyContent,
                TermsUrl = effectiveTermsUrl,
                PrivacyUrl = effectivePrivacyUrl,
                RefundPolicyContent = policies.RefundPolicyContent,
                ShippingPolicyContent = policies.ShippingPolicyContent,
                RefundPolicyUrl = NullIfWhiteSpace(policies.RefundPolicyUrl)
                    ?? (!existsInDb ? NullIfWhiteSpace(merchelloOptions.CurrentValue.Store?.RefundPolicyUrl) : null),
                ShippingPolicyUrl = NullIfWhiteSpace(policies.ShippingPolicyUrl)
                    ?? (!existsInDb ? NullIfWhiteSpace(merchelloOptions.CurrentValue.Store?.ShippingPolicyUrl) : null)
            },
            Checkout = new StoreConfigurationCheckoutDto
            {
                HeaderBackgroundImageMediaKey = checkout.HeaderBackgroundImageMediaKey,
                HeaderBackgroundImageUrl = mediaUrlResolver.ResolveMediaUrl(checkout.HeaderBackgroundImageMediaKey)
                    ?? (!existsInDb ? NullIfWhiteSpace(checkoutOptions.CurrentValue.HeaderBackgroundImageUrl) : null),
                HeaderBackgroundColor = checkout.HeaderBackgroundColor,
                LogoPosition = checkout.LogoPosition.ToString(),
                LogoMaxWidth = checkout.LogoMaxWidth,
                ExpressCheckoutLayout = checkout.ExpressCheckoutLayout.ToString(),
                PrimaryColor = checkout.PrimaryColor,
                AccentColor = checkout.AccentColor,
                BackgroundColor = checkout.BackgroundColor,
                TextColor = checkout.TextColor,
                ErrorColor = checkout.ErrorColor,
                HeadingFontFamily = checkout.HeadingFontFamily,
                BodyFontFamily = checkout.BodyFontFamily,
                BillingPhoneRequired = checkout.BillingPhoneRequired,
                RequireMarketingDoubleOptIn = checkout.RequireMarketingDoubleOptIn,
                GuestCheckoutPolicy = checkout.GuestCheckoutPolicy.ToString(),
                CompanyFieldMode = checkout.CompanyFieldMode.ToString(),
                ShowAddressTwoField = checkout.ShowAddressTwoField,
                ShowMarketingOptIn = checkout.ShowMarketingOptIn,
                DefaultMarketingOptIn = checkout.DefaultMarketingOptIn,
                HideGiftCardInputWhenUnused = checkout.HideGiftCardInputWhenUnused,
                ShowOrderNotes = checkout.ShowOrderNotes,
                ShowDeliveryInstructions = checkout.ShowDeliveryInstructions,
                ShowGiftOptions = checkout.ShowGiftOptions,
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
                Enabled = abandoned.Enabled,
                RequireMarketingConsent = abandoned.RequireMarketingConsent,
                AbandonmentThresholdHours = abandoned.AbandonmentThresholdHours,
                RecoveryExpiryDays = abandoned.RecoveryExpiryDays,
                CheckIntervalMinutes = abandoned.CheckIntervalMinutes,
                FirstEmailDelayHours = abandoned.FirstEmailDelayHours,
                ReminderEmailDelayHours = abandoned.ReminderEmailDelayHours,
                FinalEmailDelayHours = abandoned.FinalEmailDelayHours,
                MaxRecoveryEmails = Math.Clamp(abandoned.MaxRecoveryEmails, 0, 3)
            },
            Email = new StoreConfigurationEmailDto
            {
                DefaultFromAddress = email.DefaultFromAddress,
                DefaultFromName = email.DefaultFromName,
                DefaultReplyToAddress = email.DefaultReplyToAddress,
                HeaderLogoMediaKey = email.HeaderLogoMediaKey,
                HeaderBackgroundColor = email.HeaderBackgroundColor,
                LogoMaxWidth = email.LogoMaxWidth > 0 ? email.LogoMaxWidth : 150,
                DefaultFooterText = email.DefaultFooterText,
                SocialLinks = (email.SocialLinks ?? [])
                    .Select(s => new StoreConfigurationEmailSocialLinkDto
                    {
                        Platform = s.Platform,
                        Label = s.Label,
                        Url = s.Url
                    })
                    .ToList(),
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
                TermsUrl = effectiveTermsUrl,
                PrivacyUrl = effectivePrivacyUrl,
                PublicBaseUrl = NullIfWhiteSpace(ucp?.PublicBaseUrl)
                    ?? (!existsInDb ? NullIfWhiteSpace(effectiveProtocols.PublicBaseUrl) : null),
                AllowedAgents = ucp?.AllowedAgents != null
                    ? [.. ucp.AllowedAgents]
                    : [.. effectiveProtocols.Ucp.AllowedAgents],
                CapabilityCheckout = ucp?.CapabilityCheckout ?? effectiveProtocols.Ucp.Capabilities.Checkout,
                CapabilityOrder = ucp?.CapabilityOrder ?? effectiveProtocols.Ucp.Capabilities.Order,
                CapabilityIdentityLinking = ucp?.CapabilityIdentityLinking ?? effectiveProtocols.Ucp.Capabilities.IdentityLinking,
                CapabilityCart = ucp?.CapabilityCart ?? effectiveProtocols.Ucp.Capabilities.Cart,
                CapabilityCatalogSearch = ucp?.CapabilityCatalogSearch ?? effectiveProtocols.Ucp.Capabilities.CatalogSearch,
                CapabilityCatalogLookup = ucp?.CapabilityCatalogLookup ?? effectiveProtocols.Ucp.Capabilities.CatalogLookup,
                ExtensionDiscount = ucp?.ExtensionDiscount ?? effectiveProtocols.Ucp.Extensions.Discount,
                ExtensionFulfillment = ucp?.ExtensionFulfillment ?? effectiveProtocols.Ucp.Extensions.Fulfillment,
                ExtensionBuyerConsent = ucp?.ExtensionBuyerConsent ?? effectiveProtocols.Ucp.Extensions.BuyerConsent,
                ExtensionAp2Mandates = ucp?.ExtensionAp2Mandates ?? effectiveProtocols.Ucp.Extensions.Ap2Mandates,
                WebhookTimeoutSeconds = ucp?.WebhookTimeoutSeconds ?? effectiveProtocols.Ucp.WebhookTimeoutSeconds
            },
            Mcp = new StoreConfigurationMcpDto
            {
                Enabled = mcp.Enabled,
                AllowWriteProposals = mcp.AllowWriteProposals,
                PublicBaseUrl = NullIfWhiteSpace(mcp.PublicBaseUrl),
                DailyToolCallQuota = mcp.DailyToolCallQuota > 0 ? mcp.DailyToolCallQuota : 2000,
                DefaultRateLimitPerMinute = mcp.DefaultRateLimitPerMinute > 0 ? mcp.DefaultRateLimitPerMinute : 60,
                AllowedScopes = mcp.AllowedScopes is { Count: > 0 } ? [.. mcp.AllowedScopes] : []
            },
            Reviews = new StoreConfigurationReviewsDto
            {
                Enabled = reviews.Enabled,
                AutoApproveVerified = reviews.AutoApproveVerified,
                AutoApproveUnverified = reviews.AutoApproveUnverified,
                AllowGuestReviews = reviews.AllowGuestReviews,
                RequireVerifiedToReview = reviews.RequireVerifiedToReview,
                AllowPhotoUploads = reviews.AllowPhotoUploads,
                MaxPhotosPerReview = Math.Clamp(reviews.MaxPhotosPerReview, 0, 10),
                MaxPhotoSizeMb = Math.Clamp(reviews.MaxPhotoSizeMb, 1, 20),
                EnableReviewInvitations = reviews.EnableReviewInvitations,
                InvitationTrigger = reviews.InvitationTrigger,
                InvitationDelayDays = Math.Clamp(reviews.InvitationDelayDays, 0, 90),
                SendReminderEmail = reviews.SendReminderEmail,
                ReminderDelayDays = Math.Clamp(reviews.ReminderDelayDays, 1, 90),
                RequireMarketingConsent = reviews.RequireMarketingConsent,
                DefaultSort = reviews.DefaultSort
            },
            Returns = new StoreConfigurationReturnsDto
            {
                EnableCustomerSelfServiceReturns = returns.EnableCustomerSelfServiceReturns,
                ReturnWindowDays = Math.Clamp(returns.ReturnWindowDays, 0, 3650),
                RequireShippedForSelfService = returns.RequireShippedForSelfService,
                DefaultRestockingFeePercentage = Math.Clamp(returns.DefaultRestockingFeePercentage, 0m, 100m),
                AllowRefundResolution = returns.AllowRefundResolution,
                AllowStoreCreditResolution = returns.AllowStoreCreditResolution,
                AllowExchangeResolution = returns.AllowExchangeResolution,
                AutoRestockResellableByDefault = returns.AutoRestockResellableByDefault,
                ReturnAddressOverride = returns.ReturnAddressOverride
            },
            BackInStock = new StoreConfigurationBackInStockDto
            {
                Enabled = backInStock.Enabled,
                MinimumAvailableStock = Math.Clamp(backInStock.MinimumAvailableStock, 1, 10000),
                NotificationBatchSize = Math.Clamp(backInStock.NotificationBatchSize, 1, 1000),
                MaxNotificationsPerRun = Math.Clamp(backInStock.MaxNotificationsPerRun, 1, 5000),
                ExpireAfterDays = Math.Clamp(backInStock.ExpireAfterDays, 0, 3650)
            }
        };
        configuration.Version = StoreConfigurationChanges.GetVersion(configuration);
        return configuration;
    }

    private static void ValidateSetupParameters(
        ApplyStoreSetupParameters parameters,
        CrudResult<StoreConfigurationDto> result)
    {
        if (NormalizeCurrencyCode(parameters.StoreCurrencyCode) == null)
        {
            result.AddErrorMessage("A valid 3-letter ISO currency code is required.");
        }

        if (!string.IsNullOrWhiteSpace(parameters.DefaultShippingCountry) &&
            NormalizeCountryCode(parameters.DefaultShippingCountry) == null)
        {
            result.AddErrorMessage("Default shipping country must be a valid 2-letter ISO country code.");
        }

        var invoicePrefix = NullIfWhiteSpace(parameters.InvoiceNumberPrefix);
        if (invoicePrefix != null && invoicePrefix.Length > MaxInvoiceNumberPrefixLength)
        {
            result.AddErrorMessage($"Invoice number prefix must be {MaxInvoiceNumberPrefixLength} characters or fewer.");
        }

        var storeName = NullIfWhiteSpace(parameters.StoreName);
        if (storeName != null && storeName.Length > MaxStoreNameLength)
        {
            result.AddErrorMessage($"Store name must be {MaxStoreNameLength} characters or fewer.");
        }

        var storeEmail = NullIfWhiteSpace(parameters.StoreEmail);
        if (storeEmail != null)
        {
            if (storeEmail.Length > MaxStoreEmailLength)
            {
                result.AddErrorMessage($"Store email must be {MaxStoreEmailLength} characters or fewer.");
            }
            else if (!IsValidEmailAddress(storeEmail))
            {
                result.AddErrorMessage("Store email must be a valid email address.");
            }
        }

        var storePhone = NullIfWhiteSpace(parameters.StorePhone);
        if (storePhone != null && storePhone.Length > MaxStorePhoneLength)
        {
            result.AddErrorMessage($"Store phone must be {MaxStorePhoneLength} characters or fewer.");
        }

        var websiteUrl = NullIfWhiteSpace(parameters.StoreWebsiteUrl);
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

        if (parameters.StoreAddress != null && parameters.StoreAddress.Length > MaxStoreAddressLength)
        {
            result.AddErrorMessage($"Store address must be {MaxStoreAddressLength} characters or fewer.");
        }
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

            var invoiceTemplate = NullIfWhiteSpace(storePanel.InvoiceNumberTemplate);
            if (invoiceTemplate != null && invoiceTemplate.Length > 100)
            {
                result.AddErrorMessage("Invoice number template must be 100 characters or fewer.");
            }

            if (storePanel.PriceFreezeDurationMinutes < 1 || storePanel.PriceFreezeDurationMinutes > 43200)
            {
                result.AddErrorMessage("Price freeze duration must be between 1 and 43200 minutes (30 days).");
            }

            var storeName = NullIfWhiteSpace(storePanel.Name);
            if (storeName != null && storeName.Length > MaxStoreNameLength)
            {
                result.AddErrorMessage($"Store name must be {MaxStoreNameLength} characters or fewer.");
            }

            var storeEmail = NullIfWhiteSpace(storePanel.Email);
            if (storeEmail != null)
            {
                if (storeEmail.Length > MaxStoreEmailLength)
                {
                    result.AddErrorMessage($"Store email must be {MaxStoreEmailLength} characters or fewer.");
                }
                else if (!IsValidEmailAddress(storeEmail))
                {
                    result.AddErrorMessage("Store email must be a valid email address.");
                }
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

            var taxRegistrationNumber = NullIfWhiteSpace(storePanel.TaxRegistrationNumber);
            if (taxRegistrationNumber != null && taxRegistrationNumber.Length > MaxTaxRegistrationNumberLength)
            {
                result.AddErrorMessage($"VAT / Tax registration number must be {MaxTaxRegistrationNumberLength} characters or fewer.");
            }

            if (storePanel.DocumentFooterNotes != null && storePanel.DocumentFooterNotes.Length > MaxDocumentFooterNotesLength)
            {
                result.AddErrorMessage($"PDF document footer notes must be {MaxDocumentFooterNotesLength} characters or fewer.");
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

        var email = configuration.Email;
        if (email != null)
        {
            var defaultFromAddress = NullIfWhiteSpace(email.DefaultFromAddress);
            if (defaultFromAddress != null)
            {
                if (defaultFromAddress.Length > MaxStoreEmailLength)
                {
                    result.AddErrorMessage($"Default from address must be {MaxStoreEmailLength} characters or fewer.");
                }
                else if (!IsValidEmailAddress(defaultFromAddress))
                {
                    result.AddErrorMessage("Default from address must be a valid email address.");
                }
            }

            var defaultFromName = NullIfWhiteSpace(email.DefaultFromName);
            if (defaultFromName != null)
            {
                if (defaultFromName.Length > MaxEmailFromNameLength)
                {
                    result.AddErrorMessage($"Default from name must be {MaxEmailFromNameLength} characters or fewer.");
                }
                else if (defaultFromName.Contains('\r') || defaultFromName.Contains('\n'))
                {
                    result.AddErrorMessage("Default from name cannot contain newline characters.");
                }
            }

            var defaultReplyToAddress = NullIfWhiteSpace(email.DefaultReplyToAddress);
            if (defaultReplyToAddress != null)
            {
                if (defaultReplyToAddress.Length > MaxStoreEmailLength)
                {
                    result.AddErrorMessage($"Default reply-to address must be {MaxStoreEmailLength} characters or fewer.");
                }
                else if (!IsValidEmailAddress(defaultReplyToAddress))
                {
                    result.AddErrorMessage("Default reply-to address must be a valid email address.");
                }
            }

            var headerBgColor = NullIfWhiteSpace(email.HeaderBackgroundColor);
            if (headerBgColor != null)
            {
                ValidateHexColor(headerBgColor, "Email header background color", result);
            }

            if (email.LogoMaxWidth != 0 && (email.LogoMaxWidth < MinEmailLogoMaxWidth || email.LogoMaxWidth > MaxEmailLogoMaxWidth))
            {
                result.AddErrorMessage($"Email logo max width must be between {MinEmailLogoMaxWidth} and {MaxEmailLogoMaxWidth} pixels.");
            }

            var defaultFooterText = NullIfWhiteSpace(email.DefaultFooterText);
            if (defaultFooterText != null && defaultFooterText.Length > MaxEmailFooterTextLength)
            {
                result.AddErrorMessage($"Email default footer text must be {MaxEmailFooterTextLength} characters or fewer.");
            }

            if (email.SocialLinks is { Count: > 0 })
            {
                if (email.SocialLinks.Count > MaxEmailSocialLinks)
                {
                    result.AddErrorMessage($"At most {MaxEmailSocialLinks} email social links are allowed.");
                }

                foreach (var link in email.SocialLinks)
                {
                    var linkUrl = NullIfWhiteSpace(link?.Url);
                    if (linkUrl == null)
                    {
                        continue;
                    }

                    if (linkUrl.Length > MaxSocialUrlLength || !IsValidAbsoluteHttpUrl(linkUrl))
                    {
                        result.AddErrorMessage($"Social link URL '{linkUrl}' must be a valid HTTP or HTTPS URL.");
                    }

                    if (!string.IsNullOrWhiteSpace(link?.Label) && link.Label.Trim().Length > MaxSocialLabelLength)
                    {
                        result.AddErrorMessage($"Social link label must be {MaxSocialLabelLength} characters or fewer.");
                    }
                }
            }

            var emailTheme = email.Theme;
            if (emailTheme != null)
            {
                ValidateHexColor(emailTheme.PrimaryColor, "Email primary color", result);
                ValidateHexColor(emailTheme.TextColor, "Email text color", result);
                ValidateHexColor(emailTheme.BackgroundColor, "Email background color", result);
                ValidateHexColor(emailTheme.SecondaryTextColor, "Email secondary text color", result);
                ValidateHexColor(emailTheme.ContentBackgroundColor, "Email content background color", result);

                var fontFamily = NullIfWhiteSpace(emailTheme.FontFamily);
                if (fontFamily != null)
                {
                    if (fontFamily.Length > MaxFontFamilyLength)
                    {
                        result.AddErrorMessage($"Email font family must be {MaxFontFamilyLength} characters or fewer.");
                    }
                    else if (!SafeFontFamilyRegex.IsMatch(fontFamily))
                    {
                        result.AddErrorMessage("Email font family contains invalid characters.");
                    }
                }
            }
        }

        var policies = configuration.Policies;
        if (policies != null)
        {
            var policyTermsUrl = NullIfWhiteSpace(policies.TermsUrl);
            if (policyTermsUrl != null && !IsValidHttpOrRelativeUrl(policyTermsUrl))
            {
                result.AddErrorMessage("Terms URL must be a valid HTTP/HTTPS URL or a relative path starting with '/'.");
            }

            var policyPrivacyUrl = NullIfWhiteSpace(policies.PrivacyUrl);
            if (policyPrivacyUrl != null && !IsValidHttpOrRelativeUrl(policyPrivacyUrl))
            {
                result.AddErrorMessage("Privacy URL must be a valid HTTP/HTTPS URL or a relative path starting with '/'.");
            }

            var policyRefundUrl = NullIfWhiteSpace(policies.RefundPolicyUrl);
            if (policyRefundUrl != null && !IsValidHttpOrRelativeUrl(policyRefundUrl))
            {
                result.AddErrorMessage("Refund Policy URL must be a valid HTTP/HTTPS URL or a relative path starting with '/'.");
            }

            var policyShippingUrl = NullIfWhiteSpace(policies.ShippingPolicyUrl);
            if (policyShippingUrl != null && !IsValidHttpOrRelativeUrl(policyShippingUrl))
            {
                result.AddErrorMessage("Shipping Policy URL must be a valid HTTP/HTTPS URL or a relative path starting with '/'.");
            }
        }

        var checkout = configuration.Checkout;
        if (checkout != null)
        {
            if (!string.IsNullOrWhiteSpace(checkout.ExpressCheckoutLayout) &&
                (!Enum.TryParse<ExpressCheckoutLayout>(checkout.ExpressCheckoutLayout, true, out var parsedExpressLayout) ||
                 !Enum.IsDefined(parsedExpressLayout)))
            {
                result.AddErrorMessage("Invalid Express Checkout Layout value.");
            }

            if (!string.IsNullOrWhiteSpace(checkout.GuestCheckoutPolicy) &&
                !Enum.TryParse<GuestCheckoutPolicy>(checkout.GuestCheckoutPolicy, true, out _))
            {
                result.AddErrorMessage("Invalid Guest Checkout Policy value.");
            }

            if (!string.IsNullOrWhiteSpace(checkout.CompanyFieldMode) &&
                !Enum.TryParse<CheckoutFieldRequirement>(checkout.CompanyFieldMode, true, out _))
            {
                result.AddErrorMessage("Invalid Company Field Mode value.");
            }
            var confirmationRedirectUrl = NullIfWhiteSpace(checkout.ConfirmationRedirectUrl);
            if (confirmationRedirectUrl != null && !IsValidHttpOrRelativeUrl(confirmationRedirectUrl))
            {
                result.AddErrorMessage("Confirmation redirect URL must be a same-origin relative path starting with '/' or a URL on a configured store domain.");
            }

            var customScriptUrl = NullIfWhiteSpace(checkout.CustomScriptUrl);
            if (customScriptUrl != null && !IsValidHttpOrRelativeUrl(customScriptUrl))
            {
                result.AddErrorMessage("Custom script URL must be a same-origin relative path starting with '/' or an HTTPS URL on a configured store domain.");
            }
        }

        var ucp = configuration.Ucp;
        if (ucp != null)
        {
            var termsUrl = NullIfWhiteSpace(ucp.TermsUrl);
            if (termsUrl != null && !IsValidHttpOrRelativeUrl(termsUrl))
            {
                result.AddErrorMessage("Terms URL must be a valid HTTP/HTTPS URL or a relative path starting with '/'.");
            }

            var privacyUrl = NullIfWhiteSpace(ucp.PrivacyUrl);
            if (privacyUrl != null && !IsValidHttpOrRelativeUrl(privacyUrl))
            {
                result.AddErrorMessage("Privacy URL must be a valid HTTP/HTTPS URL or a relative path starting with '/'.");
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

        var mcp = configuration.Mcp;
        if (mcp != null)
        {
            var mcpPublicBaseUrl = NullIfWhiteSpace(mcp.PublicBaseUrl);
            if (mcpPublicBaseUrl != null && !IsValidAbsoluteHttpUrl(mcpPublicBaseUrl))
            {
                result.AddErrorMessage("MCP public base URL must be a valid HTTP or HTTPS URL.");
            }

            if (mcp.DailyToolCallQuota is < 1 or > 1_000_000)
            {
                result.AddErrorMessage("MCP daily tool call quota must be between 1 and 1,000,000.");
            }

            if (mcp.DefaultRateLimitPerMinute is < 1 or > 10_000)
            {
                result.AddErrorMessage("MCP rate limit per minute must be between 1 and 10,000.");
            }

            if (mcp.AllowedScopes is { Count: > 0 })
            {
                var (_, invalidScopes) = McpScopes.ParseAndValidate(mcp.AllowedScopes);
                if (invalidScopes.Count > 0)
                {
                    result.AddErrorMessage($"Unknown MCP scope(s): {string.Join(", ", invalidScopes)}.");
                }
            }
        }

        var reviews = configuration.Reviews;
        if (reviews != null)
        {
            if (reviews.MaxPhotosPerReview is < 0 or > 10)
            {
                result.AddErrorMessage("Maximum photos per review must be between 0 and 10.");
            }

            if (reviews.MaxPhotoSizeMb is < 1 or > 20)
            {
                result.AddErrorMessage("Maximum review photo size must be between 1 and 20 MB.");
            }

            if (reviews.InvitationDelayDays is < 0 or > 90)
            {
                result.AddErrorMessage("Review invitation delay must be between 0 and 90 days.");
            }

            if (reviews.ReminderDelayDays is < 1 or > 90)
            {
                result.AddErrorMessage("Review reminder delay must be between 1 and 90 days.");
            }
        }

        var returns = configuration.Returns;
        if (returns != null)
        {
            if (returns.ReturnWindowDays is < 0 or > 3650)
            {
                result.AddErrorMessage("Return window must be between 0 and 3,650 days (0 = unlimited).");
            }

            if (returns.DefaultRestockingFeePercentage is < 0m or > 100m)
            {
                result.AddErrorMessage("Default restocking fee percentage must be between 0 and 100.");
            }

            if (returns.EnableCustomerSelfServiceReturns &&
                !returns.AllowRefundResolution &&
                !returns.AllowStoreCreditResolution &&
                !returns.AllowExchangeResolution)
            {
                result.AddErrorMessage("Enable at least one return resolution type (Refund, Store Credit, or Exchange) when customer self-service returns are enabled.");
            }

            if (!string.IsNullOrEmpty(returns.ReturnAddressOverride) && returns.ReturnAddressOverride.Trim().Length > 2000)
            {
                result.AddErrorMessage("Return address override cannot exceed 2,000 characters.");
            }
        }

        var backInStock = configuration.BackInStock;
        if (backInStock != null)
        {
            if (backInStock.MinimumAvailableStock is < 1 or > 10000)
            {
                result.AddErrorMessage("Back-in-stock minimum available stock must be between 1 and 10,000.");
            }

            if (backInStock.NotificationBatchSize is < 1 or > 1000)
            {
                result.AddErrorMessage("Back-in-stock notification batch size must be between 1 and 1,000.");
            }

            if (backInStock.MaxNotificationsPerRun is < 1 or > 5000)
            {
                result.AddErrorMessage("Back-in-stock max notifications per run must be between 1 and 5,000.");
            }

            if (backInStock.ExpireAfterDays is < 0 or > 3650)
            {
                result.AddErrorMessage("Back-in-stock subscription expiry must be between 0 and 3,650 days (0 = never expire).");
            }
        }
    }

    private static void ValidateHexColor(string? value, string label, CrudResult<StoreConfigurationDto> result)
    {
        var trimmed = NullIfWhiteSpace(value);
        if (trimmed != null && !HexColorRegex.IsMatch(trimmed))
        {
            result.AddErrorMessage($"{label} must be a valid hex color (e.g., #007bff).");
        }
    }

    private static bool IsValidEmailAddress(string value)
    {
        if (value.Contains('\r') || value.Contains('\n'))
        {
            return false;
        }

        return MailAddress.TryCreate(value, out var parsed) &&
               string.Equals(parsed.Address, value, StringComparison.OrdinalIgnoreCase);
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

    private async Task<HashSet<string>> ResolveAllowedStoreHostsAsync(
        MerchelloStore existingStore,
        string? requestedWebsiteUrl,
        CancellationToken ct)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static void AddHostFromUrl(HashSet<string> target, string? url)
        {
            var trimmed = NullIfWhiteSpace(url);
            if (trimmed != null &&
                Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
                !string.IsNullOrWhiteSpace(uri.Host))
            {
                target.Add(uri.Host);
            }
        }

        AddHostFromUrl(hosts, requestedWebsiteUrl);
        AddHostFromUrl(hosts, existingStore.StoreWebsiteUrl);

        if (existingStore.Id != Guid.Empty)
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var domainHosts = await scope.ExecuteWithContextAsync(async db =>
                await db.MerchelloStoreDomains
                    .AsNoTracking()
                    .Where(d => d.StoreId == existingStore.Id)
                    .Select(d => d.Hostname)
                    .ToListAsync(ct));
            scope.Complete();

            if (domainHosts != null)
            {
                foreach (var host in domainHosts)
                {
                    var trimmed = NullIfWhiteSpace(host);
                    if (trimmed != null)
                    {
                        hosts.Add(trimmed);
                    }
                }
            }
        }

        return hosts;
    }

    private static bool HasAbsoluteCheckoutSecurityUrl(StoreConfigurationCheckoutDto? checkout)
    {
        if (checkout == null)
        {
            return false;
        }

        var script = NullIfWhiteSpace(checkout.CustomScriptUrl);
        if (script != null && !script.StartsWith('/'))
        {
            return true;
        }

        var redirect = NullIfWhiteSpace(checkout.ConfirmationRedirectUrl);
        return redirect != null && !redirect.StartsWith('/');
    }

    private static void ValidateCheckoutSecurityUrls(
        StoreConfigurationCheckoutDto? checkout,
        HashSet<string> allowedStoreHosts,
        CrudResult<StoreConfigurationDto> result)
    {
        if (checkout == null)
        {
            return;
        }

        var customScriptUrl = NullIfWhiteSpace(checkout.CustomScriptUrl);
        if (customScriptUrl != null &&
            !IsAllowedCheckoutUrl(customScriptUrl, allowedStoreHosts, requireHttpsForAbsolute: true))
        {
            result.AddErrorMessage(
                "Custom script URL must be a same-origin relative path starting with '/' or an HTTPS URL on a configured store domain.");
        }

        var confirmationRedirectUrl = NullIfWhiteSpace(checkout.ConfirmationRedirectUrl);
        if (confirmationRedirectUrl != null &&
            !IsAllowedCheckoutUrl(confirmationRedirectUrl, allowedStoreHosts, requireHttpsForAbsolute: false))
        {
            result.AddErrorMessage(
                "Confirmation redirect URL must be a same-origin relative path starting with '/' or a URL on a configured store domain.");
        }
    }

    internal static bool IsAllowedCheckoutUrl(
        string value,
        HashSet<string> allowedStoreHosts,
        bool requireHttpsForAbsolute)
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

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        var isHttps = uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isHttp = uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (requireHttpsForAbsolute)
        {
            if (!isHttps)
            {
                return false;
            }
        }
        else if (!isHttps && !isHttp)
        {
            return false;
        }

        return allowedStoreHosts.Contains(uri.Host);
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

        var existingTermsUrl = ResolveEffectivePolicyUrl(store.Policies?.TermsUrl, store.Ucp?.TermsUrl, null);
        var existingPrivacyUrl = ResolveEffectivePolicyUrl(store.Policies?.PrivacyUrl, store.Ucp?.PrivacyUrl, null);
        var resolvedTermsUrl = ResolveUpdatedPolicyUrl(policies.TermsUrl, ucp.TermsUrl, existingTermsUrl);
        var resolvedPrivacyUrl = ResolveUpdatedPolicyUrl(policies.PrivacyUrl, ucp.PrivacyUrl, existingPrivacyUrl);

        store.InvoiceNumberPrefix = string.IsNullOrWhiteSpace(storePanel.InvoiceNumberPrefix)
            ? "INV-"
            : storePanel.InvoiceNumberPrefix.Trim();
        store.InvoiceNumberTemplate = NullIfWhiteSpace(storePanel.InvoiceNumberTemplate);
        store.OrderRoundingMode = Enum.IsDefined(storePanel.OrderRoundingMode)
            ? storePanel.OrderRoundingMode
            : OrderRoundingMode.Default;
        store.DiscountSelectionMode = Enum.IsDefined(storePanel.DiscountSelectionMode)
            ? storePanel.DiscountSelectionMode
            : DiscountSelectionMode.Priority;
        store.TaxCalculationSource = Enum.IsDefined(storePanel.TaxCalculationSource)
            ? storePanel.TaxCalculationSource
            : TaxCalculationSource.Destination;
        store.MeasurementSystem = Enum.IsDefined(storePanel.MeasurementSystem)
            ? storePanel.MeasurementSystem
            : MeasurementSystem.Metric;
        store.FreezeBasketPrices = storePanel.FreezeBasketPrices;
        store.PriceFreezeDurationMinutes = Math.Clamp(
            storePanel.PriceFreezeDurationMinutes > 0 ? storePanel.PriceFreezeDurationMinutes : 1440,
            1,
            43200);
        store.DisplayPricesIncTax = storePanel.DisplayPricesIncTax;
        store.PricesIncludeTax = storePanel.PricesIncludeTax;
        store.ShippingPricesIncludeTax = storePanel.ShippingPricesIncludeTax;
        store.EnableCrossBorderDynamicVat = storePanel.EnableCrossBorderDynamicVat;
        store.HomeTaxCountryCode = NormalizeCountryCode(storePanel.HomeTaxCountryCode);
        store.ShowStockLevels = storePanel.ShowStockLevels;
        store.LowStockThreshold = Math.Max(0, storePanel.LowStockThreshold);
        store.StoreName = NullIfWhiteSpace(storePanel.Name) ?? string.Empty;
        store.StoreEmail = NullIfWhiteSpace(storePanel.Email);
        store.StorePhone = NullIfWhiteSpace(storePanel.Phone);
        store.StoreWebsiteUrl = NullIfWhiteSpace(storePanel.WebsiteUrl);
        store.StoreAddress = storePanel.Address?.Trim() ?? string.Empty;
        store.StoreLogoMediaKey = storePanel.LogoMediaKey;
        var normalizedCurrency = NormalizeCurrencyCode(storePanel.StoreCurrencyCode);
        if (normalizedCurrency != null)
        {
            store.StoreCurrencyCode = normalizedCurrency;
        }

        store.DefaultShippingCountry = NormalizeCountryCode(storePanel.DefaultShippingCountry);
        store.Ucp = new MerchelloStoreUcpSettings
        {
            TermsUrl = resolvedTermsUrl,
            PrivacyUrl = resolvedPrivacyUrl,
            PublicBaseUrl = NullIfWhiteSpace(ucp.PublicBaseUrl),
            AllowedAgents = sanitizedAllowedAgents,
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
            PrivacyContent = policies.PrivacyContent,
            TermsUrl = resolvedTermsUrl,
            PrivacyUrl = resolvedPrivacyUrl,
            RefundPolicyContent = policies.RefundPolicyContent,
            ShippingPolicyContent = policies.ShippingPolicyContent,
            RefundPolicyUrl = NullIfWhiteSpace(policies.RefundPolicyUrl),
            ShippingPolicyUrl = NullIfWhiteSpace(policies.ShippingPolicyUrl),
            TaxRegistrationNumber = NullIfWhiteSpace(storePanel.TaxRegistrationNumber),
            DocumentFooterNotes = NullIfWhiteSpace(storePanel.DocumentFooterNotes)
        };

        store.Checkout = new MerchelloStoreCheckoutSettings
        {
            HeaderBackgroundImageMediaKey = checkout.HeaderBackgroundImageMediaKey,
            HeaderBackgroundColor = NullIfWhiteSpace(checkout.HeaderBackgroundColor),
            LogoPosition = ParseLogoPosition(checkout.LogoPosition),
            LogoMaxWidth = Math.Max(1, checkout.LogoMaxWidth),
            ExpressCheckoutLayout = ParseExpressCheckoutLayout(checkout.ExpressCheckoutLayout),
            PrimaryColor = string.IsNullOrWhiteSpace(checkout.PrimaryColor) ? "#000000" : checkout.PrimaryColor,
            AccentColor = string.IsNullOrWhiteSpace(checkout.AccentColor) ? "#0066FF" : checkout.AccentColor,
            BackgroundColor = string.IsNullOrWhiteSpace(checkout.BackgroundColor) ? "#FFFFFF" : checkout.BackgroundColor,
            TextColor = string.IsNullOrWhiteSpace(checkout.TextColor) ? "#333333" : checkout.TextColor,
            ErrorColor = string.IsNullOrWhiteSpace(checkout.ErrorColor) ? "#DC2626" : checkout.ErrorColor,
            HeadingFontFamily = string.IsNullOrWhiteSpace(checkout.HeadingFontFamily) ? "system-ui" : checkout.HeadingFontFamily,
            BodyFontFamily = string.IsNullOrWhiteSpace(checkout.BodyFontFamily) ? "system-ui" : checkout.BodyFontFamily,
            BillingPhoneRequired = checkout.BillingPhoneRequired,
            RequireMarketingDoubleOptIn = checkout.RequireMarketingDoubleOptIn,
            GuestCheckoutPolicy = ParseGuestCheckoutPolicy(checkout.GuestCheckoutPolicy),
            CompanyFieldMode = ParseCheckoutFieldRequirement(checkout.CompanyFieldMode),
            ShowAddressTwoField = checkout.ShowAddressTwoField,
            ShowMarketingOptIn = checkout.ShowMarketingOptIn,
            DefaultMarketingOptIn = checkout.DefaultMarketingOptIn,
            HideGiftCardInputWhenUnused = checkout.HideGiftCardInputWhenUnused,
            ShowOrderNotes = checkout.ShowOrderNotes,
            ShowDeliveryInstructions = checkout.ShowDeliveryInstructions,
            ShowGiftOptions = checkout.ShowGiftOptions,
            ConfirmationRedirectUrl = NullIfWhiteSpace(checkout.ConfirmationRedirectUrl),
            CustomScriptUrl = NullIfWhiteSpace(checkout.CustomScriptUrl),
            OrderTerms = new OrderTermsSettings
            {
                ShowCheckbox = orderTerms.ShowCheckbox,
                CheckboxText = string.IsNullOrWhiteSpace(orderTerms.CheckboxText)
                    ? DefaultOrderTermsCheckboxText
                    : orderTerms.CheckboxText,
                CheckboxRequired = orderTerms.CheckboxRequired
            }
        };

        store.AbandonedCheckout = new MerchelloStoreAbandonedCheckoutSettings
        {
            Enabled = abandoned.Enabled,
            RequireMarketingConsent = abandoned.RequireMarketingConsent,
            AbandonmentThresholdHours = Math.Max(0.5, abandoned.AbandonmentThresholdHours),
            RecoveryExpiryDays = Math.Max(1, abandoned.RecoveryExpiryDays),
            CheckIntervalMinutes = Math.Max(5, abandoned.CheckIntervalMinutes),
            FirstEmailDelayHours = Math.Max(0, abandoned.FirstEmailDelayHours),
            ReminderEmailDelayHours = Math.Max(0, abandoned.ReminderEmailDelayHours),
            FinalEmailDelayHours = Math.Max(0, abandoned.FinalEmailDelayHours),
            MaxRecoveryEmails = Math.Clamp(abandoned.MaxRecoveryEmails, 0, 3)
        };

        store.Email = new MerchelloStoreEmailSettings
        {
            DefaultFromAddress = NullIfWhiteSpace(email.DefaultFromAddress),
            DefaultFromName = NullIfWhiteSpace(email.DefaultFromName),
            DefaultReplyToAddress = NullIfWhiteSpace(email.DefaultReplyToAddress),
            HeaderLogoMediaKey = email.HeaderLogoMediaKey,
            HeaderBackgroundColor = NullIfWhiteSpace(email.HeaderBackgroundColor),
            LogoMaxWidth = email.LogoMaxWidth > 0
                ? Math.Clamp(email.LogoMaxWidth, MinEmailLogoMaxWidth, MaxEmailLogoMaxWidth)
                : 150,
            DefaultFooterText = NullIfWhiteSpace(email.DefaultFooterText),
            SocialLinks = (email.SocialLinks ?? [])
                .Where(s => !string.IsNullOrWhiteSpace(s?.Url))
                .Take(MaxEmailSocialLinks)
                .Select(s => new EmailSocialLink
                {
                    Platform = NullIfWhiteSpace(s.Platform)?.ToLowerInvariant() ?? "website",
                    Label = NullIfWhiteSpace(s.Label),
                    Url = s.Url.Trim()
                })
                .ToList(),
            Theme = new MerchelloStoreEmailThemeSettings
            {
                PrimaryColor = string.IsNullOrWhiteSpace(theme.PrimaryColor) ? "#007bff" : theme.PrimaryColor.Trim(),
                TextColor = string.IsNullOrWhiteSpace(theme.TextColor) ? "#333333" : theme.TextColor.Trim(),
                BackgroundColor = string.IsNullOrWhiteSpace(theme.BackgroundColor) ? "#f4f4f4" : theme.BackgroundColor.Trim(),
                FontFamily = string.IsNullOrWhiteSpace(theme.FontFamily) ? "'Helvetica Neue', Helvetica, Arial, sans-serif" : theme.FontFamily.Trim(),
                SecondaryTextColor = string.IsNullOrWhiteSpace(theme.SecondaryTextColor) ? "#666666" : theme.SecondaryTextColor.Trim(),
                ContentBackgroundColor = string.IsNullOrWhiteSpace(theme.ContentBackgroundColor) ? "#ffffff" : theme.ContentBackgroundColor.Trim()
            }
        };

        if (configuration.Mcp != null)
        {
            var (validScopes, _) = McpScopes.ParseAndValidate(configuration.Mcp.AllowedScopes);
            store.Mcp = new MerchelloStoreMcpSettings
            {
                Enabled = configuration.Mcp.Enabled,
                AllowWriteProposals = configuration.Mcp.AllowWriteProposals,
                PublicBaseUrl = NullIfWhiteSpace(configuration.Mcp.PublicBaseUrl),
                DailyToolCallQuota = Math.Clamp(configuration.Mcp.DailyToolCallQuota, 1, 1_000_000),
                DefaultRateLimitPerMinute = Math.Clamp(configuration.Mcp.DefaultRateLimitPerMinute, 1, 10_000),
                AllowedScopes = [.. validScopes]
            };
        }

        if (configuration.Reviews != null)
        {
            store.Reviews = new MerchelloStoreReviewsSettings
            {
                Enabled = configuration.Reviews.Enabled,
                AutoApproveVerified = configuration.Reviews.AutoApproveVerified,
                AutoApproveUnverified = configuration.Reviews.AutoApproveUnverified,
                AllowGuestReviews = configuration.Reviews.AllowGuestReviews,
                RequireVerifiedToReview = configuration.Reviews.RequireVerifiedToReview,
                AllowPhotoUploads = configuration.Reviews.AllowPhotoUploads,
                MaxPhotosPerReview = Math.Clamp(configuration.Reviews.MaxPhotosPerReview, 0, 10),
                MaxPhotoSizeMb = Math.Clamp(configuration.Reviews.MaxPhotoSizeMb, 1, 20),
                EnableReviewInvitations = configuration.Reviews.EnableReviewInvitations,
                InvitationTrigger = configuration.Reviews.InvitationTrigger,
                InvitationDelayDays = Math.Clamp(configuration.Reviews.InvitationDelayDays, 0, 90),
                SendReminderEmail = configuration.Reviews.SendReminderEmail,
                ReminderDelayDays = Math.Clamp(configuration.Reviews.ReminderDelayDays, 1, 90),
                RequireMarketingConsent = configuration.Reviews.RequireMarketingConsent,
                DefaultSort = configuration.Reviews.DefaultSort
            };
        }

        if (configuration.Returns != null)
        {
            store.Returns = new MerchelloStoreReturnsSettings
            {
                EnableCustomerSelfServiceReturns = configuration.Returns.EnableCustomerSelfServiceReturns,
                ReturnWindowDays = Math.Clamp(configuration.Returns.ReturnWindowDays, 0, 3650),
                RequireShippedForSelfService = configuration.Returns.RequireShippedForSelfService,
                DefaultRestockingFeePercentage = Math.Clamp(configuration.Returns.DefaultRestockingFeePercentage, 0m, 100m),
                AllowRefundResolution = configuration.Returns.AllowRefundResolution,
                AllowStoreCreditResolution = configuration.Returns.AllowStoreCreditResolution,
                AllowExchangeResolution = configuration.Returns.AllowExchangeResolution,
                AutoRestockResellableByDefault = configuration.Returns.AutoRestockResellableByDefault,
                ReturnAddressOverride = NullIfWhiteSpace(configuration.Returns.ReturnAddressOverride)
            };
        }

        if (configuration.BackInStock != null)
        {
            store.BackInStock = new MerchelloStoreBackInStockSettings
            {
                Enabled = configuration.BackInStock.Enabled,
                MinimumAvailableStock = Math.Clamp(configuration.BackInStock.MinimumAvailableStock, 1, 10000),
                NotificationBatchSize = Math.Clamp(configuration.BackInStock.NotificationBatchSize, 1, 1000),
                MaxNotificationsPerRun = Math.Clamp(configuration.BackInStock.MaxNotificationsPerRun, 1, 5000),
                ExpireAfterDays = Math.Clamp(configuration.BackInStock.ExpireAfterDays, 0, 3650)
            };
        }
    }

    private static LogoPosition ParseLogoPosition(string? value)
    {
        return Enum.TryParse<LogoPosition>(value, true, out var parsed)
            ? parsed
            : LogoPosition.Left;
    }

    private static ExpressCheckoutLayout ParseExpressCheckoutLayout(string? value)
    {
        return Enum.TryParse<ExpressCheckoutLayout>(value, true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : ExpressCheckoutLayout.Auto;
    }

    private static GuestCheckoutPolicy ParseGuestCheckoutPolicy(string? value)
    {
        return Enum.TryParse<GuestCheckoutPolicy>(value, true, out var parsed)
            ? parsed
            : GuestCheckoutPolicy.AllowGuest;
    }

    private static CheckoutFieldRequirement ParseCheckoutFieldRequirement(string? value)
    {
        return Enum.TryParse<CheckoutFieldRequirement>(value, true, out var parsed)
            ? parsed
            : CheckoutFieldRequirement.Optional;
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
            InvoiceNumberTemplate = source.InvoiceNumberTemplate,
            OrderRoundingMode = source.OrderRoundingMode,
            DiscountSelectionMode = source.DiscountSelectionMode,
            TaxCalculationSource = source.TaxCalculationSource,
            MeasurementSystem = source.MeasurementSystem,
            FreezeBasketPrices = source.FreezeBasketPrices,
            PriceFreezeDurationMinutes = source.PriceFreezeDurationMinutes,
            Store = source.Store == null
                ? new StoreSettings()
                : new StoreSettings
                {
                    Name = source.Store.Name,
                    Email = source.Store.Email,
                    Phone = source.Store.Phone,
                    LogoMediaKey = source.Store.LogoMediaKey,
                    LogoUrl = source.Store.LogoUrl,
                    WebsiteUrl = source.Store.WebsiteUrl,
                    Address = source.Store.Address,
                    TaxRegistrationNumber = source.Store.TaxRegistrationNumber,
                    DocumentFooterNotes = source.Store.DocumentFooterNotes,
                    TermsUrl = source.Store.TermsUrl,
                    PrivacyUrl = source.Store.PrivacyUrl,
                    RefundPolicyUrl = source.Store.RefundPolicyUrl,
                    ShippingPolicyUrl = source.Store.ShippingPolicyUrl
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
            PricesIncludeTax = source.PricesIncludeTax,
            ShippingPricesIncludeTax = source.ShippingPricesIncludeTax,
            EnableCrossBorderDynamicVat = source.EnableCrossBorderDynamicVat,
            HomeTaxCountryCode = source.HomeTaxCountryCode,
            ShowStockLevels = source.ShowStockLevels,
            DefaultRounding = source.DefaultRounding,
            OrderGroupingStrategy = source.OrderGroupingStrategy,
            ShippingAutoSelectStrategy = source.ShippingAutoSelectStrategy,
            CarrierQuoteTimeoutSeconds = source.CarrierQuoteTimeoutSeconds,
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
            ExpressCheckoutLayout = source.ExpressCheckoutLayout,
            PrimaryColor = source.PrimaryColor,
            AccentColor = source.AccentColor,
            BackgroundColor = source.BackgroundColor,
            TextColor = source.TextColor,
            ErrorColor = source.ErrorColor,
            HeadingFontFamily = source.HeadingFontFamily,
            BodyFontFamily = source.BodyFontFamily,
            BillingPhoneRequired = source.BillingPhoneRequired,
            RequireMarketingDoubleOptIn = source.RequireMarketingDoubleOptIn,
            GuestCheckoutPolicy = source.GuestCheckoutPolicy,
            CompanyFieldMode = source.CompanyFieldMode,
            ShowAddressTwoField = source.ShowAddressTwoField,
            ShowMarketingOptIn = source.ShowMarketingOptIn,
            DefaultMarketingOptIn = source.DefaultMarketingOptIn,
            HideGiftCardInputWhenUnused = source.HideGiftCardInputWhenUnused,
            ShowOrderNotes = source.ShowOrderNotes,
            ShowDeliveryInstructions = source.ShowDeliveryInstructions,
            ShowGiftOptions = source.ShowGiftOptions,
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
            UnpaidInvoiceExpirationHours = source.UnpaidInvoiceExpirationHours,
            UnpaidInvoiceExpirationIntervalMinutes = source.UnpaidInvoiceExpirationIntervalMinutes,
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
            Enabled = source.Enabled,
            RequireMarketingConsent = source.RequireMarketingConsent,
            AbandonmentThresholdHours = source.AbandonmentThresholdHours,
            RecoveryExpiryDays = source.RecoveryExpiryDays,
            CheckIntervalMinutes = source.CheckIntervalMinutes,
            RecoveryUrlBase = source.RecoveryUrlBase,
            FirstEmailDelayHours = source.FirstEmailDelayHours,
            ReminderEmailDelayHours = source.ReminderEmailDelayHours,
            FinalEmailDelayHours = source.FinalEmailDelayHours,
            MaxRecoveryEmails = Math.Clamp(source.MaxRecoveryEmails, 0, 3)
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
            DefaultReplyToAddress = source.DefaultReplyToAddress,
            HeaderLogoMediaKey = source.HeaderLogoMediaKey,
            HeaderLogoUrl = source.HeaderLogoUrl,
            HeaderBackgroundColor = source.HeaderBackgroundColor,
            LogoMaxWidth = source.LogoMaxWidth > 0 ? source.LogoMaxWidth : 150,
            DefaultFooterText = source.DefaultFooterText,
            SocialLinks = source.SocialLinks is { Count: > 0 }
                ? source.SocialLinks.Select(s => new EmailSocialLink
                {
                    Platform = s.Platform,
                    Label = s.Label,
                    Url = s.Url
                }).ToList()
                : [],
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
            PrivacyContent = source.PrivacyContent,
            TermsUrl = source.TermsUrl,
            PrivacyUrl = source.PrivacyUrl,
            RefundPolicyContent = source.RefundPolicyContent,
            ShippingPolicyContent = source.ShippingPolicyContent,
            RefundPolicyUrl = source.RefundPolicyUrl,
            ShippingPolicyUrl = source.ShippingPolicyUrl,
            TaxRegistrationNumber = source.TaxRegistrationNumber,
            DocumentFooterNotes = source.DocumentFooterNotes
        };
    }

    private static ProtocolSettings BuildEffectiveProtocolSettings(
        ProtocolSettings? source,
        MerchelloStoreUcpSettings? ucpOverrides)
    {
        var baseProtocols = source ?? new ProtocolSettings();
        var baseUcp = baseProtocols.Ucp ?? new UcpSettings();
        var baseCapabilities = baseUcp.Capabilities ?? new UcpCapabilitySettings();
        var baseExtensions = baseUcp.Extensions ?? new UcpExtensionSettings();

        var allowedAgents = ucpOverrides?.AllowedAgents != null
            ? new List<string>(ucpOverrides.AllowedAgents)
            : baseUcp.AllowedAgents != null
                ? new List<string>(baseUcp.AllowedAgents)
                : ["*"];

        return new ProtocolSettings
        {
            ManifestCacheDurationMinutes = baseProtocols.ManifestCacheDurationMinutes,
            PublicBaseUrl = NullIfWhiteSpace(ucpOverrides?.PublicBaseUrl) ?? NullIfWhiteSpace(baseProtocols.PublicBaseUrl),
            RequireHttps = baseProtocols.RequireHttps,
            MinimumTlsVersion = baseProtocols.MinimumTlsVersion,
            Ucp = new UcpSettings
            {
                Version = baseUcp.Version,
                AllowedAgents = allowedAgents,
                SigningKeyRotationDays = baseUcp.SigningKeyRotationDays,
                WebhookTimeoutSeconds = ucpOverrides?.WebhookTimeoutSeconds ?? baseUcp.WebhookTimeoutSeconds,
                Capabilities = new UcpCapabilitySettings
                {
                    Checkout = ucpOverrides?.CapabilityCheckout ?? baseCapabilities.Checkout,
                    Order = ucpOverrides?.CapabilityOrder ?? baseCapabilities.Order,
                    IdentityLinking = ucpOverrides?.CapabilityIdentityLinking ?? baseCapabilities.IdentityLinking,
                    Cart = ucpOverrides?.CapabilityCart ?? baseCapabilities.Cart,
                    CatalogSearch = ucpOverrides?.CapabilityCatalogSearch ?? baseCapabilities.CatalogSearch,
                    CatalogLookup = ucpOverrides?.CapabilityCatalogLookup ?? baseCapabilities.CatalogLookup
                },
                Extensions = new UcpExtensionSettings
                {
                    Discount = ucpOverrides?.ExtensionDiscount ?? baseExtensions.Discount,
                    Fulfillment = ucpOverrides?.ExtensionFulfillment ?? baseExtensions.Fulfillment,
                    BuyerConsent = ucpOverrides?.ExtensionBuyerConsent ?? baseExtensions.BuyerConsent,
                    Ap2Mandates = ucpOverrides?.ExtensionAp2Mandates ?? baseExtensions.Ap2Mandates
                }
            }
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

    private static MerchelloStoreMcpSettings CloneMcpSettings(MerchelloStoreMcpSettings? source)
    {
        if (source == null)
        {
            return new MerchelloStoreMcpSettings();
        }

        return new MerchelloStoreMcpSettings
        {
            Enabled = source.Enabled,
            AllowWriteProposals = source.AllowWriteProposals,
            PublicBaseUrl = NullIfWhiteSpace(source.PublicBaseUrl),
            DailyToolCallQuota = source.DailyToolCallQuota > 0 ? source.DailyToolCallQuota : 2000,
            DefaultRateLimitPerMinute = source.DefaultRateLimitPerMinute > 0 ? source.DefaultRateLimitPerMinute : 60,
            AllowedScopes = source.AllowedScopes is { Count: > 0 } ? [.. source.AllowedScopes] : []
        };
    }

    private static MerchelloStoreReviewsSettings CloneReviewsSettings(MerchelloStoreReviewsSettings? source)
    {
        if (source == null)
        {
            return new MerchelloStoreReviewsSettings();
        }

        return new MerchelloStoreReviewsSettings
        {
            Enabled = source.Enabled,
            AutoApproveVerified = source.AutoApproveVerified,
            AutoApproveUnverified = source.AutoApproveUnverified,
            AllowGuestReviews = source.AllowGuestReviews,
            RequireVerifiedToReview = source.RequireVerifiedToReview,
            AllowPhotoUploads = source.AllowPhotoUploads,
            MaxPhotosPerReview = Math.Clamp(source.MaxPhotosPerReview, 0, 10),
            MaxPhotoSizeMb = Math.Clamp(source.MaxPhotoSizeMb, 1, 20),
            EnableReviewInvitations = source.EnableReviewInvitations,
            InvitationTrigger = source.InvitationTrigger,
            InvitationDelayDays = Math.Clamp(source.InvitationDelayDays, 0, 90),
            SendReminderEmail = source.SendReminderEmail,
            ReminderDelayDays = Math.Clamp(source.ReminderDelayDays, 1, 90),
            RequireMarketingConsent = source.RequireMarketingConsent,
            DefaultSort = source.DefaultSort
        };
    }

    private static MerchelloStoreReturnsSettings CloneReturnsSettings(MerchelloStoreReturnsSettings? source)
    {
        if (source == null)
        {
            return new MerchelloStoreReturnsSettings();
        }

        return new MerchelloStoreReturnsSettings
        {
            EnableCustomerSelfServiceReturns = source.EnableCustomerSelfServiceReturns,
            ReturnWindowDays = Math.Clamp(source.ReturnWindowDays, 0, 3650),
            RequireShippedForSelfService = source.RequireShippedForSelfService,
            DefaultRestockingFeePercentage = Math.Clamp(source.DefaultRestockingFeePercentage, 0m, 100m),
            AllowRefundResolution = source.AllowRefundResolution,
            AllowStoreCreditResolution = source.AllowStoreCreditResolution,
            AllowExchangeResolution = source.AllowExchangeResolution,
            AutoRestockResellableByDefault = source.AutoRestockResellableByDefault,
            ReturnAddressOverride = source.ReturnAddressOverride
        };
    }

    private static MerchelloStoreBackInStockSettings CloneBackInStockSettings(MerchelloStoreBackInStockSettings? source)
    {
        if (source == null)
        {
            return new MerchelloStoreBackInStockSettings();
        }

        return new MerchelloStoreBackInStockSettings
        {
            Enabled = source.Enabled,
            MinimumAvailableStock = Math.Clamp(source.MinimumAvailableStock, 1, 10000),
            NotificationBatchSize = Math.Clamp(source.NotificationBatchSize, 1, 1000),
            MaxNotificationsPerRun = Math.Clamp(source.MaxNotificationsPerRun, 1, 5000),
            ExpireAfterDays = Math.Clamp(source.ExpireAfterDays, 0, 3650)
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
        store.Mcp ??= new MerchelloStoreMcpSettings();
        store.Mcp.AllowedScopes ??= [];
        store.Reviews ??= new MerchelloStoreReviewsSettings();
        store.Returns ??= new MerchelloStoreReturnsSettings();
        store.BackInStock ??= new MerchelloStoreBackInStockSettings();
    }

    private string? ResolveRuntimeWebsiteUrl(string? configuredWebsiteUrl, string? fallbackWebsiteUrl)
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

    private string? ResolveDefaultShippingCountry(string? configuredCountryCode, bool existsInDb) =>
        NormalizeCountryCode(configuredCountryCode)
        ?? (!existsInDb ? NormalizeCountryCode(merchelloOptions.CurrentValue.DefaultShippingCountry) : null);

    private static string? ResolveEffectivePolicyUrl(
        string? policiesUrl,
        string? ucpUrl,
        string? appsettingsFallbackUrl) =>
        NullIfWhiteSpace(policiesUrl)
        ?? NullIfWhiteSpace(ucpUrl)
        ?? NullIfWhiteSpace(appsettingsFallbackUrl);

    private static bool HasPolicyContent(string? richTextJson)
    {
        if (string.IsNullOrWhiteSpace(richTextJson))
        {
            return false;
        }

        var candidate = richTextJson.Trim();
        if (candidate.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(candidate);
                if (doc.RootElement.TryGetProperty("markup", out var markupElement))
                {
                    candidate = markupElement.GetString() ?? string.Empty;
                }
            }
            catch (JsonException)
            {
                // Fall back to plain markup handling
            }
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var textOnly = HtmlTagRegex.Replace(candidate, string.Empty)
            .Replace("&nbsp;", " ", StringComparison.OrdinalIgnoreCase);
        return !string.IsNullOrWhiteSpace(textOnly);
    }

    private static string? ResolveUpdatedPolicyUrl(
        string? incomingPoliciesUrl,
        string? incomingUcpUrl,
        string? existingUrl)
    {
        var normalizedPolicies = NullIfWhiteSpace(incomingPoliciesUrl);
        var normalizedUcp = NullIfWhiteSpace(incomingUcpUrl);

        if (!string.Equals(normalizedPolicies, existingUrl, StringComparison.Ordinal))
        {
            return normalizedPolicies;
        }

        if (!string.Equals(normalizedUcp, existingUrl, StringComparison.Ordinal))
        {
            return normalizedUcp;
        }

        return normalizedPolicies ?? normalizedUcp;
    }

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

    private static MerchelloStore CreateUnpersistedPlaceholder(string storeKey)
    {
        var normalizedKey = NormalizeStoreKey(storeKey);
        var isDefault = string.Equals(normalizedKey, DefaultStoreKey, StringComparison.OrdinalIgnoreCase);
        var store = MerchelloStoreFactory.CreateUnpersisted(
            normalizedKey,
            isDefault ? "Default Store" : normalizedKey,
            isDefault);
        EnsureStoreSections(store);
        return store;
    }

    private MerchelloStore CreateDefaultStore(string storeKey)
    {
        var normalizedKey = NormalizeStoreKey(storeKey);
        var isDefault = string.Equals(normalizedKey, DefaultStoreKey, StringComparison.OrdinalIgnoreCase);
        var baseMerchello = merchelloOptions.CurrentValue ?? new MerchelloSettings();
        var baseStore = baseMerchello.Store ?? new StoreSettings();
        var baseCheckout = checkoutOptions.CurrentValue ?? new CheckoutSettings();
        var baseOrderTerms = baseCheckout.OrderTerms;
        var baseAbandoned = abandonedCheckoutOptions.CurrentValue ?? new AbandonedCheckoutSettings();
        var baseReminders = invoiceReminderOptions.CurrentValue ?? new InvoiceReminderSettings();
        var baseEmail = emailOptions.CurrentValue ?? new EmailSettings();
        var baseEmailTheme = baseEmail.Theme ?? new EmailThemeSettings();

        var initialTermsUrl = NullIfWhiteSpace(baseStore.TermsUrl);
        var initialPrivacyUrl = NullIfWhiteSpace(baseStore.PrivacyUrl);
        var initialStoreName = NullIfWhiteSpace(baseStore.Name) ?? string.Empty;

        var store = MerchelloStoreFactory.CreateUnpersisted(
            normalizedKey,
            string.IsNullOrWhiteSpace(initialStoreName)
                ? (isDefault ? "Default Store" : normalizedKey)
                : initialStoreName,
            isDefault);
        store.StoreCurrencyCode = NormalizeCurrencyCode(baseMerchello.StoreCurrencyCode);
        store.DefaultShippingCountry = NormalizeCountryCode(baseMerchello.DefaultShippingCountry);
        store.InvoiceNumberPrefix = NullIfWhiteSpace(baseMerchello.InvoiceNumberPrefix) ?? "INV-";
        store.InvoiceNumberTemplate = NullIfWhiteSpace(baseMerchello.InvoiceNumberTemplate);
        store.OrderRoundingMode = baseMerchello.OrderRoundingMode;
        store.DiscountSelectionMode = baseMerchello.DiscountSelectionMode;
        store.TaxCalculationSource = baseMerchello.TaxCalculationSource;
        store.MeasurementSystem = baseMerchello.MeasurementSystem;
        store.FreezeBasketPrices = baseMerchello.FreezeBasketPrices;
        store.PriceFreezeDurationMinutes = baseMerchello.PriceFreezeDurationMinutes > 0 ? baseMerchello.PriceFreezeDurationMinutes : 1440;
        store.DisplayPricesIncTax = baseMerchello.DisplayPricesIncTax;
        store.PricesIncludeTax = baseMerchello.PricesIncludeTax;
        store.ShippingPricesIncludeTax = baseMerchello.ShippingPricesIncludeTax;
        store.EnableCrossBorderDynamicVat = baseMerchello.EnableCrossBorderDynamicVat;
        store.HomeTaxCountryCode = NormalizeCountryCode(baseMerchello.HomeTaxCountryCode);
        store.ShowStockLevels = baseMerchello.ShowStockLevels;
        store.LowStockThreshold = Math.Max(0, baseMerchello.LowStockThreshold);
        store.StoreName = NullIfWhiteSpace(baseStore.Name) ?? string.Empty;
        store.StoreEmail = NullIfWhiteSpace(baseStore.Email);
        store.StorePhone = NullIfWhiteSpace(baseStore.Phone);
        store.StoreWebsiteUrl = NullIfWhiteSpace(baseStore.WebsiteUrl);
        store.StoreAddress = baseStore.Address?.Trim() ?? string.Empty;
        store.StoreLogoMediaKey = baseStore.LogoMediaKey;
        store.Policies = new MerchelloStorePoliciesSettings
        {
            TermsUrl = initialTermsUrl,
            PrivacyUrl = initialPrivacyUrl,
            RefundPolicyUrl = NullIfWhiteSpace(baseStore.RefundPolicyUrl),
            ShippingPolicyUrl = NullIfWhiteSpace(baseStore.ShippingPolicyUrl),
            TaxRegistrationNumber = NullIfWhiteSpace(baseStore.TaxRegistrationNumber),
            DocumentFooterNotes = NullIfWhiteSpace(baseStore.DocumentFooterNotes)
        };
        store.Ucp = new MerchelloStoreUcpSettings
        {
            TermsUrl = initialTermsUrl,
            PrivacyUrl = initialPrivacyUrl
        };
        store.Checkout = new MerchelloStoreCheckoutSettings
        {
            HeaderBackgroundColor = NullIfWhiteSpace(baseCheckout.HeaderBackgroundColor),
            LogoPosition = baseCheckout.LogoPosition,
            LogoMaxWidth = Math.Max(1, baseCheckout.LogoMaxWidth),
            ExpressCheckoutLayout = baseCheckout.ExpressCheckoutLayout,
            PrimaryColor = string.IsNullOrWhiteSpace(baseCheckout.PrimaryColor) ? "#000000" : baseCheckout.PrimaryColor,
            AccentColor = string.IsNullOrWhiteSpace(baseCheckout.AccentColor) ? "#0066FF" : baseCheckout.AccentColor,
            BackgroundColor = string.IsNullOrWhiteSpace(baseCheckout.BackgroundColor) ? "#FFFFFF" : baseCheckout.BackgroundColor,
            TextColor = string.IsNullOrWhiteSpace(baseCheckout.TextColor) ? "#333333" : baseCheckout.TextColor,
            ErrorColor = string.IsNullOrWhiteSpace(baseCheckout.ErrorColor) ? "#DC2626" : baseCheckout.ErrorColor,
            HeadingFontFamily = string.IsNullOrWhiteSpace(baseCheckout.HeadingFontFamily) ? "system-ui" : baseCheckout.HeadingFontFamily,
            BodyFontFamily = string.IsNullOrWhiteSpace(baseCheckout.BodyFontFamily) ? "system-ui" : baseCheckout.BodyFontFamily,
            BillingPhoneRequired = baseCheckout.BillingPhoneRequired,
            RequireMarketingDoubleOptIn = baseCheckout.RequireMarketingDoubleOptIn,
            GuestCheckoutPolicy = baseCheckout.GuestCheckoutPolicy,
            CompanyFieldMode = baseCheckout.CompanyFieldMode,
            ShowAddressTwoField = baseCheckout.ShowAddressTwoField,
            ShowMarketingOptIn = baseCheckout.ShowMarketingOptIn,
            DefaultMarketingOptIn = baseCheckout.DefaultMarketingOptIn,
            HideGiftCardInputWhenUnused = baseCheckout.HideGiftCardInputWhenUnused,
            ShowOrderNotes = baseCheckout.ShowOrderNotes,
            ShowDeliveryInstructions = baseCheckout.ShowDeliveryInstructions,
            ShowGiftOptions = baseCheckout.ShowGiftOptions,
            ConfirmationRedirectUrl = NullIfWhiteSpace(baseCheckout.ConfirmationRedirectUrl),
            CustomScriptUrl = NullIfWhiteSpace(baseCheckout.CustomScriptUrl),
            OrderTerms = new OrderTermsSettings
            {
                ShowCheckbox = baseOrderTerms?.ShowCheckbox ?? false,
                CheckboxText = NullIfWhiteSpace(baseOrderTerms?.CheckboxText) ?? DefaultOrderTermsCheckboxText,
                CheckboxRequired = baseOrderTerms?.CheckboxRequired ?? false
            }
        };
        store.AbandonedCheckout = new MerchelloStoreAbandonedCheckoutSettings
        {
            Enabled = baseAbandoned.Enabled,
            RequireMarketingConsent = baseAbandoned.RequireMarketingConsent,
            AbandonmentThresholdHours = Math.Max(0.5, baseAbandoned.AbandonmentThresholdHours),
            RecoveryExpiryDays = Math.Max(1, baseAbandoned.RecoveryExpiryDays),
            CheckIntervalMinutes = Math.Max(5, baseAbandoned.CheckIntervalMinutes),
            FirstEmailDelayHours = Math.Max(0, baseAbandoned.FirstEmailDelayHours),
            ReminderEmailDelayHours = Math.Max(0, baseAbandoned.ReminderEmailDelayHours),
            FinalEmailDelayHours = Math.Max(0, baseAbandoned.FinalEmailDelayHours),
            MaxRecoveryEmails = Math.Clamp(baseAbandoned.MaxRecoveryEmails, 0, 3)
        };
        store.InvoiceReminders = new MerchelloStoreInvoiceRemindersSettings
        {
            ReminderDaysBeforeDue = Math.Max(0, baseReminders.ReminderDaysBeforeDue),
            OverdueReminderIntervalDays = Math.Max(1, baseReminders.OverdueReminderIntervalDays),
            MaxOverdueReminders = Math.Max(0, baseReminders.MaxOverdueReminders),
            CheckIntervalHours = Math.Max(1, baseReminders.CheckIntervalHours)
        };
        store.Email = new MerchelloStoreEmailSettings
        {
            DefaultFromAddress = NullIfWhiteSpace(baseEmail.DefaultFromAddress),
            DefaultFromName = NullIfWhiteSpace(baseEmail.DefaultFromName),
            DefaultReplyToAddress = NullIfWhiteSpace(baseEmail.DefaultReplyToAddress),
            HeaderLogoMediaKey = baseEmail.HeaderLogoMediaKey,
            HeaderBackgroundColor = NullIfWhiteSpace(baseEmail.HeaderBackgroundColor),
            LogoMaxWidth = baseEmail.LogoMaxWidth > 0 ? baseEmail.LogoMaxWidth : 150,
            DefaultFooterText = NullIfWhiteSpace(baseEmail.DefaultFooterText),
            SocialLinks = baseEmail.SocialLinks is { Count: > 0 }
                ? baseEmail.SocialLinks.Select(s => new EmailSocialLink
                {
                    Platform = s.Platform,
                    Label = s.Label,
                    Url = s.Url
                }).ToList()
                : [],
            Theme = new MerchelloStoreEmailThemeSettings
            {
                PrimaryColor = string.IsNullOrWhiteSpace(baseEmailTheme.PrimaryColor) ? "#007bff" : baseEmailTheme.PrimaryColor,
                TextColor = string.IsNullOrWhiteSpace(baseEmailTheme.TextColor) ? "#333333" : baseEmailTheme.TextColor,
                BackgroundColor = string.IsNullOrWhiteSpace(baseEmailTheme.BackgroundColor) ? "#f4f4f4" : baseEmailTheme.BackgroundColor,
                FontFamily = string.IsNullOrWhiteSpace(baseEmailTheme.FontFamily) ? "'Helvetica Neue', Helvetica, Arial, sans-serif" : baseEmailTheme.FontFamily,
                SecondaryTextColor = string.IsNullOrWhiteSpace(baseEmailTheme.SecondaryTextColor) ? "#666666" : baseEmailTheme.SecondaryTextColor,
                ContentBackgroundColor = string.IsNullOrWhiteSpace(baseEmailTheme.ContentBackgroundColor) ? "#ffffff" : baseEmailTheme.ContentBackgroundColor
            }
        };

        EnsureStoreSections(store);
        return store;
    }
}

using Merchello.Core.AddressLookup.Providers.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.HealthChecks.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.HealthChecks.BuiltIn;

/// <summary>
/// Audits store operational &amp; configuration readiness:
/// - Digital product download signing secret (DownloadTokenSecret >= 32 chars)
/// - Lingering merchant store keys in appsettings.json when DB-backed settings exist
/// - InstallSeedData enabled in non-Development environments
/// - Store provider overrides whose settings cannot be read, or that run on defaults while the global settings differ
/// - Payment provider settings that the gateway no longer accepts
/// - More than one default store
/// </summary>
public class StoreConfigurationHealthCheck(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IOptions<MerchelloSettings> merchelloOptions,
    IConfiguration? configuration = null,
    IHostEnvironment? hostEnvironment = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IPaymentProviderManager? paymentProviderManager = null,
    IProviderSettingsProtector? settingsProtector = null,
    IShippingProviderManager? shippingProviderManager = null,
    IFulfilmentProviderManager? fulfilmentProviderManager = null,
    ITaxProviderManager? taxProviderManager = null,
    IExchangeRateProviderManager? exchangeRateProviderManager = null,
    IAddressLookupProviderManager? addressLookupProviderManager = null,
    IReviewProviderManager? reviewProviderManager = null) : IHealthCheck
{
    private const int MinDownloadSecretLength = 32;
    private const int MaxInClauseBatchSize = 500;
    private static readonly TimeSpan GatewayTimeout = TimeSpan.FromSeconds(10);

    public HealthCheckMetadata Metadata => new()
    {
        Alias = "store-configuration-readiness",
        Name = "Store Configuration & Go-Live Readiness",
        Description = "Verifies digital download signing secrets, seed-data flags, and configuration hygiene between appsettings.json and Backoffice Store Settings.",
        Icon = "icon-settings",
        SortOrder = 50,
    };

    public async Task<HealthCheckResult> ExecuteAsync(CancellationToken ct = default)
    {
        var issues = await EvaluateIssuesAsync(ct);

        if (issues.Count == 0)
        {
            return new HealthCheckResult
            {
                Status = HealthCheckStatus.Success,
                Summary = "Store configuration and go-live settings look healthy."
            };
        }

        var hasError = issues.Any(i => i.IsError);
        return new HealthCheckResult
        {
            Status = hasError ? HealthCheckStatus.Error : HealthCheckStatus.Warning,
            Summary = issues.Count == 1
                ? issues[0].Summary
                : $"{issues.Count} store configuration issue{(issues.Count == 1 ? "" : "s")} detected.",
            AffectedCount = issues.Count
        };
    }

    public async Task<HealthCheckDetailPage> GetDetailPageAsync(int page, int pageSize, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        var issues = await EvaluateIssuesAsync(ct);
        var paged = issues
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(i => new HealthCheckDetailItem
            {
                Id = i.Id,
                Name = i.Title,
                Description = i.Summary,
                EditPath = i.EditPath
            })
            .ToList();

        return new HealthCheckDetailPage
        {
            Items = paged,
            Page = page,
            PageSize = pageSize,
            TotalItems = issues.Count,
            TotalPages = issues.Count == 0 ? 0 : (int)Math.Ceiling((double)issues.Count / pageSize)
        };
    }

    private async Task<List<ConfigurationIssue>> EvaluateIssuesAsync(CancellationToken ct)
    {
        var issues = new List<ConfigurationIssue>();
        var settings = merchelloOptions.Value;
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);

        var scopeFilter = storeContext?.GetScopeFilter();
        var isEveryStoreViewed = scopeFilter == null || scopeFilter.Value.IsUnrestrictedAllStores;
        List<Guid> viewedStoreIds = scopeFilter switch
        {
            { IsAllStores: false } => [ProviderStoreScopeHelper.ResolveCacheKey(storeContext)],
            { AllowedStoreIds: { } allowedStoreIds } => [.. allowedStoreIds],
            _ => []
        };

        bool hasPersistedStore;
        List<string> defaultStoreNames;
        bool hasDigitalProducts;
        List<PaymentProviderSetting> paymentSettings;
        List<Guid> storesWithProviderRows;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (hasPersistedStore, defaultStoreNames, hasDigitalProducts, paymentSettings, storesWithProviderRows) = await scope.ExecuteWithContextAsync(async db =>
            {
                var persistedStore = await db.MerchelloStores.AsNoTracking().AnyAsync(ct);
                var defaultStores = await db.MerchelloStores
                    .AsNoTracking()
                    .Where(s => s.IsDefault)
                    .OrderBy(s => s.SortOrder)
                    .Select(s => s.DisplayName == "" ? s.StoreKey : s.DisplayName)
                    .ToListAsync(ct);

                bool digitalProducts;
                if (allowedProductRootIds is { Count: 0 })
                {
                    digitalProducts = false;
                }
                else if (allowedProductRootIds == null)
                {
                    digitalProducts = await db.RootProducts.AsNoTracking().AnyAsync(pr => pr.IsDigitalProduct, ct);
                }
                else if (allowedProductRootIds.Count <= MaxInClauseBatchSize)
                {
                    digitalProducts = await db.RootProducts
                        .AsNoTracking()
                        .AnyAsync(pr => pr.IsDigitalProduct && allowedProductRootIds.Contains(pr.Id), ct);
                }
                else
                {
                    var digitalIds = await db.RootProducts
                        .AsNoTracking()
                        .Where(pr => pr.IsDigitalProduct)
                        .Select(pr => pr.Id)
                        .ToListAsync(ct);
                    digitalProducts = digitalIds.Any(allowedProductRootIds.Contains);
                }

                // Project the columns: a legacy row can hold NULL in the test mode column.
                var paymentRows = await db.ProviderConfigurations
                    .OfType<PaymentProviderSetting>()
                    .AsNoTracking()
                    .Where(p => (p.StoreId == null || isEveryStoreViewed || viewedStoreIds.Contains(p.StoreId.Value)) &&
                                p.ProviderKey != Constants.PaymentProviders.Aliases.Manual)
                    .Select(p => new PaymentProviderSetting
                    {
                        StoreId = p.StoreId,
                        ProviderKey = p.ProviderKey,
                        DisplayName = p.DisplayName ?? p.ProviderKey,
                        IsEnabled = p.IsEnabled,
                        IsTestMode = EF.Property<bool?>(p, nameof(PaymentProviderSetting.IsTestMode)) ?? false,
                        SettingsJson = p.SettingsJson
                    })
                    .ToListAsync(ct);

                var storesWithRows = await db.ProviderConfigurations
                    .AsNoTracking()
                    .Where(p => p.StoreId != null && (isEveryStoreViewed || viewedStoreIds.Contains(p.StoreId.Value)))
                    .Select(p => p.StoreId!.Value)
                    .Distinct()
                    .ToListAsync(ct);

                return (persistedStore, defaultStores, digitalProducts, paymentRows, storesWithRows);
            });
            scope.Complete();
        }

        var isDevelopment = hostEnvironment?.IsDevelopment() ?? false;
        if (isEveryStoreViewed)
        {
            viewedStoreIds = [.. paymentSettings.Select(s => s.StoreId ?? Guid.Empty).Append(Guid.Empty).Distinct()];
        }

        var testModePaymentProviders = isDevelopment
            ? []
            : await FindTestModePaymentProvidersAsync(paymentSettings, viewedStoreIds, ct);

        if (defaultStoreNames.Count > 1)
        {
            issues.Add(new ConfigurationIssue(
                Id: "several-default-stores",
                Title: "More Than One Default Store",
                Summary: $"These stores are all marked as the default store: {string.Join(", ", defaultStoreNames)}. Visitors on an address that belongs to no store get the first of them. Open the right one on the Stores page and keep it as the only default store.",
                EditPath: "section/merchello/workspace/merchello-stores/edit/stores",
                IsError: true));
        }

        if (hasDigitalProducts &&
            (string.IsNullOrWhiteSpace(settings.DownloadTokenSecret) ||
             settings.DownloadTokenSecret.Length < MinDownloadSecretLength))
        {
            issues.Add(new ConfigurationIssue(
                Id: "missing-download-token-secret",
                Title: "Digital Download Signing Secret Missing",
                Summary: $"Digital products exist in your catalog, but Merchello:DownloadTokenSecret is not configured with at least {MinDownloadSecretLength} characters. Customers will fail to receive download links after payment.",
                EditPath: "section/merchello/workspace/merchello-root",
                IsError: true));
        }

        if (!isDevelopment && settings.InstallSeedData)
        {
            issues.Add(new ConfigurationIssue(
                Id: "seed-data-enabled-non-dev",
                Title: "Sample Seed Data Enabled Outside Development",
                Summary: "Merchello:InstallSeedData is set to true in a non-Development environment. Set it to false in production appsettings.json.",
                EditPath: "section/merchello/workspace/merchello-root",
                IsError: false));
        }

        if (testModePaymentProviders.Count > 0)
        {
            issues.Add(new ConfigurationIssue(
                Id: "payment-providers-in-test-mode",
                Title: "Payment Providers Running in Test Mode",
                Summary: $"Enabled payment provider(s) still in Test Mode outside Development: {string.Join(", ", testModePaymentProviders)}. Switch to Live Mode before accepting real orders.",
                EditPath: "section/merchello/workspace/merchello-provider-payments/edit/payments",
                IsError: false));
        }

        var (unreadableProviders, unclearProviders) = await FindProvidersWithSettingsProblemsAsync(storesWithProviderRows, ct);
        if (unreadableProviders.Count > 0)
        {
            issues.Add(new ConfigurationIssue(
                Id: "store-provider-settings-unreadable",
                Title: "Store Provider Settings Cannot Be Read",
                Summary: $"The saved settings of these store providers cannot be decrypted or read: {string.Join(", ", unreadableProviders)}. A provider that needs credentials does not run in that store. Open the provider in that store and enter its settings again, or choose the global settings.",
                EditPath: "section/merchello/workspace/merchello-providers/edit/providers",
                IsError: true));
        }

        if (unclearProviders.Count > 0)
        {
            issues.Add(new ConfigurationIssue(
                Id: "store-provider-settings-unclear",
                Title: "Store Providers Do Not Use the Global Settings",
                Summary: $"An older version saved these store providers without settings: {string.Join(", ", unclearProviders)}. They run without settings of their own, on the provider's defaults, and the global settings are different. Open the provider in that store and choose the global settings, or save settings of its own.",
                EditPath: "section/merchello/workspace/merchello-providers/edit/providers",
                IsError: false));
        }

        var refusedSettings = await FindSettingsRefusedByGatewaysAsync(storesWithProviderRows, ct);
        if (refusedSettings.Count > 0)
        {
            issues.Add(new ConfigurationIssue(
                Id: "payment-provider-settings-refused",
                Title: "Payment Provider Settings No Longer Accepted",
                Summary: string.Join(" ", refusedSettings),
                EditPath: "section/merchello/workspace/merchello-provider-payments/edit/payments",
                IsError: true));
        }

        if (hasPersistedStore)
        {
            var lingeringKeys = StoreConfigurationDiagnostics.FindConfiguredMerchantSettingKeys(configuration);
            if (lingeringKeys.Count > 0)
            {
                var preview = string.Join(", ", lingeringKeys.Take(5));
                var extra = lingeringKeys.Count > 5 ? $" (+{lingeringKeys.Count - 5} more)" : string.Empty;
                issues.Add(new ConfigurationIssue(
                    Id: "lingering-merchant-appsettings",
                    Title: "Redundant Merchant Settings in appsettings.json",
                    Summary: $"Store settings are managed in Backoffice (Merchello > Settings), so these appsettings.json keys are ignored: {preview}{extra}. Remove them from appsettings.json to keep configuration clean.",
                    EditPath: "section/merchello/workspace/merchello-root",
                    IsError: false));
            }
        }

        return issues;
    }

    /// <summary>
    /// Names of the payment providers that are on with test credentials in any store of the current view. A store without
    /// its own credentials uses the global ones, and their test mode.
    /// </summary>
    private async Task<List<string>> FindTestModePaymentProvidersAsync(
        List<PaymentProviderSetting> settings,
        IEnumerable<Guid> storeIds,
        CancellationToken ct)
    {
        var providers = paymentProviderManager == null
            ? []
            : await paymentProviderManager.GetAvailableProvidersAsync(ct);
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var storeId in storeIds)
        {
            // The resolver changes the rows it is given, so every store gets its own copies.
            var rows = settings
                .Where(s => s.StoreId == null || s.StoreId == storeId)
                .Select(s => new PaymentProviderSetting
                {
                    StoreId = s.StoreId,
                    ProviderKey = s.ProviderKey,
                    DisplayName = s.DisplayName,
                    IsEnabled = s.IsEnabled,
                    IsTestMode = s.IsTestMode,
                    SettingsJson = s.SettingsJson
                })
                .ToList();
            foreach (var alias in rows.Select(r => r.ProviderKey).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var provider = providers.FirstOrDefault(p =>
                    string.Equals(p.Metadata.Alias, alias, StringComparison.OrdinalIgnoreCase))?.Provider;
                var (setting, source) = await ProviderCredentialResolver.ResolveAsync(
                    rows,
                    alias,
                    storeId,
                    token => provider?.GetConfigurationFieldsAsync(token) ?? ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>([]),
                    json => settingsProtector?.IsProtected(json) == true ? settingsProtector.Unprotect(json) : json,
                    followsGlobalSwitch: true,
                    ct,
                    runsWithoutReadableSettings: true,
                    isBuiltIn: ProviderCredentialResolver.IsBuiltIn(provider));
                if (setting is { IsEnabled: true } && source is { IsTestMode: true })
                {
                    names.Add(setting.DisplayName ?? alias);
                }
            }
        }

        return [.. names];
    }

    /// <summary>
    /// The providers, in every store, that an older version saved without settings and for which staff must still choose
    /// between the global settings and the store's own.
    /// </summary>
    internal async Task<IReadOnlyCollection<string>> FindProvidersThatNeedASettingsChoiceAsync(CancellationToken ct)
    {
        List<Guid> storeIds;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            storeIds = await scope.ExecuteWithContextAsync(async db =>
                await db.ProviderConfigurations
                    .AsNoTracking()
                    .Where(p => p.StoreId != null)
                    .Select(p => p.StoreId!.Value)
                    .Distinct()
                    .ToListAsync(ct));
            scope.Complete();
        }

        return (await FindProvidersWithSettingsProblemsAsync(storeIds, ct)).Unclear;
    }

    /// <summary>
    /// The providers that are on in a store while their settings cannot be read, or while nobody has chosen between the
    /// defaults they run on and the global settings.
    /// </summary>
    private async Task<(SortedSet<string> Unreadable, SortedSet<string> Unclear)> FindProvidersWithSettingsProblemsAsync(
        IReadOnlyCollection<Guid> storeIds,
        CancellationToken ct)
    {
        SortedSet<string> unreadable = new(StringComparer.OrdinalIgnoreCase);
        SortedSet<string> unclear = new(StringComparer.OrdinalIgnoreCase);
        if (storeContext == null)
        {
            return (unreadable, unclear);
        }

        foreach (var storeId in storeIds)
        {
            var store = multiStoreService == null ? null : await multiStoreService.GetStoreByIdAsync(storeId, ct);
            var storeName = store?.DisplayName ?? storeId.ToString();
            using var storeScope = storeContext.BeginScope(storeId, store?.StoreKey, isDefaultStore: false, isMultiStoreActive: true);
            foreach (var (name, setting) in await LoadProviderRowsAsync(ct))
            {
                if (setting is not { StoreId: not null } || !(setting.IsEnabled || setting.CannotRun))
                {
                    continue;
                }

                if (setting.HasUnreadableConfiguration)
                {
                    unreadable.Add($"{name} ({storeName})");
                }
                else if (setting.NeedsSettingsChoice)
                {
                    unclear.Add($"{name} ({storeName})");
                }
            }
        }

        return (unreadable, unclear);
    }

    /// <summary>
    /// What the gateways say is wrong with the saved settings of the payment providers that are on.
    /// </summary>
    private async Task<SortedSet<string>> FindSettingsRefusedByGatewaysAsync(IReadOnlyCollection<Guid> storeIds, CancellationToken ct)
    {
        SortedSet<string> problems = new(StringComparer.OrdinalIgnoreCase);
        await AddProblemsAsync(credentialsStoreId: null, storeName: null);
        if (storeContext == null)
        {
            return problems;
        }

        foreach (var storeId in storeIds)
        {
            var store = multiStoreService == null ? null : await multiStoreService.GetStoreByIdAsync(storeId, ct);
            using var storeScope = storeContext.BeginScope(storeId, store?.StoreKey, isDefaultStore: false, isMultiStoreActive: true);
            await AddProblemsAsync(storeId, store?.DisplayName ?? storeId.ToString());
        }

        return problems;

        async Task AddProblemsAsync(Guid? credentialsStoreId, string? storeName)
        {
            var providers = paymentProviderManager == null ? null : await paymentProviderManager.GetEnabledProvidersAsync(ct);
            foreach (var registered in providers ?? [])
            {
                if (registered.Setting?.CredentialsStoreId != credentialsStoreId)
                {
                    continue;
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(GatewayTimeout);
                try
                {
                    if (await registered.Provider.FindSettingsProblemAsync(timeout.Token) is { Length: > 0 } problem)
                    {
                        problems.Add(storeName == null ? $"{registered.DisplayName}: {problem}" : $"{registered.DisplayName} ({storeName}): {problem}");
                    }
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // A gateway that does not answer says nothing about the settings
                }
            }
        }
    }

    private async Task<List<(string Name, ProviderConfiguration? Setting)>> LoadProviderRowsAsync(CancellationToken ct)
    {
        List<(string, ProviderConfiguration?)> rows = [];
        if (paymentProviderManager != null)
        {
            rows.AddRange((await paymentProviderManager.GetAvailableProvidersAsync(ct) ?? []).Select(p => (p.DisplayName, (ProviderConfiguration?)p.Setting)));
        }

        if (shippingProviderManager != null)
        {
            rows.AddRange((await shippingProviderManager.GetProvidersAsync(ct) ?? []).Select(p => (p.DisplayName, (ProviderConfiguration?)p.Configuration)));
        }

        if (fulfilmentProviderManager != null)
        {
            rows.AddRange((await fulfilmentProviderManager.GetProvidersAsync(ct) ?? []).Select(p => (p.DisplayName, (ProviderConfiguration?)p.Configuration)));
        }

        if (taxProviderManager != null)
        {
            rows.AddRange((await taxProviderManager.GetProvidersAsync(ct) ?? []).Select(p => (p.Metadata.DisplayName, (ProviderConfiguration?)p.Setting)));
        }

        if (exchangeRateProviderManager != null)
        {
            rows.AddRange((await exchangeRateProviderManager.GetProvidersAsync(ct) ?? []).Select(p => (p.Metadata.DisplayName, (ProviderConfiguration?)p.Setting)));
        }

        if (addressLookupProviderManager != null)
        {
            rows.AddRange((await addressLookupProviderManager.GetProvidersAsync(ct) ?? []).Select(p => (p.Metadata.DisplayName, (ProviderConfiguration?)p.Setting)));
        }

        if (reviewProviderManager != null)
        {
            rows.AddRange((await reviewProviderManager.GetProvidersAsync(ct) ?? []).Select(p => (p.Metadata.DisplayName, (ProviderConfiguration?)p.Setting)));
        }

        return rows;
    }

    private sealed record ConfigurationIssue(
        string Id,
        string Title,
        string Summary,
        string EditPath,
        bool IsError);
}

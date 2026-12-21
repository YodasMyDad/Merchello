using Merchello.Core.Data;
using Merchello.Core.HealthChecks.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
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
/// </summary>
public class StoreConfigurationHealthCheck(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IOptions<MerchelloSettings> merchelloOptions,
    IConfiguration? configuration = null,
    IHostEnvironment? hostEnvironment = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IHealthCheck
{
    private const int MinDownloadSecretLength = 32;
    private const int MaxInClauseBatchSize = 500;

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

        bool hasPersistedStore;
        bool hasDigitalProducts;
        List<string> testModePaymentProviders;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (hasPersistedStore, hasDigitalProducts, testModePaymentProviders) = await scope.ExecuteWithContextAsync(async db =>
            {
                var persistedStore = await db.MerchelloStores.AsNoTracking().AnyAsync(ct);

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

                List<string> testProviders;
                if (scopeFilter == null || scopeFilter.Value.IsUnrestrictedAllStores)
                {
                    testProviders = await db.ProviderConfigurations
                        .OfType<PaymentProviderSetting>()
                        .AsNoTracking()
                        .Where(p => p.IsEnabled &&
                                    EF.Property<bool?>(p, nameof(PaymentProviderSetting.IsTestMode)) == true &&
                                    p.ProviderKey != Constants.PaymentProviders.Aliases.Manual)
                        .Select(p => p.DisplayName ?? p.ProviderKey)
                        .ToListAsync(ct);
                }
                else if (!scopeFilter.Value.IsAllStores && scopeFilter.Value.StoreId != Guid.Empty)
                {
                    var activeStoreId = scopeFilter.Value.StoreId;
                    var candidates = await db.ProviderConfigurations
                        .OfType<PaymentProviderSetting>()
                        .AsNoTracking()
                        .Where(p => p.ProviderKey != Constants.PaymentProviders.Aliases.Manual &&
                                    (p.StoreId == null || p.StoreId == activeStoreId))
                        .Select(p => new
                        {
                            p.ProviderKey,
                            p.DisplayName,
                            p.StoreId,
                            p.IsEnabled,
                            IsTestMode = EF.Property<bool?>(p, nameof(PaymentProviderSetting.IsTestMode)) ?? false
                        })
                        .ToListAsync(ct);

                    testProviders = candidates
                        .GroupBy(p => p.ProviderKey, StringComparer.OrdinalIgnoreCase)
                        .Select(g => g.FirstOrDefault(p => p.StoreId == activeStoreId) ?? g.FirstOrDefault(p => p.StoreId == null))
                        .Where(p => p != null && p.IsEnabled && p.IsTestMode)
                        .Select(p => p!.DisplayName ?? p.ProviderKey)
                        .ToList();
                }
                else if (scopeFilter.Value.IsAllStores && scopeFilter.Value.AllowedStoreIds != null)
                {
                    var allowedStoreIds = scopeFilter.Value.AllowedStoreIds.ToList();
                    if (allowedStoreIds.Count == 0)
                    {
                        testProviders = [];
                    }
                    else
                    {
                        var candidates = await db.ProviderConfigurations
                            .OfType<PaymentProviderSetting>()
                            .AsNoTracking()
                            .Where(p => p.ProviderKey != Constants.PaymentProviders.Aliases.Manual &&
                                        (p.StoreId == null || (p.StoreId.HasValue && allowedStoreIds.Contains(p.StoreId.Value))))
                            .Select(p => new
                            {
                                p.ProviderKey,
                                p.DisplayName,
                                p.StoreId,
                                p.IsEnabled,
                                IsTestMode = EF.Property<bool?>(p, nameof(PaymentProviderSetting.IsTestMode)) ?? false
                            })
                            .ToListAsync(ct);

                        var effectiveTestNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var storeId in allowedStoreIds)
                        {
                            foreach (var group in candidates.GroupBy(p => p.ProviderKey, StringComparer.OrdinalIgnoreCase))
                            {
                                var effective = group.FirstOrDefault(p => p.StoreId == storeId) ??
                                                group.FirstOrDefault(p => p.StoreId == null);
                                if (effective is { IsEnabled: true, IsTestMode: true })
                                {
                                    effectiveTestNames.Add(effective.DisplayName ?? effective.ProviderKey);
                                }
                            }
                        }

                        testProviders = effectiveTestNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
                    }
                }
                else
                {
                    testProviders = await db.ProviderConfigurations
                        .OfType<PaymentProviderSetting>()
                        .AsNoTracking()
                        .Where(p => p.StoreId == null &&
                                    p.IsEnabled &&
                                    EF.Property<bool?>(p, nameof(PaymentProviderSetting.IsTestMode)) == true &&
                                    p.ProviderKey != Constants.PaymentProviders.Aliases.Manual)
                        .Select(p => p.DisplayName ?? p.ProviderKey)
                        .ToListAsync(ct);
                }

                return (persistedStore, digitalProducts, testProviders);
            });
            scope.Complete();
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

        var isDevelopment = hostEnvironment?.IsDevelopment() ?? false;
        if (!isDevelopment && settings.InstallSeedData)
        {
            issues.Add(new ConfigurationIssue(
                Id: "seed-data-enabled-non-dev",
                Title: "Sample Seed Data Enabled Outside Development",
                Summary: "Merchello:InstallSeedData is set to true in a non-Development environment. Set it to false in production appsettings.json.",
                EditPath: "section/merchello/workspace/merchello-root",
                IsError: false));
        }

        if (!isDevelopment && testModePaymentProviders.Count > 0)
        {
            issues.Add(new ConfigurationIssue(
                Id: "payment-providers-in-test-mode",
                Title: "Payment Providers Running in Test Mode",
                Summary: $"Enabled payment provider(s) still in Test Mode outside Development: {string.Join(", ", testModePaymentProviders)}. Switch to Live Mode before accepting real orders.",
                EditPath: "section/merchello/workspace/merchello-provider-payments/edit/payments",
                IsError: false));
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

    private sealed record ConfigurationIssue(
        string Id,
        string Title,
        string Summary,
        string EditPath,
        bool IsError);
}

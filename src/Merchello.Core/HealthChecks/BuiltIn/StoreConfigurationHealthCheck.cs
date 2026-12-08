using Merchello.Core.Data;
using Merchello.Core.HealthChecks.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Settings.Services;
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
    IHostEnvironment? hostEnvironment = null) : IHealthCheck
{
    private const int MinDownloadSecretLength = 32;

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

        bool hasPersistedStore;
        bool hasDigitalProducts;
        List<string> testModePaymentProviders;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (hasPersistedStore, hasDigitalProducts, testModePaymentProviders) = await scope.ExecuteWithContextAsync(async db =>
            {
                var persistedStore = await db.MerchelloStores.AsNoTracking().AnyAsync(ct);
                var digitalProducts = await db.RootProducts.AsNoTracking().AnyAsync(pr => pr.IsDigitalProduct, ct);
                var testProviders = await db.ProviderConfigurations
                    .OfType<PaymentProviderSetting>()
                    .AsNoTracking()
                    .Where(p => p.IsEnabled && p.IsTestMode && p.ProviderKey != Constants.PaymentProviders.Aliases.Manual)
                    .Select(p => p.DisplayName ?? p.ProviderKey)
                    .ToListAsync(ct);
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
                EditPath: "section/merchello/workspace/merchello-settings",
                IsError: true));
        }

        var isDevelopment = hostEnvironment?.IsDevelopment() ?? false;
        if (!isDevelopment && settings.InstallSeedData)
        {
            issues.Add(new ConfigurationIssue(
                Id: "seed-data-enabled-non-dev",
                Title: "Sample Seed Data Enabled Outside Development",
                Summary: "Merchello:InstallSeedData is set to true in a non-Development environment. Set it to false in production appsettings.json.",
                EditPath: "section/merchello/workspace/merchello-settings",
                IsError: false));
        }

        if (!isDevelopment && testModePaymentProviders.Count > 0)
        {
            issues.Add(new ConfigurationIssue(
                Id: "payment-providers-in-test-mode",
                Title: "Payment Providers Running in Test Mode",
                Summary: $"Enabled payment provider(s) still in Test Mode outside Development: {string.Join(", ", testModePaymentProviders)}. Switch to Live Mode before accepting real orders.",
                EditPath: "section/merchello/workspace/merchello-providers",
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
                    EditPath: "section/merchello/workspace/merchello-settings",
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

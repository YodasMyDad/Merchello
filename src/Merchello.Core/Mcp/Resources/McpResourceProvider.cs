using System.Text.Json;
using Merchello.Core.AddressLookup.Providers.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.HealthChecks.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Warehouses.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Resources;

public class McpResourceProvider(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloStoreSettingsService storeSettingsService,
    IServiceProvider serviceProvider,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IMcpResourceProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private static readonly HashSet<string> UntrustedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "storeName",
        "storeAddress",
        "name",
        "displayName",
        "title",
        "summary",
        "description",
        "fileName"
    };

    public const string StoreOverviewUri = "merchello://store/overview";
    public const string SetupChecklistUri = "merchello://store/setup-checklist";
    public const string HealthChecksUri = "merchello://store/health-checks";
    public const string ProvidersUri = "merchello://store/providers";
    public const string ShippingAndTaxUri = "merchello://store/shipping-and-tax";
    public const string CatalogSummaryUri = "merchello://store/catalog-summary";
    public const string RecentProposalsUri = "merchello://store/recent-proposals";

    private static readonly IReadOnlyList<McpResourceDefinition> Definitions =
    [
        new(
            StoreOverviewUri,
            "Store Overview",
            "Store identity, mode (simple vs advanced), currency, country, and key entity counts.",
            "application/json",
            [McpScopes.SetupRead, McpScopes.AnalyticsRead],
            [MerchelloPermissions.Settings.Read, MerchelloPermissions.Reports.Read]),
        new(
            SetupChecklistUri,
            "Store Setup Checklist",
            "Live StoreSetupService setup status, completion state, and missing onboarding steps.",
            "application/json",
            [McpScopes.SetupRead],
            [MerchelloPermissions.Settings.Read]),
        new(
            HealthChecksUri,
            "Store Health Checks",
            "Registered Merchello health checks and live status summary.",
            "application/json",
            [McpScopes.SetupRead],
            [MerchelloPermissions.Settings.Read]),
        new(
            ProvidersUri,
            "Configured Providers (Zero Secrets)",
            "Installed and enabled payment, shipping, tax, fulfilment, exchange-rate, and address-lookup providers with zero secrets.",
            "application/json",
            [McpScopes.ProvidersRead],
            [MerchelloPermissions.Settings.Read, MerchelloPermissions.Providers.Manage]),
        new(
            ShippingAndTaxUri,
            "Shipping & Tax Configuration",
            "Warehouses, service regions, flat-rate shipping options, tax groups, and shipping tax configuration.",
            "application/json",
            [McpScopes.SetupRead],
            [MerchelloPermissions.Settings.Read]),
        new(
            CatalogSummaryUri,
            "Catalog Summary",
            "Product/variant counts, product types, collections, low-stock count, and latest DataSync runs.",
            "application/json",
            [McpScopes.CatalogRead],
            [MerchelloPermissions.Catalog.Read]),
        new(
            RecentProposalsUri,
            "Recent Action Proposals",
            "Pending and recently updated AI action proposals with their Backoffice review links.",
            "application/json",
            [McpScopes.SetupRead, McpScopes.CatalogRead],
            [MerchelloPermissions.Settings.Read, MerchelloPermissions.Catalog.Read])
    ];

    public IReadOnlyList<McpResourceDefinition> ListResources(AuthenticatedMcpContext auth)
    {
        ArgumentNullException.ThrowIfNull(auth);
        return Definitions.Where(d => IsAuthorized(d, auth)).ToList();
    }

    public async Task<(bool Found, bool Authorized, string? MimeType, string? Text, string? ErrorMessage)> ReadResourceAsync(
        string uri,
        AuthenticatedMcpContext auth,
        string baseUrl,
        CancellationToken ct = default)
    {
        var def = Definitions.FirstOrDefault(d => string.Equals(d.Uri, uri?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (def == null)
        {
            return (false, false, null, null, $"Unknown resource URI '{uri}'.");
        }

        if (!IsAuthorized(def, auth))
        {
            return (true, false, null, null, $"Insufficient scope or permissions to read '{def.Uri}'.");
        }

        object payload = def.Uri switch
        {
            StoreOverviewUri => await BuildStoreOverviewAsync(ct),
            SetupChecklistUri => await BuildSetupChecklistAsync(ct),
            HealthChecksUri => await BuildHealthChecksAsync(ct),
            ProvidersUri => await BuildProvidersSummaryAsync(ct),
            ShippingAndTaxUri => await BuildShippingAndTaxAsync(ct),
            CatalogSummaryUri => await BuildCatalogSummaryAsync(ct),
            RecentProposalsUri => await BuildRecentProposalsAsync(baseUrl, ct),
            _ => new { }
        };

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        json = McpUntrustedWrapper.WrapJsonString(json, UntrustedKeys);
        json = McpOutputFilter.RedactSecrets(json);

        return (true, true, def.MimeType, json, null);
    }

    private static bool IsAuthorized(McpResourceDefinition def, AuthenticatedMcpContext auth) =>
        auth.HasAnyScope(def.RequiredAnyScopes) &&
        def.RequiredAnyPermissions.Any(auth.HasPermission);

    private async Task<object> BuildStoreOverviewAsync(CancellationToken ct)
    {
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);

        var allowedProductRootIds = multiStoreService != null && storeContext != null && !storeContext.IsAllStoresScope && storeContext.CurrentStoreId != Guid.Empty
            ? await multiStoreService.GetAllowedProductRootIdsAsync(storeContext.CurrentStoreId, ct)
            : null;
        var allowedWarehouseIds = multiStoreService != null && storeContext != null && !storeContext.IsAllStoresScope && storeContext.CurrentStoreId != Guid.Empty
            ? await multiStoreService.GetAllowedWarehouseIdsAsync(storeContext.CurrentStoreId, ct)
            : null;

        using var scope = efCoreScopeProvider.CreateScope();
        var counts = await scope.ExecuteWithContextAsync(async db => new
        {
            productRoots = allowedProductRootIds != null
                ? await db.RootProducts.AsNoTracking().CountAsync(p => allowedProductRootIds.Contains(p.Id), ct)
                : await db.RootProducts.AsNoTracking().CountAsync(ct),
            variants = allowedProductRootIds != null
                ? await db.Products.AsNoTracking().CountAsync(p => allowedProductRootIds.Contains(p.ProductRootId), ct)
                : await db.Products.AsNoTracking().CountAsync(ct),
            warehouses = allowedWarehouseIds != null
                ? await db.Warehouses.AsNoTracking().CountAsync(w => allowedWarehouseIds.Contains(w.Id), ct)
                : await db.Warehouses.AsNoTracking().CountAsync(ct),
            suppliers = await db.Suppliers.AsNoTracking().CountAsync(ct),
            taxGroups = await db.TaxGroups.AsNoTracking().CountAsync(ct),
            shippingOptions = allowedWarehouseIds != null
                ? await db.ShippingOptions.AsNoTracking().CountAsync(s => allowedWarehouseIds.Contains(s.WarehouseId), ct)
                : await db.ShippingOptions.AsNoTracking().CountAsync(ct),
            enabledProviders = await db.ProviderConfigurations.AsNoTracking()
                .Where(p => p.IsEnabled && (p.StoreId == null || storeContext == null || storeContext.IsAllStoresScope || p.StoreId == storeContext.CurrentStoreId))
                .Select(p => p.ProviderKey)
                .Distinct()
                .CountAsync(ct),
            pendingProposals = await db.McpActionProposals.AsNoTracking()
                .ApplyStoreScope(storeContext, p => p.StoreId)
                .CountAsync(p => p.Status == McpProposalStatus.Pending && p.ExpiresAtUtc > DateTime.UtcNow, ct)
        });
        scope.Complete();

        return new
        {
            storeName = runtime.Merchello.Store.Name,
            storeMode = runtime.IsSimpleMode ? "simple" : "advanced",
            setupCompleted = runtime.SetupCompleted,
            currencyCode = runtime.Merchello.StoreCurrencyCode,
            defaultShippingCountry = runtime.Merchello.DefaultShippingCountry,
            displayPricesIncTax = runtime.Merchello.DisplayPricesIncTax,
            showStockLevels = runtime.Merchello.ShowStockLevels,
            lowStockThreshold = runtime.Merchello.LowStockThreshold,
            mcpAllowWriteProposals = runtime.Mcp.AllowWriteProposals,
            counts
        };
    }

    private async Task<object> BuildSetupChecklistAsync(CancellationToken ct)
    {
        var setupService = serviceProvider.GetService<IStoreSetupService>();
        if (setupService != null)
        {
            return await setupService.GetSetupStatusAsync(ct);
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        return new
        {
            setupCompleted = runtime.SetupCompleted,
            storeMode = runtime.IsSimpleMode ? "simple" : "advanced",
            currencyCode = runtime.Merchello.StoreCurrencyCode,
            defaultShippingCountry = runtime.Merchello.DefaultShippingCountry
        };
    }

    private async Task<object> BuildHealthChecksAsync(CancellationToken ct)
    {
        var healthCheckService = serviceProvider.GetService<IHealthCheckService>();
        if (healthCheckService == null)
        {
            return new { checks = Array.Empty<object>() };
        }

        var available = await healthCheckService.GetAvailableChecksAsync(ct);
        var results = new List<object>(available.Count);
        foreach (var check in available)
        {
            var run = await healthCheckService.RunCheckAsync(check.Alias, ct);
            results.Add(new
            {
                alias = check.Alias,
                name = check.Name,
                description = check.Description,
                status = run.Status.ToString().ToLowerInvariant(),
                summary = run.Summary,
                affectedCount = run.AffectedCount
            });
        }

        return new { checks = results };
    }

    private async Task<object> BuildProvidersSummaryAsync(CancellationToken ct)
    {
        var paymentManager = serviceProvider.GetService<IPaymentProviderManager>();
        var shippingManager = serviceProvider.GetService<IShippingProviderManager>();
        var taxManager = serviceProvider.GetService<ITaxProviderManager>();
        var fulfilmentManager = serviceProvider.GetService<IFulfilmentProviderManager>();
        var exchangeRateManager = serviceProvider.GetService<IExchangeRateProviderManager>();
        var addressLookupManager = serviceProvider.GetService<IAddressLookupProviderManager>();

        var payment = paymentManager != null
            ? (await paymentManager.GetAvailableProvidersAsync(ct)).Select(p => new
            {
                alias = p.Metadata.Alias,
                displayName = p.DisplayName,
                isEnabled = p.IsEnabled,
                isTestMode = p.Setting?.IsTestMode ?? true,
                isConfigured = p.Setting != null
            }).ToArray<object>()
            : [];

        var shipping = shippingManager != null
            ? (await shippingManager.GetProvidersAsync(ct)).Select(p => new
            {
                alias = p.Metadata.Key,
                displayName = p.DisplayName,
                isEnabled = p.IsEnabled,
                isConfigured = p.Configuration != null
            }).ToArray<object>()
            : [];

        var tax = taxManager != null
            ? (await taxManager.GetProvidersAsync(ct)).Select(p => new
            {
                alias = p.Metadata.Alias,
                displayName = p.Metadata.DisplayName,
                isActive = p.IsActive,
                supportsRealTimeCalculation = p.Metadata.SupportsRealTimeCalculation
            }).ToArray<object>()
            : [];

        var fulfilment = fulfilmentManager != null
            ? (await fulfilmentManager.GetProvidersAsync(ct)).Select(p => new
            {
                alias = p.Metadata.Key,
                displayName = p.DisplayName,
                isEnabled = p.IsEnabled,
                isConfigured = p.Configuration != null
            }).ToArray<object>()
            : [];

        var exchangeRates = exchangeRateManager != null
            ? (await exchangeRateManager.GetProvidersAsync(ct)).Select(p => new
            {
                alias = p.Metadata.Alias,
                displayName = p.Metadata.DisplayName,
                isActive = p.IsActive
            }).ToArray<object>()
            : [];

        var addressLookup = addressLookupManager != null
            ? (await addressLookupManager.GetProvidersAsync(ct)).Select(p => new
            {
                alias = p.Metadata.Alias,
                displayName = p.Metadata.DisplayName,
                isActive = p.IsActive
            }).ToArray<object>()
            : [];

        return new
        {
            securityNote = "Sensitive provider secrets are never exposed via MCP.",
            payment,
            shipping,
            tax,
            fulfilment,
            exchangeRates,
            addressLookup
        };
    }

    private async Task<object> BuildShippingAndTaxAsync(CancellationToken ct)
    {
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var defaultCountry = runtime.Merchello.DefaultShippingCountry ?? Constants.FallbackCountryCode;
        var taxManager = serviceProvider.GetService<ITaxProviderManager>();
        var shippingTaxConfig = taxManager != null
            ? await taxManager.GetShippingTaxConfigurationAsync(defaultCountry, null, ct)
            : null;

        using var scope = efCoreScopeProvider.CreateScope();
        var data = await scope.ExecuteWithContextAsync(async db =>
        {
            var warehouseRows = await db.Warehouses
                .AsNoTracking()
                .OrderBy(w => w.Name)
                .Select(w => new
                {
                    w.Id,
                    w.Name,
                    w.Code,
                    w.ServiceRegionsJson
                })
                .ToListAsync(ct);

            var warehouses = warehouseRows
                .Select(w =>
                {
                    var regions = string.IsNullOrEmpty(w.ServiceRegionsJson)
                        ? []
                        : JsonSerializer.Deserialize<List<WarehouseServiceRegion>>(w.ServiceRegionsJson) ?? [];
                    return new
                    {
                        id = w.Id,
                        name = w.Name,
                        code = w.Code,
                        serviceRegions = regions.Select(r => new
                        {
                            countryCode = r.CountryCode,
                            regionCode = r.RegionCode,
                            isExcluded = r.IsExcluded
                        }).ToList()
                    };
                })
                .ToList();

            var shippingOptions = await db.ShippingOptions
                .AsNoTracking()
                .OrderBy(o => o.Name)
                .Select(o => new
                {
                    id = o.Id,
                    name = o.Name,
                    warehouseId = o.WarehouseId,
                    fixedCost = o.FixedCost,
                    isEnabled = o.IsEnabled,
                    daysFrom = o.DaysFrom,
                    daysTo = o.DaysTo
                })
                .ToListAsync(ct);

            var taxGroups = await db.TaxGroups
                .AsNoTracking()
                .OrderBy(t => t.Name)
                .Select(t => new
                {
                    id = t.Id,
                    name = t.Name,
                    taxPercentage = t.TaxPercentage,
                    rateCount = t.Rates.Count
                })
                .ToListAsync(ct);

            return new { warehouses, shippingOptions, taxGroups };
        });
        scope.Complete();

        return new
        {
            defaultShippingCountry = defaultCountry,
            shippingTaxConfiguration = shippingTaxConfig != null
                ? new
                {
                    mode = shippingTaxConfig.Mode.ToString(),
                    rate = shippingTaxConfig.Rate
                }
                : null,
            data.warehouses,
            data.shippingOptions,
            data.taxGroups
        };
    }

    private async Task<object> BuildCatalogSummaryAsync(CancellationToken ct)
    {
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var defaultLowStock = Math.Max(0, runtime.Merchello.LowStockThreshold);

        var allowedProductRootIds = multiStoreService != null && storeContext != null && !storeContext.IsAllStoresScope && storeContext.CurrentStoreId != Guid.Empty
            ? await multiStoreService.GetAllowedProductRootIdsAsync(storeContext.CurrentStoreId, ct)
            : null;
        var allowedWarehouseIds = multiStoreService != null && storeContext != null && !storeContext.IsAllStoresScope && storeContext.CurrentStoreId != Guid.Empty
            ? await multiStoreService.GetAllowedWarehouseIdsAsync(storeContext.CurrentStoreId, ct)
            : null;

        using var scope = efCoreScopeProvider.CreateScope();
        var summary = await scope.ExecuteWithContextAsync(async db =>
        {
            var productRootCount = allowedProductRootIds != null
                ? await db.RootProducts.AsNoTracking().CountAsync(p => allowedProductRootIds.Contains(p.Id), ct)
                : await db.RootProducts.AsNoTracking().CountAsync(ct);
            var variantCount = allowedProductRootIds != null
                ? await db.Products.AsNoTracking().CountAsync(p => allowedProductRootIds.Contains(p.ProductRootId), ct)
                : await db.Products.AsNoTracking().CountAsync(ct);
            var productTypes = await db.ProductTypes
                .AsNoTracking()
                .OrderBy(t => t.Name)
                .Select(t => new { id = t.Id, name = t.Name, alias = t.Alias })
                .Take(50)
                .ToListAsync(ct);
            var collections = await db.ProductCollections
                .AsNoTracking()
                .OrderBy(c => c.Name)
                .Select(c => new { id = c.Id, name = c.Name })
                .Take(50)
                .ToListAsync(ct);

            var trackedStockQuery = db.ProductWarehouses
                .AsNoTracking()
                .Where(pw => pw.TrackStock);
            if (allowedWarehouseIds != null)
            {
                trackedStockQuery = trackedStockQuery.Where(pw => allowedWarehouseIds.Contains(pw.WarehouseId));
            }
            if (allowedProductRootIds != null)
            {
                trackedStockQuery = trackedStockQuery.Where(pw => pw.Product != null && allowedProductRootIds.Contains(pw.Product.ProductRootId));
            }

            var trackedStock = await trackedStockQuery
                .Select(pw => new { pw.Stock, pw.ReservedStock, pw.ReorderPoint })
                .ToListAsync(ct);

            var lowStockCount = trackedStock.Count(pw =>
            {
                var available = pw.Stock - pw.ReservedStock;
                var threshold = pw.ReorderPoint ?? defaultLowStock;
                return available <= threshold;
            });

            var recentRuns = await db.DataSyncRuns
                .AsNoTracking()
                .OrderByDescending(r => r.DateCreatedUtc)
                .Take(5)
                .Select(r => new
                {
                    id = r.Id,
                    direction = r.Direction.ToString(),
                    entityType = r.EntityType.ToString(),
                    status = r.Status.ToString(),
                    fileName = r.InputFileName ?? r.OutputFileName,
                    dateCreatedUtc = r.DateCreatedUtc
                })
                .ToListAsync(ct);

            return new
            {
                productRootCount,
                variantCount,
                lowStockCount,
                lowStockThreshold = defaultLowStock,
                productTypes,
                collections,
                recentDataSyncRuns = recentRuns
            };
        });
        scope.Complete();

        return summary;
    }

    private async Task<object> BuildRecentProposalsAsync(string baseUrl, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        using var scope = efCoreScopeProvider.CreateScope();
        var proposals = await scope.ExecuteWithContextAsync(async db =>
            await db.McpActionProposals
                .AsNoTracking()
                .ApplyStoreScope(storeContext, p => p.StoreId)
                .OrderByDescending(p => p.DateCreatedUtc)
                .Take(20)
                .Select(p => new
                {
                    id = p.Id,
                    actionKind = p.ActionKind.ToString(),
                    mode = p.Mode.ToString(),
                    status = p.Status == McpProposalStatus.Pending && p.ExpiresAtUtc <= now
                        ? McpProposalStatus.Expired.ToString()
                        : p.Status.ToString(),
                    title = p.Title,
                    summary = p.Summary,
                    affectedCount = p.AffectedCount,
                    requiresTypedConfirm = p.RequiresTypedConfirm,
                    reviewPath = p.ReviewPath,
                    reviewUrl = string.IsNullOrWhiteSpace(p.ReviewPath)
                        ? baseUrl
                        : $"{baseUrl.TrimEnd('/')}/{p.ReviewPath.TrimStart('/')}",
                    expiresAtUtc = p.ExpiresAtUtc,
                    dateCreatedUtc = p.DateCreatedUtc
                })
                .ToListAsync(ct));
        scope.Complete();

        return new { proposals };
    }
}

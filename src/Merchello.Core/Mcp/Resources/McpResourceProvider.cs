using System.Text.Json;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.AddressLookup.Providers.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.HealthChecks.Services.Interfaces;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Mcp.Tools.Read;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Warehouses.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.Services;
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
        "rootName",
        "title",
        "summary",
        "description",
        "metaDescription",
        "pageTitle",
        "fileName",
        "originalFileName",
        "sku",
        "gtin",
        "supplierSku",
        "customerName",
        "firstName",
        "lastName",
        "tags",
        "invoiceNumber",
        "author",
        "carrier",
        "trackingNumber",
        "purchaseOrder",
        "notes",
        "message",
        "sourceColumn",
        "oldValue",
        "newValue",
        "warnings",
        "skipped",
        "headers",
        "value",
        "sampleMessage",
        "entityKey"
    };

    public const string StoreOverviewUri = "merchello://store/overview";
    public const string SetupChecklistUri = "merchello://store/setup-checklist";
    public const string HealthChecksUri = "merchello://store/health-checks";
    public const string ProvidersUri = "merchello://store/providers";
    public const string ShippingAndTaxUri = "merchello://store/shipping-and-tax";
    public const string CatalogSummaryUri = "merchello://store/catalog-summary";
    public const string RecentProposalsUri = "merchello://store/recent-proposals";
    public const string StoresUri = "merchello://store/stores";
    public const string MarketsAndPricingUri = "merchello://store/markets-and-pricing";

    public const string ProductTemplateUri = "merchello://products/{productRootId}";
    public const string OrderTemplateUri = "merchello://orders/{invoiceId}";
    public const string CustomerTemplateUri = "merchello://customers/{customerId}";
    public const string ProposalTemplateUri = "merchello://proposals/{proposalId}";
    public const string DataSyncSessionTemplateUri = "merchello://datasync/sessions/{sessionId}";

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
            [MerchelloPermissions.Settings.Read, MerchelloPermissions.Catalog.Read]),
        new(
            StoresUri,
            "Accessible Stores",
            "Merchello multi-store configuration, domain/path bindings, and active store context accessible to the authorizing user.",
            "application/json",
            [McpScopes.SetupRead],
            [MerchelloPermissions.Settings.Read]),
        new(
            MarketsAndPricingUri,
            "Markets & Price Lists",
            "Regional sales markets, currencies, rounding rules, and fixed multi-currency/member price lists.",
            "application/json",
            [McpScopes.SetupRead, McpScopes.CatalogRead],
            [MerchelloPermissions.Settings.Read, MerchelloPermissions.Catalog.Read])
    ];

    private static readonly IReadOnlyList<McpResourceTemplateDefinition> TemplateDefinitions =
    [
        new(
            ProductTemplateUri,
            "Product Detail",
            "Read a product root with its variants, prices, stock, warehouses, tax group, and collections by UUID.",
            "application/json",
            [McpScopes.CatalogRead],
            [MerchelloPermissions.Catalog.Read]),
        new(
            OrderTemplateUri,
            "Order / Invoice Detail",
            "Read a PII-minimized invoice/order summary, line items, shipments, notes, and payment status by UUID.",
            "application/json",
            [McpScopes.OrdersRead],
            [MerchelloPermissions.Orders.Read]),
        new(
            CustomerTemplateUri,
            "Customer Profile (PII-Minimized)",
            "Read a PII-minimized customer profile, tags, account terms, order count, and segment IDs by UUID.",
            "application/json",
            [McpScopes.CustomersRead],
            [MerchelloPermissions.Customers.Read]),
        new(
            ProposalTemplateUri,
            "AI Action Proposal Detail",
            "Inspect the live status, diff preview, and Backoffice review link of a staged AI proposal by UUID.",
            "application/json",
            [McpScopes.McpRead],
            [
                MerchelloPermissions.Settings.Read,
                MerchelloPermissions.Settings.Write,
                MerchelloPermissions.Catalog.Read,
                MerchelloPermissions.Catalog.Write,
                MerchelloPermissions.Orders.Read,
                MerchelloPermissions.Orders.Write,
                MerchelloPermissions.Discounts.Read,
                MerchelloPermissions.Discounts.Write,
                MerchelloPermissions.GiftCards.Manage,
                MerchelloPermissions.Providers.Manage,
                MerchelloPermissions.Customers.Read,
                MerchelloPermissions.Customers.Write
            ]),
        new(
            DataSyncSessionTemplateUri,
            "DataSync Import Session",
            "Inspect validation counts, column mappings, and auto-fix availability for an uncommitted DataSync session by UUID.",
            "application/json",
            [McpScopes.CatalogRead],
            [MerchelloPermissions.Catalog.Read])
    ];

    public IReadOnlyList<McpResourceDefinition> ListResources(AuthenticatedMcpContext auth)
    {
        ArgumentNullException.ThrowIfNull(auth);
        return Definitions.Where(d => IsAuthorized(d, auth)).ToList();
    }

    public IReadOnlyList<McpResourceTemplateDefinition> ListResourceTemplates(AuthenticatedMcpContext auth)
    {
        ArgumentNullException.ThrowIfNull(auth);
        return TemplateDefinitions.Where(t => IsTemplateAuthorized(t, auth)).ToList();
    }

    public async Task<(bool Found, bool Authorized, string? MimeType, string? Text, string? ErrorMessage)> ReadResourceAsync(
        string uri,
        AuthenticatedMcpContext auth,
        string baseUrl,
        CancellationToken ct = default)
    {
        var trimmedUri = uri?.Trim() ?? string.Empty;
        var def = Definitions.FirstOrDefault(d => string.Equals(d.Uri, trimmedUri, StringComparison.OrdinalIgnoreCase));
        if (def != null)
        {
            if (!IsAuthorized(def, auth))
            {
                return (true, false, null, null, $"Insufficient scope or permissions to read '{def.Uri}'.");
            }

            object payload = def.Uri switch
            {
                StoreOverviewUri => await BuildStoreOverviewAsync(auth, ct),
                SetupChecklistUri => await BuildSetupChecklistAsync(ct),
                HealthChecksUri => await BuildHealthChecksAsync(ct),
                ProvidersUri => await BuildProvidersSummaryAsync(ct),
                ShippingAndTaxUri => await BuildShippingAndTaxAsync(ct),
                CatalogSummaryUri => await BuildCatalogSummaryAsync(auth, ct),
                RecentProposalsUri => await BuildRecentProposalsAsync(auth, baseUrl, ct),
                StoresUri => await BuildAccessibleStoresAsync(auth, ct),
                MarketsAndPricingUri => await BuildMarketsAndPricingAsync(auth, ct),
                _ => new { }
            };

            return SerializeResourcePayload(def.MimeType, payload);
        }

        return await ReadDynamicTemplateResourceAsync(trimmedUri, auth, baseUrl, ct);
    }

    private static (bool Found, bool Authorized, string? MimeType, string? Text, string? ErrorMessage) SerializeResourcePayload(
        string mimeType,
        object payload)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        json = McpUntrustedWrapper.WrapJsonString(json, UntrustedKeys);
        json = McpOutputFilter.RedactSecrets(json);
        return (true, true, mimeType, json, null);
    }

    private static bool IsAuthorized(McpResourceDefinition def, AuthenticatedMcpContext auth)
    {
        if (string.Equals(def.Uri, MarketsAndPricingUri, StringComparison.OrdinalIgnoreCase))
        {
            return (auth.HasScope(McpScopes.SetupRead) && auth.HasPermission(MerchelloPermissions.Settings.Read)) ||
                   (auth.HasScope(McpScopes.CatalogRead) && auth.HasPermission(MerchelloPermissions.Catalog.Read));
        }

        return auth.HasAnyScope(def.RequiredAnyScopes) &&
               def.RequiredAnyPermissions.Any(auth.HasPermission);
    }

    private static bool IsTemplateAuthorized(McpResourceTemplateDefinition def, AuthenticatedMcpContext auth) =>
        auth.HasAnyScope(def.RequiredAnyScopes) &&
        def.RequiredAnyPermissions.Any(auth.HasPermission);

    private async Task<object> BuildStoreOverviewAsync(AuthenticatedMcpContext auth, CancellationToken ct)
    {
        // Settings alone do not show the size of the catalog. An empty number says that it is left out.
        var canCountProducts = (auth.HasScope(McpScopes.AnalyticsRead) && auth.HasPermission(MerchelloPermissions.Reports.Read)) ||
                               (auth.HasScope(McpScopes.CatalogRead) && auth.HasPermission(MerchelloPermissions.Catalog.Read));
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);

        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);
        var scopeFilter = storeContext?.GetScopeFilter();
        var allowedStoreIdsList = scopeFilter is { IsAllStores: true, AllowedStoreIds: { } subset }
            ? subset.ToList()
            : null;

        using var scope = efCoreScopeProvider.CreateScope();
        var counts = await scope.ExecuteWithContextAsync(async db => new
        {
            productRoots = !canCountProducts ? (int?)null : allowedProductRootIds != null
                ? await db.RootProducts.AsNoTracking().CountAsync(p => allowedProductRootIds.Contains(p.Id), ct)
                : await db.RootProducts.AsNoTracking().CountAsync(ct),
            variants = !canCountProducts ? (int?)null : allowedProductRootIds != null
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
                .Where(p => p.IsEnabled && (
                    p.StoreId == null ||
                    scopeFilter == null ||
                    scopeFilter.Value.IsUnrestrictedAllStores ||
                    (allowedStoreIdsList != null && allowedStoreIdsList.Contains(p.StoreId.Value)) ||
                    (allowedStoreIdsList == null && p.StoreId == scopeFilter.Value.StoreId)))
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
            counts,
            withheld = canCountProducts
                ? null
                : $"Product counts are left out: this needs the scope '{McpScopes.CatalogRead}' and the permission '{MerchelloPermissions.Catalog.Read}'."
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
        var searchManager = serviceProvider.GetService<ISearchProviderManager>();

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

        var search = searchManager != null
            ? (await searchManager.GetProvidersAsync(ct)).Select(p => new
            {
                alias = p.Key,
                displayName = p.DisplayName,
                isActive = p.IsActive,
                supportsFacets = p.SupportsFacets,
                supportsSuggestions = p.SupportsSuggestions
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
            addressLookup,
            search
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
        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);

        using var scope = efCoreScopeProvider.CreateScope();
        var data = await scope.ExecuteWithContextAsync(async db =>
        {
            var warehouseQuery = db.Warehouses.AsNoTracking();
            if (allowedWarehouseIds != null)
            {
                warehouseQuery = warehouseQuery.Where(w => allowedWarehouseIds.Contains(w.Id));
            }

            var warehouseRows = await warehouseQuery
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

            var shippingOptionsQuery = db.ShippingOptions.AsNoTracking();
            if (allowedWarehouseIds != null)
            {
                shippingOptionsQuery = shippingOptionsQuery.Where(o => allowedWarehouseIds.Contains(o.WarehouseId));
            }

            var shippingOptions = await shippingOptionsQuery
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

    private async Task<object> BuildCatalogSummaryAsync(AuthenticatedMcpContext auth, CancellationToken ct)
    {
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var defaultLowStock = Math.Max(0, runtime.Merchello.LowStockThreshold);

        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);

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

            var watchedStock = await LowStockRule.LoadWatchedAsync(db, trackedStockQuery, ct);
            var trackedStock = await trackedStockQuery
                .Select(pw => new { pw.ProductId, pw.WarehouseId, pw.Stock, pw.ReservedStock, pw.ReorderPoint })
                .ToListAsync(ct);

            var lowStockCount = trackedStock.Count(pw =>
            {
                var available = pw.Stock - pw.ReservedStock;
                var threshold = pw.ReorderPoint ?? defaultLowStock;
                return available <= threshold && watchedStock.Contains((pw.ProductId, pw.WarehouseId));
            });

            var allowedSyncEntityTypes = new List<DataSyncEntityType>
            {
                DataSyncEntityType.Products,
                DataSyncEntityType.Inventory
            };
            if (auth.HasScope(McpScopes.CustomersRead) && auth.HasPermission(MerchelloPermissions.Customers.Read))
            {
                allowedSyncEntityTypes.Add(DataSyncEntityType.Customers);
            }

            if (auth.HasScope(McpScopes.OrdersRead) && auth.HasPermission(MerchelloPermissions.Orders.Read))
            {
                allowedSyncEntityTypes.Add(DataSyncEntityType.Orders);
            }

            var recentRuns = await db.DataSyncRuns
                .AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .Where(r => allowedSyncEntityTypes.Contains(r.EntityType))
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

    private async Task<object> BuildRecentProposalsAsync(AuthenticatedMcpContext auth, string baseUrl, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        using var scope = efCoreScopeProvider.CreateScope();
        var rows = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.McpActionProposals
                .AsNoTracking()
                .ApplyStoreScope(storeContext, p => p.StoreId);

            var distinctPermJsons = await query
                .Select(p => p.RequiredPermissionsJson)
                .Distinct()
                .ToListAsync(ct);

            var includeNull = distinctPermJsons.Any(j => j == null && CanViewProposal(null, auth));
            var allowedJsons = distinctPermJsons
                .Where(j => j != null && CanViewProposal(j, auth))
                .Cast<string>()
                .ToList();

            if (!includeNull && allowedJsons.Count == 0)
            {
                return new List<McpActionProposal>();
            }

            if (includeNull && allowedJsons.Count > 0)
            {
                query = query.Where(p => p.RequiredPermissionsJson == null || allowedJsons.Contains(p.RequiredPermissionsJson));
            }
            else if (includeNull)
            {
                query = query.Where(p => p.RequiredPermissionsJson == null);
            }
            else
            {
                query = query.Where(p => p.RequiredPermissionsJson != null && allowedJsons.Contains(p.RequiredPermissionsJson));
            }

            return await query
                .OrderByDescending(p => p.DateCreatedUtc)
                .Take(20)
                .ToListAsync(ct);
        });
        scope.Complete();

        var proposals = rows
            .Where(p => CanViewProposal(p.RequiredPermissionsJson, auth))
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
            .ToList();

        return new { proposals };
    }

    private async Task<object> BuildAccessibleStoresAsync(AuthenticatedMcpContext auth, CancellationToken ct)
    {
        if (multiStoreService == null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            return new
            {
                isMultiStoreActive = false,
                currentStoreKey = storeContext?.CurrentStoreKey ?? "default",
                stores = new[]
                {
                    new
                    {
                        id = storeContext?.CurrentStoreId ?? Guid.Empty,
                        storeKey = storeContext?.CurrentStoreKey ?? "default",
                        displayName = runtime.Merchello.Store.Name,
                        isDefault = true,
                        isCurrentStore = true,
                        currencyCode = runtime.Merchello.StoreCurrencyCode,
                        domains = Array.Empty<object>()
                    }
                }
            };
        }

        var allStores = await multiStoreService.GetAllStoresAsync(includeInactive: false, ct);
        var userService = serviceProvider.GetService<IUserService>();
        var permissionEvaluator = serviceProvider.GetService<IMerchelloPermissionEvaluator>();
        if (userService != null && permissionEvaluator != null)
        {
            var user = await userService.GetAsync(auth.UserKey);
            allStores = user != null
                ? permissionEvaluator.FilterAccessibleStores(user, allStores).ToList()
                : [];
        }
        else
        {
            allStores = [];
        }

        var currentStoreId = storeContext?.CurrentStoreId ?? Guid.Empty;
        return new
        {
            isMultiStoreActive = allStores.Count > 1,
            currentStoreId,
            currentStoreKey = storeContext?.CurrentStoreKey ?? "default",
            hint = "MCP credentials are pinned to their issuing store. To target another accessible store, connect with a credential minted for that store and send header 'X-Merchello-Store: <storeKey>' on /merchello/mcp.",
            stores = allStores.Select(s => new
            {
                id = s.Id,
                storeKey = s.StoreKey,
                displayName = s.DisplayName,
                isDefault = s.IsDefault,
                isActive = s.IsActive,
                isCurrentStore = s.Id == currentStoreId,
                domains = (s.Domains ?? []).Select(d => new
                {
                    d.Hostname,
                    d.PathPrefix,
                    d.UmbracoRootKey,
                    d.IsPrimary
                }).ToList()
            }).ToList()
        };
    }

    private async Task<object> BuildMarketsAndPricingAsync(AuthenticatedMcpContext auth, CancellationToken ct)
    {
        var canReadMarkets = auth.HasScope(McpScopes.SetupRead) &&
            auth.HasPermission(MerchelloPermissions.Settings.Read);
        var canReadPriceLists = auth.HasScope(McpScopes.CatalogRead) &&
            auth.HasPermission(MerchelloPermissions.Catalog.Read);

        var marketService = canReadMarkets ? serviceProvider.GetService<IMarketService>() : null;
        var priceListService = canReadPriceLists ? serviceProvider.GetService<IPriceListService>() : null;

        var markets = marketService != null
            ? (await marketService.GetMarketsAsync(includeInactive: true, ct)).Select(m => new
            {
                id = m.Id,
                name = m.Name,
                alias = m.Alias,
                currencyCode = m.CurrencyCode,
                defaultCulture = m.DefaultCulture,
                pricesIncludeTax = m.PricesIncludeTax,
                shippingPricesIncludeTax = m.ShippingPricesIncludeTax,
                percentageAdjustment = m.PercentageAdjustment,
                roundingRule = m.RoundingRule.ToString(),
                isDefault = m.IsDefault,
                isActive = m.IsActive,
                countryCodes = (m.Countries ?? []).Select(c => c.CountryCode).OrderBy(c => c).ToList()
            }).ToArray<object>()
            : [];

        var priceLists = priceListService != null
            ? (await priceListService.GetPriceListsAsync(includeInactive: true, ct)).Select(pl => new
            {
                id = pl.Id,
                name = pl.Name,
                alias = pl.Alias,
                currencyCode = pl.CurrencyCode,
                pricesIncludeTax = pl.PricesIncludeTax,
                priority = pl.Priority,
                isActive = pl.IsActive,
                startsAtUtc = pl.StartsAtUtc,
                endsAtUtc = pl.EndsAtUtc,
                entryCount = pl.Entries?.Count ?? 0,
                assignmentCount = pl.Assignments?.Count ?? 0
            }).ToArray<object>()
            : [];

        return new { markets, priceLists };
    }

    private async Task<(bool Found, bool Authorized, string? MimeType, string? Text, string? ErrorMessage)> ReadDynamicTemplateResourceAsync(
        string uri,
        AuthenticatedMcpContext auth,
        string baseUrl,
        CancellationToken ct)
    {
        if (TryExtractGuidAfterPrefix(uri, "merchello://products/", out var productRootId))
        {
            if (!auth.HasScope(McpScopes.CatalogRead) || !auth.HasPermission(MerchelloPermissions.Catalog.Read))
            {
                return (true, false, null, null, "Insufficient scope or permissions to read product resource.");
            }

            var allowed = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
            if (allowed != null && !allowed.Contains(productRootId))
            {
                return (false, true, null, null, $"Product root '{productRootId}' was not found.");
            }

            var productService = serviceProvider.GetService<IProductService>();
            var detail = productService != null ? await productService.GetProductRootWithDetails(productRootId, ct) : null;
            return detail == null
                ? (false, true, null, null, $"Product root '{productRootId}' was not found.")
                : SerializeResourcePayload("application/json", detail);
        }

        if (TryExtractGuidAfterPrefix(uri, "merchello://orders/", out var invoiceId))
        {
            if (!auth.HasScope(McpScopes.OrdersRead) || !auth.HasPermission(MerchelloPermissions.Orders.Read))
            {
                return (true, false, null, null, "Insufficient scope or permissions to read order resource.");
            }

            var invoiceService = serviceProvider.GetService<IInvoiceService>();
            var paymentService = serviceProvider.GetService<IPaymentService>();
            var invoice = invoiceService != null ? await invoiceService.GetInvoiceAsync(invoiceId, ct) : null;
            if (invoice == null || !invoice.StoreId.MatchesStoreScope(storeContext))
            {
                return (false, true, null, null, $"Order/invoice '{invoiceId}' was not found.");
            }

            var paymentStatus = paymentService?.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = invoice.Payments ?? [],
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
                StoreCurrencyCode = invoice.StoreCurrencyCode
            });

            var canReadCustomers = McpCustomerDetails.CanRead(auth);
            return SerializeResourcePayload("application/json", new
            {
                invoiceId = invoice.Id,
                invoiceNumber = invoice.InvoiceNumber,
                dateCreatedUtc = invoice.DateCreated,
                isCancelled = invoice.IsCancelled,
                customerId = invoice.CustomerId,
                customerName = canReadCustomers ? invoice.BillingAddress?.Name : null,
                withheld = McpCustomerDetails.GetWithheldNote(canReadCustomers),
                currencyCode = invoice.CurrencyCode,
                storeCurrencyCode = invoice.StoreCurrencyCode,
                subTotal = invoice.SubTotal,
                tax = invoice.Tax,
                total = invoice.Total,
                totalInStoreCurrency = invoice.TotalInStoreCurrency,
                paymentStatus = paymentStatus != null
                    ? new
                    {
                        status = paymentStatus.Status.ToString(),
                        totalPaid = paymentStatus.TotalPaid,
                        totalRefunded = paymentStatus.TotalRefunded,
                        balanceDue = paymentStatus.BalanceDue
                    }
                    : null,
                orders = (invoice.Orders ?? []).Select(o => new
                {
                    o.Id,
                    status = o.Status.ToString(),
                    o.WarehouseId,
                    o.ShippingCost,
                    lineItemCount = o.LineItems?.Count ?? 0,
                    shipmentCount = o.Shipments?.Count ?? 0
                }).ToList()
            });
        }

        if (TryExtractGuidAfterPrefix(uri, "merchello://customers/", out var customerId))
        {
            if (!auth.HasScope(McpScopes.CustomersRead) || !auth.HasPermission(MerchelloPermissions.Customers.Read))
            {
                return (true, false, null, null, "Insufficient scope or permissions to read customer resource.");
            }

            var customerService = serviceProvider.GetService<ICustomerService>();
            var segmentService = serviceProvider.GetService<ICustomerSegmentService>();
            var customer = customerService != null ? await customerService.GetByIdAsync(customerId, ct) : null;
            if (customer == null || customer.IsAnonymized)
            {
                return (false, true, null, null, $"Customer '{customerId}' was not found.");
            }

            var canReadOrders = McpOrderDetails.CanRead(auth);
            var dto = await customerService!.GetDtoByIdAsync(customerId, ct);
            var segmentIds = segmentService != null ? await segmentService.GetCustomerSegmentIdsAsync(customerId, ct) : [];
            return SerializeResourcePayload("application/json", new
            {
                customer.Id,
                customer.FirstName,
                customer.LastName,
                maskedEmail = SearchCustomersMcpTool.MaskEmail(customer.Email),
                customer.AcceptsMarketing,
                customer.HasAccountTerms,
                customer.TaxExempt,
                customer.Tags,
                orderCount = canReadOrders ? dto?.OrderCount ?? 0 : (int?)null,
                withheld = McpOrderDetails.GetWithheldNote(canReadOrders),
                segmentIds,
                customer.DateCreated
            });
        }

        if (TryExtractGuidAfterPrefix(uri, "merchello://proposals/", out var proposalId))
        {
            var proposalTemplate = TemplateDefinitions.First(t => t.UriTemplate == ProposalTemplateUri);
            if (!IsTemplateAuthorized(proposalTemplate, auth))
            {
                return (true, false, null, null, "Insufficient scope or permissions to read AI action proposal resources.");
            }

            var proposalService = serviceProvider.GetService<IMcpProposalService>();
            var proposal = proposalService != null ? await proposalService.GetProposalAsync(proposalId, ct) : null;
            if (proposal == null || !McpProposalAccessHelper.CanReadProposal(proposal.RequiredPermissions, auth))
            {
                return (false, true, null, null, $"Proposal '{proposalId}' was not found.");
            }

            var cleanBase = baseUrl.TrimEnd('/');
            var reviewUrl = string.IsNullOrWhiteSpace(proposal.ReviewPath)
                ? cleanBase
                : $"{cleanBase}/{proposal.ReviewPath.TrimStart('/')}";
            return SerializeResourcePayload("application/json", new
            {
                proposal.Id,
                proposal.ActionKind,
                proposal.Mode,
                proposal.Status,
                proposal.StatusLabel,
                proposal.Title,
                proposal.Summary,
                proposal.AffectedCount,
                proposal.RequiresTypedConfirm,
                proposal.ConfirmationPhrase,
                proposal.ReviewPath,
                reviewUrl,
                proposal.IsExpired,
                proposal.ExpiresAtUtc,
                proposal.DateCreatedUtc,
                proposal.ExecutedAtUtc,
                proposal.ErrorCode,
                proposal.Preview
            });
        }

        if (TryExtractGuidAfterPrefix(uri, "merchello://datasync/sessions/", out var sessionId))
        {
            if (!auth.HasScope(McpScopes.CatalogRead) || !auth.HasPermission(MerchelloPermissions.Catalog.Read))
            {
                return (true, false, null, null, "Insufficient scope or permissions to read DataSync session resource.");
            }

            var dataSyncService = serviceProvider.GetService<IDataSyncService>();
            var session = dataSyncService != null ? await dataSyncService.GetSessionAsync(sessionId, ct) : null;
            if (session == null)
            {
                return (false, true, null, null, $"DataSync session '{sessionId}' was not found.");
            }

            var allowed = session.EntityType switch
            {
                DataSyncEntityType.Products or DataSyncEntityType.Inventory => auth.HasPermission(MerchelloPermissions.Catalog.Read),
                DataSyncEntityType.Customers => auth.HasScope(McpScopes.CustomersRead) && auth.HasPermission(MerchelloPermissions.Customers.Read),
                DataSyncEntityType.Orders => auth.HasScope(McpScopes.OrdersRead) && auth.HasPermission(MerchelloPermissions.Orders.Read),
                _ => false
            };

            if (!allowed)
            {
                return (true, false, null, null, $"Insufficient permissions to read DataSync session of entity type '{session.EntityType}'.");
            }

            return SerializeResourcePayload("application/json", session);
        }

        return (false, false, null, null, $"Unknown resource URI '{uri}'.");
    }

    private static bool TryExtractGuidAfterPrefix(string uri, string prefix, out Guid id)
    {
        id = Guid.Empty;
        if (!uri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segment = uri[prefix.Length..].Trim().TrimEnd('/');
        return Guid.TryParse(segment, out id);
    }

    private static bool CanViewProposal(string? requiredPermissionsJson, AuthenticatedMcpContext auth) =>
        McpProposalAccessHelper.CanReadProposalJson(requiredPermissionsJson, auth);
}

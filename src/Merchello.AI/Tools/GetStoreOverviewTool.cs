using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Returns a high-level snapshot of the Merchello store configuration, catalog size, warehouses, and active promotions.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.GetStoreOverview,
    "Get Merchello Store Overview",
    ScopeId = MerchelloAIConstants.ToolScopes.AnalyticsRead,
    Tags = ["merchello", "store", "overview", "analytics"])]
public sealed class GetStoreOverviewTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<StoreScopedToolArgs>
{
    public override string Description =>
        "Gets a high-level overview of the Merchello store including store identity, currency, tax display settings, product count, customer count, warehouse count, low-stock count, and active discount count.";

    protected override string? DescribeInvocation(StoreScopedToolArgs args) =>
        string.IsNullOrWhiteSpace(args.StoreKey)
            ? "Loading Merchello store overview"
            : $"Loading Merchello store overview for '{args.StoreKey}'";

    protected override async Task<object> ExecuteAsync(
        StoreScopedToolArgs args,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Reports.Read) &&
            !authorizer.HasPermission(MerchelloPermissions.Settings.Read))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Reports.Read);
        }

        var resolvedStore = await MerchelloAIStoreScopeHelper.ResolveStoreScopeAsync(
            scope.ServiceProvider,
            authorizer,
            args.StoreKey,
            cancellationToken);
        if (resolvedStore.ErrorResult is not null)
        {
            return resolvedStore.ErrorResult;
        }

        using var storeScope = MerchelloAIStoreScopeHelper.BeginResolvedStoreScope(
            scope.ServiceProvider,
            resolvedStore);

        var storeSettingsService = scope.ServiceProvider.GetRequiredService<IMerchelloStoreSettingsService>();
        var productService = scope.ServiceProvider.GetRequiredService<IProductService>();
        var customerService = scope.ServiceProvider.GetRequiredService<ICustomerService>();
        var warehouseService = scope.ServiceProvider.GetRequiredService<IWarehouseService>();
        var discountService = scope.ServiceProvider.GetRequiredService<IDiscountService>();

        var config = await storeSettingsService.GetStoreConfigurationAsync(cancellationToken);
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var productCount = await MerchelloAIStoreScopeHelper.GetScopedProductCountAsync(
            scope.ServiceProvider,
            productService,
            cancellationToken);
        var customerCount = await customerService.GetCountAsync(cancellationToken);
        var warehouses = await warehouseService.GetWarehouses(cancellationToken);
        var lowStockItems = await MerchelloAIStoreScopeHelper.GetScopedLowStockProductsAsync(
            scope.ServiceProvider,
            warehouseService,
            requestedWarehouseId: null,
            cancellationToken);
        var activeDiscounts = await discountService.QueryAsync(
            new DiscountQueryParameters
            {
                Status = DiscountStatus.Active,
                Page = 1,
                PageSize = 1
            },
            cancellationToken);

        // These numbers are part of the reports. Without that permission each one needs the permission for its own area.
        var canReadReports = authorizer.HasPermission(MerchelloPermissions.Reports.Read);
        var canReadCatalog = canReadReports || authorizer.HasPermission(MerchelloPermissions.Catalog.Read);
        var canReadCustomers = canReadReports || authorizer.HasPermission(MerchelloPermissions.Customers.Read);
        var canReadDiscounts = canReadReports || authorizer.HasPermission(MerchelloPermissions.Discounts.Read);

        return new
        {
            storeName = MerchelloAIOutputSanitizer.RedactText(config.Store.Name),
            websiteUrl = MerchelloAIOutputSanitizer.RedactText(config.Store.WebsiteUrl),
            storeCurrencyCode = runtime.Merchello.StoreCurrencyCode,
            defaultShippingCountry = runtime.Merchello.DefaultShippingCountry,
            displayPricesIncTax = config.Store.DisplayPricesIncTax,
            showStockLevels = config.Store.ShowStockLevels,
            lowStockThreshold = config.Store.LowStockThreshold,
            invoiceNumberPrefix = config.Store.InvoiceNumberPrefix,
            counts = new
            {
                products = canReadCatalog ? productCount : (int?)null,
                customers = canReadCustomers ? customerCount : (int?)null,
                warehouses = warehouses.Count,
                lowStockVariants = canReadCatalog ? lowStockItems.Count : (int?)null,
                activeDiscounts = canReadDiscounts ? activeDiscounts.TotalItems : (int?)null
            },
            withheld = MerchelloAIToolResults.JoinWithheldNotes(
                MerchelloAIToolResults.GetWithheldNote("Product and low-stock counts are", canReadCatalog, MerchelloPermissions.Catalog.Read),
                MerchelloAIToolResults.GetWithheldNote("Customer counts are", canReadCustomers, MerchelloPermissions.Customers.Read),
                MerchelloAIToolResults.GetWithheldNote("Discount counts are", canReadDiscounts, MerchelloPermissions.Discounts.Read)),
            warehouses = warehouses.Select(w => new
            {
                id = w.Id,
                name = MerchelloAIOutputSanitizer.WrapText(w.Name),
                code = w.Code
            }).ToList()
        };
    }
}

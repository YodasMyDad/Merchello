using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Searches Merchello products by name, SKU, price range, availability, or stock status.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.SearchProducts,
    "Search Merchello Products",
    ScopeId = MerchelloAIConstants.ToolScopes.CatalogRead,
    Tags = ["merchello", "products", "catalog", "search"])]
public sealed class SearchProductsTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<SearchProductsArgs>
{
    public override string Description =>
        "Searches Merchello catalog products by name or SKU with optional stock status, availability, and price range filters. Returns product IDs, names, SKUs, price ranges, variant counts, and stock/purchase status.";

    protected override string? DescribeInvocation(SearchProductsArgs args)
        => string.IsNullOrWhiteSpace(args.Search)
            ? "Listing Merchello products"
            : $"Searching Merchello products for '{args.Search}'";

    protected override async Task<object> ExecuteAsync(
        SearchProductsArgs args,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Catalog.Read))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Catalog.Read);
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

        var stockFilter = ProductStockStatusFilter.All;
        if (!string.IsNullOrWhiteSpace(args.StockStatus)
            && !Enum.TryParse(args.StockStatus, ignoreCase: true, out stockFilter))
        {
            return MerchelloAIToolResults.InvalidArgument(
                $"Invalid stockStatus '{args.StockStatus}'. Valid values: All, InStock, LowStock, OutOfStock.");
        }

        var availabilityFilter = ProductAvailabilityFilter.All;
        if (!string.IsNullOrWhiteSpace(args.Availability)
            && !Enum.TryParse(args.Availability, ignoreCase: true, out availabilityFilter))
        {
            return MerchelloAIToolResults.InvalidArgument(
                $"Invalid availability '{args.Availability}'. Valid values: All, Available, Unavailable.");
        }

        var storeSettingsService = scope.ServiceProvider.GetRequiredService<IMerchelloStoreSettingsService>();
        var productService = scope.ServiceProvider.GetRequiredService<IProductService>();

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var page = Math.Max(1, args.Page);
        var pageSize = Math.Clamp(args.PageSize, 1, 50);

        var results = await productService.QueryProductsSummary(
            new ProductQueryParameters
            {
                Search = args.Search,
                StockStatusFilter = stockFilter,
                AvailabilityFilter = availabilityFilter,
                MinPrice = args.MinPrice,
                MaxPrice = args.MaxPrice,
                LowStockThreshold = runtime.Merchello.LowStockThreshold,
                CurrentPage = page,
                AmountPerPage = pageSize
            },
            cancellationToken);

        return new
        {
            currencyCode = runtime.Merchello.StoreCurrencyCode,
            page = results.PageIndex,
            totalPages = results.TotalPages,
            totalItems = results.TotalItems,
            items = results.Items.Select(p => new
            {
                productRootId = p.ProductRootId,
                defaultVariantId = p.Id,
                rootName = MerchelloAIOutputSanitizer.WrapText(p.RootName),
                sku = MerchelloAIOutputSanitizer.WrapText(p.Sku),
                price = p.Price,
                minPrice = p.MinPrice,
                maxPrice = p.MaxPrice,
                variantCount = p.VariantCount,
                productTypeName = MerchelloAIOutputSanitizer.WrapText(p.ProductTypeName),
                collectionNames = MerchelloAIOutputSanitizer.WrapList(p.CollectionNames),
                isDigitalProduct = p.IsDigitalProduct,
                purchaseable = p.Purchaseable,
                purchaseStatus = p.PurchaseStatusLabel
            }).ToList()
        };
    }
}

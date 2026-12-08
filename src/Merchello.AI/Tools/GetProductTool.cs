using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Retrieves full details for a Merchello ProductRoot including options, variants, SEO fields, and stock summary.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.GetProduct,
    "Get Merchello Product Details",
    ScopeId = MerchelloAIConstants.ToolScopes.CatalogRead,
    Tags = ["merchello", "products", "catalog", "variants"])]
public sealed class GetProductTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<GetProductArgs>
{
    public override string Description =>
        "Gets complete details for a Merchello product by ProductRootId, including description, SEO metadata, product options, add-ons, variants, prices, stock status, and custom Element Type properties.";

    protected override string? DescribeInvocation(GetProductArgs args)
        => $"Loading Merchello product {args.ProductRootId}";

    protected override async Task<object> ExecuteAsync(
        GetProductArgs args,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Catalog.Read))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Catalog.Read);
        }

        if (await MerchelloAIToolResults.EnsureActiveStoreAccessAsync(scope.ServiceProvider, authorizer, cancellationToken) is { } storeDenied)
        {
            return storeDenied;
        }

        if (args.ProductRootId == Guid.Empty)
        {
            return MerchelloAIToolResults.InvalidArgument("productRootId must be a valid non-empty GUID.");
        }

        var productService = scope.ServiceProvider.GetRequiredService<IProductService>();
        var storeSettingsService = scope.ServiceProvider.GetRequiredService<IMerchelloStoreSettingsService>();

        var product = await productService.GetProductRootWithDetails(args.ProductRootId, cancellationToken);
        if (product is null)
        {
            return MerchelloAIToolResults.NotFound($"Product '{args.ProductRootId}' was not found.");
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);

        return new
        {
            currencyCode = runtime.Merchello.StoreCurrencyCode,
            id = product.Id,
            rootName = product.RootName,
            rootUrl = product.RootUrl,
            productTypeName = product.ProductTypeName,
            taxGroupName = product.TaxGroupName,
            isDigitalProduct = product.IsDigitalProduct,
            aggregateStockStatus = product.AggregateStockStatusLabel,
            description = product.Description,
            seo = new
            {
                pageTitle = product.PageTitle,
                metaDescription = product.MetaDescription,
                canonicalUrl = product.CanonicalUrl,
                noIndex = product.NoIndex
            },
            shoppingFeed = new
            {
                brand = product.ShoppingFeedBrand,
                condition = product.ShoppingFeedCondition,
                googleShoppingFeedCategory = product.GoogleShoppingFeedCategory
            },
            elementTypeAlias = product.ElementTypeAlias,
            elementProperties = product.ElementProperties,
            options = product.ProductOptions.Select(o => new
            {
                o.Name,
                o.Alias,
                o.IsVariant,
                o.IsMultiSelect,
                values = o.Values.Select(v => new
                {
                    v.Name,
                    v.PriceAdjustment,
                    v.SkuSuffix
                }).ToList()
            }).ToList(),
            variants = product.Variants.Select(v => new
            {
                v.Id,
                v.Name,
                v.Sku,
                v.Gtin,
                v.Default,
                v.Price,
                v.CostOfGoods,
                v.OnSale,
                v.PreviousPrice,
                v.AvailableForPurchase,
                v.CanPurchase,
                v.TotalStock,
                v.TotalReservedStock,
                stockStatus = v.StockStatusLabel
            }).ToList()
        };
    }
}

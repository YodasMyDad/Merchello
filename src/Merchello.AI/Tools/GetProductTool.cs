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

        if (args.ProductRootId == Guid.Empty)
        {
            return MerchelloAIToolResults.InvalidArgument("productRootId must be a valid non-empty GUID.");
        }

        var allowedProductRootIds = await MerchelloAIStoreScopeHelper.GetAllowedProductRootIdsAsync(
            scope.ServiceProvider,
            cancellationToken);
        if (allowedProductRootIds is not null && !allowedProductRootIds.Contains(args.ProductRootId))
        {
            return MerchelloAIToolResults.NotFound($"Product '{args.ProductRootId}' was not found.");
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
            rootName = MerchelloAIOutputSanitizer.WrapText(product.RootName),
            rootUrl = MerchelloAIOutputSanitizer.RedactText(product.RootUrl),
            productTypeName = MerchelloAIOutputSanitizer.WrapText(product.ProductTypeName),
            taxGroupName = MerchelloAIOutputSanitizer.WrapText(product.TaxGroupName),
            isDigitalProduct = product.IsDigitalProduct,
            aggregateStockStatus = product.AggregateStockStatusLabel,
            description = MerchelloAIOutputSanitizer.WrapText(product.Description),
            seo = new
            {
                pageTitle = MerchelloAIOutputSanitizer.WrapText(product.PageTitle),
                metaDescription = MerchelloAIOutputSanitizer.WrapText(product.MetaDescription),
                canonicalUrl = MerchelloAIOutputSanitizer.RedactText(product.CanonicalUrl),
                noIndex = product.NoIndex
            },
            shoppingFeed = new
            {
                brand = MerchelloAIOutputSanitizer.WrapText(product.ShoppingFeedBrand),
                condition = MerchelloAIOutputSanitizer.WrapText(product.ShoppingFeedCondition),
                googleShoppingFeedCategory = MerchelloAIOutputSanitizer.WrapText(product.GoogleShoppingFeedCategory)
            },
            elementTypeAlias = product.ElementTypeAlias,
            elementProperties = MerchelloAIOutputSanitizer.SanitizeObjectDictionary(product.ElementProperties),
            options = product.ProductOptions.Select(o => new
            {
                Name = MerchelloAIOutputSanitizer.WrapText(o.Name),
                o.Alias,
                o.IsVariant,
                o.IsMultiSelect,
                values = o.Values.Select(v => new
                {
                    Name = MerchelloAIOutputSanitizer.WrapText(v.Name),
                    v.PriceAdjustment,
                    v.SkuSuffix
                }).ToList()
            }).ToList(),
            variants = product.Variants.Select(v =>
            {
                var sale = Core.Products.Extensions.ProductSalePricingExtensions.GetEffectiveSalePricing(
                    v.Price, v.OnSale, v.PreviousPrice, v.SaleStartUtc, v.SaleEndUtc);
                return new
                {
                    v.Id,
                    Name = MerchelloAIOutputSanitizer.WrapText(v.Name),
                    Sku = MerchelloAIOutputSanitizer.WrapText(v.Sku),
                    v.Gtin,
                    v.Default,
                    Price = sale.EffectivePrice,
                    v.CostOfGoods,
                    OnSale = sale.IsOnSale,
                    PreviousPrice = sale.CompareAtPrice,
                    v.SaleStartUtc,
                    v.SaleEndUtc,
                    v.AvailableForPurchase,
                    v.CanPurchase,
                    v.TotalStock,
                    v.TotalReservedStock,
                    stockStatus = v.StockStatusLabel
                };
            }).ToList()
        };
    }
}

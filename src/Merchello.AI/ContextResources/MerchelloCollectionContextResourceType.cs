using System.Globalization;
using System.Text;
using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Contexts.ResourceTypes;

namespace Merchello.AI.ContextResources;

/// <summary>
/// Native Umbraco.AI Context Resource Type that grounds AI prompts and Copilot with the products,
/// pricing, and availability of a live Merchello product collection.
/// Singleton-safe: resolves all scoped services inside <see cref="IServiceScopeFactory"/>.
/// </summary>
[AIContextResourceType(
    MerchelloAIConstants.ContextResourceTypes.MerchelloCollection,
    "Merchello Collection",
    Description = "Grounds AI with a Merchello product collection and a summary of its live products and pricing.",
    Icon = "icon-folder")]
public sealed class MerchelloCollectionContextResourceType(
    IAIContextResourceTypeInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : AIContextResourceTypeBase<MerchelloCollectionContextResourceSettings, MerchelloCollectionContextResourceData>(infrastructure)
{
    public override async Task<MerchelloCollectionContextResourceData?> ResolveDataAsync(
        MerchelloCollectionContextResourceSettings settings,
        CancellationToken cancellationToken = default)
    {
        var rawCollectionId = settings.CollectionId?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (!Guid.TryParse(rawCollectionId, out var collectionId) || collectionId == Guid.Empty)
        {
            return null;
        }

        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Catalog.Read))
        {
            return null;
        }

        var resolvedStore = await MerchelloAIStoreScopeHelper.ResolveStoreScopeAsync(
            scope.ServiceProvider,
            authorizer,
            requestedStoreKey: settings.StoreId,
            cancellationToken);
        if (resolvedStore.ErrorResult is not null)
        {
            return null;
        }

        using var storeScope = MerchelloAIStoreScopeHelper.BeginResolvedStoreScope(
            scope.ServiceProvider,
            resolvedStore);

        var collectionService = scope.ServiceProvider.GetRequiredService<IProductCollectionService>();
        var productService = scope.ServiceProvider.GetRequiredService<IProductService>();
        var storeSettingsService = scope.ServiceProvider.GetRequiredService<IMerchelloStoreSettingsService>();

        var collection = await collectionService.GetCollection(collectionId, cancellationToken);
        if (collection is null)
        {
            return null;
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var currency = runtime.Merchello.StoreCurrencyCode;
        var maxProducts = Math.Clamp(settings.MaxProducts, 1, 50);

        var page = await productService.QueryProductsSummary(
            new ProductQueryParameters
            {
                CollectionIds = [collectionId],
                CurrentPage = 1,
                AmountPerPage = maxProducts,
                LowStockThreshold = runtime.Merchello.LowStockThreshold
            },
            cancellationToken);

        var allowedProductRootIds = await MerchelloAIStoreScopeHelper.GetAllowedProductRootIdsAsync(
            scope.ServiceProvider,
            cancellationToken);

        // The query already asks only for products of this store, so its total is right. This is a second lock on the list.
        var filteredItems = allowedProductRootIds is null
            ? page.Items.ToList()
            : page.Items.Where(p => allowedProductRootIds.Contains(p.ProductRootId)).ToList();

        var products = filteredItems
            .Select(p =>
            {
                var minPrice = (p.MinPrice ?? p.Price).ToString("0.00", CultureInfo.InvariantCulture);
                var maxPrice = (p.MaxPrice ?? p.Price).ToString("0.00", CultureInfo.InvariantCulture);
                var priceLabel = minPrice == maxPrice ? $"{currency} {minPrice}" : $"{currency} {minPrice}–{maxPrice}";
                var skuPart = string.IsNullOrWhiteSpace(p.Sku) ? string.Empty : $" [{p.Sku}]";
                return $"{p.RootName}{skuPart}: {priceLabel} ({p.VariantCount} variant{(p.VariantCount == 1 ? "" : "s")})";
            })
            .ToList();

        return new MerchelloCollectionContextResourceData
        {
            CollectionId = collection.Id,
            CollectionName = collection.Name ?? "Collection",
            CurrencyCode = currency,
            TotalProducts = page.TotalItems,
            Products = products
        };
    }

    protected override string FormatDataForLlm(MerchelloCollectionContextResourceData data)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## Merchello Collection: {MerchelloAIOutputSanitizer.WrapText(data.CollectionName)}");
        sb.AppendLine($"- **Collection ID**: `{data.CollectionId}`");
        sb.AppendLine($"- **Base Currency**: {data.CurrencyCode}");
        sb.AppendLine($"- **Total Products**: {data.TotalProducts}");

        if (data.Products.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Products");
            foreach (var product in data.Products)
            {
                sb.AppendLine($"- {MerchelloAIOutputSanitizer.WrapText(product)}");
            }
        }

        return sb.ToString().TrimEnd();
    }
}

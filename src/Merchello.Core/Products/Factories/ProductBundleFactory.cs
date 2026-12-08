using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Products.Factories;

/// <summary>
/// Factory for creating <see cref="ProductBundleComponent"/> entities (P5.2).
/// </summary>
public class ProductBundleFactory
{
    public ProductBundleComponent CreateComponent(
        Guid bundleProductId,
        Guid componentProductId,
        int quantity = 1,
        bool isOptional = false,
        decimal? priceAdjustment = null,
        int sortOrder = 0) =>
        new()
        {
            Id = GuidExtensions.NewSequentialGuid,
            BundleProductId = bundleProductId,
            ComponentProductId = componentProductId,
            Quantity = Math.Max(1, quantity),
            IsOptional = isOptional,
            PriceAdjustment = priceAdjustment,
            SortOrder = sortOrder
        };
}

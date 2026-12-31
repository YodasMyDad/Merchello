using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Products.Factories;

public class ProductFactory(SlugHelper slugHelper)
{
    public Product Create(ProductRoot productRoot, string name, decimal price, decimal costOfGoods, string gtin, string sku, bool isDefault, string? variantOptionsKey = null)
    {
        return new Product
        {
            ProductRoot = productRoot,
            Name = name,
            Price = price,
            Gtin = gtin,
            Sku = sku,
            CostOfGoods = costOfGoods,
            Default = isDefault,
            VariantOptionsKey = variantOptionsKey,
            Url = slugHelper.GenerateSlug(name)
        };
    }

    /// <summary>
    /// Makes a product to ask a price for. It holds only what a price needs, so never show or save it.
    /// </summary>
    internal static Product CreateForPricing(Guid id, Guid productRootId, Guid taxGroupId, decimal price) => new()
    {
        Id = id,
        ProductRootId = productRootId,
        ProductRoot = new ProductRoot { Id = productRootId, TaxGroupId = taxGroupId },
        Price = price
    };
}

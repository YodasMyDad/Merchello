using Merchello.Core.Products.Models;
using Merchello.Site.Category.Models;

namespace Merchello.Site.Category.Factories;

/// <summary>
/// Makes products to ask a price for. They hold only what the price resolver reads, so never show or save them.
/// </summary>
public static class CategoryProductFactory
{
    public static Product CreateForPricing(CategoryProduct product) => new()
    {
        Id = product.Id,
        ProductRootId = product.ProductRootId,
        ProductRoot = new ProductRoot { Id = product.ProductRootId, TaxGroupId = product.TaxGroupId },
        Price = product.Price
    };
}

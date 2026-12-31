using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// The regular price of a variant and the sale on top of it, if there is one.
/// </summary>
internal sealed record ProductPrice(decimal Regular, decimal? Sale = null, DateTime? SaleStartUtc = null, DateTime? SaleEndUtc = null)
{
    public bool IsTimed => Sale.HasValue && (SaleStartUtc.HasValue || SaleEndUtc.HasValue);

    public static ProductPrice From(Product variant) =>
        variant.OnSale && variant.PreviousPrice > variant.Price
            ? new ProductPrice(variant.PreviousPrice.Value, variant.Price, variant.SaleStartUtc, variant.SaleEndUtc)
            : new ProductPrice(variant.Price);

    public void ApplyTo(UpdateVariantDto update)
    {
        update.Price = Sale ?? Regular;
        update.OnSale = Sale.HasValue;
        update.PreviousPrice = Sale.HasValue ? Regular : null;
        update.ClearPreviousPrice = !Sale.HasValue;
        update.SaleStartUtc = SaleStartUtc;
        update.ClearSaleStartUtc = !SaleStartUtc.HasValue;
        update.SaleEndUtc = SaleEndUtc;
        update.ClearSaleEndUtc = !SaleEndUtc.HasValue;
    }
}

using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Extensions;

/// <summary>
/// Single source of truth for evaluating product variant sale pricing and scheduled sale windows (<see cref="Product.SaleStartUtc"/> / <see cref="Product.SaleEndUtc"/>).
/// </summary>
public static class ProductSalePricingExtensions
{
    /// <summary>
    /// Computes the active selling price, compare-at price, and sale status for a product variant at <paramref name="utcNow"/>.
    /// </summary>
    public static EffectiveSalePricing GetEffectiveSalePricing(this Product product, DateTime? utcNow = null) =>
        GetEffectiveSalePricing(
            product.Price,
            product.OnSale,
            product.PreviousPrice,
            product.SaleStartUtc,
            product.SaleEndUtc,
            utcNow);

    /// <summary>
    /// Computes the active selling price, compare-at price, and sale status from projected scalar fields.
    /// </summary>
    public static EffectiveSalePricing GetEffectiveSalePricing(
        decimal price,
        bool onSale,
        decimal? previousPrice,
        DateTime? saleStartUtc,
        DateTime? saleEndUtc,
        DateTime? utcNow = null)
    {
        if (!onSale)
        {
            return new EffectiveSalePricing(price, null, false, ProductSaleScheduleStatus.None);
        }

        var now = utcNow ?? DateTime.UtcNow;
        var hasValidCompareAt = previousPrice.HasValue && previousPrice.Value > price;

        if (saleStartUtc.HasValue && now < saleStartUtc.Value)
        {
            return new EffectiveSalePricing(
                hasValidCompareAt ? previousPrice!.Value : price,
                null,
                false,
                ProductSaleScheduleStatus.Scheduled);
        }

        if (saleEndUtc.HasValue && now > saleEndUtc.Value)
        {
            return new EffectiveSalePricing(
                hasValidCompareAt ? previousPrice!.Value : price,
                null,
                false,
                ProductSaleScheduleStatus.Ended);
        }

        return new EffectiveSalePricing(
            price,
            hasValidCompareAt ? previousPrice : null,
            true,
            ProductSaleScheduleStatus.Active);
    }

    /// <summary>
    /// Formats a Google/Meta/TikTok/Pinterest <c>sale_price_effective_date</c> range when a scheduled sale window is configured.
    /// Returns null if neither start nor end date is configured or the sale is not currently active.
    /// </summary>
    public static string? FormatSalePriceEffectiveDate(
        bool onSale,
        decimal price,
        decimal? previousPrice,
        DateTime? saleStartUtc,
        DateTime? saleEndUtc,
        DateTime? utcNow = null)
    {
        if (!saleStartUtc.HasValue && !saleEndUtc.HasValue)
        {
            return null;
        }

        var pricing = GetEffectiveSalePricing(price, onSale, previousPrice, saleStartUtc, saleEndUtc, utcNow);
        if (!pricing.IsOnSale || !pricing.CompareAtPrice.HasValue)
        {
            return null;
        }

        var start = NormalizeAsUtc(saleStartUtc ?? utcNow ?? DateTime.UtcNow);
        var end = saleEndUtc.HasValue
            ? NormalizeAsUtc(saleEndUtc.Value)
            : start.AddYears(1);
        if (end <= start)
        {
            return null;
        }

        return $"{start:yyyy-MM-ddTHH:mm:ssZ}/{end:yyyy-MM-ddTHH:mm:ssZ}";
    }

    private static DateTime NormalizeAsUtc(DateTime value) =>
        value.Kind == DateTimeKind.Local
            ? value.ToUniversalTime()
            : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}

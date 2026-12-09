using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Accounting.Providers.Models;

public class PriceAdjusterContext
{
    public required Basket Basket { get; init; }
    public required string CurrencyCode { get; init; }
    public string? CountryCode { get; init; }
    public string? RegionCode { get; init; }
    public decimal SubTotal { get; init; }
    public decimal Shipping { get; init; }
    public decimal Tax { get; init; }
    public decimal PaymentFee { get; init; }
    public decimal Total { get; init; }
    public List<PriceAdjustment> Adjustments { get; } = [];
}

namespace Merchello.Core.Products.Models;

/// <summary>
/// Context passed into <see cref="Services.Interfaces.IProductPricingResolver"/> for dynamic/formula product pricing (P5.3).
/// </summary>
public class ProductPricingResolutionContext
{
    public required Guid ProductId { get; init; }
    public string? Sku { get; init; }
    public required decimal BasePriceInStoreCurrency { get; init; }
    public decimal? CompareAtPriceInStoreCurrency { get; init; }
    public required string StoreCurrencyCode { get; init; }
    public required string TargetCurrencyCode { get; init; }
    public int Quantity { get; init; } = 1;
    public string? CountryCode { get; init; }
    public Guid? MarketId { get; init; }
    public IReadOnlyList<Guid>? CustomerSegmentIds { get; init; }
    public IReadOnlyList<Guid>? MemberGroupKeys { get; init; }
    public IReadOnlyList<string>? MemberGroupNames { get; init; }
    public bool StorePricesIncludeTax { get; init; }
    public Dictionary<string, string>? CustomProperties { get; init; }
}

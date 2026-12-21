namespace Merchello.Core.Markets.Models;

/// <summary>
/// Authoritative resolved unit price tier derived from <see cref="PriceListEntry"/> quantity breaks.
/// </summary>
public sealed record ResolvedPriceTier
{
    public int MinQuantity { get; init; }

    public int? MaxQuantity { get; init; }

    public decimal UnitPrice { get; init; }

    public decimal? CompareAtPrice { get; init; }

    public string CurrencyCode { get; init; } = "USD";

    public bool PricesIncludeTax { get; init; }

    public Guid? PriceListId { get; init; }

    public Guid? MarketId { get; init; }

    /// <summary>
    /// Resolution source: "MemberTierPriceList", "MarketPriceList", "MarketFormula", or "LiveExchangeRate".
    /// </summary>
    public string Source { get; init; } = "MarketPriceList";
}

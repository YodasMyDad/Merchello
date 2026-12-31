namespace Merchello.Core.Markets.Models;

/// <summary>
/// Authoritative resolved unit price produced by <see cref="Services.Interfaces.IPriceResolutionService"/>.
/// </summary>
public class ResolvedProductPrice
{
    public decimal UnitPrice { get; init; }

    public decimal? CompareAtPrice { get; init; }

    public string CurrencyCode { get; init; } = "USD";

    /// <summary>
    /// True when the price came from a fixed Price List entry override rather than live FX conversion.
    /// Basket/Invoice pipelines preserve <see cref="UnitPrice"/> verbatim to prevent reverse-FX rounding drift.
    /// </summary>
    public bool IsFixedPresentmentOverride { get; init; }

    public Guid? PriceListId { get; init; }

    /// <summary>
    /// The smallest quantity that gets this price: the price list's quantity break, or 1. Null when the resolver does not
    /// say, then a frozen price holds for the quantity it was given for, and more.
    /// </summary>
    public int? MinQuantity { get; init; }

    public Guid? MarketId { get; init; }

    public bool PricesIncludeTax { get; init; }

    /// <summary>
    /// Resolution source: "MemberTierPriceList", "MarketPriceList", "MarketFormula", or "LiveExchangeRate".
    /// </summary>
    public string Source { get; init; } = "LiveExchangeRate";
}

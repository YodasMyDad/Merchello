namespace Merchello.Core.ProductFeeds.Models;

/// <summary>
/// The price of one variant for a new shopper from the feed's country in the feed's currency, after Markets and price
/// lists. The amounts have the same tax basis as the price they come from: see <see cref="PricesIncludeTax"/>.
/// </summary>
public sealed record ProductFeedResolvedPrice
{
    /// <summary>
    /// What one unit costs, in the feed currency, before rounding of a live conversion.
    /// </summary>
    public required decimal UnitPrice { get; init; }

    /// <summary>
    /// The higher price before the sale, in the feed currency. Null when the variant is not on sale at this price.
    /// </summary>
    public decimal? CompareAtPrice { get; init; }

    /// <summary>
    /// <see cref="UnitPrice"/> in the store currency, to compare it with other store amounts.
    /// </summary>
    public required decimal UnitPriceInStoreCurrency { get; init; }

    /// <summary>
    /// <see cref="UnitPriceInStoreCurrency"/> without tax, to work out a margin: a cost never includes tax.
    /// </summary>
    public decimal? NetUnitPriceInStoreCurrency { get; init; }

    /// <summary>
    /// True when the amounts include tax. A Market or price list can differ from the store here.
    /// </summary>
    public required bool PricesIncludeTax { get; init; }

    /// <summary>
    /// The price list that set the price, or null when it comes from the catalogue price of the variant.
    /// </summary>
    public Guid? PriceListId { get; init; }

    public bool IsOnSale => CompareAtPrice > UnitPrice;
}

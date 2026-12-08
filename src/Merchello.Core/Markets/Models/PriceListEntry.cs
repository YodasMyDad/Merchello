using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Markets.Models;

/// <summary>
/// Exact per-product, per-currency price override (optionally tiered by MinQuantity) inside a <see cref="PriceList"/>.
/// </summary>
public class PriceListEntry
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid PriceListId { get; set; }

    public Guid ProductId { get; set; }

    public string CurrencyCode { get; set; } = "USD";

    public decimal Price { get; set; }

    public decimal? CompareAtPrice { get; set; }

    /// <summary>
    /// Minimum quantity threshold for this price tier (1 = default base price).
    /// </summary>
    public int MinQuantity { get; set; } = 1;

    /// <summary>
    /// Optional entry-level gross-tax override. Null inherits PriceList / Market / Store setting.
    /// </summary>
    public bool? PricesIncludeTax { get; set; }

    public PriceList? PriceList { get; set; }
}

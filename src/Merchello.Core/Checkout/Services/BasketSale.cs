using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// What is sold in a basket, in one currency: that of the store, or that of the shopper with every amount converted first,
/// as on the order.
/// </summary>
internal sealed record BasketSale
{
    public required string CurrencyCode { get; init; }

    /// <summary>From <see cref="CurrencyCode"/> to the store currency.</summary>
    public required decimal ToStoreRate { get; init; }

    /// <summary>The lines of the basket.</summary>
    public required List<LineItem> Goods { get; init; }

    /// <summary>Lines for what price adjusters add or take off. The order has them, the basket itself does not.</summary>
    public List<LineItem> Adjustments { get; init; } = [];

    public required decimal Shipping { get; init; }

    public required decimal TaxableShipping { get; init; }

    public List<LineItem> LineItems => Adjustments.Count == 0 ? Goods : [.. Goods, .. Adjustments];

    /// <summary>What price adjusters charge. A basket does not count it as part of its subtotal.</summary>
    public decimal AddedCharges => Adjustments.Where(li => li.IsPriceAdjustmentCharge()).Sum(li => li.Amount * li.Quantity);
}

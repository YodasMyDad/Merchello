namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// What one subscription charges on each renewal.
/// </summary>
public sealed record SubscriptionRenewalQuote
{
    public required string CurrencyCode { get; init; }

    /// <summary>
    /// The product price for one unit, with the tax the renewal collects.
    /// </summary>
    public required decimal UnitAmount { get; init; }

    public required int Quantity { get; init; }

    /// <summary>
    /// Whether <see cref="UnitAmount"/> contains tax.
    /// </summary>
    public bool TaxIncluded { get; init; }

    /// <summary>
    /// Whether the price in the catalog or price list was tax inclusive.
    /// </summary>
    public bool PricesIncludeTax { get; init; }

    public decimal ProductTaxRate { get; init; }

    /// <summary>
    /// The delivery terms. Null for a digital product.
    /// </summary>
    public SubscriptionRenewalShipping? Shipping { get; init; }

    /// <summary>
    /// The payment providers that charge their own price for this plan instead, and nothing for delivery on top of it.
    /// </summary>
    public IReadOnlyList<string> PlanPriceProviders { get; init; } = [];

    /// <summary>
    /// What each renewal charges in full.
    /// </summary>
    public decimal RenewalTotal => (UnitAmount * Quantity) + (Shipping?.Amount ?? 0m);

    /// <summary>
    /// False while the delivery cost cannot be known yet, because there is no address or no delivery option.
    /// </summary>
    public bool IsShippingKnown { get; init; } = true;
}

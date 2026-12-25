namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// The delivery terms of a subscription's renewals, as the shopper accepted them. Kept on the order line that starts the
/// subscription and on the subscription. A subscription without this record was sold before renewals charged delivery: it
/// never gets any.
/// </summary>
public sealed record SubscriptionRenewalShipping
{
    public RenewalShippingMode Mode { get; init; }

    /// <summary>
    /// What each renewal charges for delivery, tax included, in the subscription's currency.
    /// </summary>
    public decimal Amount { get; init; }

    /// <summary>
    /// The tax rate (percent) contained in <see cref="Amount"/>.
    /// </summary>
    public decimal TaxRate { get; init; }

    /// <summary>
    /// The delivery cost before tax rules were applied, in the subscription's currency.
    /// </summary>
    public decimal RawCost { get; init; }

    /// <summary>
    /// Whether <see cref="RawCost"/> includes the tax of the store's home country.
    /// </summary>
    public bool RawCostIncludesTax { get; init; }

    /// <summary>
    /// The tax rate (percent) of the product when the amount was worked out.
    /// </summary>
    public decimal ProductTaxRate { get; init; }

    /// <summary>
    /// Whether the buyer was tax exempt.
    /// </summary>
    public bool IsTaxExempt { get; init; }

    /// <summary>
    /// The quantity and destination the amount is for. An order that was edited before it was paid gets a new amount.
    /// </summary>
    public int Quantity { get; init; }

    public string? CountryCode { get; init; }

    public string? RegionCode { get; init; }

    /// <summary>
    /// Whether the payment provider bills product and delivery as one amount with quantity 1. Quantities and prices that
    /// the provider reports then say nothing about the product.
    /// </summary>
    public bool IsBilledAsOneAmount { get; init; }
}

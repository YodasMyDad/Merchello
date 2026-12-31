using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Checkout.Services.Parameters;

/// <summary>
/// Parameters for calculating the amounts of a basket in the currency of the shopper.
/// </summary>
public class PresentmentTotalsParameters
{
    /// <summary>
    /// The basket, already calculated in the store currency.
    /// </summary>
    public required Basket Basket { get; init; }

    /// <summary>
    /// Delivery in the store currency, as quoted.
    /// </summary>
    public required decimal ShippingAmount { get; init; }

    /// <summary>
    /// The part of <see cref="ShippingAmount"/> that is taxed.
    /// </summary>
    public required decimal TaxableShippingAmount { get; init; }

    public string? ShippingCountryCode { get; init; }

    public string? ShippingRegionCode { get; init; }

    /// <summary>
    /// The currency that the shopper pays in.
    /// </summary>
    public required string PresentmentCurrency { get; init; }

    public required string StoreCurrency { get; init; }

    /// <summary>
    /// How many units of the store currency one unit of <see cref="PresentmentCurrency"/> is worth. Amounts are divided by it.
    /// Null when both currencies are the same.
    /// </summary>
    public decimal? PricingRate { get; init; }

    /// <summary>
    /// The delivery of each order. An invoice converts them one by one, so with more than one order the sum can differ by a cent.
    /// </summary>
    public IReadOnlyList<OrderShippingAmount>? OrderShipping { get; init; }

    /// <summary>
    /// Whether the buyer pays no tax. When null it is worked out from the basket and its customer.
    /// </summary>
    public bool? IsTaxExempt { get; init; }

    public string? TaxExemptionNumber { get; init; }
}

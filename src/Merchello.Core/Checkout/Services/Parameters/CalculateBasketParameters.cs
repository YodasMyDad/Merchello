using Merchello.Core.Checkout.Models;
using Merchello.Core.DraftOrders.Models;

namespace Merchello.Core.Checkout.Services.Parameters;

/// <summary>
/// Parameters for calculating a basket
/// </summary>
public class CalculateBasketParameters
{
    /// <summary>
    /// The basket to calculate
    /// </summary>
    public required Basket Basket { get; init; }

    /// <summary>
    /// Country code for shipping/tax. When null, uses DefaultShippingCountry from settings.
    /// </summary>
    public string? CountryCode { get; init; }

    /// <summary>
    /// Optional region/state code for shipping/tax. When null, falls back to the basket's shipping address region.
    /// </summary>
    public string? RegionCode { get; init; }

    /// <summary>
    /// Whether shipping should be taxable. When null (default), queries the tax provider config.
    /// </summary>
    public bool? IsShippingTaxable { get; init; }

    /// <summary>
    /// When set, use this shipping amount instead of auto-selecting from quotes.
    /// Used when the user has explicitly selected a shipping option.
    /// </summary>
    public decimal? ShippingAmountOverride { get; init; }

    /// <summary>
    /// Optional portion of shipping that is taxable (excluding providers whose rates already include tax).
    /// When null, all of ShippingAmount is treated as taxable (subject to shipping tax configuration).
    /// </summary>
    public decimal? TaxableShippingAmountOverride { get; init; }

    /// <summary>
    /// Optional delivery charges that make up <see cref="ShippingAmountOverride"/>, when the basket is sent from several
    /// places. In another currency each is converted on its own, as on the orders.
    /// </summary>
    public IReadOnlyList<ShippingCharge>? ShippingCharges { get; init; }

    /// <summary>
    /// Optional selected payment provider alias for payment method fee / surcharge calculation.
    /// </summary>
    public string? SelectedPaymentProviderAlias { get; set; }

    /// <summary>
    /// Optional selected payment method alias for payment method fee / surcharge calculation.
    /// </summary>
    public string? SelectedPaymentMethodAlias { get; set; }

    /// <summary>
    /// When true, explicitly clears any previously persisted selected payment provider/method
    /// from protected basket metadata so stale payment fees are removed (e.g. null selection,
    /// zero-total orders, or express checkout).
    /// </summary>
    public bool ClearPaymentMethodSelection { get; init; }

    /// <summary>
    /// Optional warehouse ID to resolve the origin tax address from when <see cref="Tax.Models.TaxCalculationSource.Origin"/>
    /// is enabled (e.g., the selected Click &amp; Collect pickup warehouse).
    /// </summary>
    public Guid? OriginWarehouseIdOverride { get; init; }

    /// <summary>
    /// Set while staff save a draft order or make an order from it.
    /// </summary>
    internal QuoteCalculation? QuoteCalculation { get; init; }
}

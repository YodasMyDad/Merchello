using Merchello.Core.Settings.Models;

namespace Merchello.Core.Tax.Services.Models;

/// <summary>
/// Input for calculating complete order tax including line items (products) AND shipping.
/// Use this for checkout totals and invoices.
/// </summary>
public class OrderTaxInput
{
    /// <summary>
    /// Taxable line items with their totals, tax rates, and pre-calculated discount amounts.
    /// </summary>
    public required IReadOnlyList<TaxableItemWithDiscounts> TaxableItems { get; init; }

    /// <summary>
    /// Total unlinked (order-level) before-tax discount to be pro-rated across all taxable items.
    /// Should be negative (e.g., -10.00 for a $10 discount).
    /// </summary>
    public decimal UnlinkedBeforeTaxDiscountTotal { get; init; }

    /// <summary>
    /// Total of all taxable line item amounts (used for pro-rating order-level discounts).
    /// </summary>
    public decimal TotalTaxableAmount { get; init; }

    /// <summary>
    /// Shipping amount to potentially apply tax to.
    /// </summary>
    public decimal ShippingAmount { get; init; }

    /// <summary>
    /// Whether shipping should be taxed. Should come from ITaxProviderManager.GetShippingTaxConfigurationAsync().
    /// </summary>
    public bool IsShippingTaxable { get; init; }

    /// <summary>
    /// The specific shipping tax rate to use. Should come from ITaxProviderManager.GetShippingTaxConfigurationAsync().
    /// - null = use proportional calculation (weighted average of line item rates)
    /// - 0m = shipping is explicitly not taxable
    /// - positive value = use this specific rate percentage (e.g., 20 for 20%)
    /// </summary>
    public decimal? ShippingTaxRate { get; init; }

    /// <summary>
    /// Rounding mode controlling unit, line, or order-total tax rounding.
    /// Default preserves existing Merchello 2.x per-line rounding.
    /// </summary>
    public OrderRoundingMode RoundingMode { get; init; } = OrderRoundingMode.Default;

    /// <summary>
    /// Optional payment method fee amount in calculation currency.
    /// </summary>
    public decimal PaymentFeeAmount { get; init; }

    /// <summary>
    /// Whether the payment method fee is taxable.
    /// </summary>
    public bool IsPaymentFeeTaxable { get; init; }

    /// <summary>
    /// Tax rate percentage applied to the payment method fee when <see cref="IsPaymentFeeTaxable"/> is true.
    /// </summary>
    public decimal PaymentFeeTaxRate { get; init; }

    /// <summary>
    /// When true, catalog item prices already include tax (gross pricing, P4.1) and tax is backed out.
    /// Defaults to false (tax-exclusive NET pricing) for 100% backward compatibility.
    /// </summary>
    public bool PricesIncludeTax { get; init; }

    /// <summary>
    /// When true, shipping amounts already include tax and shipping tax is backed out rather than added.
    /// </summary>
    public bool ShippingPricesIncludeTax { get; init; }

    /// <summary>
    /// When true alongside <see cref="PricesIncludeTax"/>, strips embedded home-country VAT and applies destination VAT.
    /// </summary>
    public bool EnableCrossBorderDynamicVat { get; init; }

    /// <summary>
    /// Optional store home tax rate percentage fallback used when stripping embedded VAT for B2B tax-exempt or cross-border orders.
    /// </summary>
    public decimal? HomeTaxRate { get; init; }

    /// <summary>
    /// When true, the customer/order is tax-exempt. Under gross pricing, strips embedded home VAT so the buyer pays true NET.
    /// </summary>
    public bool IsTaxExempt { get; init; }
}

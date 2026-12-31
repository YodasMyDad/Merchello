using Merchello.Core.Accounting.Models;
using Merchello.Core.Settings.Models;

namespace Merchello.Core.Accounting.Services.Parameters;

/// <summary>
/// Parameters for calculating totals from line items
/// </summary>
public class CalculateLineItemsParameters
{
    /// <summary>
    /// All line items including products, custom items, and discounts
    /// </summary>
    public required List<LineItem> LineItems { get; init; }

    /// <summary>
    /// Gross shipping cost before any FreeShipping discounts.
    /// </summary>
    public required decimal ShippingAmount { get; init; }

    /// <summary>
    /// Optional portion of ShippingAmount that is taxable (excluding carriers whose rates already include tax).
    /// When null, defaults to ShippingAmount.
    /// </summary>
    public decimal? TaxableShippingAmount { get; init; }

    /// <summary>
    /// Currency code for rounding
    /// </summary>
    public required string CurrencyCode { get; init; }

    /// <summary>
    /// Whether shipping is taxable. Should come from ITaxProviderManager.GetShippingTaxConfigurationAsync().
    /// </summary>
    public bool IsShippingTaxable { get; init; } = true;

    /// <summary>
    /// The specific shipping tax rate to use. Should come from ITaxProviderManager.GetShippingTaxConfigurationAsync().
    /// - null = use proportional calculation (weighted average of line item rates, EU/UK VAT compliant)
    /// - 0m = shipping is explicitly not taxable
    /// - positive value = use this specific rate percentage (e.g., 20 for 20%)
    /// </summary>
    public decimal? ShippingTaxRate { get; init; }

    /// <summary>
    /// When true, the customer or invoice is tax-exempt so all product and shipping taxes are zeroed.
    /// </summary>
    public bool IsTaxExempt { get; init; }

    /// <summary>
    /// Controls order/line tax rounding mode (Default preserves legacy 2.x rounding).
    /// </summary>
    public OrderRoundingMode RoundingMode { get; init; } = OrderRoundingMode.Default;

    /// <summary>
    /// Optional explicit payment method fee amount in calculation currency (overrides LineItemType.PaymentFee sum when set).
    /// </summary>
    public decimal? PaymentFeeAmount { get; init; }

    /// <summary>
    /// Whether the explicit payment fee is taxable.
    /// </summary>
    public bool IsPaymentFeeTaxable { get; init; }

    /// <summary>
    /// Tax rate percentage applied to the explicit payment fee when taxable.
    /// </summary>
    public decimal PaymentFeeTaxRate { get; init; }

    /// <summary>
    /// When true, product/addon prices already include tax (gross pricing, P4.1).
    /// </summary>
    public bool PricesIncludeTax { get; init; }

    /// <summary>
    /// When true, shipping amounts already include tax (P4.1).
    /// </summary>
    public bool ShippingPricesIncludeTax { get; init; }

    /// <summary>
    /// When true alongside <see cref="PricesIncludeTax"/>, strips embedded home-country VAT and applies destination VAT.
    /// </summary>
    public bool EnableCrossBorderDynamicVat { get; init; }

    /// <summary>
    /// Optional home-country embedded tax rate percentage fallback for gross-pricing B2B tax-exempt or cross-border VAT stripping.
    /// </summary>
    public decimal? HomeTaxRate { get; init; }

    /// <summary>
    /// Optional per-tax-group home tax rates for accurate multi-rate VAT stripping under gross pricing.
    /// </summary>
    public IReadOnlyDictionary<Guid, decimal>? HomeTaxRatesByGroup { get; init; }

    /// <summary>
    /// Tax a tax provider returned, by line item ID. Only used for lines priced without tax in an order that also has
    /// lines priced with tax, so the total holds the provider's tax and not our own estimate.
    /// </summary>
    public IReadOnlyDictionary<Guid, decimal>? ProviderTaxByLineItemId { get; init; }
}

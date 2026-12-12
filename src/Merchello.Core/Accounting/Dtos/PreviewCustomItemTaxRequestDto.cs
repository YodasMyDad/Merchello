namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Request DTO for previewing tax calculation on a custom item
/// </summary>
public class PreviewCustomItemTaxRequestDto
{
    /// <summary>
    /// Unit price of the custom item
    /// </summary>
    public decimal Price { get; set; }

    /// <summary>
    /// Quantity of items
    /// </summary>
    public int Quantity { get; set; }

    /// <summary>
    /// Tax group ID (null for no tax)
    /// </summary>
    public Guid? TaxGroupId { get; set; }

    /// <summary>
    /// Total add-on price adjustment per unit.
    /// </summary>
    public decimal AddonsTotal { get; set; }

    /// <summary>
    /// Optional ISO 4217 currency code for rounding (defaults to store currency).
    /// </summary>
    public string? CurrencyCode { get; set; }

    /// <summary>
    /// Optional destination ISO country code for geographic tax rate lookup.
    /// </summary>
    public string? ShippingCountryCode { get; set; }

    /// <summary>
    /// Optional destination region/state code for geographic tax rate lookup.
    /// </summary>
    public string? ShippingRegionCode { get; set; }

    /// <summary>
    /// Optional override indicating whether the entered price is tax-inclusive (gross).
    /// When omitted, defaults to the active store's runtime <c>PricesIncludeTax</c> setting.
    /// </summary>
    public bool? PricesIncludeTax { get; set; }

    /// <summary>
    /// Whether the target order/customer is tax-exempt (strips embedded VAT when gross pricing is active).
    /// </summary>
    public bool IsTaxExempt { get; set; }
}

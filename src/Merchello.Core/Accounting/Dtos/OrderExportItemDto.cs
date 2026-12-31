namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// DTO for order export CSV data
/// </summary>
public class OrderExportItemDto
{
    public string InvoiceNumber { get; set; } = string.Empty;
    public DateTime InvoiceDate { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string BillingName { get; set; } = string.Empty;
    /// <summary>
    /// True when the tax is already part of the subtotal and shipping, so it does not come on top.
    /// </summary>
    public bool PricesIncludeTax { get; set; }
    public decimal SubTotal { get; set; }
    public decimal Discount { get; set; }
    public decimal PaymentFee { get; set; }
    public decimal Tax { get; set; }
    public decimal Shipping { get; set; }
    /// <summary>
    /// What was added to the total after tax, such as an amount rounded up for charity. Below zero when it was taken off.
    /// </summary>
    public decimal AdjustmentsAfterTax { get; set; }
    public decimal Total { get; set; }
    public string CurrencyCode { get; set; } = string.Empty;
    public string StoreCurrencyCode { get; set; } = string.Empty;
    public decimal? SubTotalInStoreCurrency { get; set; }
    public decimal? DiscountInStoreCurrency { get; set; }
    public decimal? PaymentFeeInStoreCurrency { get; set; }
    public decimal? TaxInStoreCurrency { get; set; }
    public decimal? ShippingInStoreCurrency { get; set; }
    public decimal? AdjustmentsAfterTaxInStoreCurrency { get; set; }
    public decimal? TotalInStoreCurrency { get; set; }
}

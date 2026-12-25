namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Result of previewing invoice edit calculations.
/// All calculations are performed server-side - this is the single source of truth.
/// </summary>
public class PreviewEditResultDto
{
    public string CurrencyCode { get; set; } = string.Empty;
    public string CurrencySymbol { get; set; } = string.Empty;
    public string StoreCurrencyCode { get; set; } = string.Empty;
    public string StoreCurrencySymbol { get; set; } = string.Empty;
    public decimal? PricingExchangeRate { get; set; }

    /// <summary>
    /// Subtotal before discounts (products + custom items)
    /// </summary>
    public decimal SubTotal { get; set; }

    /// <summary>
    /// Total discount amount (always positive)
    /// </summary>
    public decimal DiscountTotal { get; set; }

    /// <summary>
    /// Subtotal after discounts (SubTotal - DiscountTotal)
    /// </summary>
    public decimal AdjustedSubTotal { get; set; }

    /// <summary>
    /// The subtotal in the terms of the shown line prices. Differs from <see cref="SubTotal"/> when tax was taken out of
    /// the prices, for example for an exempt buyer.
    /// </summary>
    public decimal ShownSubTotal { get; set; }

    /// <summary>
    /// The discount that goes with <see cref="ShownSubTotal"/> (always positive).
    /// </summary>
    public decimal ShownDiscountTotal { get; set; }

    /// <summary>
    /// <see cref="ShownSubTotal"/> less <see cref="ShownDiscountTotal"/>.
    /// </summary>
    public decimal ShownAdjustedSubTotal { get; set; }

    /// <summary>
    /// The shipping to show in the summary, so that the rows add up to the total: with its tax when the tax is shown as
    /// included, without it when tax has a row of its own.
    /// </summary>
    public decimal ShownShippingTotal { get; set; }

    /// <summary>
    /// The payment fee to show in the summary, on the same basis.
    /// </summary>
    public decimal ShownPaymentFee { get; set; }

    /// <summary>
    /// What was added to the total after tax, such as an amount rounded up for charity. Below zero when it was taken off.
    /// </summary>
    public decimal AdjustmentsAfterTax { get; set; }

    /// <summary>
    /// Total shipping cost across all orders
    /// </summary>
    public decimal ShippingTotal { get; set; }

    /// <summary>
    /// Tax amount calculated on discounted amounts
    /// </summary>
    public decimal Tax { get; set; }

    /// <summary>
    /// The store's tax provider gave no answer, so <see cref="Tax"/> is worked out from the store's own rates. The edit cannot
    /// be saved until the provider answers, and the total can then be another one: never charge this total.
    /// </summary>
    public bool IsTaxEstimated { get; set; }

    /// <summary>
    /// Whether <see cref="SubTotal"/> and <see cref="DiscountTotal"/> include tax. True as soon as one item's price does.
    /// </summary>
    public bool PricesIncludeTax { get; set; }

    /// <summary>
    /// Grand total (AdjustedSubTotal + Tax + ShippingTotal)
    /// </summary>
    public decimal Total { get; set; }
    public decimal? TotalInStoreCurrency { get; set; }

    /// <summary>
    /// Net amount already paid on this invoice
    /// </summary>
    public decimal AmountPaid { get; set; }

    /// <summary>
    /// Projected remaining balance due after applying the proposed edit
    /// </summary>
    public decimal BalanceDue { get; set; }

    /// <summary>
    /// Projected overpayment / refund needed after applying the proposed edit
    /// </summary>
    public decimal CreditDue { get; set; }

    /// <summary>
    /// Per-line-item calculated totals for display
    /// </summary>
    public List<LineItemPreviewDto> LineItems { get; set; } = [];

    /// <summary>
    /// What the edit does to each discount that is already on the invoice, for whole orders and for single lines.
    /// </summary>
    public List<DiscountPreviewDto>? Discounts { get; set; }

    /// <summary>
    /// Validation warnings (e.g., discount exceeds item value)
    /// </summary>
    public List<string> Warnings { get; set; } = [];
}

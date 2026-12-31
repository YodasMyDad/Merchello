namespace Merchello.Core.DraftOrders.Models;

/// <summary>
/// What the buyer of a quote pays for the address they have chosen, in the currency of the quote. A basket keeps store
/// currency, so these are what checkout shows and the invoice charges, to the penny.
/// </summary>
internal sealed record QuoteAmounts
{
    public decimal SubTotal { get; init; }

    public decimal Discount { get; init; }

    public decimal AdjustedSubTotal { get; init; }

    public decimal Shipping { get; init; }

    public decimal Tax { get; init; }

    public decimal PaymentFee { get; init; }

    public decimal PaymentFeeTax { get; init; }

    public decimal Total { get; init; }

    /// <summary>The tax rate of the delivery charge in percent, or null when it is not taxed.</summary>
    public decimal? ShippingTaxRate { get; init; }

    /// <summary>
    /// False when the order goes to another country or region than the quote was made for, so its tax was worked out again.
    /// </summary>
    public bool IsTaxAsQuoted { get; init; }

    /// <summary>The country these amounts and the tax rates of the lines are for, or null before the buyer has one.</summary>
    public string? CountryCode { get; init; }

    /// <summary>The region these amounts and the tax rates of the lines are for, or null.</summary>
    public string? RegionCode { get; init; }
}

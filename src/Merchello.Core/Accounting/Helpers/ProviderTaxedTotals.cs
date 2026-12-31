namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// The totals of a <see cref="ProviderTaxedSale"/>.
/// </summary>
internal sealed record ProviderTaxedTotals
{
    public required decimal SubTotal { get; init; }
    public required decimal Discount { get; init; }
    public required decimal AdjustedSubTotal { get; init; }

    /// <summary>The delivery charge before its discount.</summary>
    public required decimal Shipping { get; init; }

    /// <summary>The delivery charge after its discount.</summary>
    public required decimal NetShipping { get; init; }

    public required decimal PaymentFee { get; init; }
    public required decimal PaymentFeeTax { get; init; }

    /// <summary>The provider's tax on the lines.</summary>
    public required decimal LineTax { get; init; }

    /// <summary>The provider's tax on the delivery.</summary>
    public required decimal ShippingTax { get; init; }

    /// <summary>All tax, with that of the payment fee.</summary>
    public required decimal Tax { get; init; }

    public required decimal Total { get; init; }
}

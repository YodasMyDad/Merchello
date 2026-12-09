namespace Merchello.Core.Payments.Models;

/// <summary>
/// Lightweight line item summary supplied on <see cref="PaymentRequest"/> for gateways that
/// require itemized order lines (e.g., Klarna, Kustom, Nets Easy, Mollie Klarna).
/// </summary>
public class PaymentRequestLineItem
{
    /// <summary>
    /// Product or fee display name.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// Optional SKU or line reference.
    /// </summary>
    public string? Sku { get; init; }

    /// <summary>
    /// Line quantity (minimum 1).
    /// </summary>
    public int Quantity { get; init; } = 1;

    /// <summary>
    /// Unit price in invoice presentment currency (tax-inclusive when <see cref="TaxAmount"/> is included in <see cref="TotalAmount"/>).
    /// </summary>
    public decimal UnitPrice { get; init; }

    /// <summary>
    /// Line total in invoice presentment currency (gross, including line tax).
    /// </summary>
    public decimal TotalAmount { get; init; }

    /// <summary>
    /// Line tax amount in invoice presentment currency.
    /// </summary>
    public decimal TaxAmount { get; init; }

    /// <summary>
    /// Effective tax rate percentage (e.g., 20 for 20%).
    /// </summary>
    public decimal TaxRate { get; init; }

    /// <summary>
    /// Line category (e.g., "physical", "digital", "shipping_fee", "discount", "surcharge").
    /// </summary>
    public string Type { get; init; } = "physical";
}

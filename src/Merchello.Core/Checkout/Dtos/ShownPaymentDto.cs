namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// A payment as the customer sees it on the confirmation and order status pages.
/// </summary>
public class ShownPaymentDto
{
    /// <summary>
    /// Name of the payment method, for example "Visa ending in 4242" or "Gift Card (GC-****-Q2MB)".
    /// </summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>
    /// The amount in the currency of the order.
    /// </summary>
    public decimal Amount { get; set; }

    public string FormattedAmount { get; set; } = string.Empty;

    public bool IsGiftCard { get; set; }
}

namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Whether an earlier payment stops the current basket from being paid.
/// </summary>
public class PaymentHoldDto
{
    /// <summary>
    /// True when the basket must not be charged yet.
    /// </summary>
    public bool IsHeld { get; set; }

    /// <summary>
    /// Explains the hold to the shopper.
    /// </summary>
    public string? Message { get; set; }

    /// <summary>
    /// Checkout translation key for <see cref="Message"/>.
    /// </summary>
    public string? MessageKey { get; set; }

    /// <summary>
    /// True when the shopper may choose to pay again. Warn them first that both payments could go through.
    /// </summary>
    public bool CanPayAnotherWay { get; set; }

    /// <summary>
    /// The idempotency keys that paying again must use, because their payments may still be charged. Forget all others.
    /// Null when the server does not know the order.
    /// </summary>
    public List<string>? OpenPaymentKeys { get; set; }
}

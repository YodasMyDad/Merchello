namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Whether a payment session can still be charged.
/// </summary>
public class CheckPaymentSessionResultDto
{
    /// <summary>
    /// True when the session matches the current basket, addresses, delivery, discounts and total.
    /// Only then may it be charged. When false, start a new session.
    /// </summary>
    public bool IsCurrent { get; set; }

    /// <summary>
    /// Set when this basket must not be charged at all, for example because an earlier payment is still being
    /// confirmed. Show it to the shopper and do not start a new session.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Checkout translation key for <see cref="ErrorMessage"/>.
    /// </summary>
    public string? ErrorMessageKey { get; set; }
}

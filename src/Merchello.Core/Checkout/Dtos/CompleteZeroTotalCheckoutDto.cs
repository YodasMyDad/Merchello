namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Optional request body for completing a zero-value ($0.00) checkout order.
/// </summary>
public class CompleteZeroTotalCheckoutDto
{
    /// <summary>
    /// Optional client-generated idempotency key to prevent duplicate submissions.
    /// </summary>
    public string? IdempotencyKey { get; set; }
}

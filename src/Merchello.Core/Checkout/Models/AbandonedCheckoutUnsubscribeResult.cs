namespace Merchello.Core.Checkout.Models;

/// <summary>
/// Result of processing a signed abandoned-checkout recovery email unsubscribe token.
/// </summary>
public class AbandonedCheckoutUnsubscribeResult
{
    public bool Success { get; set; }
    public AbandonedCheckoutUnsubscribeStatus Status { get; set; } = AbandonedCheckoutUnsubscribeStatus.Invalid;
    public string? Email { get; set; }
    public string? MaskedEmail { get; set; }
    public string Message { get; set; } = string.Empty;
    public int UpdatedCount { get; set; }
}

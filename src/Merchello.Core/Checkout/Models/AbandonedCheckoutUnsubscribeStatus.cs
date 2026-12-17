namespace Merchello.Core.Checkout.Models;

/// <summary>
/// Structured outcome status for processing a signed abandoned-checkout recovery email unsubscribe token.
/// </summary>
public enum AbandonedCheckoutUnsubscribeStatus
{
    Invalid = 0,
    MissingToken = 10,
    Unsubscribed = 20
}

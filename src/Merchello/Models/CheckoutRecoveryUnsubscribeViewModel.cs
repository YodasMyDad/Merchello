using Merchello.Core.Checkout.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Models;

/// <summary>
/// View model for rendering the abandoned-cart recovery email unsubscribe page.
/// </summary>
public class CheckoutRecoveryUnsubscribeViewModel(
    CheckoutSettings settings,
    StoreSettings store,
    string? token,
    bool isProcessed,
    bool isSuccess,
    string message,
    string? maskedEmail = null)
    : CheckoutViewModel(CheckoutStep.Information, settings, store)
{
    public string? Token { get; } = token;
    public bool IsProcessed { get; } = isProcessed;
    public bool IsSuccess { get; } = isSuccess;
    public string Message { get; } = message;
    public string? MaskedEmail { get; } = maskedEmail;
}

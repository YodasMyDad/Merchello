using Merchello.Core.Checkout.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Models;

/// <summary>
/// View model for rendering the marketing double-opt-in confirmation page.
/// </summary>
public class MarketingConsentConfirmViewModel(
    CheckoutSettings settings,
    StoreSettings store,
    string? token,
    bool isProcessed,
    bool isSuccess,
    string message,
    string confirmActionUrl,
    string? maskedEmail = null,
    string? messageKey = null)
    : CheckoutViewModel(CheckoutStep.Information, settings, store)
{
    public override bool HasTokenInAddress { get; init; } = true;
    public string? Token { get; } = token;
    public bool IsProcessed { get; } = isProcessed;
    public bool IsSuccess { get; } = isSuccess;
    public string Message { get; } = message;
    public string? MessageKey { get; } = messageKey;
    public string ConfirmActionUrl { get; } = confirmActionUrl;
    public string? MaskedEmail { get; } = maskedEmail;
}

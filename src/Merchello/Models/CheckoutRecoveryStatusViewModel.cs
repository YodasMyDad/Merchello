using Merchello.Core.Checkout.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Models;

/// <summary>
/// View model for rendering customer-facing abandoned-cart recovery status pages
/// (expired, invalid, already completed, basket missing, rate limited).
/// </summary>
public class CheckoutRecoveryStatusViewModel(
    CheckoutSettings settings,
    StoreSettings store,
    string statusCode,
    string heading,
    string message)
    : CheckoutViewModel(CheckoutStep.Information, settings, store)
{
    public override bool HasTokenInAddress { get; init; } = true;
    public string StatusCode { get; } = statusCode;
    public string Heading { get; } = heading;
    public string Message { get; } = message;

    /// <summary>Where the customer signs in, when that is what the page asks for.</summary>
    public string? SignInUrl { get; init; }
}

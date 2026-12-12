using Merchello.Core.Checkout.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Models;

/// <summary>
/// View model for the password reset page.
/// </summary>
public class PasswordResetViewModel
{
    /// <summary>
    /// Email address from the reset link.
    /// </summary>
    public string Email { get; set; } = "";

    /// <summary>
    /// Reset token from the reset link.
    /// </summary>
    public string Token { get; set; } = "";

    /// <summary>
    /// Whether the token is valid.
    /// </summary>
    public bool TokenValid { get; set; }

    /// <summary>
    /// Error message if the token is invalid or expired.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Resolved runtime checkout branding settings (populated asynchronously by controller).
    /// </summary>
    public CheckoutSettings? CheckoutSettings { get; set; }

    /// <summary>
    /// Resolved runtime store settings (populated asynchronously by controller).
    /// </summary>
    public StoreSettings? StoreSettings { get; set; }

    /// <summary>
    /// Culture code for localization.
    /// </summary>
    public string Culture { get; set; } = "en";

    /// <summary>
    /// Localized checkout strings for the view.
    /// </summary>
    public Dictionary<string, string> LocalizedStrings { get; set; } = [];

    /// <summary>
    /// Base checkout URL for the active store (e.g. "/checkout" or "/uk/checkout").
    /// </summary>
    public string CheckoutBaseUrl { get; init; } = "/checkout";

    /// <summary>
    /// Base home URL for the active store (e.g. "/" or "/uk/").
    /// </summary>
    public string StoreHomeUrl { get; init; } = "/";
}
